// <copyright file="VeyloraBloodCastleStatueFixUpdatePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Persistence.Initialization.Updates;

using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.Persistence.Initialization.VersionSeasonSix.Maps;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Adds the missing Statue of Saint (132) spawn at (14, 95) to Season 1 Blood Castle 1-7 maps.
/// </summary>
[PlugIn]
[Display(Name = PlugInName, Description = PlugInDescription)]
[Guid("D1A9F3C2-8B74-4E50-9C12-7E5A3B1D9001")]
public class VeyloraBloodCastleStatueFixUpdatePlugIn : UpdatePlugInBase
{
    /// <summary>
    /// The plugin display name.
    /// </summary>
    internal const string PlugInName = "Add missing Statue of Saint (132) to Blood Castle 1-7";

    /// <summary>
    /// The plugin description.
    /// </summary>
    internal const string PlugInDescription = "Spawns the missing Crystal Statue (132) at (14, 95) in Blood Castle 1 through 7 with proper level HP.";

    /// <inheritdoc />
    public override string DataInitializationKey => VersionSeasonSix.DataInitialization.Id;

    /// <inheritdoc />
    public override string Name => PlugInName;

    /// <inheritdoc />
    public override string Description => PlugInDescription;

    /// <inheritdoc />
    public override bool IsMandatory => true;

    /// <inheritdoc />
    public override DateTime CreatedAt => new(2026, 11, 29, 21, 55, 0, DateTimeKind.Utc);

    /// <inheritdoc />
    protected override ValueTask ApplyAsync(IContext context, GameConfiguration gameConfiguration)
    {
        var statueDef = gameConfiguration.Monsters.FirstOrDefault(m => m.Number == 132);
        if (statueDef is null)
        {
            return ValueTask.CompletedTask;
        }

        // Season 1 Blood Castle 1-7 are map numbers 11-17
        (short MapNumber, int CastleLevel)[] maps =
        [
            (11, 1), (12, 2), (13, 3), (14, 4), (15, 5), (16, 6), (17, 7),
        ];

        foreach (var (mapNum, bcLevel) in maps)
        {
            var map = gameConfiguration.Maps.FirstOrDefault(m => m.Number == mapNum);
            if (map is null || map.MonsterSpawns.Any(s => s.MonsterDefinition?.Number == 132))
            {
                continue;
            }

            var spawn = context.CreateNew<MonsterSpawnArea>();
            spawn.GameMap = map;
            spawn.MonsterDefinition = statueDef;
            spawn.Quantity = 1;
            spawn.X1 = 14;
            spawn.Y1 = 95;
            spawn.X2 = 14;
            spawn.Y2 = 95;
            spawn.Direction = Direction.SouthWest;
            spawn.SpawnTrigger = SpawnTrigger.OnceAtEventStart;
            spawn.MaximumHealthOverride = BloodCastleBase.CrystalStatueHealthPerLevel[bcLevel];
            map.MonsterSpawns.Add(spawn);
        }

        return ValueTask.CompletedTask;
    }
}
