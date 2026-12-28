// <copyright file="VeyloraRankingPacketHandler.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraRanking;

using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.Network;

/// <summary>
/// Handles <c>0xFA 0x10</c> ranking requests from the game client and replies with <c>0xC2 0xFA 0x11</c>.
/// </summary>
internal static class VeyloraRankingPacketHandler
{
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(500);
    private static readonly ConcurrentDictionary<Player, DateTime> LastRequestUtc = new();

    /// <summary>
    /// Handles a client ranking request packet.
    /// </summary>
    /// <param name="player">The requesting player.</param>
    /// <param name="packet">The raw C1 packet (<c>0xC1 0x05 0xFA 0x10 &lt;cat&gt;</c>).</param>
    public static async ValueTask HandleRequestAsync(Player player, Memory<byte> packet)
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
        var category = packet.Length >= 5 ? packet.Span[4] : (byte)0;

        try
        {
            var response = await VeyloraRankingService.GetRankingPacketAsync(category).ConfigureAwait(false);
            await connection.SendAsync(() =>
            {
                response.CopyTo(connection.Output.GetSpan(response.Length));
                return response.Length;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogWarning(ex, "Failed to serve in-game ranking request for category {Category}.", category);
        }
    }
}
