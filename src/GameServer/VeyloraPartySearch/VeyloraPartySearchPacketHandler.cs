// <copyright file="VeyloraPartySearchPacketHandler.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraPartySearch;

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.Network;

/// <summary>
/// Handles <c>0xFA 0x14</c> Party Search list requests and replies with <c>0xC2 .. 0xFA 0x15</c>.
/// </summary>
internal static class VeyloraPartySearchPacketHandler
{
    public const byte RequestSubCode = 0x14;
    public const byte ResponseSubCode = 0x15;
    private const int EntrySize = 18;
    private const int MaxEntries = 30;

    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(400);
    private static readonly ConcurrentDictionary<Player, DateTime> LastRequestUtc = new();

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
            var snapshots = VeyloraPartySearchRegistry.GetActiveSnapshots();
            var count = Math.Min(snapshots.Count, MaxEntries);
            var totalLen = 6 + (count * EntrySize);
            var packet = new byte[totalLen];
            packet[0] = 0xC2;
            packet[1] = (byte)(totalLen >> 8);
            packet[2] = (byte)(totalLen & 0xFF);
            packet[3] = 0xFA;
            packet[4] = ResponseSubCode;
            packet[5] = (byte)count;

            var offset = 6;
            for (var i = 0; i < count; i++)
            {
                var s = snapshots[i];
                var nameBytes = Encoding.UTF8.GetBytes(s.MasterName);
                var copyLen = Math.Min(nameBytes.Length, 10);
                nameBytes.AsSpan(0, copyLen).CopyTo(packet.AsSpan(offset, copyLen));
                packet[offset + 11] = s.MemberCount;
                packet[offset + 12] = s.MaxMembers;
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset + 13, 2), s.MasterLevel);
                packet[offset + 15] = s.MapNumber;
                packet[offset + 16] = s.HasPassword ? (byte)1 : (byte)0;
                packet[offset + 17] = s.IsOfflevel ? (byte)1 : (byte)0;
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
            player.Logger.LogWarning(ex, "Failed to serve Party Search list packet.");
        }
    }
}
