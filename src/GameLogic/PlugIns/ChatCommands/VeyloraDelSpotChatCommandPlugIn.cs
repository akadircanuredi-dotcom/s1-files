// <copyright file="VeyloraDelSpotChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A GM chat command (<c>/delspot</c>) that deletes the nearest automatic monster spot within 5 tiles
/// of the GM's current coordinates from PostgreSQL and removes its live monsters from the map.
/// </summary>
[Guid("D7C2A904-1E5B-4F83-8C61-3A9D5E2F4B80")]
[PlugIn]
[Display(Name = "Veylora Delete Spot Command", Description = "Deletes the nearest spot within 5 tiles of your position (/delspot).")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraDelSpotChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/delspot";

    /// <summary>
    /// Gets or sets the database callback that deletes automatic spots near (x, y) on a map.
    /// </summary>
    public static Func<short, byte, byte, CancellationToken, Task<int>>? SpotDeleter { get; set; }

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.CurrentMap is not { } gameMap)
        {
            return;
        }

        if (SpotDeleter is null)
        {
            await player.ShowBlueMessageAsync("[DelSpot] Database deleter is not configured.").ConfigureAwait(false);
            return;
        }

        var x = player.Position.X;
        var y = player.Position.Y;

        int dbDeleted;
        try
        {
            dbDeleted = await SpotDeleter(gameMap.Definition.Number, x, y, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogError(ex, "Failed to delete spot near ({X}, {Y}) on map {Map}.", x, y, gameMap.Definition.Name);
            await player.ShowBlueMessageAsync("[DelSpot] Database error while deleting spot.").ConfigureAwait(false);
            return;
        }

        var nearbyMonsters = gameMap.GetAttackablesInRange(player.Position, 12)
            .OfType<Monster>()
            .Where(m => m.Definition.ObjectKind == NpcObjectKind.Monster
                        && m.SpawnArea.SpawnTrigger == SpawnTrigger.Automatic
                        && x >= Math.Min(m.SpawnArea.X1, m.SpawnArea.X2) - 5
                        && x <= Math.Max(m.SpawnArea.X1, m.SpawnArea.X2) + 5
                        && y >= Math.Min(m.SpawnArea.Y1, m.SpawnArea.Y2) - 5
                        && y <= Math.Max(m.SpawnArea.Y1, m.SpawnArea.Y2) + 5)
            .ToList();

        var removed = 0;
        foreach (var monster in nearbyMonsters)
        {
            try
            {
                await gameMap.RemoveAsync(monster).ConfigureAwait(false);
                await monster.DisposeAsync().ConfigureAwait(false);
                removed++;
            }
            catch (Exception ex)
            {
                player.Logger.LogWarning(ex, "Error removing monster {Monster} during /delspot.", monster);
            }
        }

        await player.ShowBlueMessageAsync(
            $"[DelSpot] Deleted {dbDeleted} spot(s) from DB and removed {removed} monster(s) near ({x}, {y}).").ConfigureAwait(false);
    }
}
