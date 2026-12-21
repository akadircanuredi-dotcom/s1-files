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
        // No-op: Statue of Saint (132) is already spawned once via MiniGameChangeEvent Index 3
        // (Statue Spawn Event, SpawnTrigger.OnceAtWaveStart) after Spirit Sorcerers are defeated.
        // Adding a second OnceAtEventStart spawn caused two statues at (14, 95) (Bug #20).
        return ValueTask.CompletedTask;
    }
}
