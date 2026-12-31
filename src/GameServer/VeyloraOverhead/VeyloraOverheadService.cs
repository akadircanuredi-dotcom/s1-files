// <copyright file="VeyloraOverheadService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraOverhead;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.GameServer.VeyloraResetTree;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Tracks character online time and serves overhead VIP badge + online-time title packets (<c>0xFA 0x16</c> / <c>0xFA 0x17</c>).
/// </summary>
public static class VeyloraOverheadService
{
    public const byte PacketCode = 0xFA;
    public const byte RequestSubCode = 0x16;
    public const byte ResponseSubCode = 0x17;

    private const int EntrySize = 5; // uint16 id, byte vipTier, byte titleTier, byte auraTier
    private const int MaxEntries = 80;
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1200);

    private static readonly ConcurrentDictionary<Player, DateTime> LastRequestUtc = new();
    private static readonly ConcurrentDictionary<Guid, (byte Tier, DateTime CachedUtc)> VipTierCache = new();
    private static readonly ConcurrentDictionary<Guid, (int Minutes, DateTime CachedUtc)> OnlineMinutesCache = new();
    private static readonly ConcurrentDictionary<Guid, int> PendingMinuteDeltas = new();
    private static readonly ConcurrentDictionary<Guid, DateTime> LastMinuteTickUtc = new();

    /// <summary>
    /// Gets or sets the database callback returning the active VIP tier (<c>0</c>=Free, <c>1</c>=Silver, <c>2</c>=Gold).
    /// </summary>
    public static Func<Guid, CancellationToken, Task<byte>>? LoadVipTierAsync { get; set; }

    /// <summary>
    /// Gets or sets the database callback loading stored online minutes for a character.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<int>>? LoadOnlineMinutesAsync { get; set; }

    /// <summary>
    /// Gets or sets the database callback incrementing stored online minutes for a batch of characters.
    /// </summary>
    public static Func<IReadOnlyDictionary<Guid, int>, CancellationToken, Task>? FlushOnlineMinuteDeltasAsync { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether overhead VIP/title DB queries are enabled.
    /// </summary>
    public static bool IsEnabled { get; set; }

    /// <summary>
    /// Maps cumulative online minutes to title tier (<c>0..6</c>).
    /// </summary>
    public static byte GetTitleTier(int onlineMinutes)
    {
        if (onlineMinutes >= 36000) return 6; // 600h+ Legend
        if (onlineMinutes >= 18000) return 5; // 300h+ Warlord
        if (onlineMinutes >= 9000) return 4;  // 150h+ Professional
        if (onlineMinutes >= 4500) return 3;  // 75h+  Fighter
        if (onlineMinutes >= 1800) return 2;  // 30h+  Guard
        if (onlineMinutes >= 600) return 1;   // 10h+  Scout
        return 0;                             // 0-9h  Noob
    }

    public static async ValueTask HandleRequestAsync(Player player)
    {
        if (player is not RemotePlayer { Connection: { Connected: true } connection })
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (LastRequestUtc.TryGetValue(player, out var prev) && (now - prev) < MinRequestInterval)
        {
            return;
        }

        LastRequestUtc[player] = now;

        try
        {
            var targets = new List<Player>(32) { player };
            if (player.CurrentMap is { } map)
            {
                foreach (var p in map.GetAttackablesInRange(player.Position, 20).OfType<Player>())
                {
                    if (!ReferenceEquals(p, player))
                    {
                        targets.Add(p);
                        if (targets.Count >= MaxEntries)
                        {
                            break;
                        }
                    }
                }
            }

            // Record 1 online minute per character every 60s lazily on poll (covers online + nearby /offlevel)
            var flushed = false;
            var entries = new List<(ushort Id, byte VipTier, byte TitleTier, byte AuraTier)>(targets.Count);
            foreach (var t in targets)
            {
                if (t.SelectedCharacter is not { } ch || t.Account is not { } acc)
                {
                    continue;
                }

                var accId = acc.GetId();
                var charId = ch.GetId();
                if (charId == Guid.Empty)
                {
                    continue;
                }

                var lastTick = LastMinuteTickUtc.GetOrAdd(charId, now);
                if ((now - lastTick) >= TimeSpan.FromMinutes(1))
                {
                    var elapsed = (int)Math.Clamp((now - lastTick).TotalMinutes, 1, 5);
                    LastMinuteTickUtc[charId] = now;
                    PendingMinuteDeltas.AddOrUpdate(charId, elapsed, (_, old) => old + elapsed);
                    OnlineMinutesCache.AddOrUpdate(
                        charId,
                        (elapsed, now),
                        (_, old) => (old.Minutes + elapsed, old.CachedUtc));
                    flushed = true;
                }

                await VeyloraResetTreeService.EnsureLoadedAndAppliedAsync(t).ConfigureAwait(false);
                var vipTier = await GetCachedVipTierAsync(accId, now).ConfigureAwait(false);
                var mins = await GetCachedOnlineMinutesAsync(charId, now).ConfigureAwait(false);
                var auraTier = VeyloraResetTreeService.GetAuraTier(charId);
                var clientObjectId = ReferenceEquals(t, player) ? ViewExtensions.ConstantPlayerId : t.Id;
                entries.Add((clientObjectId, vipTier, GetTitleTier(mins), auraTier));
            }

            if (flushed && IsEnabled && FlushOnlineMinuteDeltasAsync is { } flusher && PendingMinuteDeltas.Count > 0)
            {
                var batch = new Dictionary<Guid, int>();
                foreach (var kv in PendingMinuteDeltas)
                {
                    if (PendingMinuteDeltas.TryRemove(kv.Key, out var delta) && delta > 0)
                    {
                        batch[kv.Key] = delta;
                    }
                }

                if (batch.Count > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await flusher(batch, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Re-queue on transient error
                            foreach (var kv in batch)
                            {
                                PendingMinuteDeltas.AddOrUpdate(kv.Key, kv.Value, (_, old) => old + kv.Value);
                            }
                        }
                    });
                }
            }

            var totalLen = 6 + (entries.Count * EntrySize);
            var packet = new byte[totalLen];
            packet[0] = 0xC2;
            packet[1] = (byte)(totalLen >> 8);
            packet[2] = (byte)(totalLen & 0xFF);
            packet[3] = PacketCode;
            packet[4] = ResponseSubCode;
            packet[5] = (byte)entries.Count;

            var offset = 6;
            foreach (var (id, vipTier, titleTier, auraTier) in entries)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset, 2), id);
                packet[offset + 2] = vipTier;
                packet[offset + 3] = titleTier;
                packet[offset + 4] = auraTier;
                offset += EntrySize;
            }

            await connection.SendAsync(() =>
            {
                packet.CopyTo(connection.Output.GetSpan(packet.Length));
                return packet.Length;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogWarning(ex, "Failed to serve overhead VIP/title packet.");
        }
    }

    private static async Task<byte> GetCachedVipTierAsync(Guid accountId, DateTime now)
    {
        if (accountId == Guid.Empty)
        {
            return 0;
        }

        if (VipTierCache.TryGetValue(accountId, out var cached) && (now - cached.CachedUtc) < TimeSpan.FromSeconds(45))
        {
            return cached.Tier;
        }

        byte tier = 0;
        if (IsEnabled && LoadVipTierAsync is { } loader)
        {
            tier = await loader(accountId, CancellationToken.None).ConfigureAwait(false);
        }

        VipTierCache[accountId] = (tier, now);
        return tier;
    }

    private static async Task<int> GetCachedOnlineMinutesAsync(Guid charId, DateTime now)
    {
        if (OnlineMinutesCache.TryGetValue(charId, out var cached) && (now - cached.CachedUtc) < TimeSpan.FromMinutes(10))
        {
            return cached.Minutes;
        }

        int mins = 0;
        if (IsEnabled && LoadOnlineMinutesAsync is { } loader)
        {
            mins = await loader(charId, CancellationToken.None).ConfigureAwait(false);
        }

        var pending = PendingMinuteDeltas.TryGetValue(charId, out var p) ? p : 0;
        OnlineMinutesCache[charId] = (mins + pending, now);
        return mins + pending;
    }
}
