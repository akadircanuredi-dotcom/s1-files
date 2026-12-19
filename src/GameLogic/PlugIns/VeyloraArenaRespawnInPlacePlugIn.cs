// <copyright file="VeyloraArenaRespawnInPlacePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Respawns players on Arena (Map 6) at their exact death coordinates instead of teleporting back to the safezone.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Arena Respawn In Place", Description = "Respawns players on Arena (Map 6) at the exact position where they died.")]
[Guid("A4E9C2D1-6B3F-4E8A-9C12-5D7F8A2E6019")]
public class VeyloraArenaRespawnInPlacePlugIn : IPlayerSpawnGateSelectionPlugIn
{
    private const short ArenaMapNumber = 6;

    /// <inheritdoc />
    public ValueTask SelectSpawnGateAsync(Player player, SpawnGateSelectionArgs args)
    {
        if (args.Gate is null
            && !player.IsAlive
            && player.CurrentMap is { Definition.Number: ArenaMapNumber } map
            && player.CurrentMiniGame is null
            && player.DuelRoom is null
            && player.GuildWarContext is null)
        {
            var position = player.Position;
            args.Gate = new ExitGate
            {
                Map = map.Definition,
                X1 = position.X,
                X2 = position.X,
                Y1 = position.Y,
                Y2 = position.Y,
            };
        }

        return ValueTask.CompletedTask;
    }
}
