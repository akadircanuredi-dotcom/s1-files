// <copyright file="VeyloraPunishmentService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Progressive punishment for VeyloraGuard detections: points per category with time decay,
/// escalating warn -> kick -> temporary account ban -> permanent account + HWID ban.
/// </summary>
/// <remarks>
/// Bans are only executed when <c>VEYLORA_ENFORCE_PUNISHMENT=true</c>; otherwise the decision is logged only.
/// Thresholds: <c>VEYLORA_PUNISH_WARN</c>, <c>VEYLORA_PUNISH_KICK</c>, <c>VEYLORA_PUNISH_TEMPBAN</c>,
/// <c>VEYLORA_PUNISH_PERMBAN</c>, <c>VEYLORA_PUNISH_DECAY_PER_HOUR</c>, <c>VEYLORA_PUNISH_TEMPBAN_HOURS</c>.
/// </remarks>
public static class VeyloraPunishmentService
{
    private static readonly ConcurrentDictionary<string, Score> Scores = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> AccountBanCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<QueuedBanEntry> InMemoryBanQueue = new();
    private static readonly object BanQueueLock = new();
    private static readonly object WaveTimerLock = new();
    private static Timer? _waveTimer;
    private static DateTime? _nextWaveUtc;
    private static int _waveRunning;

    /// <summary>
    /// Represents a pending delayed ban queued for execution in a randomized ban wave.
    /// </summary>
    /// <param name="Id">Optional database row identifier.</param>
    /// <param name="AccountName">The account login name, if known.</param>
    /// <param name="Hwid">The 24-char HWID hex, if known.</param>
    /// <param name="Signals">Optional 5-signal HWID fingerprint.</param>
    /// <param name="IsPermanent"><c>true</c> for permanent account + HWID ban.</param>
    /// <param name="DurationHours">Duration in hours for temporary bans.</param>
    /// <param name="Reason">The ban reason.</param>
    /// <param name="Category">The detection category.</param>
    /// <param name="ExecuteAfterUtc">Earliest UTC time the ban may execute.</param>
    public sealed record QueuedBanEntry(
        long Id,
        string? AccountName,
        string? Hwid,
        string?[]? Signals,
        bool IsPermanent,
        double? DurationHours,
        string Reason,
        string Category,
        DateTime ExecuteAfterUtc);

    /// <summary>
    /// The action decided for a detection.
    /// </summary>
    public enum PunishmentAction
    {
        /// <summary>Only logged.</summary>
        None = 0,

        /// <summary>Warn the player.</summary>
        Warn = 1,

        /// <summary>Disconnect the player.</summary>
        Kick = 2,

        /// <summary>Temporary account ban.</summary>
        TempBan = 3,

        /// <summary>Permanent account and HWID ban.</summary>
        PermanentBan = 4,

        /// <summary>No automatic action; flagged for GM review.</summary>
        GmReview = 5,
    }

    /// <summary>Gets or sets the warn threshold.</summary>
    public static int WarnThreshold { get; set; } = EnvInt("VEYLORA_PUNISH_WARN", 20);

    /// <summary>Gets or sets the kick threshold.</summary>
    public static int KickThreshold { get; set; } = EnvInt("VEYLORA_PUNISH_KICK", 50);

    /// <summary>Gets or sets the temporary ban threshold.</summary>
    public static int TempBanThreshold { get; set; } = EnvInt("VEYLORA_PUNISH_TEMPBAN", 100);

    /// <summary>Gets or sets the permanent ban threshold.</summary>
    public static int PermanentBanThreshold { get; set; } = EnvInt("VEYLORA_PUNISH_PERMBAN", 200);

    /// <summary>Gets or sets the decay in points per hour.</summary>
    public static double DecayPerHour { get; set; } = EnvInt("VEYLORA_PUNISH_DECAY_PER_HOUR", 10);

    /// <summary>Gets or sets the temporary ban duration.</summary>
    public static TimeSpan TempBanDuration { get; set; } = TimeSpan.FromHours(EnvInt("VEYLORA_PUNISH_TEMPBAN_HOURS", 24));

    /// <summary>Gets or sets a value indicating whether bans are actually executed.</summary>
    public static bool EnforceBans { get; set; } =
        string.Equals(Environment.GetEnvironmentVariable("VEYLORA_ENFORCE_PUNISHMENT"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets or sets a value indicating whether non-critical bans are delayed into randomized ban waves (<c>VEYLORA_BAN_WAVE_ENABLED</c>).</summary>
    public static bool BanWaveEnabled { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("VEYLORA_BAN_WAVE_ENABLED"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets or sets the minimum randomized wave delay in hours (<c>VEYLORA_BAN_WAVE_MIN_HOURS</c>).</summary>
    public static int BanWaveMinHours { get; set; } = EnvInt("VEYLORA_BAN_WAVE_MIN_HOURS", 6);

    /// <summary>Gets or sets the maximum randomized wave delay in hours (<c>VEYLORA_BAN_WAVE_MAX_HOURS</c>).</summary>
    public static int BanWaveMaxHours { get; set; } = EnvInt("VEYLORA_BAN_WAVE_MAX_HOURS", 24);

    /// <summary>Gets or sets the delegate persisting a queued ban into PostgreSQL.</summary>
    public static Func<QueuedBanEntry, CancellationToken, Task>? BanQueueEnqueuer { get; set; }

    /// <summary>Gets or sets the delegate reading due queued bans.</summary>
    public static Func<DateTime, CancellationToken, Task<IReadOnlyList<QueuedBanEntry>>>? BanQueueDueReader { get; set; }

    /// <summary>Gets or sets the delegate marking a queued ban as executed.</summary>
    public static Func<long, CancellationToken, Task>? BanQueueExecutedMarker { get; set; }

    /// <summary>Gets or sets the delegate returning the count of pending queued bans.</summary>
    public static Func<CancellationToken, Task<int>>? BanQueuePendingCounter { get; set; }

    /// <summary>Gets or sets the delegate that disconnects an online player matching an account name or HWID.</summary>
    public static Func<string?, string?, Task>? OnlinePlayerKicker { get; set; }

    /// <summary>Gets the next scheduled wave execution timestamp (UTC).</summary>
    public static DateTime? NextWaveUtc => _nextWaveUtc;

    private static readonly HashSet<string> ImmediateBanCategories = new(StringComparer.Ordinal)
    {
        "FORGED_HMAC",
        "FORGED_CRYPTO",
        "ITEM_DUPE",
    };

    /// <summary>
    /// Gets or sets the delegate persisting an account ban (login, until UTC or <c>null</c> = permanent, reason, by).
    /// </summary>
    public static Func<string, DateTime?, string, string, CancellationToken, Task>? AccountBanner { get; set; }

    /// <summary>
    /// Gets or sets the delegate removing an account ban.
    /// </summary>
    public static Func<string, CancellationToken, Task<bool>>? AccountUnbanner { get; set; }

    /// <summary>
    /// Gets or sets the delegate returning the ban end (<see cref="DateTime.MaxValue"/> = permanent) of an account, or <c>null</c>.
    /// </summary>
    public static Func<string, CancellationToken, Task<DateTime?>>? AccountBanChecker { get; set; }

    private static readonly HashSet<string> LogOnlyWhenNotEnforcedCategories = new(StringComparer.Ordinal)
    {
        "MOVE_HACK",
        "TELEPORT_HACK",
        "ATTACK_RANGE",
        "ATTACK_INVALID",
        "SKILL_COOLDOWN",
        "POTION_RATE",
    };

    private static readonly HashSet<string> GmAlertCategories = new(StringComparer.Ordinal)
    {
        "AUTO_POT",
        "BOT_HEURISTIC",
        "ECONOMY_DUPE_DB",
        "ZEN_ANOMALY",
        "ZEN_OVERFLOW",
        "TELEPORT_HACK",
        "ITEM_DUPE",
        "FORGED_CRYPTO",
        "LAUNCH_TOKEN_REUSE",
        "NEW_DEVICE_LOGIN",
        "BAN_QUEUED",
        "NPC_EXPLOIT",
        "SIG_MATCH_KICK",
        "SIG_MATCH_BAN",
    };

    /// <summary>
    /// Gets the points of a category. Negative values mean "jump straight to permanent ban", zero = GM review only.
    /// </summary>
    public static IReadOnlyDictionary<string, int> CategoryPoints { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["FORGED_HMAC"] = -1,
        ["FORGED_CRYPTO"] = -1,
        ["ITEM_DUPE"] = -1,
        ["FILE_INTEGRITY"] = 40,
        ["LAUNCH_TOKEN_REUSE"] = 40,
        ["SIG_MATCH_BAN"] = 100,
        ["SIG_MATCH_KICK"] = 50,
        ["CLIENT_DETECTION"] = 35,
        ["HEARTBEAT_FAIL"] = 25,
        ["HEARTBEAT_TIMEOUT"] = 15,
        ["PACKET_FLOOD"] = 20,
        ["MALFORMED_PACKET"] = 15,
        ["TELEPORT_HACK"] = 20,
        ["NPC_EXPLOIT"] = 20,
        ["ATTACK_INVALID"] = 15,
        ["SPEEDHACK"] = 10,
        ["SKILL_HACK"] = 10,
        ["MOVE_HACK"] = 10,
        ["ATTACK_RANGE"] = 10,
        ["SKILL_COOLDOWN"] = 10,
        ["POTION_RATE"] = 10,
        ["HWID_SPOOF"] = 10,
        ["VM_DETECTED"] = 5,
        ["SAFEZONE_ATTACK"] = 5,
        ["DUPE_GUARD"] = 5,
        ["ZEN_OVERFLOW"] = 0,
        ["ZEN_ANOMALY"] = 0,
        ["ECONOMY_DUPE_DB"] = 0,
        ["AUTO_POT"] = 0,
        ["BOT_HEURISTIC"] = 0,
        ["GM_AUDIT"] = 0,
        ["HWID_LIMIT"] = 0,
        ["ECONOMY_STATE"] = 0,
        ["NEW_DEVICE_LOGIN"] = 0,
        ["BAN_QUEUED"] = 0,
    };

    /// <summary>
    /// Evaluates a detection without side effects except updating the score.
    /// </summary>
    /// <param name="accountKey">The account (or IP) key.</param>
    /// <param name="category">The category.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>The action and the resulting score.</returns>
    public static (PunishmentAction Action, double Points) Evaluate(string accountKey, string category, DateTime nowUtc)
    {
        if (!CategoryPoints.TryGetValue(category, out var add))
        {
            add = 0;
        }

        if (add < 0)
        {
            var s = Scores.GetOrAdd(accountKey, _ => new Score());
            lock (s)
            {
                s.Points = PermanentBanThreshold;
                s.LastUpdateUtc = nowUtc;
            }

            return (PunishmentAction.PermanentBan, PermanentBanThreshold);
        }

        if (add == 0)
        {
            return (PunishmentAction.GmReview, GetPoints(accountKey, nowUtc));
        }

        var score = Scores.GetOrAdd(accountKey, _ => new Score { LastUpdateUtc = nowUtc });
        double points;
        lock (score)
        {
            ApplyDecay(score, nowUtc);
            score.Points += add;
            points = score.Points;
        }

        var action = points >= PermanentBanThreshold ? PunishmentAction.PermanentBan
            : points >= TempBanThreshold ? PunishmentAction.TempBan
            : points >= KickThreshold ? PunishmentAction.Kick
            : points >= WarnThreshold ? PunishmentAction.Warn
            : PunishmentAction.None;
        return (action, points);
    }

    /// <summary>
    /// Gets the current (decayed) points of an account.
    /// </summary>
    /// <param name="accountKey">The account key.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>The points.</returns>
    public static double GetPoints(string accountKey, DateTime nowUtc)
    {
        if (!Scores.TryGetValue(accountKey, out var score))
        {
            return 0;
        }

        lock (score)
        {
            ApplyDecay(score, nowUtc);
            return score.Points;
        }
    }

    /// <summary>
    /// Resets the score of an account.
    /// </summary>
    /// <param name="accountKey">The account key.</param>
    public static void Reset(string accountKey) => Scores.TryRemove(accountKey, out _);

    /// <summary>
    /// Reports a detection for a player and executes the resulting action.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="category">The category.</param>
    /// <param name="details">The details.</param>
    /// <returns>The executed action.</returns>
    public static async ValueTask<PunishmentAction> ReportAsync(Player player, string category, string details)
    {
        var key = player.Account?.LoginName
            ?? ((player as IHasIpAddress)?.IpAddress is { Length: > 0 } ip ? "ip:" + ip : $"player:{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(player)}");
        var (action, points) = Evaluate(key, category, DateTime.UtcNow);
        var isPrivileged = player.Account?.State is DataModel.Entities.AccountState.GameMaster
            or DataModel.Entities.AccountState.GameMasterInvisible
            or DataModel.Entities.AccountState.Spectator
            || player.SelectedCharacter?.CharacterStatus is DataModel.Entities.CharacterStatus.GameMaster;
        var logOnlyValidation = !EnforceBans && LogOnlyWhenNotEnforcedCategories.Contains(category);
        var severity = action >= PunishmentAction.TempBan && action != PunishmentAction.GmReview ? "CRITICAL" : (action == PunishmentAction.GmReview ? "WARN" : "HIGH");
        VeyloraGuardService.LogSecurityEvent(player, category, severity, $"{details} [points={points:0}, action={action}, enforce={EnforceBans}, logOnly={logOnlyValidation}, gm={isPrivileged}]");

        if (GmAlertCategories.Contains(category))
        {
            var alertKey = $"gm:{key}:{category}";
            if (VeyloraValidationService.ShouldEmitGlobalAlert(alertKey, DateTime.UtcNow))
            {
                await VeyloraGuardService.AlertGameMastersAsync($"[Guard/{category}] {player.SelectedCharacter?.Name ?? key}: {details}").ConfigureAwait(false);
            }
        }

        if (isPrivileged || logOnlyValidation || action == PunishmentAction.GmReview)
        {
            return isPrivileged || action == PunishmentAction.GmReview ? PunishmentAction.GmReview : PunishmentAction.None;
        }

        try
        {
            switch (action)
            {
                case PunishmentAction.Warn:
                    var warnLang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
                    var warnMsg = warnLang switch
                    {
                        "tr" => "[VeyloraGuard] Şüpheli aktivite kaydedildi.",
                        "ru" => "[VeyloraGuard] Зафиксирована подозрительная активность.",
                        "pl" => "[VeyloraGuard] Wykryto podejrzaną aktywność.",
                        "es" => "[VeyloraGuard] Actividad sospechosa registrada.",
                        "pt" => "[VeyloraGuard] Atividade suspeita registrada.",
                        _ => "[VeyloraGuard] Suspicious activity logged.",
                    };
                    await player.ShowBlueMessageAsync(warnMsg).ConfigureAwait(false);
                    break;
                case PunishmentAction.Kick:
                    await player.DisconnectAsync().ConfigureAwait(false);
                    break;
                case PunishmentAction.TempBan when EnforceBans && player.Account is { } acc:
                    if (ShouldQueueForWave(category))
                    {
                        await EnqueueBanAsync(acc.LoginName, VeyloraGuardService.GetHwid(player), VeyloraGuardService.GetHwidSignals(player), isPermanent: false, TempBanDuration.TotalHours, $"Auto {category}", category, DateTime.UtcNow).ConfigureAwait(false);
                        VeyloraGuardService.LogSecurityEvent(player, "BAN_QUEUED", "HIGH", $"TempBan queued for ban wave ({category}, {TempBanDuration.TotalHours:0.#}h).");
                    }
                    else
                    {
                        await BanAccountAsync(acc.LoginName, DateTime.UtcNow + TempBanDuration, $"Auto {category}", "VeyloraGuard").ConfigureAwait(false);
                        await player.DisconnectAsync().ConfigureAwait(false);
                    }

                    break;
                case PunishmentAction.PermanentBan when EnforceBans:
                    var hwid = VeyloraGuardService.GetHwid(player);
                    var signals = VeyloraGuardService.GetHwidSignals(player);
                    if (ShouldQueueForWave(category))
                    {
                        await EnqueueBanAsync(player.Account?.LoginName, hwid, signals, isPermanent: true, null, $"Auto {category}", category, DateTime.UtcNow).ConfigureAwait(false);
                        VeyloraGuardService.LogSecurityEvent(player, "BAN_QUEUED", "CRITICAL", $"PermanentBan queued for ban wave ({category}).");
                    }
                    else
                    {
                        if (player.Account is { } acc2)
                        {
                            await BanAccountAsync(acc2.LoginName, null, $"Auto {category}", "VeyloraGuard").ConfigureAwait(false);
                        }

                        if (!string.IsNullOrEmpty(hwid))
                        {
                            await VeyloraGuardService.BanHwidAsync(hwid, player.Account?.LoginName, $"Auto {category}", "VeyloraGuard", signals).ConfigureAwait(false);
                        }

                        await player.DisconnectAsync().ConfigureAwait(false);
                    }

                    break;
                case PunishmentAction.TempBan:
                case PunishmentAction.PermanentBan:
                    // Log-only mode: still remove the player from the game for immediate critical categories.
                    if (!ShouldQueueForWave(category))
                    {
                        await player.DisconnectAsync().ConfigureAwait(false);
                    }

                    break;
            }
        }
        catch
        {
            // never break the caller
        }

        return action;
    }

    /// <summary>
    /// Bans an account (memory cache + persistence).
    /// </summary>
    /// <param name="loginName">The login name.</param>
    /// <param name="untilUtc">End of the ban, <c>null</c> = permanent.</param>
    /// <param name="reason">The reason.</param>
    /// <param name="bannedBy">Who banned.</param>
    /// <returns>The task.</returns>
    public static async ValueTask BanAccountAsync(string loginName, DateTime? untilUtc, string reason, string bannedBy)
    {
        AccountBanCache[loginName] = untilUtc ?? DateTime.MaxValue;
        if (AccountBanner is { } banner)
        {
            try
            {
                await banner(loginName, untilUtc, reason, bannedBy, default).ConfigureAwait(false);
            }
            catch
            {
                // cache still holds the ban
            }
        }
    }

    /// <summary>
    /// Removes an account ban.
    /// </summary>
    /// <param name="loginName">The login name.</param>
    /// <returns><c>true</c> if removed in persistence.</returns>
    public static async ValueTask<bool> UnbanAccountAsync(string loginName)
    {
        AccountBanCache.TryRemove(loginName, out _);
        Reset(loginName);
        if (AccountUnbanner is { } unbanner)
        {
            try
            {
                return await unbanner(loginName, default).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Checks whether an account is currently banned.
    /// </summary>
    /// <param name="loginName">The login name.</param>
    /// <returns>The ban end or <c>null</c>.</returns>
    public static async ValueTask<DateTime?> GetAccountBanAsync(string loginName)
    {
        if (string.IsNullOrWhiteSpace(loginName))
        {
            return null;
        }

        var now = DateTime.UtcNow;
        if (AccountBanCache.TryGetValue(loginName, out var until))
        {
            if (until > now)
            {
                return until;
            }

            AccountBanCache.TryRemove(loginName, out _);
        }

        if (AccountBanChecker is { } checker)
        {
            try
            {
                var dbUntil = await checker(loginName, default).ConfigureAwait(false);
                if (dbUntil is { } u && u > now)
                {
                    AccountBanCache[loginName] = u;
                    return u;
                }
            }
            catch
            {
                // fail open on DB errors
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether a detection category should be delayed into a randomized ban wave.
    /// Critical categories (<c>FORGED_HMAC</c>, <c>FORGED_CRYPTO</c>, <c>ITEM_DUPE</c>) are always immediate.
    /// </summary>
    /// <param name="category">The category.</param>
    /// <returns><c>true</c> if queued for wave execution.</returns>
    public static bool ShouldQueueForWave(string category)
    {
        return BanWaveEnabled && !ImmediateBanCategories.Contains(category);
    }

    /// <summary>
    /// Computes a randomized wave delay within [<see cref="BanWaveMinHours"/>, <see cref="BanWaveMaxHours"/>].
    /// </summary>
    /// <returns>The randomized delay.</returns>
    public static TimeSpan PickRandomizedWaveDelay()
    {
        int minMin = Math.Max(1, Math.Min(BanWaveMinHours, BanWaveMaxHours) * 60);
        int maxMin = Math.Max(minMin, Math.Max(BanWaveMinHours, BanWaveMaxHours) * 60);
        int chosen = maxMin == minMin ? minMin : RandomNumberGenerator.GetInt32(minMin, maxMin + 1);
        return TimeSpan.FromMinutes(chosen);
    }

    /// <summary>
    /// Queues a non-critical ban for delayed wave execution.
    /// </summary>
    /// <param name="accountName">The account name.</param>
    /// <param name="hwid">The HWID.</param>
    /// <param name="signals">Optional 5-signal HWID array.</param>
    /// <param name="isPermanent">Whether permanent.</param>
    /// <param name="durationHours">Duration for temp bans.</param>
    /// <param name="reason">The reason.</param>
    /// <param name="category">The detection category.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>The queued entry.</returns>
    public static async ValueTask<QueuedBanEntry> EnqueueBanAsync(
        string? accountName,
        string? hwid,
        string?[]? signals,
        bool isPermanent,
        double? durationHours,
        string reason,
        string category,
        DateTime nowUtc)
    {
        var executeAfter = nowUtc + PickRandomizedWaveDelay();
        var entry = new QueuedBanEntry(0, accountName, hwid, signals, isPermanent, durationHours, reason, category, executeAfter);
        if (BanQueueEnqueuer is { } enqueuer)
        {
            try
            {
                await enqueuer(entry, default).ConfigureAwait(false);
            }
            catch
            {
                lock (BanQueueLock)
                {
                    InMemoryBanQueue.Add(entry);
                }
            }
        }
        else
        {
            lock (BanQueueLock)
            {
                InMemoryBanQueue.Add(entry);
            }
        }

        EnsureWaveSchedulerStarted();
        return entry;
    }

    /// <summary>
    /// Executes all queued bans due on or before <paramref name="nowUtc"/> (or all pending when <paramref name="ignoreSchedule"/> is true).
    /// </summary>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="ignoreSchedule">If <c>true</c>, flushes all pending entries immediately.</param>
    /// <returns>The number of bans executed.</returns>
    public static async ValueTask<int> ExecutePendingBanWaveAsync(DateTime nowUtc, bool ignoreSchedule = false)
    {
        var cutoff = ignoreSchedule ? DateTime.MaxValue : nowUtc;
        var due = new List<QueuedBanEntry>();

        lock (BanQueueLock)
        {
            for (int i = InMemoryBanQueue.Count - 1; i >= 0; i--)
            {
                if (InMemoryBanQueue[i].ExecuteAfterUtc <= cutoff)
                {
                    due.Add(InMemoryBanQueue[i]);
                    InMemoryBanQueue.RemoveAt(i);
                }
            }
        }

        if (BanQueueDueReader is { } reader)
        {
            try
            {
                due.AddRange(await reader(cutoff, default).ConfigureAwait(false));
            }
            catch
            {
                // Ignore transient DB errors; next wave retries.
            }
        }

        int executed = 0;
        foreach (var entry in due)
        {
            if (EnforceBans)
            {
                if (!string.IsNullOrWhiteSpace(entry.AccountName))
                {
                    DateTime? until = entry.IsPermanent ? null : nowUtc.AddHours(entry.DurationHours ?? TempBanDuration.TotalHours);
                    await BanAccountAsync(entry.AccountName, until, $"{entry.Reason} (wave)", "VeyloraWave").ConfigureAwait(false);
                }

                if (entry.IsPermanent && !string.IsNullOrWhiteSpace(entry.Hwid))
                {
                    await VeyloraGuardService.BanHwidAsync(entry.Hwid, entry.AccountName, $"{entry.Reason} (wave)", "VeyloraWave", entry.Signals).ConfigureAwait(false);
                }

                if (OnlinePlayerKicker is { } kicker)
                {
                    try
                    {
                        await kicker(entry.AccountName, entry.Hwid).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort disconnect.
                    }
                }
            }

            if (entry.Id > 0 && BanQueueExecutedMarker is { } marker)
            {
                try
                {
                    await marker(entry.Id, default).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore marker errors.
                }
            }

            executed++;
        }

        return executed;
    }

    /// <summary>
    /// Gets the count of queued bans waiting in memory or database.
    /// </summary>
    /// <returns>The pending count.</returns>
    public static async ValueTask<int> GetPendingBanWaveCountAsync()
    {
        int count;
        lock (BanQueueLock)
        {
            count = InMemoryBanQueue.Count;
        }

        if (BanQueuePendingCounter is { } counter)
        {
            try
            {
                count += await counter(default).ConfigureAwait(false);
            }
            catch
            {
                // Keep memory count.
            }
        }

        return count;
    }

    /// <summary>
    /// Starts the randomized background ban-wave scheduler if not already running.
    /// </summary>
    public static void EnsureWaveSchedulerStarted()
    {
        lock (WaveTimerLock)
        {
            if (_waveTimer is not null || !BanWaveEnabled)
            {
                return;
            }

            _waveTimer = new Timer(_ => _ = RunScheduledWaveAsync(), null, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15));
            _nextWaveUtc ??= DateTime.UtcNow + PickRandomizedWaveDelay();
        }
    }

    /// <summary>
    /// Clears in-memory ban queue entries (used by tests).
    /// </summary>
    public static void ClearInMemoryBanQueue()
    {
        lock (BanQueueLock)
        {
            InMemoryBanQueue.Clear();
        }
    }

    private static async Task RunScheduledWaveAsync()
    {
        if (Interlocked.Exchange(ref _waveRunning, 1) == 1)
        {
            return;
        }

        try
        {
            var now = DateTime.UtcNow;
            if (_nextWaveUtc is { } next && now < next)
            {
                return;
            }

            await ExecutePendingBanWaveAsync(now, ignoreSchedule: false).ConfigureAwait(false);
            _nextWaveUtc = now + PickRandomizedWaveDelay();
        }
        catch
        {
            // Keep scheduler alive.
        }
        finally
        {
            Interlocked.Exchange(ref _waveRunning, 0);
        }
    }

    private static void ApplyDecay(Score score, DateTime nowUtc)
    {
        var hours = (nowUtc - score.LastUpdateUtc).TotalHours;
        if (hours > 0)
        {
            score.Points = Math.Max(0, score.Points - (hours * DecayPerHour));
            score.LastUpdateUtc = nowUtc;
        }
    }

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private sealed class Score
    {
        public double Points { get; set; }

        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;
    }
}
