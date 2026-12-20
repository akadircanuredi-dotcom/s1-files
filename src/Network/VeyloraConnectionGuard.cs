// <copyright file="VeyloraConnectionGuard.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;

/// <summary>
/// Per-IP connection limits, connect-rate limiting, and temporary IP blocking for <see cref="Listener"/>.
/// </summary>
public static class VeyloraConnectionGuard
{
    private const int MaxTrackedIps = 50_000;

    private static readonly ConcurrentDictionary<string, IpState> States = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> BlockedIps = new(StringComparer.Ordinal);
    private static long _lastPruneTicks = Environment.TickCount64;
    private static long _totalRejected;

    /// <summary>Gets or sets the maximum concurrent connections allowed per IP.</summary>
    public static int MaxConnectionsPerIp { get; set; } = EnvInt("VEYLORA_MAX_CONN_PER_IP", 12);

    /// <summary>Gets or sets the maximum new connections allowed per IP within 10 seconds.</summary>
    public static int MaxConnectRatePer10Seconds { get; set; } = EnvInt("VEYLORA_MAX_CONN_RATE_PER_10S", 15);

    /// <summary>Gets or sets the automatic temporary IP block duration on floods.</summary>
    public static TimeSpan BlockDuration { get; set; } = TimeSpan.FromSeconds(EnvInt("VEYLORA_IP_BLOCK_SECONDS", 300));

    /// <summary>Gets or sets a value indicating whether loopback addresses are also limited.</summary>
    public static bool LimitLoopback { get; set; } =
        string.Equals(Environment.GetEnvironmentVariable("VEYLORA_GUARD_LIMIT_LOOPBACK"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets or sets the malformed-packet count per IP that triggers a temporary block.</summary>
    public static int BadPacketBlockThreshold { get; set; } = EnvInt("VEYLORA_IP_BAD_PACKET_THRESHOLD", 25);

    /// <summary>
    /// Attempts to accept a new connection from the specified endpoint.
    /// </summary>
    /// <param name="remoteEndPoint">The remote endpoint.</param>
    /// <param name="ip">The normalized IP string, or <c>null</c> when unavailable.</param>
    /// <param name="reason">The rejection reason when returning <c>false</c>.</param>
    /// <returns><c>true</c> if the connection is allowed; otherwise, <c>false</c>.</returns>
    public static bool TryAcquire(EndPoint? remoteEndPoint, out string? ip, out string? reason)
    {
        return TryAcquire(remoteEndPoint, DateTime.UtcNow, out ip, out reason);
    }

    /// <summary>
    /// Attempts to accept a new connection from the specified endpoint at a specific UTC timestamp.
    /// </summary>
    /// <param name="remoteEndPoint">The remote endpoint.</param>
    /// <param name="nowUtc">The current UTC timestamp.</param>
    /// <param name="ip">The normalized IP string, or <c>null</c> when unavailable.</param>
    /// <param name="reason">The rejection reason when returning <c>false</c>.</param>
    /// <returns><c>true</c> if the connection is allowed; otherwise, <c>false</c>.</returns>
    public static bool TryAcquire(EndPoint? remoteEndPoint, DateTime nowUtc, out string? ip, out string? reason)
    {
        ip = NormalizeIp(remoteEndPoint);
        reason = null;
        if (string.IsNullOrEmpty(ip))
        {
            return true;
        }

        if (!LimitLoopback && IsLoopback(remoteEndPoint))
        {
            return true;
        }

        MaybePrune(nowUtc);

        if (BlockedIps.TryGetValue(ip, out var blockedUntil))
        {
            if (blockedUntil > nowUtc)
            {
                Interlocked.Increment(ref _totalRejected);
                reason = $"IP temporarily blocked until {blockedUntil:O}";
                return false;
            }

            BlockedIps.TryRemove(ip, out _);
        }

        if (States.Count > MaxTrackedIps && !States.ContainsKey(ip))
        {
            PruneExpired(nowUtc);
        }

        var state = States.GetOrAdd(ip, static _ => new IpState());
        bool shouldBlock = false;
        lock (state.SyncLock)
        {
            PruneConnectTimes(state.ConnectTimesUtc, nowUtc);
            if (state.ConnectTimesUtc.Count >= MaxConnectRatePer10Seconds)
            {
                shouldBlock = true;
            }
            else if (state.ActiveConnections >= MaxConnectionsPerIp)
            {
                Interlocked.Increment(ref _totalRejected);
                reason = $"Per-IP connection limit exceeded ({state.ActiveConnections}/{MaxConnectionsPerIp})";
                return false;
            }
            else
            {
                state.ConnectTimesUtc.Enqueue(nowUtc);
                state.ActiveConnections++;
                state.LastSeenUtc = nowUtc;
                return true;
            }
        }

        if (shouldBlock)
        {
            BlockIp(ip, BlockDuration, "connect-rate flood", nowUtc);
            Interlocked.Increment(ref _totalRejected);
            reason = $"Connect rate limit exceeded (>{MaxConnectRatePer10Seconds}/10s); IP temporarily blocked";
        }

        return false;
    }

    /// <summary>
    /// Releases an active connection slot for the specified IP.
    /// </summary>
    /// <param name="ip">The normalized IP string.</param>
    public static void Release(string? ip)
    {
        if (string.IsNullOrEmpty(ip))
        {
            return;
        }

        if (!States.TryGetValue(ip, out var state))
        {
            return;
        }

        lock (state.SyncLock)
        {
            if (state.ActiveConnections > 0)
            {
                state.ActiveConnections--;
            }

            state.LastSeenUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Records a malformed packet or flood strike for an IP and temporarily blocks it once the threshold is reached.
    /// </summary>
    /// <param name="ip">The IP string.</param>
    /// <param name="nowUtc">Optional timestamp for deterministic testing.</param>
    /// <returns><c>true</c> if the IP was blocked as a result of this strike.</returns>
    public static bool RecordBadPacket(string? ip, DateTime? nowUtc = null)
    {
        if (string.IsNullOrEmpty(ip))
        {
            return false;
        }

        if (!LimitLoopback && IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed))
        {
            return false;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var state = States.GetOrAdd(ip, static _ => new IpState());
        bool shouldBlock;
        lock (state.SyncLock)
        {
            if ((now - state.LastBadPacketUtc).TotalSeconds > 60)
            {
                state.BadPacketStrikes = 0;
            }

            state.LastBadPacketUtc = now;
            state.LastSeenUtc = now;
            state.BadPacketStrikes++;
            shouldBlock = state.BadPacketStrikes >= BadPacketBlockThreshold;
            if (shouldBlock)
            {
                state.BadPacketStrikes = 0;
            }
        }

        if (shouldBlock)
        {
            BlockIp(ip, BlockDuration, "malformed packet flood", now);
        }

        return shouldBlock;
    }

    /// <summary>
    /// Temporarily blocks an IP address.
    /// </summary>
    /// <param name="ip">The IP string.</param>
    /// <param name="duration">The block duration.</param>
    /// <param name="reason">The reason (kept for diagnostics).</param>
    /// <param name="nowUtc">Optional timestamp for deterministic testing.</param>
    public static void BlockIp(string? ip, TimeSpan duration, string reason, DateTime? nowUtc = null)
    {
        _ = reason;
        if (string.IsNullOrEmpty(ip) || duration <= TimeSpan.Zero)
        {
            return;
        }

        if (!LimitLoopback && IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed))
        {
            return;
        }

        var until = (nowUtc ?? DateTime.UtcNow) + duration;
        BlockedIps.AddOrUpdate(ip, until, (_, existing) => existing > until ? existing : until);
    }

    /// <summary>
    /// Checks whether an IP is currently temporarily blocked.
    /// </summary>
    /// <param name="ip">The IP string.</param>
    /// <param name="nowUtc">Optional timestamp for deterministic testing.</param>
    /// <returns><c>true</c> if blocked.</returns>
    public static bool IsBlocked(string? ip, DateTime? nowUtc = null)
    {
        if (string.IsNullOrEmpty(ip))
        {
            return false;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        if (BlockedIps.TryGetValue(ip, out var until))
        {
            if (until > now)
            {
                return true;
            }

            BlockedIps.TryRemove(ip, out _);
        }

        return false;
    }

    /// <summary>
    /// Gets a compact diagnostic summary for GM commands.
    /// </summary>
    /// <returns>The summary string.</returns>
    public static string GetStatsSummary()
    {
        PruneExpired(DateTime.UtcNow);
        return $"TrackedIPs={States.Count}, BlockedIPs={BlockedIps.Count}, Rejected={Interlocked.Read(ref _totalRejected)}, MaxPerIP={MaxConnectionsPerIp}, MaxRate10s={MaxConnectRatePer10Seconds}";
    }

    /// <summary>
    /// Clears all state for a specific IP (used by unit tests and manual unblocks).
    /// </summary>
    /// <param name="ip">The IP string.</param>
    public static void ResetIp(string ip)
    {
        States.TryRemove(ip, out _);
        BlockedIps.TryRemove(ip, out _);
    }

    private static string? NormalizeIp(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ipEndPoint)
        {
            return null;
        }

        var addr = ipEndPoint.Address;
        if (addr.IsIPv4MappedToIPv6)
        {
            addr = addr.MapToIPv4();
        }

        return addr.ToString();
    }

    private static bool IsLoopback(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ipEndPoint)
        {
            return false;
        }

        var addr = ipEndPoint.Address;
        if (addr.IsIPv4MappedToIPv6)
        {
            addr = addr.MapToIPv4();
        }

        return IPAddress.IsLoopback(addr);
    }

    private static void PruneConnectTimes(Queue<DateTime> times, DateTime nowUtc)
    {
        var cutoff = nowUtc.AddSeconds(-10);
        while (times.Count > 0 && times.Peek() < cutoff)
        {
            times.Dequeue();
        }
    }

    private static void MaybePrune(DateTime nowUtc)
    {
        var nowTicks = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastPruneTicks);
        if (nowTicks - last < 60_000)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastPruneTicks, nowTicks, last) == last)
        {
            PruneExpired(nowUtc);
        }
    }

    private static void PruneExpired(DateTime nowUtc)
    {
        foreach (var kv in BlockedIps)
        {
            if (kv.Value <= nowUtc)
            {
                BlockedIps.TryRemove(kv.Key, out _);
            }
        }

        var staleCutoff = nowUtc.AddMinutes(-5);
        foreach (var kv in States)
        {
            var st = kv.Value;
            bool remove;
            lock (st.SyncLock)
            {
                PruneConnectTimes(st.ConnectTimesUtc, nowUtc);
                remove = st.ActiveConnections <= 0 && st.ConnectTimesUtc.Count == 0 && st.LastSeenUtc < staleCutoff;
            }

            if (remove)
            {
                States.TryRemove(kv.Key, out _);
            }
        }
    }

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private sealed class IpState
    {
        public object SyncLock { get; } = new();

        public Queue<DateTime> ConnectTimesUtc { get; } = new();

        public int ActiveConnections { get; set; }

        public int BadPacketStrikes { get; set; }

        public DateTime LastBadPacketUtc { get; set; } = DateTime.MinValue;

        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    }
}
