// <copyright file="VeyloraGuardService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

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

    private static readonly byte[] SerialMagic = [0xF3, 0xE2, 0x97, 0x93];
    private static readonly ConditionalWeakTable<Player, PlayerGuardState> PlayerStates = new();
    private static readonly ConcurrentDictionary<string, byte> ActiveBanCache = new(StringComparer.Ordinal);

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
    }

    /// <summary>
    /// Gets or creates guard state for a player.
    /// </summary>
    public static PlayerGuardState GetState(Player player) => PlayerStates.GetOrCreateValue(player);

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
