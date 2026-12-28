// <copyright file="VeyloraRankingService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraRanking;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Represents one leaderboard entry sent to the client (<c>0xFA 0x11</c>).
/// </summary>
/// <param name="Name">The character or guild name (max 10 UTF-8 bytes).</param>
/// <param name="ClassNumber">OpenMU <c>CharacterClass.Number</c>, or <c>0xFF</c> for guild rows.</param>
/// <param name="VipTier">VIP tier (<c>0</c>=None, <c>1</c>=Silver, <c>2</c>=Gold).</param>
/// <param name="Score">Primary ranking score (Resets, Guild Score, MiniGame Score, or PK count).</param>
/// <param name="SubValue">Secondary metric (Level for Reset tab, member count for Guild tab, 0 otherwise).</param>
/// <param name="Appearance25">25-byte extended equipment preview matching <c>ReadEquipmentExtended</c>.</param>
public sealed record VeyloraRankingEntry(
    string Name,
    byte ClassNumber,
    byte VipTier,
    uint Score,
    ushort SubValue,
    byte[] Appearance25);

/// <summary>
/// Caches and serializes in-game leaderboard packets (<c>0xFA 0x10</c> / <c>0xFA 0x11</c>).
/// </summary>
public static class VeyloraRankingService
{
    /// <summary>
    /// Packet header code shared with VeyloraGuard.
    /// </summary>
    public const byte PacketCode = 0xFA;

    /// <summary>
    /// Client-to-server request subcode.
    /// </summary>
    public const byte RequestSubCode = 0x10;

    /// <summary>
    /// Server-to-client response subcode.
    /// </summary>
    public const byte ResponseSubCode = 0x11;

    /// <summary>
    /// Total number of ranking categories.
    /// </summary>
    public const byte TotalCategories = 6;

    /// <summary>
    /// Maximum entries returned per category.
    /// </summary>
    public const int MaxEntries = 20;

    /// <summary>
    /// Size of the extended equipment preview block expected by MuMain's <c>ReadEquipmentExtended</c>.
    /// </summary>
    public const int AppearanceLength = 25;

    /// <summary>
    /// Fixed byte size per serialized ranking entry (11 + 1 + 1 + 4 + 2 + 25 = 44 bytes).
    /// </summary>
    public const int EntryByteSize = 44;

    /// <summary>
    /// Header size of the <c>0xC2</c> response packet (2 + 1 + 1 + 1 + 1 + 1 + 1 = 8 bytes).
    /// </summary>
    public const int HeaderByteSize = 8;

    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<byte, (DateTime ExpiresUtc, byte[] Packet)> Cache = new();

    /// <summary>
    /// Gets or sets the database query delegate wired from <c>Startup.VeyloraRankingWiring</c>.
    /// </summary>
    public static Func<byte, CancellationToken, Task<IReadOnlyList<VeyloraRankingEntry>>>? LoadCategoryEntriesAsync { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether ranking queries are enabled.
    /// </summary>
    public static bool IsEnabled { get; set; }

    /// <summary>
    /// Returns a cached (or freshly queried) <c>0xC2 0xFA 0x11</c> packet for the requested category.
    /// </summary>
    /// <param name="category">The category index (<c>0..5</c>).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The serialized packet bytes.</returns>
    public static async Task<byte[]> GetRankingPacketAsync(byte category, CancellationToken cancellationToken = default)
    {
        if (category >= TotalCategories)
        {
            category = 0;
        }

        var now = DateTime.UtcNow;
        if (Cache.TryGetValue(category, out var cached) && cached.ExpiresUtc > now)
        {
            return cached.Packet;
        }

        IReadOnlyList<VeyloraRankingEntry> entries = Array.Empty<VeyloraRankingEntry>();
        if (IsEnabled && LoadCategoryEntriesAsync is { } loader)
        {
            entries = await loader(category, cancellationToken).ConfigureAwait(false);
        }

        var packet = BuildRankingPacket(category, entries);
        Cache[category] = (now.Add(CacheDuration), packet);
        return packet;
    }

    /// <summary>
    /// Serializes a category's entries into a <c>0xC2</c> packet (<c>0xFA 0x11</c>).
    /// </summary>
    /// <param name="category">The category index (<c>0..5</c>).</param>
    /// <param name="entries">The ranking entries (capped at <see cref="MaxEntries"/>).</param>
    /// <returns>The wire packet bytes.</returns>
    public static byte[] BuildRankingPacket(byte category, IReadOnlyList<VeyloraRankingEntry> entries)
    {
        if (category >= TotalCategories)
        {
            category = 0;
        }

        var count = Math.Min(entries.Count, MaxEntries);
        var totalSize = HeaderByteSize + (count * EntryByteSize);
        var packet = new byte[totalSize];

        packet[0] = 0xC2;
        packet[1] = (byte)((totalSize >> 8) & 0xFF);
        packet[2] = (byte)(totalSize & 0xFF);
        packet[3] = PacketCode;
        packet[4] = ResponseSubCode;
        packet[5] = category;
        packet[6] = TotalCategories;
        packet[7] = (byte)count;

        for (var i = 0; i < count; i++)
        {
            var entry = entries[i];
            var span = packet.AsSpan(HeaderByteSize + (i * EntryByteSize), EntryByteSize);

            // Name[11]: max 10 UTF-8 bytes, null-padded.
            var nameBytes = Encoding.UTF8.GetBytes(entry.Name ?? string.Empty);
            var copyLen = Math.Min(nameBytes.Length, 10);
            nameBytes.AsSpan(0, copyLen).CopyTo(span[..11]);

            span[11] = entry.ClassNumber;
            span[12] = entry.VipTier;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(13, 4), entry.Score);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(17, 2), entry.SubValue);

            var equipSpan = span.Slice(19, AppearanceLength);
            equipSpan.Fill(0xFF);
            if (entry.Appearance25 is { Length: >= AppearanceLength })
            {
                entry.Appearance25.AsSpan(0, AppearanceLength).CopyTo(equipSpan);
            }
            else if (entry.Appearance25 is { Length: > 0 })
            {
                entry.Appearance25.CopyTo(equipSpan);
            }
        }

        return packet;
    }

    /// <summary>
    /// Clears the in-memory ranking cache (useful for tests).
    /// </summary>
    public static void ClearCache()
    {
        Cache.Clear();
    }
}
