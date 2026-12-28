// <copyright file="VeyloraGuardCrypto.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

/// <summary>
/// Cryptographic primitives of the VeyloraGuard session protocol.
/// </summary>
/// <remarks>
/// Wire formats (C1, code <see cref="PacketCode"/>):
/// <list type="bullet">
/// <item>Server to client: <c>C1 15 FA 01 nonce[16] flags[1]</c>.</item>
/// <item>Client to server: <c>C1 39 FA 02 counter[4 LE] flags[1] digest[32] mac[16]</c>,
/// where <c>mac = HMAC-SHA256(key, nonce || hwid[12] || counter[4 LE] || flags || digest)[0..16]</c>.</item>
/// </list>
/// Keys come from <c>VEYLORA_GUARD_KEY</c> (comma separated, hex or base64) and/or the file named by
/// <c>VEYLORA_GUARD_KEY_FILE</c> (one key per line). Multiple keys allow rolling client builds.
/// Expected client digests come from <c>VEYLORA_CLIENT_DIGESTS</c> or <c>VEYLORA_CLIENT_DIGESTS_FILE</c> (hex SHA-256).
/// </remarks>
public static class VeyloraGuardCrypto
{
    /// <summary>The C1 packet code used by the guard session protocol.</summary>
    public const byte PacketCode = 0xFA;

    /// <summary>Sub code of the server nonce packet.</summary>
    public const byte NonceSubCode = 0x01;

    /// <summary>Sub code of the client heartbeat packet.</summary>
    public const byte HeartbeatSubCode = 0x02;

    /// <summary>Sub code of the VLP1 packet-crypto capability advertisement packet (server to client).</summary>
    public const byte CryptoCapSubCode = 0x03;

    /// <summary>Sub code of the multi-signal HWID + launcher token hash session packet (client to server).</summary>
    public const byte SessionSignalsSubCode = 0x04;

    /// <summary>Sub code of the v2 client heartbeat packet including client monotonic tick (client to server).</summary>
    public const byte HeartbeatV2SubCode = 0x05;

    /// <summary>Version byte of a server-signed Launch Ticket v3.</summary>
    public const byte LaunchTicketVersion = 0x03;

    /// <summary>Exact byte length of a server-signed Launch Ticket v3.</summary>
    public const int LaunchTicketLength = 32;

    /// <summary>Default path to the VPS-only Launch Ticket v3 HMAC signing key.</summary>
    public const string DefaultLaunchTicketKeyFile = "/opt/games/.veylora_launch_ticket_key";

    /// <summary>Maximum age of an unactivated Launch Ticket v3 on first login (generous for slow PCs).</summary>
    public static readonly TimeSpan LaunchTicketInitialWindow = TimeSpan.FromMinutes(10);

    /// <summary>Allowed clock skew when validating Launch Ticket v3 issue timestamps.</summary>
    public static readonly TimeSpan LaunchTicketClockSkew = TimeSpan.FromMinutes(2);

    private static readonly byte[] LaunchTicketDomain = "VLT3"u8.ToArray();

    /// <summary>Length of the nonce.</summary>
    public const int NonceLength = 16;

    /// <summary>Length of the truncated MAC.</summary>
    public const int MacLength = 16;

    /// <summary>Length of the SHA-256 files digest.</summary>
    public const int DigestLength = 32;

    /// <summary>Length of one hashed HWID signal.</summary>
    public const int SignalHashLength = 8;

    /// <summary>Number of HWID signals carried in <see cref="SessionSignalsSubCode"/>.</summary>
    public const int SignalCount = 5;

    /// <summary>Length of the nonce packet.</summary>
    public const int NoncePacketLength = 4 + NonceLength + 1;

    /// <summary>Length of the heartbeat packet.</summary>
    public const int HeartbeatPacketLength = 4 + 4 + 1 + DigestLength + MacLength;

    /// <summary>Length of the session signals packet (<c>C1 60 FA 04 ver[1] present[1] spoof[1] env[1] signals[40] tokenHash[32] mac[16]</c>).</summary>
    public const int SessionSignalsPacketLength = 4 + 4 + (SignalCount * SignalHashLength) + DigestLength + MacLength; // 96

    /// <summary>Length of the v2 heartbeat packet (<c>C1 41 FA 05 counter[4] flags[1] clientTickMs[8] digest[32] mac[16]</c>).</summary>
    public const int HeartbeatV2PacketLength = 4 + 4 + 1 + 8 + DigestLength + MacLength; // 65

    private static IReadOnlyList<byte[]> _keys = LoadKeys();
    private static IReadOnlyList<byte[]> _launchTicketKeys = LoadLaunchTicketKeys();
    private static IReadOnlySet<string> _expectedDigests = LoadDigests();
    private static readonly object DigestWatchLock = new();
    private static FileSystemWatcher? _digestWatcher;
    private static Timer? _digestDebounceTimer;

    static VeyloraGuardCrypto()
    {
        StartDigestWatcher();
    }

    /// <summary>
    /// Client flag bits reported inside the authenticated heartbeat.
    /// </summary>
    [Flags]
    public enum ClientFlags : byte
    {
        /// <summary>No flag.</summary>
        None = 0,

        /// <summary>Client file check passed.</summary>
        FilesOk = 0x01,

        /// <summary>Debugger detected.</summary>
        Debugger = 0x02,

        /// <summary>Unexpected module injected.</summary>
        InjectedModule = 0x04,

        /// <summary>Code section hash changed.</summary>
        CodeTampered = 0x08,

        /// <summary>Blacklisted tool found.</summary>
        BlacklistedTool = 0x10,

        /// <summary>Clock / speed manipulation.</summary>
        ClockTampered = 0x20,

        /// <summary>API inline hook or IAT tampering detected.</summary>
        ApiHook = 0x40,

        /// <summary>Virtual machine / hypervisor detected (score-only signal, never standalone kick/ban).</summary>
        VmDetected = 0x80,
    }

    /// <summary>Gets the configured keys.</summary>
    public static IReadOnlyList<byte[]> Keys => _keys;

    /// <summary>Gets a value indicating whether at least one key is configured (otherwise log-only).</summary>
    public static bool IsKeyConfigured => _keys.Count > 0;

    /// <summary>Gets the configured launch ticket signing keys (server-only secret).</summary>
    public static IReadOnlyList<byte[]> LaunchTicketKeys => _launchTicketKeys;

    /// <summary>Gets a value indicating whether at least one launch ticket signing key is configured.</summary>
    public static bool IsLaunchTicketKeyConfigured => _launchTicketKeys.Count > 0;

    /// <summary>Gets the accepted client file digests (upper-case hex). Empty = not checked.</summary>
    public static IReadOnlySet<string> ExpectedDigests => Volatile.Read(ref _expectedDigests);

    /// <summary>
    /// Replaces the configuration (used by tests and hot reload).
    /// </summary>
    /// <param name="keys">The keys.</param>
    /// <param name="digests">The expected digests.</param>
    public static void Configure(IEnumerable<byte[]> keys, IEnumerable<string>? digests)
    {
        _keys = keys.Where(k => k.Length >= 16).ToList();
        Volatile.Write(ref _expectedDigests, new HashSet<string>((digests ?? []).Select(d => d.Trim().ToUpperInvariant()).Where(d => d.Length == DigestLength * 2), StringComparer.Ordinal));
    }

    /// <summary>
    /// Replaces the launch ticket signing keys (used by tests and hot reload).
    /// </summary>
    /// <param name="keys">The launch ticket signing keys.</param>
    public static void ConfigureLaunchTicketKeys(IEnumerable<byte[]> keys)
    {
        _launchTicketKeys = keys.Where(k => k.Length >= 16).ToList();
    }

    /// <summary>
    /// Reloads keys and digests from environment / files.
    /// </summary>
    public static void Reload()
    {
        _keys = LoadKeys();
        _launchTicketKeys = LoadLaunchTicketKeys();
        Volatile.Write(ref _expectedDigests, LoadDigests());
    }

    /// <summary>
    /// Reloads expected client digests from <c>VEYLORA_CLIENT_DIGESTS</c> / <c>VEYLORA_CLIENT_DIGESTS_FILE</c>.
    /// </summary>
    /// <returns>The number of active client digests after reload.</returns>
    public static int ReloadDigests()
    {
        var updated = LoadDigests();
        Volatile.Write(ref _expectedDigests, updated);
        return updated.Count;
    }

    private static void StartDigestWatcher()
    {
        var path = Environment.GetEnvironmentVariable("VEYLORA_CLIENT_DIGESTS_FILE")?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var dir = Path.GetDirectoryName(path);
        var file = Path.GetFileName(path);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir))
        {
            return;
        }

        lock (DigestWatchLock)
        {
            try
            {
                _digestWatcher?.Dispose();
                var watcher = new FileSystemWatcher(dir, file)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                    EnableRaisingEvents = true,
                };
                FileSystemEventHandler handler = (_, _) => ScheduleDigestReload();
                watcher.Changed += handler;
                watcher.Created += handler;
                watcher.Renamed += (_, _) => ScheduleDigestReload();
                _digestWatcher = watcher;
            }
            catch
            {
                // Non-fatal: manual /sigreload still reloads digests.
            }
        }
    }

    private static void ScheduleDigestReload()
    {
        lock (DigestWatchLock)
        {
            _digestDebounceTimer?.Dispose();
            _digestDebounceTimer = new Timer(_ => ReloadDigests(), null, 500, Timeout.Infinite);
        }
    }

    /// <summary>Creates a cryptographically random nonce.</summary>
    /// <returns>The nonce.</returns>
    public static byte[] CreateNonce() => RandomNumberGenerator.GetBytes(NonceLength);

    /// <summary>
    /// Computes the truncated heartbeat MAC.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="nonce">The session nonce.</param>
    /// <param name="hwid">The 12-byte HWID.</param>
    /// <param name="counter">The counter.</param>
    /// <param name="flags">The client flags.</param>
    /// <param name="digest">The 32-byte files digest.</param>
    /// <returns>The 16-byte MAC.</returns>
    public static byte[] ComputeMac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, uint counter, byte flags, ReadOnlySpan<byte> digest)
    {
        Span<byte> msg = stackalloc byte[NonceLength + 12 + 4 + 1 + DigestLength];
        msg.Clear();
        nonce[..Math.Min(NonceLength, nonce.Length)].CopyTo(msg);
        hwid[..Math.Min(12, hwid.Length)].CopyTo(msg[NonceLength..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(msg[(NonceLength + 12)..], counter);
        msg[NonceLength + 16] = flags;
        digest[..Math.Min(DigestLength, digest.Length)].CopyTo(msg[(NonceLength + 17)..]);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(key, msg, full);
        return full[..MacLength].ToArray();
    }

    /// <summary>
    /// Verifies a heartbeat MAC against all configured keys in constant time.
    /// </summary>
    /// <param name="nonce">The nonce.</param>
    /// <param name="hwid">The HWID.</param>
    /// <param name="counter">The counter.</param>
    /// <param name="flags">The flags.</param>
    /// <param name="digest">The digest.</param>
    /// <param name="mac">The received MAC.</param>
    /// <param name="keyIndex">The matching key index.</param>
    /// <returns><c>true</c> if a key matched.</returns>
    public static bool TryVerify(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, uint counter, byte flags, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> mac, out int keyIndex)
    {
        keyIndex = -1;
        if (mac.Length < MacLength)
        {
            return false;
        }

        var keys = _keys;
        for (int i = 0; i < keys.Count; i++)
        {
            var expected = ComputeMac(keys[i], nonce, hwid, counter, flags, digest);
            if (CryptographicOperations.FixedTimeEquals(expected, mac[..MacLength]))
            {
                keyIndex = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the truncated MAC for a v2 heartbeat containing <paramref name="clientTickMs"/>.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="nonce">The session nonce.</param>
    /// <param name="hwid">The 12-byte HWID.</param>
    /// <param name="counter">The counter.</param>
    /// <param name="flags">The client flags.</param>
    /// <param name="clientTickMs">The client monotonic tick count in milliseconds.</param>
    /// <param name="digest">The 32-byte files digest.</param>
    /// <returns>The 16-byte MAC.</returns>
    public static byte[] ComputeMacV2(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, uint counter, byte flags, ulong clientTickMs, ReadOnlySpan<byte> digest)
    {
        Span<byte> msg = stackalloc byte[NonceLength + 12 + 4 + 1 + 8 + DigestLength];
        msg.Clear();
        nonce[..Math.Min(NonceLength, nonce.Length)].CopyTo(msg);
        hwid[..Math.Min(12, hwid.Length)].CopyTo(msg[NonceLength..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(msg[(NonceLength + 12)..], counter);
        msg[NonceLength + 16] = flags;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(msg[(NonceLength + 17)..], clientTickMs);
        digest[..Math.Min(DigestLength, digest.Length)].CopyTo(msg[(NonceLength + 25)..]);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(key, msg, full);
        return full[..MacLength].ToArray();
    }

    /// <summary>
    /// Verifies a v2 heartbeat MAC against all configured keys in constant time.
    /// </summary>
    /// <param name="nonce">The nonce.</param>
    /// <param name="hwid">The HWID.</param>
    /// <param name="counter">The counter.</param>
    /// <param name="flags">The flags.</param>
    /// <param name="clientTickMs">The client monotonic tick in milliseconds.</param>
    /// <param name="digest">The digest.</param>
    /// <param name="mac">The received MAC.</param>
    /// <param name="keyIndex">The matching key index.</param>
    /// <returns><c>true</c> if a key matched.</returns>
    public static bool TryVerifyV2(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, uint counter, byte flags, ulong clientTickMs, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> mac, out int keyIndex)
    {
        keyIndex = -1;
        if (mac.Length < MacLength)
        {
            return false;
        }

        var keys = _keys;
        for (int i = 0; i < keys.Count; i++)
        {
            var expected = ComputeMacV2(keys[i], nonce, hwid, counter, flags, clientTickMs, digest);
            if (CryptographicOperations.FixedTimeEquals(expected, mac[..MacLength]))
            {
                keyIndex = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the truncated MAC for the session signals payload (<c>0xFA 0x04</c>, bytes 4..79).
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="nonce">The session nonce.</param>
    /// <param name="hwid">The 12-byte HWID.</param>
    /// <param name="body">The 76-byte body (<c>ver..tokenHash</c>).</param>
    /// <returns>The 16-byte MAC.</returns>
    public static byte[] ComputeSessionSignalsMac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, ReadOnlySpan<byte> body)
    {
        Span<byte> msg = stackalloc byte[NonceLength + 12 + body.Length];
        msg.Clear();
        nonce[..Math.Min(NonceLength, nonce.Length)].CopyTo(msg);
        hwid[..Math.Min(12, hwid.Length)].CopyTo(msg[NonceLength..]);
        body.CopyTo(msg[(NonceLength + 12)..]);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(key, msg, full);
        return full[..MacLength].ToArray();
    }

    /// <summary>
    /// Verifies a session signals MAC against all configured keys in constant time.
    /// </summary>
    /// <param name="nonce">The session nonce.</param>
    /// <param name="hwid">The 12-byte HWID.</param>
    /// <param name="body">The 76-byte body.</param>
    /// <param name="mac">The 16-byte MAC.</param>
    /// <param name="keyIndex">The matching key index.</param>
    /// <returns><c>true</c> if a key matched.</returns>
    public static bool TryVerifySessionSignals(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid, ReadOnlySpan<byte> body, ReadOnlySpan<byte> mac, out int keyIndex)
    {
        keyIndex = -1;
        if (mac.Length < MacLength)
        {
            return false;
        }

        var keys = _keys;
        for (int i = 0; i < keys.Count; i++)
        {
            var expected = ComputeSessionSignalsMac(keys[i], nonce, hwid, body);
            if (CryptographicOperations.FixedTimeEquals(expected, mac[..MacLength]))
            {
                keyIndex = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks the reported files digest against the manifest.
    /// </summary>
    /// <param name="digest">The digest.</param>
    /// <returns><c>true</c> if accepted or no manifest configured.</returns>
    public static bool IsDigestAccepted(ReadOnlySpan<byte> digest)
    {
        var set = _expectedDigests;
        return set.Count == 0 || set.Contains(Convert.ToHexString(digest));
    }

    /// <summary>
    /// Parses a key in hex or base64 notation.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The key bytes or <c>null</c>.</returns>
    public static byte[]? ParseKey(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.StartsWith('#'))
        {
            return null;
        }

        try
        {
            if (text.Length % 2 == 0 && text.All(Uri.IsHexDigit))
            {
                return Convert.FromHexString(text);
            }

            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a 32-byte server-signed Launch Ticket v3:
    /// <c>[0]=0x03 | [1..4]=issuedAtUnixSec LE | [5..15]=nonce(11) | [16..31]=HMAC-SHA256("VLT3" || [0..15])[0..16]</c>.
    /// </summary>
    /// <param name="key">The signing key bytes.</param>
    /// <param name="issuedAtUtc">The UTC issue timestamp.</param>
    /// <param name="nonce11">An 11-byte random nonce.</param>
    /// <returns>The 32-byte ticket.</returns>
    public static byte[] CreateLaunchTicket(ReadOnlySpan<byte> key, DateTime issuedAtUtc, ReadOnlySpan<byte> nonce11)
    {
        var ticket = new byte[LaunchTicketLength];
        ticket[0] = LaunchTicketVersion;
        uint issuedSec = (uint)new DateTimeOffset(DateTime.SpecifyKind(issuedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ticket.AsSpan(1, 4), issuedSec);
        nonce11[..Math.Min(11, nonce11.Length)].CopyTo(ticket.AsSpan(5, 11));

        Span<byte> macInput = stackalloc byte[LaunchTicketDomain.Length + 16];
        LaunchTicketDomain.CopyTo(macInput);
        ticket.AsSpan(0, 16).CopyTo(macInput[LaunchTicketDomain.Length..]);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(key, macInput, full);
        full[..16].CopyTo(ticket.AsSpan(16, 16));
        return ticket;
    }

    /// <summary>
    /// Verifies a 32-byte server-signed Launch Ticket v3 in constant time against all configured ticket keys.
    /// </summary>
    /// <param name="ticket">The raw 32-byte ticket.</param>
    /// <param name="issuedAtUtc">When valid, receives the ticket's UTC issue timestamp.</param>
    /// <returns><c>true</c> if the version and HMAC signature are valid.</returns>
    public static bool TryVerifyLaunchTicket(ReadOnlySpan<byte> ticket, out DateTime issuedAtUtc)
    {
        issuedAtUtc = default;
        if (ticket.Length != LaunchTicketLength || ticket[0] != LaunchTicketVersion)
        {
            return false;
        }

        var keys = _launchTicketKeys;
        if (keys.Count == 0)
        {
            return false;
        }

        Span<byte> macInput = stackalloc byte[LaunchTicketDomain.Length + 16];
        LaunchTicketDomain.CopyTo(macInput);
        ticket[..16].CopyTo(macInput[LaunchTicketDomain.Length..]);
        Span<byte> full = stackalloc byte[32];
        var providedMac = ticket.Slice(16, 16);

        for (int i = 0; i < keys.Count; i++)
        {
            HMACSHA256.HashData(keys[i], macInput, full);
            if (CryptographicOperations.FixedTimeEquals(full[..16], providedMac))
            {
                uint issuedSec = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ticket.Slice(1, 4));
                issuedAtUtc = DateTimeOffset.FromUnixTimeSeconds(issuedSec).UtcDateTime;
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<byte[]> LoadKeys()
    {
        var entries = new List<string>();
        if (Environment.GetEnvironmentVariable("VEYLORA_GUARD_KEY") is { Length: > 0 } env)
        {
            entries.AddRange(env.Split(',', ';'));
        }

        if (Environment.GetEnvironmentVariable("VEYLORA_GUARD_KEY_FILE") is { Length: > 0 } file && File.Exists(file))
        {
            entries.AddRange(File.ReadAllLines(file));
        }

        return entries.Select(ParseKey).Where(k => k is { Length: >= 16 }).Select(k => k!).ToList();
    }

    private static IReadOnlyList<byte[]> LoadLaunchTicketKeys()
    {
        var entries = new List<string>();
        if (Environment.GetEnvironmentVariable("VEYLORA_LAUNCH_TICKET_KEY") is { Length: > 0 } env)
        {
            entries.AddRange(env.Split(',', ';'));
        }

        var file = Environment.GetEnvironmentVariable("VEYLORA_LAUNCH_TICKET_KEY_FILE")?.Trim();
        if (string.IsNullOrEmpty(file) && File.Exists(DefaultLaunchTicketKeyFile))
        {
            file = DefaultLaunchTicketKeyFile;
        }

        if (!string.IsNullOrEmpty(file) && File.Exists(file))
        {
            entries.AddRange(File.ReadAllLines(file));
        }

        return entries.Select(ParseKey).Where(k => k is { Length: >= 16 }).Select(k => k!).ToList();
    }

    private static IReadOnlySet<string> LoadDigests()
    {
        var entries = new List<string>();
        if (Environment.GetEnvironmentVariable("VEYLORA_CLIENT_DIGESTS") is { Length: > 0 } env)
        {
            entries.AddRange(env.Split(',', ';'));
        }

        if (Environment.GetEnvironmentVariable("VEYLORA_CLIENT_DIGESTS_FILE") is { Length: > 0 } file && File.Exists(file))
        {
            entries.AddRange(File.ReadAllLines(file));
        }

        return new HashSet<string>(entries.Select(e => e.Trim().ToUpperInvariant()).Where(e => e.Length == DigestLength * 2), StringComparer.Ordinal);
    }
}
