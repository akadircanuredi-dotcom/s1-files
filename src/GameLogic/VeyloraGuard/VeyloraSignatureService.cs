// <copyright file="VeyloraSignatureService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Server-updatable cheat signature database loaded from <c>VEYLORA_SIGNATURES_FILE</c>
/// (default <c>/opt/games/veylora-signatures.json</c>) with hot-reload, LZ77 compression,
/// and per-session HMAC-SHA256 signing.
/// </summary>
public static class VeyloraSignatureService
{
    /// <summary>Default path of the signature database file.</summary>
    public const string DefaultPath = "/opt/games/veylora-signatures.json";

    /// <summary>Wire packet sub-code carrying compressed signed signature DB chunks (server to client, C2).</summary>
    public const byte SignaturePushSubCode = 0x06;

    /// <summary>Wire packet sub-code reporting a signature match ID (client to server, C1).</summary>
    public const byte SignatureMatchSubCode = 0x07;

    /// <summary>Maximum payload bytes per C2 chunk.</summary>
    public const int MaxChunkBytes = 4000;

    /// <summary>Maximum allowed uncompressed canonical DB size (256 KB).</summary>
    public const int MaxRawDbBytes = 256 * 1024;

    private static readonly byte[] SignDomain = Encoding.ASCII.GetBytes("VLSIG1");
    private static readonly object ReloadLock = new();
    private static FileSystemWatcher? _watcher;
    private static Timer? _debounceTimer;
    private static SignatureDatabase _current = new(0, DateTime.UtcNow, [], [], [], [], [], [], [], [], [], new Dictionary<string, SignatureEntry>(), []);
    private static string _configuredPath = ResolvePath();
    private static long _totalMatches;

    /// <summary>
    /// Action severity configured exclusively by the server.
    /// </summary>
    public enum SignatureSeverity
    {
        /// <summary>Log and alert only.</summary>
        Log = 0,

        /// <summary>Report as kick-severity violation.</summary>
        Kick = 1,

        /// <summary>Report as ban-severity violation (routed through punishment service / ban wave).</summary>
        Ban = 2,
    }

    /// <summary>
    /// A single cheat signature entry.
    /// </summary>
    /// <param name="Id">Unique signature identifier.</param>
    /// <param name="Category">Category code (<c>P</c>, <c>W</c>, <c>M</c>, <c>D</c>, <c>H</c>, <c>B</c>, <c>C</c>, <c>F</c>, <c>R</c>).</param>
    /// <param name="Severity">Configured server-side severity.</param>
    /// <param name="Value">Normalized value string or space-separated hex wildcard pattern.</param>
    /// <param name="Description">Human-readable description.</param>
    public sealed record SignatureEntry(string Id, char Category, SignatureSeverity Severity, string Value, string Description);

    /// <summary>
    /// Parsed byte pattern with mask (<c>mask[i] == 0xFF</c> exact match, <c>0x00</c> wildcard).
    /// </summary>
    /// <param name="Bytes">Expected bytes.</param>
    /// <param name="Mask">Wildcard mask.</param>
    public sealed record BytePattern(byte[] Bytes, byte[] Mask);

    /// <summary>
    /// Loaded immutable snapshot of the signature database.
    /// </summary>
    public sealed record SignatureDatabase(
        int Version,
        DateTime LoadedAtUtc,
        IReadOnlyList<SignatureEntry> Processes,
        IReadOnlyList<SignatureEntry> Windows,
        IReadOnlyList<SignatureEntry> Modules,
        IReadOnlyList<SignatureEntry> Drivers,
        IReadOnlyList<SignatureEntry> Sha256Hashes,
        IReadOnlyList<SignatureEntry> Patterns,
        IReadOnlyList<SignatureEntry> Crc32Hashes,
        IReadOnlyList<SignatureEntry> FileMappings,
        IReadOnlyList<SignatureEntry> RegistryKeys,
        IReadOnlyDictionary<string, SignatureEntry> ById,
        byte[] CanonicalCompressed);

    /// <summary>Gets the active immutable signature database snapshot.</summary>
    public static SignatureDatabase Current => Volatile.Read(ref _current);

    /// <summary>Gets the total number of reported signature matches since server start.</summary>
    public static long TotalMatches => Interlocked.Read(ref _totalMatches);

    /// <summary>Gets the path currently watched for signatures.</summary>
    public static string ConfiguredPath => _configuredPath;

    /// <summary>
    /// Initializes loading and hot-reload file watching.
    /// </summary>
    /// <param name="pathOverride">Optional explicit path override.</param>
    public static void Initialize(string? pathOverride = null)
    {
        lock (ReloadLock)
        {
            _configuredPath = string.IsNullOrWhiteSpace(pathOverride) ? ResolvePath() : pathOverride.Trim();
            Reload();
            StartWatcherLocked();
        }
    }

    /// <summary>
    /// Reloads the signature database from disk if the file exists.
    /// </summary>
    /// <returns><c>true</c> if loaded successfully; otherwise, <c>false</c>.</returns>
    public static bool Reload()
    {
        lock (ReloadLock)
        {
            var path = _configuredPath;
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var db = LoadFromJson(json);
                Volatile.Write(ref _current, db);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Parses and validates a signature database JSON string.
    /// </summary>
    /// <param name="json">The raw JSON content.</param>
    /// <returns>The parsed immutable <see cref="SignatureDatabase"/>.</returns>
    public static SignatureDatabase LoadFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        int version = root.TryGetProperty("version", out var vEl) && vEl.TryGetInt32(out var v) ? v : 1;

        var byId = new Dictionary<string, SignatureEntry>(StringComparer.OrdinalIgnoreCase);
        var processes = ReadEntries(root, "processes", 'P', byId);
        var windows = ReadEntries(root, "windows", 'W', byId);
        var modules = ReadEntries(root, "modules", 'M', byId);
        var drivers = ReadEntries(root, "drivers", 'D', byId);
        var sha256 = ReadEntries(root, "sha256", 'H', byId);
        var patterns = ReadEntries(root, "patterns", 'B', byId);
        var crc32 = ReadEntries(root, "crc32", 'C', byId);
        var fileMappings = ReadEntries(root, "file_mappings", 'F', byId);
        var registry = ReadEntries(root, "registry", 'R', byId);

        var canonical = SerializeCanonical(version, processes, windows, modules, drivers, sha256, patterns, crc32, fileMappings, registry);
        if (canonical.Length > MaxRawDbBytes)
        {
            throw new InvalidOperationException($"Signature database canonical size ({canonical.Length}) exceeds {MaxRawDbBytes} bytes.");
        }

        var compressed = CompressLz(canonical);
        return new SignatureDatabase(version, DateTime.UtcNow, processes, windows, modules, drivers, sha256, patterns, crc32, fileMappings, registry, byId, compressed);
    }

    /// <summary>
    /// Parses a wildcard hex byte pattern (e.g. <c>"48 8B ?? ?? 89"</c>).
    /// </summary>
    /// <param name="patternText">The space-separated pattern string.</param>
    /// <param name="pattern">Outputs the parsed bytes and mask.</param>
    /// <returns><c>true</c> if valid; otherwise, <c>false</c>.</returns>
    public static bool TryParseBytePattern(string patternText, out BytePattern pattern)
    {
        pattern = new BytePattern([], []);
        if (string.IsNullOrWhiteSpace(patternText))
        {
            return false;
        }

        var tokens = patternText.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length is 0 or > 128)
        {
            return false;
        }

        var bytes = new byte[tokens.Length];
        var mask = new byte[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (tok is "??" or "?")
            {
                bytes[i] = 0;
                mask[i] = 0;
            }
            else if (tok.Length == 2 && byte.TryParse(tok, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var b))
            {
                bytes[i] = b;
                mask[i] = 0xFF;
            }
            else
            {
                return false;
            }
        }

        pattern = new BytePattern(bytes, mask);
        return true;
    }

    /// <summary>
    /// Serializes the signature database into the compact line-based <c>V1</c> format consumed by MuMain.
    /// </summary>
    /// <returns>The UTF-8 canonical bytes.</returns>
    public static byte[] SerializeCanonical(
        int version,
        IReadOnlyList<SignatureEntry> processes,
        IReadOnlyList<SignatureEntry> windows,
        IReadOnlyList<SignatureEntry> modules,
        IReadOnlyList<SignatureEntry> drivers,
        IReadOnlyList<SignatureEntry> sha256,
        IReadOnlyList<SignatureEntry> patterns,
        IReadOnlyList<SignatureEntry>? crc32 = null,
        IReadOnlyList<SignatureEntry>? fileMappings = null,
        IReadOnlyList<SignatureEntry>? registry = null)
    {
        var sb = new StringBuilder(4096);
        sb.Append("V1\n");
        sb.Append(version).Append('\n');
        AppendSection(sb, processes);
        AppendSection(sb, windows);
        AppendSection(sb, modules);
        AppendSection(sb, drivers);
        AppendSection(sb, sha256);
        AppendSection(sb, patterns);
        if (crc32 is { Count: > 0 })
        {
            AppendSection(sb, crc32);
        }

        if (fileMappings is { Count: > 0 })
        {
            AppendSection(sb, fileMappings);
        }

        if (registry is { Count: > 0 })
        {
            AppendSection(sb, registry);
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>
    /// Compresses bytes using the deterministic self-contained LZ77 codec shared with MuMain.
    /// </summary>
    /// <param name="input">Uncompressed bytes.</param>
    /// <returns>Compressed bytes.</returns>
    public static byte[] CompressLz(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return [];
        }

        var output = new List<byte>(input.Length);
        var literals = new List<byte>(128);

        void FlushLiterals()
        {
            int off = 0;
            while (off < literals.Count)
            {
                int take = Math.Min(128, literals.Count - off);
                output.Add((byte)(take - 1));
                for (int k = 0; k < take; k++)
                {
                    output.Add(literals[off + k]);
                }

                off += take;
            }

            literals.Clear();
        }

        int i = 0;
        while (i < input.Length)
        {
            int bestLen = 0;
            int bestDist = 0;
            int maxDist = Math.Min(4095, i);
            int maxLen = Math.Min(130, input.Length - i);

            if (maxLen >= 3)
            {
                for (int dist = 1; dist <= maxDist; dist++)
                {
                    int len = 0;
                    int src = i - dist;
                    while (len < maxLen && input[src + len] == input[i + len])
                    {
                        len++;
                    }

                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestDist = dist;
                        if (bestLen == maxLen)
                        {
                            break;
                        }
                    }
                }
            }

            if (bestLen >= 3)
            {
                FlushLiterals();
                output.Add((byte)(128 + (bestLen - 3)));
                output.Add((byte)((bestDist >> 8) & 0xFF));
                output.Add((byte)(bestDist & 0xFF));
                i += bestLen;
            }
            else
            {
                literals.Add(input[i++]);
                if (literals.Count == 128)
                {
                    FlushLiterals();
                }
            }
        }

        FlushLiterals();
        return output.ToArray();
    }

    /// <summary>
    /// Decompresses bytes compressed with <see cref="CompressLz"/> with strict output bounds.
    /// </summary>
    /// <param name="input">Compressed bytes.</param>
    /// <param name="expectedRawLength">Expected uncompressed length.</param>
    /// <param name="output">Decompressed output.</param>
    /// <returns><c>true</c> if valid; otherwise, <c>false</c>.</returns>
    public static bool TryDecompressLz(ReadOnlySpan<byte> input, int expectedRawLength, out byte[] output)
    {
        output = [];
        if (expectedRawLength < 0 || expectedRawLength > MaxRawDbBytes)
        {
            return false;
        }

        var result = new byte[expectedRawLength];
        int ip = 0;
        int op = 0;
        while (ip < input.Length)
        {
            byte token = input[ip++];
            if (token < 128)
            {
                int litLen = token + 1;
                if (ip + litLen > input.Length || op + litLen > expectedRawLength)
                {
                    return false;
                }

                input.Slice(ip, litLen).CopyTo(result.AsSpan(op));
                ip += litLen;
                op += litLen;
            }
            else
            {
                int matchLen = (token - 128) + 3;
                if (ip + 2 > input.Length || op + matchLen > expectedRawLength)
                {
                    return false;
                }

                int dist = (input[ip] << 8) | input[ip + 1];
                ip += 2;
                if (dist <= 0 || dist > op)
                {
                    return false;
                }

                for (int k = 0; k < matchLen; k++)
                {
                    result[op] = result[op - dist];
                    op++;
                }
            }
        }

        if (op != expectedRawLength)
        {
            return false;
        }

        output = result;
        return true;
    }

    /// <summary>
    /// Builds HMAC-signed C2 chunk packets carrying the compressed signature database for a session nonce.
    /// </summary>
    /// <param name="nonce">The 16-byte session nonce.</param>
    /// <param name="key">The signing key.</param>
    /// <param name="rawLength">Outputs the canonical uncompressed length.</param>
    /// <returns>The list of ready-to-send C2 packets.</returns>
    public static IReadOnlyList<byte[]> BuildSignedPackets(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> key, out int rawLength)
    {
        var db = Current;
        var canonical = SerializeCanonical(db.Version, db.Processes, db.Windows, db.Modules, db.Drivers, db.Sha256Hashes, db.Patterns, db.Crc32Hashes, db.FileMappings, db.RegistryKeys);
        rawLength = canonical.Length;
        var compressed = db.CanonicalCompressed.Length > 0 ? db.CanonicalCompressed : CompressLz(canonical);
        var mac = ComputeDbMac(key, nonce, compressed, rawLength);

        int totalLen = compressed.Length;
        int chunkCount = Math.Max(1, (totalLen + MaxChunkBytes - 1) / MaxChunkBytes);
        if (chunkCount > 255)
        {
            return [];
        }

        var packets = new List<byte[]>(chunkCount);
        for (int idx = 0; idx < chunkCount; idx++)
        {
            int offset = idx * MaxChunkBytes;
            int chunkLen = Math.Min(MaxChunkBytes, totalLen - offset);
            // C2 lenHi lenLo FA 06 chunkIdx chunkCount totalLen[4] rawLen[4] mac[16] payload[chunkLen]
            int pktLen = 5 + 2 + 4 + 4 + VeyloraGuardCrypto.MacLength + chunkLen;
            var pkt = new byte[pktLen];
            pkt[0] = 0xC2;
            pkt[1] = (byte)((pktLen >> 8) & 0xFF);
            pkt[2] = (byte)(pktLen & 0xFF);
            pkt[3] = VeyloraGuardCrypto.PacketCode;
            pkt[4] = SignaturePushSubCode;
            pkt[5] = (byte)idx;
            pkt[6] = (byte)chunkCount;
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(7), (uint)totalLen);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(11), (uint)rawLength);
            mac.CopyTo(pkt, 15);
            if (chunkLen > 0)
            {
                compressed.AsSpan(offset, chunkLen).CopyTo(pkt.AsSpan(31));
            }

            packets.Add(pkt);
        }

        return packets;
    }

    /// <summary>
    /// Computes the truncated HMAC-SHA256 signature binding a compressed DB blob to a session nonce.
    /// </summary>
    public static byte[] ComputeDbMac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> compressed, int rawLength)
    {
        var msg = new byte[SignDomain.Length + nonce.Length + 8 + compressed.Length];
        int off = 0;
        SignDomain.CopyTo(msg.AsSpan(off));
        off += SignDomain.Length;
        nonce.CopyTo(msg.AsSpan(off));
        off += nonce.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off), (uint)compressed.Length);
        off += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(off), (uint)rawLength);
        off += 4;
        compressed.CopyTo(msg.AsSpan(off));
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(key, msg, full);
        return full[..VeyloraGuardCrypto.MacLength].ToArray();
    }

    /// <summary>
    /// Verifies a client signature-match MAC (<c>0xFA 0x07</c>).
    /// </summary>
    public static bool TryVerifyMatchMac(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hwid12, byte category, ReadOnlySpan<byte> idBytes, ReadOnlySpan<byte> mac)
    {
        if (mac.Length < VeyloraGuardCrypto.MacLength)
        {
            return false;
        }

        Span<byte> msg = stackalloc byte[VeyloraGuardCrypto.NonceLength + 12 + 2 + idBytes.Length];
        msg.Clear();
        nonce[..Math.Min(VeyloraGuardCrypto.NonceLength, nonce.Length)].CopyTo(msg);
        hwid12[..Math.Min(12, hwid12.Length)].CopyTo(msg[VeyloraGuardCrypto.NonceLength..]);
        msg[VeyloraGuardCrypto.NonceLength + 12] = category;
        msg[VeyloraGuardCrypto.NonceLength + 13] = (byte)idBytes.Length;
        idBytes.CopyTo(msg[(VeyloraGuardCrypto.NonceLength + 14)..]);

        var keys = VeyloraGuardCrypto.Keys;
        Span<byte> full = stackalloc byte[32];
        for (int i = 0; i < keys.Count; i++)
        {
            HMACSHA256.HashData(keys[i], msg, full);
            if (CryptographicOperations.FixedTimeEquals(full[..VeyloraGuardCrypto.MacLength], mac[..VeyloraGuardCrypto.MacLength]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Handles a verified client signature-match report using the server's authoritative severity.
    /// </summary>
    /// <param name="player">The reporting player.</param>
    /// <param name="payload">Payload after the 4-byte C1 header (<c>idLen[1] id[idLen] category[1] mac[16]</c>).</param>
    /// <returns>The task.</returns>
    public static async ValueTask HandleMatchReportAsync(Player player, ReadOnlyMemory<byte> payload)
    {
        if (!VeyloraGuardCrypto.IsKeyConfigured || payload.Length < 2 + VeyloraGuardCrypto.MacLength)
        {
            return;
        }

        var st = VeyloraGuardService.GetState(player);
        byte[]? nonce;
        byte[]? hwid;
        lock (st.SyncLock)
        {
            nonce = st.SessionNonce;
            hwid = st.RawHwidBytes;
        }

        if (nonce is null || hwid is null || hwid.Length != 12)
        {
            return;
        }

        string sigId;
        byte category;
        bool macValid;
        {
            var span = payload.Span;
            int idLen = span[0];
            if (idLen is <= 0 or > 64 || span.Length < 1 + idLen + 1 + VeyloraGuardCrypto.MacLength)
            {
                return;
            }

            var idBytes = span.Slice(1, idLen);
            category = span[1 + idLen];
            var mac = span.Slice(2 + idLen, VeyloraGuardCrypto.MacLength);
            macValid = TryVerifyMatchMac(nonce, hwid, category, idBytes, mac);
            sigId = Encoding.ASCII.GetString(idBytes);
        }

        if (!macValid)
        {
            await VeyloraPunishmentService.ReportAsync(player, "FORGED_HMAC", $"Signature match report HMAC failed (id={sigId}).").ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref _totalMatches);
        if (!Current.ById.TryGetValue(sigId, out var entry))
        {
            VeyloraGuardService.LogSecurityEvent(player, "SIG_MATCH", "WARN", $"Unknown signature id={sigId} (cat={(char)category}).");
            return;
        }

        var desc = $"Matched signature {entry.Id} ({entry.Category}/{entry.Severity}): {entry.Description}";
        switch (entry.Severity)
        {
            case SignatureSeverity.Log:
                VeyloraGuardService.LogSecurityEvent(player, "SIG_MATCH", "WARN", desc);
                await VeyloraGuardService.AlertGameMastersAsync($"[Sig/LOG] {player.SelectedCharacter?.Name ?? "?"}: {entry.Id}").ConfigureAwait(false);
                break;

            case SignatureSeverity.Kick:
                await VeyloraPunishmentService.ReportAsync(player, "SIG_MATCH_KICK", desc).ConfigureAwait(false);
                if (VeyloraGuardService.EnforceClientGuard || VeyloraPunishmentService.EnforceBans)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case SignatureSeverity.Ban:
                await VeyloraPunishmentService.ReportAsync(player, "SIG_MATCH_BAN", desc).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Formats a short status summary for <c>/sigstats</c>.
    /// </summary>
    /// <returns>Summary text.</returns>
    public static string GetStatsSummary()
    {
        var db = Current;
        return $"v={db.Version} P={db.Processes.Count} W={db.Windows.Count} M={db.Modules.Count} D={db.Drivers.Count} H={db.Sha256Hashes.Count} B={db.Patterns.Count} C={db.Crc32Hashes.Count} F={db.FileMappings.Count} R={db.RegistryKeys.Count} lz={db.CanonicalCompressed.Length}B matches={TotalMatches} key={VeyloraGuardCrypto.IsKeyConfigured}";
    }

    private static string ResolvePath()
    {
        return Environment.GetEnvironmentVariable("VEYLORA_SIGNATURES_FILE") is { Length: > 0 } env
            ? env.Trim()
            : DefaultPath;
    }

    private static void StartWatcherLocked()
    {
        _watcher?.Dispose();
        _watcher = null;
        var dir = Path.GetDirectoryName(_configuredPath);
        var file = Path.GetFileName(_configuredPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler handler = (_, _) => ScheduleReload();
            watcher.Changed += handler;
            watcher.Created += handler;
            watcher.Renamed += (_, _) => ScheduleReload();
            _watcher = watcher;
        }
        catch
        {
            // Non-fatal: manual /sigreload still works.
        }
    }

    private static void ScheduleReload()
    {
        lock (ReloadLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => Reload(), null, 500, Timeout.Infinite);
        }
    }

    private static List<SignatureEntry> ReadEntries(JsonElement root, string propName, char category, Dictionary<string, SignatureEntry> byId)
    {
        var list = new List<SignatureEntry>();
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim() : null;
            var val = el.TryGetProperty("value", out var valEl) ? valEl.GetString()?.Trim() : null;
            var sevStr = el.TryGetProperty("severity", out var sevEl) ? sevEl.GetString()?.Trim().ToLowerInvariant() : "log";
            var desc = el.TryGetProperty("desc", out var descEl) ? descEl.GetString()?.Trim() ?? string.Empty : string.Empty;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(val) || id.Length > 64)
            {
                continue;
            }

            // Strip delimiter chars from wire-serialized fields.
            id = id.Replace('|', '_').Replace('\n', ' ').Replace('\r', ' ');
            var cleanVal = val.Replace('|', ' ').Replace('\n', ' ').Replace('\r', ' ');
            if (category is 'P' or 'W' or 'M' or 'D' or 'H' or 'C' or 'F' or 'R')
            {
                cleanVal = cleanVal.ToLowerInvariant();
            }

            if (category == 'H' && cleanVal.Length != 64)
            {
                continue;
            }

            if (category == 'C' && (cleanVal.Length != 8 || !cleanVal.All(Uri.IsHexDigit)))
            {
                continue;
            }

            if (category == 'R' && !cleanVal.StartsWith("hkcu\\", StringComparison.Ordinal) && !cleanVal.StartsWith("hklm\\", StringComparison.Ordinal))
            {
                continue;
            }

            if (category == 'B' && !TryParseBytePattern(cleanVal, out _))
            {
                continue;
            }

            var sev = sevStr switch
            {
                "ban" => SignatureSeverity.Ban,
                "kick" => SignatureSeverity.Kick,
                _ => SignatureSeverity.Log,
            };

            var entry = new SignatureEntry(id, category, sev, cleanVal, desc);
            list.Add(entry);
            byId[id] = entry;
        }

        return list;
    }

    private static void AppendSection(StringBuilder sb, IReadOnlyList<SignatureEntry> entries)
    {
        foreach (var e in entries)
        {
            sb.Append(e.Category).Append(':').Append(e.Id).Append('|').Append((int)e.Severity).Append('|').Append(e.Value).Append('\n');
        }
    }
}
