// <copyright file="VeyloraAddSpotChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands.Arguments;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A GM chat command (<c>/addspot &lt;monsterNumber&gt; [quantity] [respawnSeconds] [mode: 1=point, 2=spread]</c>)
/// that permanently saves a point or spread spot at the GM's current coordinates in PostgreSQL and spawns it immediately on the map.
/// </summary>
[Guid("B3E8F1A2-4C7D-49E0-9A15-6D2C8E4B7F10")]
[PlugIn]
[Display(Name = "Veylora Add Spot Command", Description = "Adds a permanent point or spread spot at your current coordinates (/addspot <monsterNumber> [quantity] [respawnSeconds] [1|2]).")]
[ChatCommandHelp(Command, typeof(AddSpotChatCommandArgs), CharacterStatus.GameMaster)]
public sealed class VeyloraAddSpotChatCommandPlugIn : ChatCommandPlugInBase<AddSpotChatCommandArgs>
{
    private const string Command = "/addspot";
    private const int SpreadRadius = 3;

    /// <summary>
    /// Gets or sets the database callback that persists a new spot in <c>config."MonsterSpawnArea"</c>.
    /// </summary>
    public static Func<short, short, byte, byte, byte, byte, short, TimeSpan?, CancellationToken, Task<bool>>? SpotInserter { get; set; }

    /// <inheritdoc />
    public override string Key => Command;

    /// <inheritdoc />
    public override CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc />
    protected override async ValueTask DoHandleCommandAsync(Player player, AddSpotChatCommandArgs arguments)
    {
        if (player.CurrentMap is not { } gameMap)
        {
            return;
        }

        if (SpotInserter is null)
        {
            await player.ShowBlueMessageAsync("[AddSpot] Database inserter is not configured.").ConfigureAwait(false);
            return;
        }

        var monsterDef = player.GameContext.Configuration.Monsters
            .FirstOrDefault(m => m.Number == arguments.MonsterNumber
                                 && m.IsActive
                                 && m.ObjectKind == NpcObjectKind.Monster
                                 && m.Designation != "Training Dummy");
        if (monsterDef is null)
        {
            await player.ShowBlueMessageAsync($"[AddSpot] Monster #{arguments.MonsterNumber} not found, inactive, or not a monster.").ConfigureAwait(false);
            return;
        }

        var qty = arguments.Quantity <= 0 ? (short)6 : Math.Min(arguments.Quantity, (short)20);
        TimeSpan? respawnOverride = arguments.RespawnSeconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp((int)arguments.RespawnSeconds, 1, 86400))
            : null;
        var x = player.Position.X;
        var y = player.Position.Y;

        if (gameMap.Terrain.AIgrid[x, y] != 1)
        {
            await player.ShowBlueMessageAsync($"[AddSpot] Coordinate ({x}, {y}) is not a valid walkable monster spawn tile.").ConfigureAwait(false);
            return;
        }

        var radius = arguments.Mode <= 1 ? 0 : (arguments.Mode == 2 ? SpreadRadius : Math.Clamp((int)arguments.Mode, 3, 8));
        var isSpread = radius > 0;
        byte x1 = isSpread ? (byte)Math.Max(0, x - radius) : x;
        byte y1 = isSpread ? (byte)Math.Max(0, y - radius) : y;
        byte x2 = isSpread ? (byte)Math.Min(255, x + radius) : x;
        byte y2 = isSpread ? (byte)Math.Min(255, y + radius) : y;

        try
        {
            var ok = await SpotInserter(gameMap.Definition.Number, monsterDef.Number, x1, y1, x2, y2, qty, respawnOverride, CancellationToken.None).ConfigureAwait(false);
            if (!ok)
            {
                await player.ShowBlueMessageAsync("[AddSpot] Failed to save spot to database.").ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex)
        {
            player.Logger.LogError(ex, "Failed to insert spot for monster #{MonsterNumber} at ({X}, {Y}).", monsterDef.Number, x, y);
            await player.ShowBlueMessageAsync("[AddSpot] Database error while saving spot.").ConfigureAwait(false);
            return;
        }

        var area = new MonsterSpawnArea
        {
            GameMap = gameMap.Definition,
            MonsterDefinition = monsterDef,
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Direction = Direction.Undefined,
            Quantity = qty,
            SpawnTrigger = SpawnTrigger.Automatic,
            RespawnDelayOverride = respawnOverride,
        };

        for (var i = 0; i < qty; i++)
        {
            var intelligence = new BasicMonsterIntelligence();
            var monster = new Monster(
                area,
                monsterDef,
                gameMap,
                player.GameContext.DropGenerator,
                intelligence,
                player.GameContext.PlugInManager,
                player.GameContext.PathFinderPool);
            intelligence.Npc = monster;
            monster.SpawnIndex = i;
            monster.Initialize();
            await gameMap.AddAsync(monster).ConfigureAwait(false);
            monster.OnSpawn();
        }

        var mobName = monsterDef.Designation.ValueInNeutralLanguage.Split('|')[0];
        var respawnInfo = respawnOverride is { } r ? $", respawn {(int)r.TotalSeconds}s" : string.Empty;
        var modeInfo = isSpread ? $", spread ({x1},{y1})-({x2},{y2})" : ", point";
        await player.ShowBlueMessageAsync(
            $"[AddSpot] Added {qty}x {mobName} (#{monsterDef.Number}) at ({x}, {y}) on {gameMap.Definition.Name}{modeInfo}{respawnInfo}.").ConfigureAwait(false);
    }
}

/// <summary>
/// Arguments for <see cref="VeyloraAddSpotChatCommandPlugIn"/>.
/// </summary>
public sealed class AddSpotChatCommandArgs : ArgumentsBase
{
    /// <summary>
    /// Gets or sets the monster definition number.
    /// </summary>
    public short MonsterNumber { get; set; }

    /// <summary>
    /// Gets or sets the number of monsters to spawn (defaults to 6).
    /// </summary>
    public short Quantity { get; set; } = 6;

    /// <summary>
    /// Gets or sets the optional respawn interval override in seconds (0 uses monster default).
    /// </summary>
    public short RespawnSeconds { get; set; }

    /// <summary>
    /// Gets or sets the spot mode: <c>1</c> for a single-point spot, <c>2</c> for a spread spot.
    /// </summary>
    public short Mode { get; set; } = 1;
}
