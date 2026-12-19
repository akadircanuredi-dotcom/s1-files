// <copyright file="VeyloraSiegeChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.CastleSiege;
using MUnique.OpenMU.GameLogic.CastleSiege.Actions;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Provides 5-language chat commands for Castle Siege status, leaderboard, guild registration, and Sign of Lord delivery via <c>/siege</c>.
/// </summary>
[Guid("E3C6D9E4-1A53-4B22-9C37-8D4E5F6A7B20")]
[PlugIn]
[Display(Name = "Veylora Siege Command", Description = "Castle Siege status, ranking list, guild registration, and Sign of Lord submission via /siege.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraSiegeChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/siege";
    private const int MaxMarksPerCommand = 32;

    /// <summary>
    /// Gets or sets an optional resolver override used by unit tests.
    /// </summary>
    internal static Func<Player, CastleSiegeContext?>? ContextResolverOverride { get; set; }

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.SelectedCharacter is null)
        {
            return;
        }

        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var context = ContextResolverOverride?.Invoke(player) ?? CastleSiegeContextResolver.GetContext(player);
        if (context is not { Configuration.Enabled: true, IsInitialized: true })
        {
            var inactive = lang switch
            {
                "tr" => "[Castle Siege] Su anda aktif degil.",
                "ru" => "[Castle Siege] В данный момент осада отключена.",
                "es" => "[Castle Siege] No esta activo actualmente.",
                "pt" => "[Castle Siege] Nao esta ativo no momento.",
                _ => "[Castle Siege] Currently not active.",
            };
            await SendMsgAsync(player, inactive).ConfigureAwait(false);
            return;
        }

        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sub = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "help";

        switch (sub)
        {
            case "status":
            case "durum":
            case "estado":
            case "статус":
                await HandleStatusAsync(player, context, lang).ConfigureAwait(false);
                break;

            case "list":
            case "liste":
            case "lista":
            case "список":
                await HandleListAsync(player, context, lang).ConfigureAwait(false);
                break;

            case "register":
            case "kayit":
            case "kayıt":
            case "inscribir":
            case "inscrever":
            case "регистрация":
                await HandleRegisterAsync(player, context, lang).ConfigureAwait(false);
                break;

            case "marks":
            case "mark":
            case "marcas":
            case "знаки":
                await HandleMarksAsync(player, context, lang).ConfigureAwait(false);
                break;

            default:
                await SendHelpAsync(player, lang).ConfigureAwait(false);
                break;
        }
    }

    private static async ValueTask SendHelpAsync(Player player, string lang)
    {
        var msg = lang switch
        {
            "tr" => "[Castle Siege] Komutlar: /siege status | /siege list | /siege register | /siege marks",
            "ru" => "[Castle Siege] Команды: /siege status | /siege list | /siege register | /siege marks",
            "es" => "[Castle Siege] Comandos: /siege status | /siege list | /siege register | /siege marks",
            "pt" => "[Castle Siege] Comandos: /siege status | /siege list | /siege register | /siege marks",
            _ => "[Castle Siege] Commands: /siege status | /siege list | /siege register | /siege marks",
        };
        await SendMsgAsync(player, msg).ConfigureAwait(false);
    }

    private static async ValueTask HandleStatusAsync(Player player, CastleSiegeContext context, string lang)
    {
        CastleSiegeState state;
        DateTime stateEndUtc;
        DateTime nextBattleUtc;
        Guid? ownerGuildId;
        int registeredCount;
        int maxAttackers;
        int minLevel;
        int minMembers;

        await context.ExecutionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var utcNow = context.TimeProvider.GetUtcNow().UtcDateTime;
            state = context.CurrentState;
            stateEndUtc = context.StateEndTimeUtc;
            nextBattleUtc = state == CastleSiegeState.Start
                ? stateEndUtc
                : context.Schedule.GetNextStateStartUtc(CastleSiegeState.Start, utcNow) ?? stateEndUtc;
            ownerGuildId = context.SiegeData.IsOccupied ? context.SiegeData.OwnerGuildId : null;
            registeredCount = context.RegisteredGuilds.Count;
            maxAttackers = context.Configuration.MaxAttackingGuilds;
            minLevel = context.Configuration.RegisterMinLevel;
            minMembers = context.Configuration.RegisterMinMembers;
        }
        finally
        {
            context.ExecutionLock.Release();
        }

        var ownerName = await ResolveOwnerGuildNameAsync(context, ownerGuildId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ownerName))
        {
            ownerName = lang switch
            {
                "tr" => "Sahipsiz",
                "ru" => "Нет владельца",
                "es" => "Sin dueno",
                "pt" => "Sem dono",
                _ => "Unoccupied",
            };
        }

        var tz = context.GameContext.ServerTimeZone;
        var endLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(stateEndUtc, DateTimeKind.Utc), tz);
        var battleLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nextBattleUtc, DateTimeKind.Utc), tz);
        var stateLabel = GetStateLabel(state, lang);
        var endStr = endLocal.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
        var battleStr = battleLocal.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);

        var line1 = lang switch
        {
            "tr" => $"[Castle Siege] Asama: {stateLabel} (Bitis: {endStr}) | Savas: {battleStr}",
            "ru" => $"[Castle Siege] Этап: {stateLabel} (до {endStr}) | Бой: {battleStr}",
            "es" => $"[Castle Siege] Fase: {stateLabel} (Fin: {endStr}) | Batalla: {battleStr}",
            "pt" => $"[Castle Siege] Fase: {stateLabel} (Fim: {endStr}) | Batalha: {battleStr}",
            _ => $"[Castle Siege] Phase: {stateLabel} (Ends: {endStr}) | Battle: {battleStr}",
        };

        var line2 = lang switch
        {
            "tr" => $"[Castle Siege] Sahip: {ownerName} | Kayitli Lonca: {registeredCount} (Saldiri: {maxAttackers}) | Sart: Lv.{minLevel}+, {minMembers}+ Uye",
            "ru" => $"[Castle Siege] Владелец: {ownerName} | Заявки: {registeredCount} (Топ-{maxAttackers}) | Условия: Lv.{minLevel}+, {minMembers}+ игр.",
            "es" => $"[Castle Siege] Dueno: {ownerName} | Gremios: {registeredCount} (Top {maxAttackers}) | Req: Nv.{minLevel}+, {minMembers}+ miemb.",
            "pt" => $"[Castle Siege] Dono: {ownerName} | Guildas: {registeredCount} (Top {maxAttackers}) | Req: Nv.{minLevel}+, {minMembers}+ memb.",
            _ => $"[Castle Siege] Owner: {ownerName} | Registered: {registeredCount} (Top {maxAttackers}) | Req: Lv.{minLevel}+, {minMembers}+ members",
        };

        await SendMsgAsync(player, line1).ConfigureAwait(false);
        await SendMsgAsync(player, line2).ConfigureAwait(false);
    }

    private static async ValueTask HandleListAsync(Player player, CastleSiegeContext context, string lang)
    {
        List<(string GuildName, int Marks)> entries;
        await context.ExecutionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            entries = context.RegisteredGuilds.Values
                .OrderByDescending(g => g.Marks)
                .ThenBy(g => g.RegistrationOrder)
                .Take(10)
                .Select(g => (g.GuildName, g.Marks))
                .ToList();
        }
        finally
        {
            context.ExecutionLock.Release();
        }

        if (entries.Count == 0)
        {
            var empty = lang switch
            {
                "tr" => "[Castle Siege] Bu hafta henuz kayitli lonca yok. (/siege status)",
                "ru" => "[Castle Siege] На этой неделе пока нет зарегистрированных гильдий.",
                "es" => "[Castle Siege] Aun no hay gremios registrados esta semana.",
                "pt" => "[Castle Siege] Ainda nao ha guildas registradas nesta semana.",
                _ => "[Castle Siege] No guilds registered yet this cycle.",
            };
            await SendMsgAsync(player, empty).ConfigureAwait(false);
            return;
        }

        var header = lang switch
        {
            "tr" => $"[Castle Siege] Kayitli Loncalar ({entries.Count}):",
            "ru" => $"[Castle Siege] Список гильдий ({entries.Count}):",
            "es" => $"[Castle Siege] Gremios registrados ({entries.Count}):",
            "pt" => $"[Castle Siege] Guildas registradas ({entries.Count}):",
            _ => $"[Castle Siege] Registered Guilds ({entries.Count}):",
        };
        await SendMsgAsync(player, header).ConfigureAwait(false);

        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            await SendMsgAsync(player, $"#{i + 1} {e.GuildName} - {e.Marks} Sign of Lord").ConfigureAwait(false);
        }
    }

    private static async ValueTask HandleRegisterAsync(Player player, CastleSiegeContext context, string lang)
    {
        if (context.CurrentState != CastleSiegeState.RegisterGuild)
        {
            var msg = lang switch
            {
                "tr" => "[Castle Siege] Lonca kayit asamasinda degiliz. Asama icin /siege status yazin.",
                "ru" => "[Castle Siege] Сейчас не этап регистрации гильдий. Проверьте /siege status.",
                "es" => "[Castle Siege] No estamos en periodo de registro. Usa /siege status.",
                "pt" => "[Castle Siege] Nao estamos no periodo de registro. Use /siege status.",
                _ => "[Castle Siege] Guild registration is not open right now. Check /siege status.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var (guild, authError) = await CastleSiegeGuildResolver.ResolveAuthorizedGuildAsync(player).ConfigureAwait(false);
        if (guild is null)
        {
            var errMsg = lang switch
            {
                "tr" => "[Castle Siege] Sadece Lonca (veya Ittifak) Lideri kayit yapabilir.",
                "ru" => "[Castle Siege] Только Глава гильдии (или альянса) может подать заявку.",
                "es" => "[Castle Siege] Solo el Guild Master (o lider de alianza) puede registrar.",
                "pt" => "[Castle Siege] Apenas o Guild Master (ou lider de alianca) pode registrar.",
                _ => $"[Castle Siege] Only Guild/Alliance Master can register ({authError}).",
            };
            await SendMsgAsync(player, errMsg).ConfigureAwait(false);
            return;
        }

        var combinedLevel = player.Level + (int)(player.Attributes?[Stats.MasterLevel] ?? 0);
        if (combinedLevel < context.Configuration.RegisterMinLevel)
        {
            var msg = lang switch
            {
                "tr" => $"[Castle Siege] Yetersiz seviye! En az Lv.{context.Configuration.RegisterMinLevel} olmalisiniz.",
                "ru" => $"[Castle Siege] Недостаточный уровень! Минимум Lv.{context.Configuration.RegisterMinLevel}.",
                "es" => $"[Castle Siege] Nivel insuficiente! Requiere Nv.{context.Configuration.RegisterMinLevel}+.",
                "pt" => $"[Castle Siege] Nivel insuficiente! Requer Nv.{context.Configuration.RegisterMinLevel}+.",
                _ => $"[Castle Siege] Level too low! Minimum Lv.{context.Configuration.RegisterMinLevel} required.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (player.GameContext is IGameServerContext gs)
        {
            var members = await gs.GuildServer.GetGuildListAsync(guild.RuntimeId).ConfigureAwait(false);
            if (members.Count < context.Configuration.RegisterMinMembers)
            {
                var msg = lang switch
                {
                    "tr" => $"[Castle Siege] Yetersiz uye! Loncanizda en az {context.Configuration.RegisterMinMembers} uye olmali (Mevcut: {members.Count}).",
                    "ru" => $"[Castle Siege] Недостаточно участников! Минимум {context.Configuration.RegisterMinMembers} в гильдии (сейчас: {members.Count}).",
                    "es" => $"[Castle Siege] Miembros insuficientes! Minimo {context.Configuration.RegisterMinMembers} (Actual: {members.Count}).",
                    "pt" => $"[Castle Siege] Membros insuficientes! Minimo {context.Configuration.RegisterMinMembers} (Atual: {members.Count}).",
                    _ => $"[Castle Siege] Not enough guild members! Minimum {context.Configuration.RegisterMinMembers} required (Current: {members.Count}).",
                };
                await SendMsgAsync(player, msg).ConfigureAwait(false);
                return;
            }
        }

        if (context.SiegeData.OwnerGuildId == guild.PersistentId)
        {
            var msg = lang switch
            {
                "tr" => "[Castle Siege] Kale sahibi lonca otomatik savunucudur, kayit gerekmez.",
                "ru" => "[Castle Siege] Владелец замка участвует автоматически в защите.",
                "es" => "[Castle Siege] El dueno del castillo defiende automaticamente.",
                "pt" => "[Castle Siege] O dono do castelo defende automaticamente.",
                _ => "[Castle Siege] The castle owner defends automatically and cannot register as attacker.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (context.RegisteredGuilds.ContainsKey(guild.PersistentId))
        {
            var msg = lang switch
            {
                "tr" => $"[Castle Siege] '{guild.Name}' loncasi zaten kayitli!",
                "ru" => $"[Castle Siege] Гильдия '{guild.Name}' уже зарегистрирована!",
                "es" => $"[Castle Siege] El gremio '{guild.Name}' ya esta registrado!",
                "pt" => $"[Castle Siege] A guilda '{guild.Name}' ja esta registrada!",
                _ => $"[Castle Siege] Guild '{guild.Name}' is already registered!",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var action = new CastleSiegeRegisterGuildAction();
        await action.RegisterAsync(player, context).ConfigureAwait(false);

        if (context.RegisteredGuilds.ContainsKey(guild.PersistentId))
        {
            var ok = lang switch
            {
                "tr" => $"[Castle Siege] '{guild.Name}' loncasi kusatma icin basariyla kaydedildi!",
                "ru" => $"[Castle Siege] Гильдия '{guild.Name}' успешно зарегистрирована на осаду!",
                "es" => $"[Castle Siege] Gremio '{guild.Name}' registrado con exito para el asedio!",
                "pt" => $"[Castle Siege] Guilda '{guild.Name}' registrada com sucesso para o cerco!",
                _ => $"[Castle Siege] Guild '{guild.Name}' registered successfully for Castle Siege!",
            };
            await SendMsgAsync(player, ok).ConfigureAwait(false);
        }
    }

    private static async ValueTask HandleMarksAsync(Player player, CastleSiegeContext context, string lang)
    {
        if (context.CurrentState != CastleSiegeState.RegisterMark)
        {
            var msg = lang switch
            {
                "tr" => "[Castle Siege] Sign of Lord teslim asamasinda degiliz. (/siege status)",
                "ru" => "[Castle Siege] Сейчас не этап сдачи Sign of Lord. (/siege status)",
                "es" => "[Castle Siege] No es periodo de entrega de Sign of Lord. (/siege status)",
                "pt" => "[Castle Siege] Nao e periodo de entrega de Sign of Lord. (/siege status)",
                _ => "[Castle Siege] Sign of Lord delivery is not open right now. (/siege status)",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var (guild, _) = await CastleSiegeGuildResolver.ResolveAuthorizedGuildAsync(player).ConfigureAwait(false);
        if (guild is null || !context.RegisteredGuilds.TryGetValue(guild.PersistentId, out var registration))
        {
            var msg = lang switch
            {
                "tr" => "[Castle Siege] Kayitli bir lonca/ittifak lideri degilsiniz.",
                "ru" => "[Castle Siege] Ваша гильдия не зарегистрирована или вы не глава.",
                "es" => "[Castle Siege] Tu gremio no esta registrado o no eres el lider.",
                "pt" => "[Castle Siege] Sua guilda nao esta registrada ou voce nao e o lider.",
                _ => "[Castle Siege] Your guild is not registered or you are not the authorized master.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var signDef = context.Configuration.SignOfLordItemDefinition;
        var signLevel = context.Configuration.SignOfLordItemLevel;
        if (signDef is null || player.Inventory is null)
        {
            return;
        }

        var matchingSlots = player.Inventory.Items
            .Where(i => i.ItemSlot >= InventoryConstants.EquippableSlotsCount
                && i.Definition == signDef
                && i.Level == signLevel)
            .Take(MaxMarksPerCommand)
            .Select(i => i.ItemSlot)
            .ToList();

        if (matchingSlots.Count == 0)
        {
            var none = lang switch
            {
                "tr" => "[Castle Siege] Envanterinizde Sign of Lord (Rena +3) bulunamadi.",
                "ru" => "[Castle Siege] В инвентаре нет Sign of Lord (Rena +3).",
                "es" => "[Castle Siege] No tienes Sign of Lord (Rena +3) en tu inventario.",
                "pt" => "[Castle Siege] Nenhum Sign of Lord (Rena +3) encontrado no inventario.",
                _ => "[Castle Siege] No Sign of Lord (Rena +3) found in your inventory.",
            };
            await SendMsgAsync(player, none).ConfigureAwait(false);
            return;
        }

        var marksBefore = registration.Marks;
        var markAction = new CastleSiegeRegisterMarkAction();
        foreach (var slot in matchingSlots)
        {
            await markAction.RegisterMarkAsync(player, context, slot).ConfigureAwait(false);
        }

        var delivered = registration.Marks - marksBefore;
        var summary = lang switch
        {
            "tr" => $"[Castle Siege] {delivered} adet Sign of Lord teslim edildi! ({guild.Name} Toplam: {registration.Marks})",
            "ru" => $"[Castle Siege] Сдано {delivered} Sign of Lord! ({guild.Name} Всего: {registration.Marks})",
            "es" => $"[Castle Siege] Entregados {delivered} Sign of Lord! ({guild.Name} Total: {registration.Marks})",
            "pt" => $"[Castle Siege] Entregues {delivered} Sign of Lord! ({guild.Name} Total: {registration.Marks})",
            _ => $"[Castle Siege] Delivered {delivered} Sign of Lord! ({guild.Name} Total: {registration.Marks})",
        };
        await SendMsgAsync(player, summary).ConfigureAwait(false);
    }

    private static async ValueTask<string> ResolveOwnerGuildNameAsync(CastleSiegeContext context, Guid? ownerGuildId)
    {
        if (ownerGuildId is not { } persistentGuildId
            || context.GameContext is not IGameServerContext gameServerContext)
        {
            return string.Empty;
        }

        var selectedOwnerName = context.FinalGuildList.GetValueOrDefault(persistentGuildId)?.GuildName;
        if (!string.IsNullOrWhiteSpace(selectedOwnerName))
        {
            return selectedOwnerName;
        }

        var guildServer = gameServerContext.GuildServer;
        var runtimeGuildId = await guildServer.GetGuildIdAsync(persistentGuildId).ConfigureAwait(false);
        if (runtimeGuildId != 0
            && await guildServer.GetGuildAsync(runtimeGuildId).ConfigureAwait(false) is { Name.Length: > 0 } runtimeGuild)
        {
            return runtimeGuild.Name;
        }

        return string.Empty;
    }

    private static string GetStateLabel(CastleSiegeState state, string lang)
    {
        return (lang, state) switch
        {
            ("tr", CastleSiegeState.Idle1) => "Hazirlik (Kayit Oncesi)",
            ("tr", CastleSiegeState.RegisterGuild) => "Lonca Kaydi Acik",
            ("tr", CastleSiegeState.Idle2) => "Ara (Sign of Lord Oncesi)",
            ("tr", CastleSiegeState.RegisterMark) => "Sign of Lord Teslimi Acik",
            ("tr", CastleSiegeState.Idle3) => "Degerlendirme",
            ("tr", CastleSiegeState.Notify) => "Savas Duyurusu (Secilenler Hazir)",
            ("tr", CastleSiegeState.Ready) => "Harita Hazirligi (Kapilar Kapali)",
            ("tr", CastleSiegeState.Start) => "SAVAS DEVAM EDIYOR!",
            ("tr", CastleSiegeState.End) => "Savas Bitti (Sonuc)",
            ("tr", CastleSiegeState.EndCycle) => "Dongu Sonu",

            ("ru", CastleSiegeState.Idle1) => "Пауза (до регистрации)",
            ("ru", CastleSiegeState.RegisterGuild) => "Регистрация гильдий открыта",
            ("ru", CastleSiegeState.Idle2) => "Перерыв (сбор Sign of Lord)",
            ("ru", CastleSiegeState.RegisterMark) => "Сдача Sign of Lord открыта",
            ("ru", CastleSiegeState.Idle3) => "Подведение итогов",
            ("ru", CastleSiegeState.Notify) => "Уведомление (атакующие выбраны)",
            ("ru", CastleSiegeState.Ready) => "Подготовка (ворота закрыты)",
            ("ru", CastleSiegeState.Start) => "БИТВА ЗА ЗАМОК ИДЕТ!",
            ("ru", CastleSiegeState.End) => "Осада завершена",
            ("ru", CastleSiegeState.EndCycle) => "Конец цикла",

            ("es", CastleSiegeState.RegisterGuild) => "Registro de Gremios Abierto",
            ("es", CastleSiegeState.RegisterMark) => "Entrega de Sign of Lord Abierta",
            ("es", CastleSiegeState.Start) => "BATALLA EN CURSO",

            ("pt", CastleSiegeState.RegisterGuild) => "Registro de Guildas Aberto",
            ("pt", CastleSiegeState.RegisterMark) => "Entrega de Sign of Lord Aberta",
            ("pt", CastleSiegeState.Start) => "BATALHA EM ANDAMENTO",

            _ => state.ToString(),
        };
    }

    private static ValueTask SendMsgAsync(Player player, string text)
    {
        return player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(text, MessageType.BlueNormal));
    }
}
