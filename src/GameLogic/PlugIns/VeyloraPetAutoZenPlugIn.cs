// <copyright file="VeyloraPetAutoZenPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.PlugIns.PeriodicTasks;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Automatically picks up nearby Zen for offline (<c>/offlevel</c>) players when Pet Panda, Rudolf, Unicorn, or Skeleton is equipped.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Pet Auto Zen Pickup", Description = "Automatically picks up nearby Zen for offline (/offlevel) players when Pet Panda, Rudolf, Unicorn, or Skeleton is equipped.")]
[Guid("B7E2D4F9-6C31-4A85-9D14-3E8A5C2F7015")]
public class VeyloraPetAutoZenPlugIn : IPeriodicTaskPlugIn
{
    private const int PickupRange = 9;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

    private readonly PerServerSchedule _schedule = new();

    /// <inheritdoc />
    public async ValueTask ExecuteTaskAsync(GameContext gameContext)
    {
        if (!this._schedule.TryStartRun(gameContext, CheckInterval))
        {
            return;
        }

        var players = await gameContext.GetPlayersAsync().ConfigureAwait(false);
        foreach (var player in players)
        {
            if (player is not OfflinePlayer)
            {
                continue;
            }

            if (!player.IsConnected || !player.IsAlive || player.CurrentMap is not { } map)
            {
                continue;
            }

            if (player.PlayerState.CurrentState.IsTradeOpened())
            {
                continue;
            }

            if (player.Inventory?.GetItem(InventoryConstants.PetSlot) is not { Durability: > 0.0, Definition: { Group: 13, Number: 67 or 80 or 106 or 123 } })
            {
                continue;
            }

            try
            {
                var drops = map.GetDropsInRange(player.Position, PickupRange);
                foreach (var droppedMoney in drops.OfType<DroppedMoney>())
                {
                    await droppedMoney.TryPickUpByAsync(player).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                player.Logger.LogDebug(ex, "Unexpected error during pet auto Zen pickup for {Player}.", player);
            }
        }
    }

    /// <inheritdoc />
    public void ForceStart()
    {
        this._schedule.ForceStart();
    }
}
