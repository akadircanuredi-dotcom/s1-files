// <copyright file="VeyloraGuardService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Central security, HWID, heartbeat, packet rate-limit, and anti-dupe service for Veylora MU.
/// </summary>
public static class VeyloraGuardService
{
    /// <summary>
    /// Maximum active game clients allowed per HWID.
    /// </summary>
    public const int MaxClientsPerHwid = 7;

    private const uint HeartbeatSalt = 0x5645594Cu; // "VEYL"
    private const int MaxPacketsPerSecond = 140;
    private const int CriticalEconomyMinIntervalMs = 120;
    private const int SafezoneAttackDisconnectStrikes = 5;
    private const int MalformedDisconnectStrikes = 5;

    /// <summary>
    /// Maximum zen a character (inventory + vault) may hold before it is flagged.
    /// </summary>
    public const long MaxZen = 2_000_000_000L;

    private static readonly byte[] SerialMagic = [0xF3, 0xE2, 0x97, 0x93];
    private static readonly ConditionalWeakTable<Player, PlayerGuardState> PlayerStates = new();
    private static readonly ConcurrentDictionary<string, byte> ActiveBanCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Player, byte> TrackedPlayers = new(ReferenceEqualityComparer.Instance);
    private static readonly object TimerLock = new();
    private static Timer? _periodicTimer;
    private static int _periodicRunning;
    private static int _auditTick;

    private static volatile bool _enforceClientGuard =
        string.Equals(Environment.GetEnvironmentVariable("VEYLORA_ENFORCE_CLIENT_GUARD"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a value indicating whether strict client serial + heartbeat enforcement is active.
    /// Keep <c>false</c> during client rollout so older clients are logged without immediate kick.
    /// </summary>
    public static bool EnforceClientGuard
    {
        get => _enforceClientGuard;
        set => _enforceClientGuard = value;
    }

    /// <summary>
    /// Gets or sets the delegate that persists security events to PostgreSQL.
    /// </summary>
    public static Func<string?, string?, string?, string?, string, string, string, Task>? SecurityLogger { get; set; }

    /// <summary>
    /// Gets or sets the delegate that checks whether an HWID is currently banned.
    /// </summary>
    public static Func<string, CancellationToken, Task<bool>>? HwidBanChecker { get; set; }

    /// <summary>
    /// Gets or sets the delegate that records an account-to-HWID association.
    /// </summary>
    public static Func<string, string, string?, CancellationToken, Task>? AccountHwidRecorder { get; set; }

    /// <summary>
    /// Gets or sets the delegate that inserts or updates an HWID ban.
    /// </summary>
    public static Func<string, string?, string, string, CancellationToken, Task>? HwidBanner { get; set; }

    /// <summary>
    /// Gets or sets the delegate that removes an HWID ban.
    /// </summary>
    public static Func<string, CancellationToken, Task<bool>>? HwidUnbanner { get; set; }

    /// <summary>
    /// Gets or sets the delegate that resolves the most recent account and HWID for a character name.
    /// </summary>
    public static Func<string, CancellationToken, Task<(string? AccountName, string? Hwid)?>>? CharacterHwidLookup { get; set; }

    /// <summary>
    /// Gets or sets the delegate that reads recent security log lines for a character.
    /// </summary>
    public static Func<string, int, CancellationToken, Task<IReadOnlyList<string>>>? SecurityLogReader { get; set; }

    /// <summary>
    /// Gets or sets the delegate that returns network-layer connection guard statistics.
    /// </summary>
    public static Func<string>? ConnectionStatsProvider { get; set; }

    /// <summary>
    /// Gets or sets the delegate that records a malformed packet or flood event for an IP address.
    /// </summary>
    public static Action<string>? IpBadPacketRecorder { get; set; }

    /// <summary>
    /// Gets or sets the delegate that temporarily blocks an IP address at the listener.
    /// </summary>
    public static Action<string, TimeSpan, string>? IpBlocker { get; set; }

    /// <summary>Gets the number of currently tracked connected players.</summary>
    public static int TrackedPlayersCount => TrackedPlayers.Count;

    /// <summary>Gets the number of HWIDs in the in-memory active ban cache.</summary>
    public static int ActiveBanCacheCount => ActiveBanCache.Count;

    /// <summary>
    /// Result of packet rate-limit inspection.
    /// </summary>
    public enum PacketRateVerdict
    {
        /// <summary>Allow packet processing.</summary>
        Allow = 0,

        /// <summary>Silently drop this packet.</summary>
        Drop = 1,

        /// <summary>Disconnect the client immediately.</summary>
        Disconnect = 2,
    }

    /// <summary>
    /// Per-player runtime guard state.
    /// </summary>
    public sealed class PlayerGuardState
    {
        /// <summary>Gets the synchronization lock.</summary>
        public object SyncLock { get; } = new();

        /// <summary>Gets or sets the parsed 24-char hex HWID.</summary>
        public string? Hwid { get; set; }

        /// <summary>Gets or sets the raw 12-byte HWID payload.</summary>
        public byte[]? RawHwidBytes { get; set; }

        /// <summary>Gets or sets a value indicating whether login presented a valid VeyloraGuard serial.</summary>
        public bool HasValidClientSerial { get; set; }

        /// <summary>Gets the UTC timestamp when the player object was first seen by the guard.</summary>
        public DateTime ConnectedAtUtc { get; } = DateTime.UtcNow;

        /// <summary>Gets or sets the UTC timestamp of the last valid heartbeat.</summary>
        public DateTime? LastHeartbeatUtc { get; set; }

        /// <summary>Gets or sets the last heartbeat counter value.</summary>
        public int LastHeartbeatCounter { get; set; } = -1;

        /// <summary>Gets or sets how many times the exact same counter repeated.</summary>
        public int SameHeartbeatCounterCount { get; set; }

        /// <summary>Gets or sets the window start tick count for packet rate limiting.</summary>
        public long WindowStartTicks { get; set; } = Environment.TickCount64;

        /// <summary>Gets or sets the packet count in the current 1s window.</summary>
        public int PacketCountInWindow { get; set; }

        /// <summary>Gets or sets consecutive flood strikes.</summary>
        public int FloodStrikes { get; set; }

        /// <summary>Gets or sets the timestamp of the last critical economy action.</summary>
        public long LastEconomyActionTicks { get; set; }

        /// <summary>Gets or sets consecutive economy race-condition strikes.</summary>
        public int EconomyRaceStrikes { get; set; }

        /// <summary>Gets or sets consecutive safezone/incapacitated attack strikes.</summary>
        public int SafezoneAttackStrikes { get; set; }

        /// <summary>Gets or sets the per-session nonce sent to the client.</summary>
        public byte[]? SessionNonce { get; set; }

        /// <summary>Gets or sets the UTC time the nonce was sent.</summary>
        public DateTime? NonceSentUtc { get; set; }

        /// <summary>Gets or sets the last accepted secure heartbeat counter.</summary>
        public long LastSecureCounter { get; set; } = -1;

        /// <summary>Gets or sets the UTC time of the last accepted secure heartbeat.</summary>
        public DateTime? LastSecureHeartbeatUtc { get; set; }

        /// <summary>Gets or sets the number of secure heartbeats arriving too fast.</summary>
        public int FastHeartbeatStrikes { get; set; }

        /// <summary>Gets or sets malformed/unknown packet strikes.</summary>
        public int MalformedStrikes { get; set; }

        /// <summary>Gets or sets a value indicating whether the player is leaving (logout / disconnect window).</summary>
        public bool IsLeaving { get; set; }

        /// <summary>Gets the per-player economy lock which serializes trade, shop, mix, vault and item moves.</summary>
        public SemaphoreSlim EconomyLock { get; } = new(1, 1);

        /// <summary>Gets or sets a value indicating whether a valid position has been recorded.</summary>
        internal bool HasLastValidPosition { get; set; }

        /// <summary>Gets or sets the map ID corresponding to <see cref="LastValidPosition"/>.</summary>
        internal ushort? LastValidMapId { get; set; }

        /// <summary>Gets or sets the last validated walkable position.</summary>
        internal MUnique.OpenMU.Pathfinding.Point LastValidPosition { get; set; }

        /// <summary>Gets or sets the UTC timestamp until which legitimate teleport/warp jumps are allowed.</summary>
        internal DateTime AuthorizedTeleportUntilUtc { get; set; }

        /// <summary>Gets or sets the start of the current walk-packet distance window.</summary>
        internal DateTime WalkPacketWindowStartUtc { get; set; }

        /// <summary>Gets or sets accumulated walk-packet distance inside the current window.</summary>
        internal double WalkPacketDistanceInWindow { get; set; }

        /// <summary>Gets or sets the start of the safezone entry tracking window.</summary>
        internal DateTime SafezoneEntryWindowStartUtc { get; set; }

        /// <summary>Gets or sets safezone entries inside the current window.</summary>
        internal int SafezoneEntryCount { get; set; }

        /// <summary>Gets or sets a value indicating whether the player was last observed in a safezone.</summary>
        internal bool LastWasInSafezone { get; set; }

        /// <summary>Gets the last accepted cast timestamp per skill identifier.</summary>
        internal Dictionary<ushort, DateTime> SkillLastUsedUtc { get; } = new();

        /// <summary>Gets per-consumable-type rate and auto-pot cadence trackers.</summary>
        internal Dictionary<string, ConsumeTracker> ConsumeTrackers { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets per-check validation alert debounce timestamps.</summary>
        internal Dictionary<string, DateTime> ValidationDebounceUtc { get; } = new(StringComparer.Ordinal);

        /// <summary>Gets or sets the start timestamp of the uninterrupted action session for bot heuristics.</summary>
        internal DateTime BotSessionStartUtc { get; set; }

        /// <summary>Gets or sets the timestamp of the last recorded action for bot heuristics.</summary>
        internal DateTime BotLastActionUtc { get; set; }

        /// <summary>Gets recent inter-action intervals (ms) for bot cadence analysis.</summary>
        internal Queue<double> BotActionIntervalsMs { get; } = new();
    }

    /// <summary>
    /// Tracks consumable timestamps and intervals for one item category.
    /// </summary>
    internal sealed class ConsumeTracker
    {
        /// <summary>Gets timestamps within the current 1-second rate window.</summary>
        public Queue<DateTime> Timestamps { get; } = new();

        /// <summary>Gets recent inter-use intervals in milliseconds for cadence detection.</summary>
        public Queue<double> IntervalsMs { get; } = new();

        /// <summary>Gets or sets the UTC timestamp of the last use.</summary>
        public DateTime LastUseUtc { get; set; }
    }

    /// <summary>
    /// Gets or creates guard state for a player.
    /// </summary>
    public static PlayerGuardState GetState(Player player) => PlayerStates.GetOrCreateValue(player);

    /// <summary>
    /// Gets the HWID of a player, if known.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns>The HWID.</returns>
    public static string? GetHwid(Player player)
    {
        if (!PlayerStates.TryGetValue(player, out var st))
        {
            return null;
        }

        lock (st.SyncLock)
        {
            return st.Hwid;
        }
    }

    /// <summary>
    /// Parses a 16-byte Login ClientSerial sent by the client.
    /// Format: 4-byte magic prefix + 12-byte hardware fingerprint.
    /// </summary>
    public static bool TryParseClientSerial(ReadOnlySpan<byte> serial, out string hwidHex, out byte[] rawHwidBytes)
    {
        hwidHex = string.Empty;
        rawHwidBytes = Array.Empty<byte>();
        if (serial.Length < 16)
        {
            return false;
        }

        for (int i = 0; i < SerialMagic.Length; i++)
        {
            if (serial[i] != SerialMagic[i])
            {
                return false;
            }
        }

        var payload = serial.Slice(4, 12);
        bool allZero = true;
        for (int i = 0; i < payload.Length; i++)
        {
            if (payload[i] != 0)
            {
                allZero = false;
                break;
            }
        }

        if (allZero)
        {
            return false;
        }

        rawHwidBytes = payload.ToArray();
        hwidHex = Convert.ToHexString(payload);
        return true;
    }

    /// <summary>
    /// Computes the deterministic 32-bit heartbeat token matching the MuMain C++ implementation.
    /// </summary>
    public static uint ComputeTokenForMeta(ReadOnlySpan<byte> hwidBytes12, byte meta)
    {
        uint hash = 2166136261u ^ HeartbeatSalt;
        for (int i = 0; i < hwidBytes12.Length; i++)
        {
            hash ^= hwidBytes12[i];
            hash *= 16777619u;
        }

        hash ^= meta;
        hash *= 16777619u;
        hash ^= (hash >> 15);
        hash *= 0x85EBCA6Bu;
        hash ^= (hash >> 13);
        hash *= 0xC2B2AE35u;
        hash ^= (hash >> 16);
        return (hash & 0xFFFFFF00u) | meta;
    }

    /// <summary>
    /// Checks packet flood and critical economy race-condition rate limits.
    /// </summary>
    public static PacketRateVerdict CheckPacketRateLimit(Player player, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 3)
        {
            return PacketRateVerdict.Allow;
        }

        var headerType = packet[0];
        byte code = (headerType is 0xC1 or 0xC3) ? packet[2] : (packet.Length >= 4 ? packet[3] : (byte)0);

        var state = GetState(player);
        var now = Environment.TickCount64;
        bool logFlood = false;
        bool logRace = false;
        int currentCount = 0;

        lock (state.SyncLock)
        {
            if (now - state.WindowStartTicks >= 1000)
            {
                state.WindowStartTicks = now;
                state.PacketCountInWindow = 1;
                if (state.FloodStrikes > 0)
                {
                    state.FloodStrikes--;
                }
            }
            else
            {
                state.PacketCountInWindow++;
                currentCount = state.PacketCountInWindow;
                if (state.PacketCountInWindow > MaxPacketsPerSecond)
                {
                    state.FloodStrikes++;
                    if (state.FloodStrikes >= 3)
                    {
                        logFlood = true;
                    }
                    else
                    {
                        return PacketRateVerdict.Drop;
                    }
                }
            }

            if (!logFlood && IsCriticalEconomyPacket(code, packet, headerType))
            {
                if (now - state.LastEconomyActionTicks < CriticalEconomyMinIntervalMs)
                {
                    state.EconomyRaceStrikes++;
                    if (state.EconomyRaceStrikes == 5 || state.EconomyRaceStrikes % 15 == 0)
                    {
                        logRace = true;
                    }
                    else
                    {
                        return PacketRateVerdict.Drop;
                    }
                }
                else
                {
                    state.LastEconomyActionTicks = now;
                    state.EconomyRaceStrikes = 0;
                }
            }
        }

        if (logFlood)
        {
            LogSecurityEvent(player, "PACKET_FLOOD", "HIGH", $"Exceeded {MaxPacketsPerSecond} pkt/s (count={currentCount}, lastCode=0x{code:X2}).");
            return PacketRateVerdict.Disconnect;
        }

        if (logRace)
        {
            LogSecurityEvent(player, "DUPE_GUARD", "WARN", $"Rapid consecutive economy packet 0x{code:X2} blocked (<{CriticalEconomyMinIntervalMs}ms).");
            return PacketRateVerdict.Drop;
        }

        return PacketRateVerdict.Allow;
    }

    /// <summary>
    /// Validates a client heartbeat token received via ChecksumResponse (0x03).
    /// </summary>
    public static bool ValidateAndRecordHeartbeat(Player player, uint token)
    {
        if (player.Account is null)
        {
            return true;
        }

        var state = GetState(player);
        byte meta = (byte)(token & 0xFFu);
        byte counter = (byte)(meta & 0x7Fu);
        bool integrityOk = (meta & 0x80u) != 0;

        byte[]? rawHwid;
        bool hasValidSerial;
        bool replayDetected = false;
        lock (state.SyncLock)
        {
            rawHwid = state.RawHwidBytes;
            hasValidSerial = state.HasValidClientSerial;
        }

        if (!hasValidSerial || rawHwid is null || rawHwid.Length != 12)
        {
            return !EnforceClientGuard;
        }

        if (VeyloraGuardCrypto.IsKeyConfigured)
        {
            // The legacy token is forgeable (public salt); with a key configured only the HMAC heartbeat counts.
            lock (state.SyncLock)
            {
                state.LastHeartbeatUtc ??= DateTime.UtcNow;
            }

            return true;
        }

        uint expected = ComputeTokenForMeta(rawHwid, meta);
        if (token != expected)
        {
            LogSecurityEvent(player, "HEARTBEAT_FAIL", "CRITICAL", $"Invalid heartbeat token 0x{token:X8} (expected 0x{expected:X8}).");
            return !EnforceClientGuard;
        }

        if (!integrityOk)
        {
            LogSecurityEvent(player, "FILE_INTEGRITY", "CRITICAL", "Client reported missing or tampered Data files.");
            return !EnforceClientGuard;
        }

        lock (state.SyncLock)
        {
            if (state.LastHeartbeatCounter == counter)
            {
                state.SameHeartbeatCounterCount++;
                if (state.SameHeartbeatCounterCount >= 4)
                {
                    replayDetected = true;
                }
            }
            else
            {
                state.LastHeartbeatCounter = counter;
                state.SameHeartbeatCounterCount = 0;
            }

            state.LastHeartbeatUtc = DateTime.UtcNow;
        }

        if (replayDetected)
        {
            LogSecurityEvent(player, "HEARTBEAT_FAIL", "HIGH", $"Replayed heartbeat counter {counter}.");
            return !EnforceClientGuard;
        }

        return true;
    }

    /// <summary>
    /// Checks whether a player's heartbeat has timed out while client enforcement is enabled.
    /// </summary>
    public static bool IsHeartbeatTimedOut(Player player)
    {
        if (!EnforceClientGuard || player.Account is null)
        {
            return false;
        }

        var state = GetState(player);
        var now = DateTime.UtcNow;
        lock (state.SyncLock)
        {
            if (!state.HasValidClientSerial)
            {
                return true;
            }

            if (VeyloraGuardCrypto.IsKeyConfigured)
            {
                var reference = state.LastSecureHeartbeatUtc ?? state.NonceSentUtc ?? state.ConnectedAtUtc;
                return (now - reference).TotalSeconds > (state.LastSecureHeartbeatUtc is null ? 75 : 95);
            }

            if (state.LastHeartbeatUtc is null)
            {
                return (now - state.ConnectedAtUtc).TotalSeconds > 75;
            }

            return (now - state.LastHeartbeatUtc.Value).TotalSeconds > 95;
        }
    }

    /// <summary>
    /// Records a safezone or incapacitated attack strike; returns true if the player should be disconnected.
    /// </summary>
    public static bool RecordSafezoneAttackStrike(Player player, string reason)
    {
        var state = GetState(player);
        int strikes;
        lock (state.SyncLock)
        {
            state.SafezoneAttackStrikes++;
            strikes = state.SafezoneAttackStrikes;
        }

        if (strikes >= SafezoneAttackDisconnectStrikes)
        {
            LogSecurityEvent(player, "SAFEZONE_ATTACK", "HIGH", $"Repeated {reason} attempts ({strikes}x); disconnecting.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks whether an HWID is banned (uses in-memory cache + DB checker).
    /// </summary>
    public static async ValueTask<bool> IsHwidBannedAsync(string hwid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hwid))
        {
            return false;
        }

        if (ActiveBanCache.ContainsKey(hwid))
        {
            return true;
        }

        if (HwidBanChecker is { } checker)
        {
            try
            {
                return await checker(hwid, ct).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Records an account login with its HWID and IP.
    /// </summary>
    public static async ValueTask RecordAccountHwidAsync(string accountName, string hwid, string? ip, CancellationToken ct = default)
    {
        if (AccountHwidRecorder is { } recorder && !string.IsNullOrWhiteSpace(accountName) && !string.IsNullOrWhiteSpace(hwid))
        {
            try
            {
                await recorder(accountName, hwid, ip, ct).ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal telemetry write.
            }
        }
    }

    /// <summary>
    /// Bans an HWID in database and memory cache.
    /// </summary>
    public static async ValueTask BanHwidAsync(string hwid, string? accountName, string reason, string bannedBy, CancellationToken ct = default)
    {
        ActiveBanCache[hwid] = 1;
        if (HwidBanner is { } banner)
        {
            await banner(hwid, accountName, reason, bannedBy, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes an HWID ban from database and memory cache.
    /// </summary>
    public static async ValueTask<bool> UnbanHwidAsync(string hwid, CancellationToken ct = default)
    {
        ActiveBanCache.TryRemove(hwid, out _);
        if (HwidUnbanner is { } unbanner)
        {
            return await unbanner(hwid, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Fire-and-forget security log helper that never throws to callers.
    /// </summary>
    public static void LogSecurityEvent(Player? player, string category, string severity, string details)
    {
        var accountName = player?.Account?.LoginName;
        var charName = player?.SelectedCharacter?.Name;
        var ip = (player as IHasIpAddress)?.IpAddress;
        string? hwid = null;
        if (player is not null && PlayerStates.TryGetValue(player, out var st))
        {
            lock (st.SyncLock)
            {
                hwid = st.Hwid;
            }
        }

        player?.Logger.LogWarning("[VeyloraGuard] {Category} ({Severity}) Acc={Account} Char={Char} IP={Ip} HWID={Hwid} -> {Details}", category, severity, accountName ?? "-", charName ?? "-", ip ?? "-", hwid ?? "-", details);

        if (SecurityLogger is { } logger)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await logger(accountName, charName, ip, hwid, category, severity, details).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore logging failures to protect server uptime.
                }
            });
        }
    }

    /// <summary>
    /// Logs a GM audit event (command execution, item creation, zen grant, etc.) into <c>veylora.security_log</c>.
    /// </summary>
    /// <param name="gm">The game master player, if applicable.</param>
    /// <param name="action">The action subtype.</param>
    /// <param name="details">The audit details.</param>
    public static void LogGmAuditEvent(Player? gm, string action, string details)
    {
        var accountName = gm?.Account?.LoginName;
        var charName = gm?.SelectedCharacter?.Name;
        var ip = (gm as IHasIpAddress)?.IpAddress;
        string? hwid = null;
        if (gm is not null && PlayerStates.TryGetValue(gm, out var st))
        {
            lock (st.SyncLock)
            {
                hwid = st.Hwid;
            }
        }

        var message = $"[{action}] {details}";
        gm?.Logger.LogInformation("[VeyloraAudit] GM={Char} Acc={Account} IP={Ip} -> {Details}", charName ?? "-", accountName ?? "-", ip ?? "-", message);

        if (SecurityLogger is { } logger)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await logger(accountName, charName, ip, hwid, "GM_AUDIT", "INFO", message).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore audit logging failures to protect server uptime.
                }
            });
        }
    }

    /// <summary>
    /// Sends a live blue alert message to all connected game masters.
    /// </summary>
    /// <param name="message">The alert message.</param>
    /// <returns>A task representing the notification broadcast.</returns>
    public static async ValueTask AlertGameMastersAsync(string message)
    {
        var trimmed = message.Length > 180 ? message[..180] : message;
        foreach (var p in TrackedPlayers.Keys.ToList())
        {
            if (!p.IsConnected)
            {
                continue;
            }

            var isGm = p.SelectedCharacter?.CharacterStatus is DataModel.Entities.CharacterStatus.GameMaster
                || p.Account?.State is DataModel.Entities.AccountState.GameMaster or DataModel.Entities.AccountState.GameMasterInvisible;
            if (!isGm)
            {
                continue;
            }

            try
            {
                await p.ShowBlueMessageAsync(trimmed).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient send errors.
            }
        }
    }

    /// <summary>
    /// Registers a player for periodic guard checks (heartbeat timeout, item uniqueness audit).
    /// </summary>
    /// <param name="player">The player.</param>
    public static void Track(Player player)
    {
        TrackedPlayers[player] = 0;
        EnsureTimer();
    }

    /// <summary>
    /// Removes a player from periodic checks and marks it as leaving, so economy packets are rejected.
    /// </summary>
    /// <param name="player">The player.</param>
    public static void Untrack(Player player)
    {
        TrackedPlayers.TryRemove(player, out _);
        MarkLeaving(player);
    }

    /// <summary>
    /// Marks the player as being in the logout / disconnect window.
    /// </summary>
    /// <param name="player">The player.</param>
    public static void MarkLeaving(Player player)
    {
        if (PlayerStates.TryGetValue(player, out var st))
        {
            lock (st.SyncLock)
            {
                st.IsLeaving = true;
            }
        }
    }

    /// <summary>
    /// Counts tracked, connected players using the given HWID.
    /// </summary>
    /// <param name="hwid">The HWID.</param>
    /// <param name="except">Player to exclude.</param>
    /// <returns>The count.</returns>
    public static int CountPlayersWithHwid(string hwid, Player? except = null)
    {
        int count = 0;
        foreach (var p in TrackedPlayers.Keys)
        {
            if (!ReferenceEquals(p, except) && p.IsConnected && string.Equals(GetHwid(p), hwid, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Creates and stores a new session nonce for the player.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns>The nonce.</returns>
    public static byte[] BeginSecureSession(Player player)
    {
        var nonce = VeyloraGuardCrypto.CreateNonce();
        var st = GetState(player);
        lock (st.SyncLock)
        {
            st.SessionNonce = nonce;
            st.NonceSentUtc = DateTime.UtcNow;
            st.LastSecureCounter = -1;
            st.LastSecureHeartbeatUtc = null;
            st.FastHeartbeatStrikes = 0;
        }

        return nonce;
    }

    /// <summary>
    /// Result of a secure heartbeat verification.
    /// </summary>
    public enum SecureHeartbeatResult
    {
        /// <summary>Valid.</summary>
        Ok = 0,

        /// <summary>Guard not configured or no session; ignored.</summary>
        Ignored = 1,

        /// <summary>Malformed packet.</summary>
        Malformed = 2,

        /// <summary>MAC did not verify with any key.</summary>
        ForgedMac = 3,

        /// <summary>Counter replayed or not increasing.</summary>
        Replay = 4,

        /// <summary>Heartbeats arrive faster than allowed.</summary>
        TooFast = 5,

        /// <summary>Files digest not in manifest.</summary>
        FileMismatch = 6,

        /// <summary>Client reported a detection flag.</summary>
        ClientDetection = 7,
    }

    /// <summary>
    /// Verifies a secure heartbeat payload (<c>counter[4] flags[1] digest[32] mac[16]</c>) without side effects other than guard state.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="payload">The payload after the 4-byte header.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>The result.</returns>
    public static SecureHeartbeatResult VerifySecureHeartbeat(Player player, ReadOnlySpan<byte> payload, DateTime nowUtc)
    {
        if (!VeyloraGuardCrypto.IsKeyConfigured)
        {
            return SecureHeartbeatResult.Ignored;
        }

        if (payload.Length < VeyloraGuardCrypto.HeartbeatPacketLength - 4)
        {
            return SecureHeartbeatResult.Malformed;
        }

        var st = GetState(player);
        byte[]? nonce;
        byte[]? hwid;
        lock (st.SyncLock)
        {
            nonce = st.SessionNonce;
            hwid = st.RawHwidBytes;
        }

        if (nonce is null || hwid is null || hwid.Length != 12)
        {
            return SecureHeartbeatResult.Ignored;
        }

        uint counter = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload);
        byte flags = payload[4];
        var digest = payload.Slice(5, VeyloraGuardCrypto.DigestLength);
        var mac = payload.Slice(5 + VeyloraGuardCrypto.DigestLength, VeyloraGuardCrypto.MacLength);
        if (!VeyloraGuardCrypto.TryVerify(nonce, hwid, counter, flags, digest, mac, out _))
        {
            return SecureHeartbeatResult.ForgedMac;
        }

        lock (st.SyncLock)
        {
            if (counter <= st.LastSecureCounter)
            {
                return SecureHeartbeatResult.Replay;
            }

            // Sliding timing window: client sends every ~20 s; anything below 5 s repeatedly is scripted.
            if (st.LastSecureHeartbeatUtc is { } last && (nowUtc - last).TotalSeconds < 5)
            {
                st.FastHeartbeatStrikes++;
                if (st.FastHeartbeatStrikes >= 3)
                {
                    return SecureHeartbeatResult.TooFast;
                }
            }
            else if (st.FastHeartbeatStrikes > 0)
            {
                st.FastHeartbeatStrikes--;
            }

            st.LastSecureCounter = counter;
            st.LastSecureHeartbeatUtc = nowUtc;
            st.LastHeartbeatUtc = nowUtc;
        }

        var f = (VeyloraGuardCrypto.ClientFlags)flags;
        if (!f.HasFlag(VeyloraGuardCrypto.ClientFlags.FilesOk) || !VeyloraGuardCrypto.IsDigestAccepted(digest))
        {
            return SecureHeartbeatResult.FileMismatch;
        }

        if ((f & ~VeyloraGuardCrypto.ClientFlags.FilesOk) != 0)
        {
            return SecureHeartbeatResult.ClientDetection;
        }

        return SecureHeartbeatResult.Ok;
    }

    /// <summary>
    /// Records a malformed / unknown packet strike; returns <c>true</c> if the client should be disconnected.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="details">The details.</param>
    /// <returns><c>true</c> to disconnect.</returns>
    public static bool RecordMalformedPacket(Player player, string details)
    {
        if ((player as IHasIpAddress)?.IpAddress is { Length: > 0 } ip)
        {
            IpBadPacketRecorder?.Invoke(ip);
        }

        var st = GetState(player);
        int strikes;
        lock (st.SyncLock)
        {
            strikes = ++st.MalformedStrikes;
        }

        if (strikes == 1 || strikes % 10 == 0)
        {
            LogSecurityEvent(player, "MALFORMED_PACKET", "WARN", $"{details} (strike {strikes}).");
        }

        return strikes >= MalformedDisconnectStrikes;
    }

    /// <summary>
    /// Notifies the network-layer guard of a flood or malformed-packet event for the player's IP.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="blockDuration">If specified, blocks the IP immediately for this duration.</param>
    /// <param name="reason">The reason.</param>
    public static void NotifyIpAbuse(Player player, TimeSpan? blockDuration = null, string reason = "abuse")
    {
        if ((player as IHasIpAddress)?.IpAddress is not { Length: > 0 } ip)
        {
            return;
        }

        if (blockDuration is { } duration)
        {
            IpBlocker?.Invoke(ip, duration, reason);
        }
        else
        {
            IpBadPacketRecorder?.Invoke(ip);
        }
    }

    /// <summary>
    /// Determines whether a packet is an economy-relevant action which must be serialized and is blocked while leaving.
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <returns><c>true</c> if economy relevant.</returns>
    public static bool IsEconomyPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 3)
        {
            return false;
        }

        var headerType = packet[0];
        byte code = (headerType is 0xC1 or 0xC3) ? packet[2] : (packet.Length >= 4 ? packet[3] : (byte)0);
        if (IsCriticalEconomyPacket(code, packet, headerType))
        {
            return true;
        }

        // 0x22 pickup, 0x23 drop, 0x24 item move (inventory/vault/trade/shop/chaos), 0x26 consume, 0x32 npc buy, 0x33 npc sell,
        // 0x34 repair, 0x36 trade request, 0x3A trade money, 0x81 vault money, 0x3F personal shop.
        return code is 0x22 or 0x23 or 0x24 or 0x26 or 0x32 or 0x33 or 0x34 or 0x3A or 0x81 or 0x3F;
    }

    /// <summary>
    /// Returns <c>true</c> if the player is currently in the leaving window.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns><c>true</c> if leaving.</returns>
    public static bool IsLeaving(Player player)
    {
        if (!PlayerStates.TryGetValue(player, out var st))
        {
            return false;
        }

        lock (st.SyncLock)
        {
            return st.IsLeaving;
        }
    }

    /// <summary>
    /// Audits all tracked players: the same persistent item id in two places is logged as CRITICAL and both holders
    /// are disconnected (quarantine); zen above <see cref="MaxZen"/> is reported for GM review.
    /// </summary>
    /// <returns>The number of duplicates found.</returns>
    public static async ValueTask<int> AuditItemUniquenessAsync()
    {
        var owners = new Dictionary<Guid, Player>();
        var offenders = new HashSet<Player>();
        int duplicates = 0;
        foreach (var p in TrackedPlayers.Keys.ToList())
        {
            if (!p.IsConnected || p.SelectedCharacter is null)
            {
                continue;
            }

            try
            {
                var seenLocal = new Dictionary<Guid, DataModel.Entities.Item>();
                var items = new List<DataModel.Entities.Item>();
                if (p.Inventory is { } inv)
                {
                    items.AddRange(inv.Items);
                }

                if (p.Vault is { } vault)
                {
                    items.AddRange(vault.Items);
                }

                if (p.ShopStorage is { } shop)
                {
                    items.AddRange(shop.Items);
                }

                foreach (var item in items)
                {
                    var id = item.GetId();
                    if (id == Guid.Empty)
                    {
                        continue;
                    }

                    if (seenLocal.TryGetValue(id, out var existingLocal))
                    {
                        if (!ReferenceEquals(existingLocal, item))
                        {
                            duplicates++;
                            offenders.Add(p);
                            LogSecurityEvent(p, "ITEM_DUPE", "CRITICAL", $"Duplicate persistent item id={id} ({item.Definition?.Name}) found in two distinct instances on {p.SelectedCharacter?.Name}.");
                        }

                        continue;
                    }

                    seenLocal[id] = item;

                    if (owners.TryGetValue(id, out var other) && !ReferenceEquals(other, p))
                    {
                        duplicates++;
                        offenders.Add(p);
                        offenders.Add(other);
                        LogSecurityEvent(p, "ITEM_DUPE", "CRITICAL", $"Item {item.Definition?.Name} id={id} also held by {other.SelectedCharacter?.Name}.");
                    }
                    else
                    {
                        owners[id] = p;
                    }
                }

                var invMoney = p.Money;
                var vaultMoney = p.Vault?.ItemStorage.Money ?? 0;
                if (invMoney > MaxZen || vaultMoney > MaxZen)
                {
                    LogSecurityEvent(p, "ZEN_OVERFLOW", "HIGH", $"Zen exceeds cap {MaxZen}: inv={invMoney}, vault={vaultMoney}.");
                }
            }
            catch (Exception ex)
            {
                p.Logger.LogDebug(ex, "Item uniqueness audit failed for player.");
            }
        }

        foreach (var o in offenders)
        {
            await VeyloraPunishmentService.ReportAsync(o, "ITEM_DUPE", "Duplicate persistent item instance (quarantine).").ConfigureAwait(false);
        }

        return duplicates;
    }

    private static void EnsureTimer()
    {
        if (_periodicTimer is not null)
        {
            return;
        }

        lock (TimerLock)
        {
            _periodicTimer ??= new Timer(_ => _ = RunPeriodicChecksAsync(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        }
    }

    private static async Task RunPeriodicChecksAsync()
    {
        if (Interlocked.Exchange(ref _periodicRunning, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var p in TrackedPlayers.Keys.ToList())
            {
                if (!p.IsConnected)
                {
                    TrackedPlayers.TryRemove(p, out _);
                    continue;
                }

                if (IsHeartbeatTimedOut(p))
                {
                    await VeyloraPunishmentService.ReportAsync(p, "HEARTBEAT_TIMEOUT", "No valid heartbeat within window; disconnecting.").ConfigureAwait(false);
                    await p.DisconnectAsync().ConfigureAwait(false);
                }
            }

            if (++_auditTick % 4 == 0)
            {
                await AuditItemUniquenessAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // keep timer alive
        }
        finally
        {
            Interlocked.Exchange(ref _periodicRunning, 0);
        }
    }

    private static bool IsCriticalEconomyPacket(byte code, ReadOnlySpan<byte> packet, byte headerType)
    {
        // 0x37: TradeAccept, 0x3C: TradeButton, 0x86: ChaosMachineMix
        if (code is 0x37 or 0x3C or 0x86)
        {
            return true;
        }

        // 0x3F / 0x06: Personal Shop Buy Request
        if (code == 0x3F && (headerType is 0xC1 or 0xC3) && packet.Length >= 4 && packet[3] == 0x06)
        {
            return true;
        }

        return false;
    }
}
