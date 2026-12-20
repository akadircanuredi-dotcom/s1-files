// <copyright file="VeyloraArenaRespawnInPlacePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.Pathfinding;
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
        var mapDef = player.CurrentMap?.Definition ?? player.SelectedCharacter?.CurrentMap;
        if (args.Gate is null
            && !player.IsAlive
            && mapDef?.Number == ArenaMapNumber
            && player.CurrentMiniGame is null
            && player.DuelRoom is null
            && player.GuildWarContext is null)
        {
            var position = player.CurrentMap is null && player.SelectedCharacter is { } character
                ? new Point(character.PositionX, character.PositionY)
                : player.Position;

            if (player.CurrentMap is { } map && !map.Terrain.WalkMap[position.X, position.Y])
            {
                position = map.Terrain.GetRandomCoordinate(position, 2);
            }

            args.Gate = new ExitGate
            {
                Map = mapDef,
                X1 = position.X,
                X2 = position.X,
                Y1 = position.Y,
                Y2 = position.Y,
            };
        }

        return ValueTask.CompletedTask;
    }
}
