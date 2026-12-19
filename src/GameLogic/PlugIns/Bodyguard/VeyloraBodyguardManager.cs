// <copyright file="VeyloraBodyguardManager.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using System.Collections.Concurrent;
using System.Threading;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Pathfinding;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Manages rented bodyguard sessions, atomic payments, VIP daily allowances, DC grace periods,
/// map restrictions, and respawn lifecycles.
/// </summary>
public sealed class VeyloraBodyguardManager
{
    private const int DbSyncIntervalSeconds = 30;
    private const int MaxMuNameLength = 10;

    private readonly ConcurrentDictionary<Guid, ActiveSession> _activeByAccountId = new();
    private readonly ConcurrentDictionary<Guid, string> _forbiddenPausedByAccountId = new();
    private readonly ConcurrentDictionary<string, byte> _activeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _accountLocks = new();
    private readonly ConcurrentDictionary<(Guid AccountId, DateOnly Day), BodyguardDailyUsage> _inMemoryDailyUsage = new();

    /// <summary>Gets the shared singleton manager instance.</summary>
    public static VeyloraBodyguardManager Instance { get; } = new();

    /// <summary>Gets or sets the active VIP tier lookup callback.</summary>
    public static Func<Guid, CancellationToken, Task<string?>>? VipTierProvider { get; set; }

    /// <summary>Gets or sets the optional fallback VIP boolean lookup callback.</summary>
    public static Func<Guid, CancellationToken, ValueTask<bool>>? VipAccountChecker { get; set; }

    /// <summary>Gets or sets the current configuration snapshot (updated by <see cref="VeyloraBodyguardPlugIn"/>).</summary>
    public VeyloraBodyguardConfiguration Configuration { get; set; } = new();

    /// <summary>
    /// Computes the remaining rental seconds and DC grace seconds after <paramref name="elapsedSeconds"/> offline.
    /// The grace pool is finite per rental and never resets on reconnect.
    /// </summary>
    public static (int NewRemainingSeconds, int NewDcGraceSeconds) ApplyOfflineElapsed(
        int remainingSeconds,
        int dcGraceRemainingSeconds,
        int elapsedSeconds)
    {
        var safeElapsed = Math.Max(0, elapsedSeconds);
        var graceUsed = Math.Min(Math.Max(0, dcGraceRemainingSeconds), safeElapsed);
        var newGrace = Math.Max(0, dcGraceRemainingSeconds) - graceUsed;
        var billable = safeElapsed - graceUsed;
        var newRemaining = Math.Max(0, remainingSeconds - billable);
        return (newRemaining, newGrace);
    }

    /// <summary>
    /// Parses a <c>/rent ...</c> chat command without executing side effects.
    /// </summary>
    public static RentCommandParseResult ParseRentCommand(string rawCommand, int maxHours = 3)
    {
        var parts = (rawCommand ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length <= 1)
        {
            return new RentCommandParseResult(RentCommandAction.ShowHelp, null, 1, null, null);
        }

        var sub = parts[1].ToLowerInvariant();
        if (sub is "stop" or "off" or "cancel")
        {
            return new RentCommandParseResult(RentCommandAction.Stop, null, 0, null, null);
        }

        if (sub is "resume" or "call")
        {
            return new RentCommandParseResult(RentCommandAction.Resume, null, 0, null, null);
        }

        var classSpec = VeyloraBodyguardGearService.ResolveClassSpec(sub);
        if (classSpec is null)
        {
            return new RentCommandParseResult(RentCommandAction.InvalidArgs, null, 0, null, "invalid_class");
        }

        var hours = 1;
        string? currency = null;

        if (parts.Length == 2)
        {
            // Currency omitted on purpose: caller must display payment options and NOT charge.
            return new RentCommandParseResult(RentCommandAction.MissingCurrency, classSpec, 1, null, null);
        }

        if (parts.Length == 3)
        {
            var arg2 = parts[2].ToLowerInvariant();
            if (int.TryParse(arg2, out var parsedHours))
            {
                if (parsedHours < 1 || parsedHours > maxHours)
                {
                    return new RentCommandParseResult(RentCommandAction.InvalidArgs, classSpec, parsedHours, null, "invalid_hours");
                }

                // `/rent bk 2` -> currency still omitted.
                return new RentCommandParseResult(RentCommandAction.MissingCurrency, classSpec, parsedHours, null, null);
            }

            currency = NormalizeCurrency(arg2);
            if (currency is null)
            {
                return new RentCommandParseResult(RentCommandAction.InvalidArgs, classSpec, 1, null, "invalid_currency");
            }

            return new RentCommandParseResult(RentCommandAction.Start, classSpec, 1, currency, null);
        }

        // 4+ parts: /rent <class> <hours> <currency>
        if (!int.TryParse(parts[2], out hours) || hours < 1 || hours > maxHours)
        {
            return new RentCommandParseResult(RentCommandAction.InvalidArgs, classSpec, hours, null, "invalid_hours");
        }

        currency = NormalizeCurrency(parts[3]);
        if (currency is null)
        {
            return new RentCommandParseResult(RentCommandAction.InvalidArgs, classSpec, hours, null, "invalid_currency");
        }

        return new RentCommandParseResult(RentCommandAction.Start, classSpec, hours, currency, null);
    }

    /// <summary>Checks whether the owner's current map or mini-game forbids bodyguards.</summary>
    public static bool IsMapForbiddenForBodyguard(Player owner, VeyloraBodyguardConfiguration config)
    {
        if (owner.CurrentMiniGame is not null)
        {
            return true;
        }

        var mapNum = owner.CurrentMap?.Definition.Number;
        if (mapNum is null)
        {
            return true;
        }

        return config.GetForbiddenMapSet().Contains(mapNum.Value);
    }

    /// <summary>Gets the current server day (UTC+3) for daily VIP/GP allowance tracking.</summary>
    public static DateOnly GetCurrentQuotaDay() => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));

    /// <summary>Gets whether the given account ID currently has an active spawned bodyguard.</summary>
    public bool HasActiveBodyguard(Guid accountId) => this._activeByAccountId.ContainsKey(accountId);

    /// <summary>Allocates a unique bodyguard name (`&lt;= 10` characters) starting with <c>Guard_&lt;CLASS&gt;</c>.</summary>
    public string AllocateUniqueName(string classCode)
    {
        var preferred = $"Guard_{classCode}";
        if (preferred.Length <= MaxMuNameLength && this._activeNames.TryAdd(preferred, 0))
        {
            return preferred;
        }

        for (var i = 2; i <= 999; i++)
        {
            var candidate = $"Guard_{classCode}{i}";
            if (candidate.Length > MaxMuNameLength)
            {
                candidate = $"G_{classCode}{i}";
            }

            if (candidate.Length > MaxMuNameLength)
            {
                candidate = candidate[..MaxMuNameLength];
            }

            if (this._activeNames.TryAdd(candidate, 0))
            {
                return candidate;
            }
        }

        var fallback = $"G_{Guid.NewGuid():N}"[..MaxMuNameLength];
        this._activeNames.TryAdd(fallback, 0);
        return fallback;
    }

    /// <summary>Releases a previously allocated bodyguard name.</summary>
    public void ReleaseName(string name)
    {
        if (!string.IsNullOrEmpty(name))
        {
            this._activeNames.TryRemove(name, out _);
        }
    }

    /// <summary>
    /// Validates balance/quota/party, spawns the bodyguard, joins the owner's party,
    /// and atomically charges WCoin/GP or records VIP usage only after spawn + party succeed.
    /// </summary>
    public async ValueTask<(bool Success, string Message)> StartRentalAsync(
        Player owner,
        VeyloraBodyguardGearService.BodyguardClassSpec classSpec,
        int hours,
        string currency)
    {
        var lang = GetLang(owner);
        var cfg = this.Configuration;
        if (!cfg.Enabled)
        {
            return (false, Localize(lang,
                "[Bodyguard] Kiralik bot sistemi su anda kapali.",
                "[Bodyguard] Rented bodyguard system is currently disabled.",
                "[Bodyguard] El sistema de guardaespaldas esta desactivado.",
                "[Bodyguard] O sistema de guarda-costas esta desativado.",
                "[Bodyguard] Система аренды телохранителя сейчас отключена."));
        }

        if (owner.Account is not { } account || owner.SelectedCharacter is not { } ownerChar || owner.CurrentMap is null)
        {
            return (false, Localize(lang,
                "[Bodyguard] Oyunda ve haritada olmalisiniz.",
                "[Bodyguard] You must be in the world on a valid map.",
                "[Bodyguard] Debes estar en el mundo en un mapa valido.",
                "[Bodyguard] Voce precisa estar no mundo em um mapa valido.",
                "[Bodyguard] Вы должны находиться в игре на карте."));
        }

        if (!string.IsNullOrEmpty(account.LoginName) && owner.GameContext.OfflinePlayerManager.IsActive(account.LoginName))
        {
            return (false, Localize(lang,
                "[Bodyguard] /offlevel aktifken kiralik bot kullanilamaz.",
                "[Bodyguard] You cannot use a bodyguard while /offlevel is active.",
                "[Bodyguard] No puedes usar guardaespaldas mientras /offlevel este activo.",
                "[Bodyguard] Nao e possivel usar guarda-costas com /offlevel ativo.",
                "[Bodyguard] Нельзя использовать телохранителя во время активного /offlevel."));
        }

        if (IsMapForbiddenForBodyguard(owner, cfg))
        {
            return (false, Localize(lang,
                "[Bodyguard] Bu harita/etkinlikte kiralik bot cagiralamaz (BC/DS/CC/Boss/Siege yasak).",
                "[Bodyguard] Bodyguards are disabled on event/boss/siege maps.",
                "[Bodyguard] Los guardaespaldas estan desactivados en mapas de evento/jefe.",
                "[Bodyguard] Guarda-costas sao desativados em mapas de evento/chefe.",
                "[Bodyguard] Телохранители отключены на картах событий и боссов."));
        }

        var accountId = account.GetId();
        var acctLock = this._accountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await acctLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this._activeByAccountId.ContainsKey(accountId))
            {
                return (false, Localize(lang,
                    "[Bodyguard] Zaten aktif bir kiralik botunuz var. Bitirmek icin: /rent stop",
                    "[Bodyguard] You already have an active bodyguard. Use /rent stop to dismiss it.",
                    "[Bodyguard] Ya tienes un guardaespaldas activo. Usa /rent stop para despedirlo.",
                    "[Bodyguard] Voce ja possui um guarda-costas ativo. Use /rent stop para dispensar.",
                    "[Bodyguard] У вас уже есть активный телохранитель. Отключить: /rent stop"));
            }

            if (VeyloraBodyguardRepository.GetOpenRentalAsync is not null)
            {
                var openRecord = await VeyloraBodyguardRepository.GetOpenRentalAsync(accountId, CancellationToken.None).ConfigureAwait(false);
                if (openRecord is not null)
                {
                    return (false, Localize(lang,
                        "[Bodyguard] Devam eden veya duraklatilmis kiralamaniz var. Geri cagirmak icin /rent resume veya bitirmek icin /rent stop yazin.",
                        "[Bodyguard] You have an open/paused rental. Type /rent resume to recall or /rent stop to end it.",
                        "[Bodyguard] Tienes un alquiler pausado. Escribe /rent resume o /rent stop.",
                        "[Bodyguard] Voce tem um aluguel pausado. Digite /rent resume ou /rent stop.",
                        "[Bodyguard] У вас есть активная/приостановленная аренда. Введите /rent resume или /rent stop."));
                }
            }

            var today = GetCurrentQuotaDay();
            var dailyUsage = await this.GetDailyUsageInternalAsync(accountId, today).ConfigureAwait(false);

            int wcoinCost = 0;
            int gpCost = 0;
            int durationSeconds = hours * 3600;
            int initialVipConsumeSeconds = 0;

            if (currency == "wc")
            {
                wcoinCost = cfg.WCoinPerHour * hours;
                if (account.WCoinC < wcoinCost)
                {
                    return (false, Localize(lang,
                        $"[Bodyguard] Yetersiz WCoin! Gereken: {wcoinCost} WC, Mevcut: {account.WCoinC} WC.",
                        $"[Bodyguard] Insufficient WCoin! Required: {wcoinCost} WC, Available: {account.WCoinC} WC.",
                        $"[Bodyguard] WCoin insuficiente! Requerido: {wcoinCost} WC, Disponible: {account.WCoinC} WC.",
                        $"[Bodyguard] WCoin insuficiente! Necessario: {wcoinCost} WC, Disponivel: {account.WCoinC} WC.",
                        $"[Bodyguard] Недостаточно WCoin! Нужно: {wcoinCost} WC, У вас: {account.WCoinC} WC."));
                }
            }
            else if (currency == "gp")
            {
                if (cfg.MaxDailyGpHours > 0)
                {
                    var maxGpSeconds = cfg.MaxDailyGpHours * 3600;
                    if (dailyUsage.GpUsedSeconds + durationSeconds > maxGpSeconds)
                    {
                        var leftMin = Math.Max(0, (maxGpSeconds - dailyUsage.GpUsedSeconds) / 60);
                        return (false, Localize(lang,
                            $"[Bodyguard] Gunluk GP kiralama limitiniz doldu ({cfg.MaxDailyGpHours} saat/gun). Kalan: {leftMin} dk.",
                            $"[Bodyguard] Daily GP rental limit reached ({cfg.MaxDailyGpHours}h/day). Remaining: {leftMin}m.",
                            $"[Bodyguard] Limite diario GP alcanzado ({cfg.MaxDailyGpHours}h/dia). Restante: {leftMin}m.",
                            $"[Bodyguard] Limite diario de GP atingido ({cfg.MaxDailyGpHours}h/dia). Restante: {leftMin}m.",
                            $"[Bodyguard] Дневной лимит аренды за GP исчерпан ({cfg.MaxDailyGpHours}ч/день). Осталось: {leftMin} мин."));
                    }
                }

                gpCost = cfg.GoblinPointsPerHour * hours;
                if (account.GoblinPoints < gpCost)
                {
                    return (false, Localize(lang,
                        $"[Bodyguard] Yetersiz Goblin Point! Gereken: {gpCost} GP, Mevcut: {account.GoblinPoints} GP.",
                        $"[Bodyguard] Insufficient Goblin Points! Required: {gpCost} GP, Available: {account.GoblinPoints} GP.",
                        $"[Bodyguard] Goblin Points insuficientes! Requerido: {gpCost} GP, Disponible: {account.GoblinPoints} GP.",
                        $"[Bodyguard] Goblin Points insuficientes! Necessario: {gpCost} GP, Disponivel: {account.GoblinPoints} GP.",
                        $"[Bodyguard] Недостаточно Goblin Point! Нужно: {gpCost} GP, У вас: {account.GoblinPoints} GP."));
                }
            }
            else if (currency == "vip")
            {
                var isVip = await IsAccountVipAsync(accountId).ConfigureAwait(false);
                if (!isVip)
                {
                    return (false, Localize(lang,
                        "[Bodyguard] Ucretsiz VIP hakki sadece aktif VIP uyeler icindir.",
                        "[Bodyguard] Free VIP bodyguard rental is only available to active VIP members.",
                        "[Bodyguard] El alquiler VIP gratuito es solo para miembros VIP activos.",
                        "[Bodyguard] O aluguel VIP gratuito e apenas para membros VIP ativos.",
                        "[Bodyguard] Бесплатная VIP аренда доступна только активным VIP игрокам."));
                }

                var vipMaxSeconds = Math.Max(0, cfg.VipDailyFreeMinutes * 60);
                var vipRemaining = Math.Max(0, vipMaxSeconds - dailyUsage.VipUsedSeconds);
                if (vipRemaining <= 0)
                {
                    return (false, Localize(lang,
                        $"[Bodyguard] Bugunku ucretsiz VIP hakkiniz ({cfg.VipDailyFreeMinutes} dk) doldu.",
                        $"[Bodyguard] Your daily free VIP allowance ({cfg.VipDailyFreeMinutes}m) is exhausted.",
                        $"[Bodyguard] Tu cuota VIP diaria gratuita ({cfg.VipDailyFreeMinutes}m) se agoto.",
                        $"[Bodyguard] Sua cota diaria VIP gratuita ({cfg.VipDailyFreeMinutes}m) acabou.",
                        $"[Bodyguard] Ваш дневной бесплатный VIP лимит ({cfg.VipDailyFreeMinutes} мин) исчерпан."));
                }

                durationSeconds = Math.Min(durationSeconds, vipRemaining);
                initialVipConsumeSeconds = Math.Min(vipRemaining, Math.Max(60, cfg.VipMinSessionMinutes * 60));
            }

            var rental = new BodyguardRentalRecord
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                CharacterId = ownerChar.Id,
                CharacterName = ownerChar.Name,
                ClassCode = classSpec.Code,
                CurrencyType = currency,
                RemainingSeconds = durationSeconds,
                DcGraceRemainingSeconds = Math.Max(0, cfg.DcGraceSeconds),
                Status = "active",
                DisconnectedAtUtc = null,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            var spawnResult = await this.SpawnAndAttachToPartyAsync(owner, rental, classSpec).ConfigureAwait(false);
            if (!spawnResult.Success || spawnResult.Session is null)
            {
                return (false, Localize(lang,
                    "[Bodyguard] Bot olusturulamadi (odeme alinamadi). Lutfen tekrar deneyin.",
                    "[Bodyguard] Failed to spawn bodyguard (not charged). Please try again.",
                    "[Bodyguard] No se pudo invocar el guardaespaldas (no cobrado).",
                    "[Bodyguard] Falha ao invocar guarda-costas (nao cobrado).",
                    "[Bodyguard] Не удалось призвать телохранителя (оплата не списана)."));
            }

            // Spawn + Party succeeded -> now atomically charge payment & persist rental.
            try
            {
                if (wcoinCost > 0)
                {
                    account.WCoinC -= wcoinCost;
                    await owner.SaveProgressAsync().ConfigureAwait(false);
                }
                else if (gpCost > 0)
                {
                    account.GoblinPoints -= gpCost;
                    await owner.SaveProgressAsync().ConfigureAwait(false);
                    await this.AddDailyUsageInternalAsync(accountId, today, 0, durationSeconds).ConfigureAwait(false);
                }
                else if (currency == "vip")
                {
                    spawnResult.Session.VipChargedUpfrontSeconds = initialVipConsumeSeconds;
                    await this.AddDailyUsageInternalAsync(accountId, today, initialVipConsumeSeconds, 0).ConfigureAwait(false);
                }

                if (VeyloraBodyguardRepository.InsertRentalAsync is not null)
                {
                    await VeyloraBodyguardRepository.InsertRentalAsync(rental, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                owner.Logger.LogError(ex, "Failed to persist bodyguard payment/rental for {Player}; rolling back.", owner.Name);
                await this.DespawnSessionAsync(spawnResult.Session).ConfigureAwait(false);
                if (wcoinCost > 0)
                {
                    account.WCoinC += wcoinCost;
                    await owner.SaveProgressAsync().ConfigureAwait(false);
                }
                else if (gpCost > 0)
                {
                    account.GoblinPoints += gpCost;
                    await owner.SaveProgressAsync().ConfigureAwait(false);
                }

                return (false, Localize(lang,
                    "[Bodyguard] Odeme kaydedilemedi, islem iptal edildi (iade yapildi).",
                    "[Bodyguard] Payment persistence failed; rental cancelled (refunded).",
                    "[Bodyguard] Error al registrar pago; alquiler cancelado (reembolsado).",
                    "[Bodyguard] Falha ao salvar pagamento; aluguel cancelado (reembolsado).",
                    "[Bodyguard] Ошибка сохранения оплаты; аренда отменена (возврат средств)."));
            }

            var mins = durationSeconds / 60;
            var costText = currency switch
            {
                "wc" => $"{wcoinCost} WCoin",
                "gp" => $"{gpCost} GP",
                _ => $"VIP ({mins} dk)",
            };
            return (true, Localize(lang,
                $"[Bodyguard] {spawnResult.Session.Bot.Name} ({classSpec.Code}) yaninizda cagrildi! Sure: {mins} dk | Odeme: {costText}",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} ({classSpec.Code}) spawned alongside you! Duration: {mins}m | Paid: {costText}",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} ({classSpec.Code}) invocado junto a ti! Duracion: {mins}m | Pago: {costText}",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} ({classSpec.Code}) invocado ao seu lado! Duracao: {mins}m | Pago: {costText}",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} ({classSpec.Code}) призван рядом с вами! Время: {mins} мин | Оплата: {costText}"));
        }
        finally
        {
            acctLock.Release();
        }
    }

    /// <summary>Stops and permanently ends the owner's active or paused bodyguard rental.</summary>
    public async ValueTask<string> StopRentalByCommandAsync(Player owner)
    {
        var lang = GetLang(owner);
        if (owner.Account is not { } account)
        {
            return string.Empty;
        }

        var accountId = account.GetId();
        var acctLock = this._accountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await acctLock.WaitAsync().ConfigureAwait(false);
        try
        {
            this._forbiddenPausedByAccountId.TryRemove(accountId, out _);

            if (this._activeByAccountId.TryRemove(accountId, out var session))
            {
                await this.FinalizeVipBillingForSessionAsync(session).ConfigureAwait(false);
                await this.DespawnSessionAsync(session).ConfigureAwait(false);
                if (VeyloraBodyguardRepository.MarkRentalEndedAsync is not null)
                {
                    await VeyloraBodyguardRepository.MarkRentalEndedAsync(session.Rental.Id, CancellationToken.None).ConfigureAwait(false);
                }

                return Localize(lang,
                    $"[Bodyguard] {session.Bot.Name} gonderildi ve kiralama sonlandirildi.",
                    $"[Bodyguard] {session.Bot.Name} dismissed and rental ended.",
                    $"[Bodyguard] {session.Bot.Name} despedido y alquiler finalizado.",
                    $"[Bodyguard] {session.Bot.Name} dispensado e aluguel encerrado.",
                    $"[Bodyguard] {session.Bot.Name} отозван, аренда завершена.");
            }

            if (VeyloraBodyguardRepository.GetOpenRentalAsync is not null)
            {
                var openRecord = await VeyloraBodyguardRepository.GetOpenRentalAsync(accountId, CancellationToken.None).ConfigureAwait(false);
                if (openRecord is not null)
                {
                    if (VeyloraBodyguardRepository.MarkRentalEndedAsync is not null)
                    {
                        await VeyloraBodyguardRepository.MarkRentalEndedAsync(openRecord.Id, CancellationToken.None).ConfigureAwait(false);
                    }

                    return Localize(lang,
                        "[Bodyguard] Bekleyen kiralama kaydiniz sonlandirildi.",
                        "[Bodyguard] Your paused bodyguard rental has been ended.",
                        "[Bodyguard] Tu alquiler pausado ha finalizado.",
                        "[Bodyguard] Seu aluguel pausado foi encerrado.",
                        "[Bodyguard] Ваша приостановленная аренда завершена.");
                }
            }

            return Localize(lang,
                "[Bodyguard] Aktif bir kiralik botunuz bulunmuyor.",
                "[Bodyguard] You do not have an active bodyguard rental.",
                "[Bodyguard] No tienes un guardaespaldas activo.",
                "[Bodyguard] Voce nao possui um aluguel ativo.",
                "[Bodyguard] У вас нет активной аренды телохранителя.");
        }
        finally
        {
            acctLock.Release();
        }
    }

    /// <summary>Resumes an active/paused rental if the owner is on a valid map and has party space.</summary>
    public async ValueTask<string> ResumeRentalAsync(Player owner, bool autoOnEnterWorld = false)
    {
        var lang = GetLang(owner);
        var cfg = this.Configuration;
        if (!cfg.Enabled || owner.Account is not { } account || owner.SelectedCharacter is not { } ownerChar || owner.CurrentMap is null)
        {
            return string.Empty;
        }

        var accountId = account.GetId();
        if (this._activeByAccountId.ContainsKey(accountId))
        {
            return autoOnEnterWorld ? string.Empty : Localize(lang,
                "[Bodyguard] Bodyguard zaten yaninizda.",
                "[Bodyguard] Your bodyguard is already active.",
                "[Bodyguard] Tu guardaespaldas ya esta activo.",
                "[Bodyguard] Seu guarda-costas ja esta ativo.",
                "[Bodyguard] Ваш телохранитель уже рядом с вами.");
        }

        var acctLock = this._accountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await acctLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this._activeByAccountId.ContainsKey(accountId))
            {
                return string.Empty;
            }

            if (VeyloraBodyguardRepository.GetOpenRentalAsync is null)
            {
                return string.Empty;
            }

            var rental = await VeyloraBodyguardRepository.GetOpenRentalAsync(accountId, CancellationToken.None).ConfigureAwait(false);
            if (rental is null || rental.CharacterId != ownerChar.Id)
            {
                return autoOnEnterWorld ? string.Empty : Localize(lang,
                    "[Bodyguard] Geri cagrilacak kiralama kaydi bulunamadi.",
                    "[Bodyguard] No active or paused bodyguard rental found for this character.",
                    "[Bodyguard] No se encontro alquiler activo para este personaje.",
                    "[Bodyguard] Nenhum aluguel encontrado para este personagem.",
                    "[Bodyguard] Для этого персонажа нет активной или приостановленной аренды.");
            }

            if (rental.Status == "paused_dc" && rental.DisconnectedAtUtc is { } dcAt)
            {
                var elapsed = (int)Math.Max(0, (DateTime.UtcNow - dcAt).TotalSeconds);
                var (newRem, newGrace) = ApplyOfflineElapsed(rental.RemainingSeconds, rental.DcGraceRemainingSeconds, elapsed);
                rental.RemainingSeconds = newRem;
                rental.DcGraceRemainingSeconds = newGrace;
            }

            if (rental.CurrencyType == "vip")
            {
                // Cap remaining VIP rental to today's remaining daily allowance (unused daily quota never rolls over).
                var isVip = await IsAccountVipAsync(accountId).ConfigureAwait(false);
                var today = GetCurrentQuotaDay();
                var usage = await this.GetDailyUsageInternalAsync(accountId, today).ConfigureAwait(false);
                var vipLeft = isVip ? Math.Max(0, (cfg.VipDailyFreeMinutes * 60) - usage.VipUsedSeconds) : 0;
                rental.RemainingSeconds = Math.Min(rental.RemainingSeconds, vipLeft);
            }

            if (rental.RemainingSeconds <= 0)
            {
                if (VeyloraBodyguardRepository.MarkRentalEndedAsync is not null)
                {
                    await VeyloraBodyguardRepository.MarkRentalEndedAsync(rental.Id, CancellationToken.None).ConfigureAwait(false);
                }

                this._forbiddenPausedByAccountId.TryRemove(accountId, out _);
                return Localize(lang,
                    "[Bodyguard] Kiralama sureniz doldu.",
                    "[Bodyguard] Your bodyguard rental has expired.",
                    "[Bodyguard] Tu alquiler de guardaespaldas ha expirado.",
                    "[Bodyguard] Seu aluguel de guarda-costas expirou.",
                    "[Bodyguard] Время аренды телохранителя истекло.");
            }

            if (IsMapForbiddenForBodyguard(owner, cfg))
            {
                this._forbiddenPausedByAccountId[accountId] = ownerChar.Name;
                if (VeyloraBodyguardRepository.UpdateRentalStateAsync is not null)
                {
                    await VeyloraBodyguardRepository.UpdateRentalStateAsync(
                        rental.Id,
                        rental.RemainingSeconds,
                        rental.DcGraceRemainingSeconds,
                        "paused_dc",
                        DateTime.UtcNow,
                        CancellationToken.None).ConfigureAwait(false);
                }

                return Localize(lang,
                    "[Bodyguard] Etkinlik haritasinda oldugunuz icin bot bekletiliyor; cikinca /rent resume yazin.",
                    "[Bodyguard] Bodyguard paused while on event map; type /rent resume when back.",
                    "[Bodyguard] Guardaespaldas en pausa en mapa de evento; usa /rent resume al volver.",
                    "[Bodyguard] Guarda-costas pausado no mapa de evento; use /rent resume ao voltar.",
                    "[Bodyguard] Телохранитель на паузе на карте события; вернитесь и введите /rent resume.");
            }

            var classSpec = VeyloraBodyguardGearService.ResolveClassSpec(rental.ClassCode);
            if (classSpec is null)
            {
                return string.Empty;
            }

            rental.Status = "active";
            rental.DisconnectedAtUtc = null;
            rental.UpdatedAtUtc = DateTime.UtcNow;

            var spawnResult = await this.SpawnAndAttachToPartyAsync(owner, rental, classSpec).ConfigureAwait(false);
            if (!spawnResult.Success || spawnResult.Session is null)
            {
                return Localize(lang,
                    "[Bodyguard] Parti dolu oldugu icin bot cagrilamadi. Yer acip /rent resume yazin.",
                    "[Bodyguard] Could not recall bodyguard (party may be full). Type /rent resume once free.",
                    "[Bodyguard] No se pudo re-invocar (grupo lleno). Usa /rent resume.",
                    "[Bodyguard] Nao foi possivel chamar novamente (party cheia). Use /rent resume.",
                    "[Bodyguard] Не удалось призвать (возможно, группа полна). Введите /rent resume.");
            }

            this._forbiddenPausedByAccountId.TryRemove(accountId, out _);
            if (VeyloraBodyguardRepository.UpdateRentalStateAsync is not null)
            {
                await VeyloraBodyguardRepository.UpdateRentalStateAsync(
                    rental.Id,
                    rental.RemainingSeconds,
                    rental.DcGraceRemainingSeconds,
                    "active",
                    null,
                    CancellationToken.None).ConfigureAwait(false);
            }

            var remMin = Math.Max(1, rental.RemainingSeconds / 60);
            var graceMin = rental.DcGraceRemainingSeconds / 60;
            return Localize(lang,
                $"[Bodyguard] {spawnResult.Session.Bot.Name} geri geldi! Kalan sure: {remMin} dk (DC tolerans: {graceMin} dk)",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} returned! Remaining: {remMin}m (DC grace: {graceMin}m)",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} regreso! Restante: {remMin}m (Gracia DC: {graceMin}m)",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} voltou! Restante: {remMin}m (Tolerancia DC: {graceMin}m)",
                $"[Bodyguard] {spawnResult.Session.Bot.Name} вернулся! Осталось: {remMin} мин (Запас DC: {graceMin} мин)");
        }
        finally
        {
            acctLock.Release();
        }
    }

    /// <summary>
    /// Called immediately when the owning player disconnects, switches character, or enters <c>/offlevel</c>.
    /// Despawns the bot and pauses the rental so DC grace starts cleanly.
    /// </summary>
    public async ValueTask HandleOwnerDisconnectedAsync(Player owner)
    {
        if (owner.Account is not { } account)
        {
            return;
        }

        var accountId = account.GetId();
        if (!this._activeByAccountId.TryRemove(accountId, out var session))
        {
            return;
        }

        var acctLock = this._accountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await acctLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var elapsed = (int)Math.Max(0, (DateTime.UtcNow - session.LastProgressTickUtc).TotalSeconds);
            session.Rental.RemainingSeconds = Math.Max(0, session.Rental.RemainingSeconds - elapsed);
            await this.SyncVipUsageDuringSessionAsync(session, elapsed).ConfigureAwait(false);
            await this.DespawnSessionAsync(session).ConfigureAwait(false);

            if (session.Rental.RemainingSeconds <= 0)
            {
                if (VeyloraBodyguardRepository.MarkRentalEndedAsync is not null)
                {
                    await VeyloraBodyguardRepository.MarkRentalEndedAsync(session.Rental.Id, CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            if (VeyloraBodyguardRepository.UpdateRentalStateAsync is not null)
            {
                await VeyloraBodyguardRepository.UpdateRentalStateAsync(
                    session.Rental.Id,
                    session.Rental.RemainingSeconds,
                    session.Rental.DcGraceRemainingSeconds,
                    "paused_dc",
                    DateTime.UtcNow,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            acctLock.Release();
        }
    }

    /// <summary>Temporarily parks the bodyguard when the owner enters a forbidden event/boss map.</summary>
    internal async ValueTask ParkForForbiddenMapAsync(Player owner, string? mapName)
    {
        if (owner.Account is not { } account)
        {
            return;
        }

        var accountId = account.GetId();
        if (!this._activeByAccountId.ContainsKey(accountId))
        {
            return;
        }

        await this.HandleOwnerDisconnectedAsync(owner).ConfigureAwait(false);
        if (owner.SelectedCharacter is { } ch)
        {
            this._forbiddenPausedByAccountId[accountId] = ch.Name;
        }

        var lang = GetLang(owner);
        var msg = Localize(lang,
            $"[Bodyguard] {mapName ?? "Etkinlik"} haritasina girdiginiz icin bot beklemeye alindi. Cikinca otomatik geri gelecek.",
            $"[Bodyguard] Bodyguard paused for {mapName ?? "event"} map. It will return automatically when you leave.",
            $"[Bodyguard] Guardaespaldas en pausa en {mapName ?? "evento"}. Volvera automaticamente al salir.",
            $"[Bodyguard] Guarda-costas pausado em {mapName ?? "evento"}. Voltara automaticamente ao sair.",
            $"[Bodyguard] Телохранитель на паузе ({mapName ?? "событие"}). Вернется автоматически после выхода.");
        await owner.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(msg, MessageType.BlueNormal)).ConfigureAwait(false);
    }

    /// <summary>Called periodically (every ~5s) to advance active timers, expire finished rentals, and auto-unpark from events.</summary>
    internal async ValueTask OnPeriodicTickAsync(IGameContext gameContext)
    {
        var now = DateTime.UtcNow;

        foreach (var (accountId, session) in this._activeByAccountId.ToList())
        {
            if (!session.Owner.IsConnected || session.Owner.SelectedCharacter is null)
            {
                await this.HandleOwnerDisconnectedAsync(session.Owner).ConfigureAwait(false);
                continue;
            }

            var deltaSeconds = (int)(now - session.LastProgressTickUtc).TotalSeconds;
            if (deltaSeconds < 5)
            {
                continue;
            }

            session.LastProgressTickUtc = now;
            session.Rental.RemainingSeconds = Math.Max(0, session.Rental.RemainingSeconds - deltaSeconds);
            await this.SyncVipUsageDuringSessionAsync(session, deltaSeconds).ConfigureAwait(false);

            if (session.Rental.RemainingSeconds <= 0)
            {
                if (this._activeByAccountId.TryRemove(accountId, out _))
                {
                    await this.DespawnSessionAsync(session).ConfigureAwait(false);
                    if (VeyloraBodyguardRepository.MarkRentalEndedAsync is not null)
                    {
                        await VeyloraBodyguardRepository.MarkRentalEndedAsync(session.Rental.Id, CancellationToken.None).ConfigureAwait(false);
                    }

                    var lang = GetLang(session.Owner);
                    var expMsg = Localize(lang,
                        $"[Bodyguard] {session.Bot.Name} kiralama suresi sona erdi.",
                        $"[Bodyguard] {session.Bot.Name} rental duration has expired.",
                        $"[Bodyguard] El alquiler de {session.Bot.Name} ha expirado.",
                        $"[Bodyguard] O tempo do guarda-costas {session.Bot.Name} terminou.",
                        $"[Bodyguard] Срок аренды телохранителя {session.Bot.Name} истек.");
                    await session.Owner.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(expMsg, MessageType.BlueNormal)).ConfigureAwait(false);
                }

                continue;
            }

            if ((now - session.LastDbFlushUtc).TotalSeconds >= DbSyncIntervalSeconds)
            {
                session.LastDbFlushUtc = now;
                if (VeyloraBodyguardRepository.UpdateRentalStateAsync is not null)
                {
                    await VeyloraBodyguardRepository.UpdateRentalStateAsync(
                        session.Rental.Id,
                        session.Rental.RemainingSeconds,
                        session.Rental.DcGraceRemainingSeconds,
                        "active",
                        null,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        // Auto-unpark players who left a forbidden event/boss map back onto a normal map.
        if (!this._forbiddenPausedByAccountId.IsEmpty)
        {
            var players = await gameContext.GetPlayersAsync().ConfigureAwait(false);
            foreach (var (accountId, _) in this._forbiddenPausedByAccountId.ToList())
            {
                var owner = players.FirstOrDefault(p => p.IsConnected && p.Account?.GetId() == accountId && p is not IVeyloraBodyguard);
                if (owner is null || owner.CurrentMap is null)
                {
                    continue;
                }

                if (!IsMapForbiddenForBodyguard(owner, this.Configuration))
                {
                    var resumeMsg = await this.ResumeRentalAsync(owner, autoOnEnterWorld: true).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(resumeMsg))
                    {
                        await owner.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(resumeMsg, MessageType.BlueNormal)).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    /// <summary>Checks whether the given account has an active VIP tier.</summary>
    public static async ValueTask<bool> IsAccountVipAsync(Guid accountId)
    {
        if (VipTierProvider is not null)
        {
            try
            {
                var tier = await VipTierProvider(accountId, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(tier))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore provider exception and fall through.
            }
        }

        if (VipAccountChecker is not null)
        {
            try
            {
                return await VipAccountChecker(accountId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Fetches daily VIP/GP rental usage for display in `/rent`.</summary>
    public ValueTask<BodyguardDailyUsage> GetDailyUsageAsync(Guid accountId)
        => this.GetDailyUsageInternalAsync(accountId, GetCurrentQuotaDay());

    private async ValueTask<BodyguardDailyUsage> GetDailyUsageInternalAsync(Guid accountId, DateOnly day)
    {
        if (VeyloraBodyguardRepository.GetDailyUsageAsync is not null)
        {
            return await VeyloraBodyguardRepository.GetDailyUsageAsync(accountId, day, CancellationToken.None).ConfigureAwait(false);
        }

        return this._inMemoryDailyUsage.TryGetValue((accountId, day), out var usage) ? usage : default;
    }

    private async ValueTask AddDailyUsageInternalAsync(Guid accountId, DateOnly day, int addVipSeconds, int addGpSeconds)
    {
        if (VeyloraBodyguardRepository.AddDailyUsageAsync is not null)
        {
            await VeyloraBodyguardRepository.AddDailyUsageAsync(accountId, day, addVipSeconds, addGpSeconds, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        this._inMemoryDailyUsage.AddOrUpdate(
            (accountId, day),
            _ => new BodyguardDailyUsage(addVipSeconds, addGpSeconds),
            (_, prev) => new BodyguardDailyUsage(prev.VipUsedSeconds + addVipSeconds, prev.GpUsedSeconds + addGpSeconds));
    }

    private async ValueTask SyncVipUsageDuringSessionAsync(ActiveSession session, int deltaSeconds)
    {
        if (session.Rental.CurrencyType != "vip" || deltaSeconds <= 0)
        {
            return;
        }

        session.SessionElapsedSeconds += deltaSeconds;
        var extraBillable = session.SessionElapsedSeconds - session.VipChargedUpfrontSeconds;
        if (extraBillable > 0)
        {
            session.VipChargedUpfrontSeconds += extraBillable;
            await this.AddDailyUsageInternalAsync(session.Rental.AccountId, GetCurrentQuotaDay(), extraBillable, 0).ConfigureAwait(false);
        }
    }

    private ValueTask FinalizeVipBillingForSessionAsync(ActiveSession session)
    {
        var elapsed = (int)Math.Max(0, (DateTime.UtcNow - session.LastProgressTickUtc).TotalSeconds);
        return this.SyncVipUsageDuringSessionAsync(session, elapsed);
    }

    private async ValueTask<(bool Success, ActiveSession? Session)> SpawnAndAttachToPartyAsync(
        Player owner,
        BodyguardRentalRecord rental,
        VeyloraBodyguardGearService.BodyguardClassSpec classSpec)
    {
        if (owner.CurrentMap is not { } ownerMap || owner.SelectedCharacter is null)
        {
            return (false, null);
        }

        var botName = this.AllocateUniqueName(classSpec.Code);
        var spawnPoint = VeyloraBodyguardController.FindWalkablePointNear(ownerMap, owner.Position);
        var ownerLevel = Math.Clamp((int)(owner.Attributes?[Stats.Level] ?? 1), 1, 400);

        VeyloraBodyguardPlayer? bot = null;
        try
        {
            var (templateAccount, templateChar) = VeyloraBodyguardGearService.CreateInMemoryEntities(
                owner.GameContext.Configuration,
                classSpec,
                botName,
                ownerLevel,
                ownerMap.Definition,
                spawnPoint);

            bot = new VeyloraBodyguardPlayer(owner.GameContext, owner, rental.Id, classSpec, this.Configuration);
            if (!await bot.StartBodyguardAsync(templateAccount, templateChar, ownerLevel).ConfigureAwait(false))
            {
                await bot.DisposeAsync().ConfigureAwait(false);
                this.ReleaseName(botName);
                return (false, null);
            }

            var session = new ActiveSession(owner, bot, rental);
            this._activeByAccountId[rental.AccountId] = session;
            return (true, session);
        }
        catch (Exception ex)
        {
            owner.Logger.LogError(ex, "Error spawning bodyguard for {Owner}.", owner.Name);
            if (bot is not null)
            {
                await this.CleanupBotOnlyAsync(bot, botName).ConfigureAwait(false);
            }
            else
            {
                this.ReleaseName(botName);
            }

            return (false, null);
        }
    }

    private async ValueTask DespawnSessionAsync(ActiveSession session)
    {
        await this.CleanupBotOnlyAsync(session.Bot, session.Bot.Name).ConfigureAwait(false);
    }

    private async ValueTask CleanupBotOnlyAsync(VeyloraBodyguardPlayer bot, string botName)
    {
        try
        {
            if (bot.Party is { } party)
            {
                await party.KickMySelfAsync(bot).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            bot.Logger.LogDebug(ex, "Error kicking bodyguard {Name} from party.", botName);
        }

        try
        {
            await bot.StopAsync().ConfigureAwait(false);
            await bot.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bot.Logger.LogDebug(ex, "Error stopping bodyguard {Name}.", botName);
        }
        finally
        {
            this.ReleaseName(botName);
        }
    }

    private static string? NormalizeCurrency(string token) => token.Trim().ToLowerInvariant() switch
    {
        "wc" or "wcoin" or "wcoins" => "wc",
        "gp" or "goblin" or "goblinpoint" or "goblinpoints" => "gp",
        "vip" => "vip",
        _ => null,
    };

    private static string GetLang(Player p) => p.Culture.TwoLetterISOLanguageName.ToLowerInvariant();

    private static string Localize(string lang, string tr, string en, string es, string pt, string ru) => lang switch
    {
        "tr" => tr,
        "es" => es,
        "pt" => pt,
        "ru" => ru,
        _ => en,
    };

    /// <summary>Parsed outcome of a <c>/rent</c> command.</summary>
    public sealed record RentCommandParseResult(
        RentCommandAction Action,
        VeyloraBodyguardGearService.BodyguardClassSpec? ClassSpec,
        int Hours,
        string? Currency,
        string? ErrorCode);

    /// <summary>Command action kind.</summary>
    public enum RentCommandAction
    {
        /// <summary>Show classes, prices, and syntax.</summary>
        ShowHelp,

        /// <summary>Stop and finalize active rental.</summary>
        Stop,

        /// <summary>Resume a paused rental.</summary>
        Resume,

        /// <summary>Start a new rental.</summary>
        Start,

        /// <summary>Currency was omitted; show currency options without charging.</summary>
        MissingCurrency,

        /// <summary>Invalid argument.</summary>
        InvalidArgs,
    }

    private sealed class ActiveSession
    {
        public ActiveSession(Player owner, VeyloraBodyguardPlayer bot, BodyguardRentalRecord rental)
        {
            this.Owner = owner;
            this.Bot = bot;
            this.Rental = rental;
            var now = DateTime.UtcNow;
            this.LastProgressTickUtc = now;
            this.LastDbFlushUtc = now;
        }

        public Player Owner { get; }
        public VeyloraBodyguardPlayer Bot { get; }
        public BodyguardRentalRecord Rental { get; }
        public DateTime LastProgressTickUtc { get; set; }
        public DateTime LastDbFlushUtc { get; set; }
        public int SessionElapsedSeconds { get; set; }
        public int VipChargedUpfrontSeconds { get; set; }
    }
}
