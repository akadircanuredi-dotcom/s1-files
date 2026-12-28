// <copyright file="VeyloraVipInfoPacketHandler.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraVip;

using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Handles <c>0xFA 0x12</c> VIP info requests from the game client and replies with <c>0xC1 0x10 0xFA 0x13</c>.
/// </summary>
internal static class VeyloraVipInfoPacketHandler
{
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(500);
    private static readonly ConcurrentDictionary<Player, DateTime> LastRequestUtc = new();

    /// <summary>
    /// Handles a client VIP status &amp; remaining time request.
    /// </summary>
    /// <param name="player">The requesting player.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous operation.</returns>
    public static async ValueTask HandleRequestAsync(Player player)
    {
        if (player is not RemotePlayer { Connection: { Connected: true } connection, Account: { } account })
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
            var response = await VeyloraVipInfoService.GetVipInfoPacketAsync(account.GetId()).ConfigureAwait(false);
            await connection.SendAsync(() =>
            {
                response.CopyTo(connection.Output.GetSpan(response.Length));
                return response.Length;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogWarning(ex, "Failed to serve in-game VIP info request.");
        }
    }
}
