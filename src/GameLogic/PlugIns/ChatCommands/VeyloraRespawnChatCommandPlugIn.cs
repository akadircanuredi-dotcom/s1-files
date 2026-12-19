// <copyright file="VeyloraRespawnChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Pathfinding;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A GM chat command (<c>/respawn</c>) that reloads all automatic monster spawns for the current map
/// directly from PostgreSQL, removes old monsters, and spawns the updated spots without restarting the server.
/// </summary>
[Guid("C4A7E291-5F38-4D1B-8E62-9B1A0D7C3E45")]
[PlugIn]
[Display(Name = "Veylora Respawn Map Command", Description = "Reloads and respawns all automatic monsters on the current map from the database (/respawn).")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraRespawnChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/respawn";
    private static readonly ConcurrentDictionary<ushort, byte> RespawnsInProgress = new();

    /// <summary>
    /// Gets or sets the database loader callback that returns all active automatic monster spawns for a map number.
    /// </summary>
    public static Func<short, CancellationToken, Task<IReadOnlyList<RespawnEntry>>>? MapSpawnsLoader { get; set; }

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

        if (MapSpawnsLoader is null)
        {
            await player.ShowBlueMessageAsync("[Respawn] Database loader is not configured.").ConfigureAwait(false);
            return;
        }

        if (!RespawnsInProgress.TryAdd(gameMap.MapId, 0))
        {
            await player.ShowBlueMessageAsync("[Respawn] Bu haritada zaten bir respawn islemi suruyor.").ConfigureAwait(false);
            return;
        }

        try
        {
            IReadOnlyList<RespawnEntry> dbSpawns;
            try
            {
                dbSpawns = await MapSpawnsLoader(gameMap.Definition.Number, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogError(ex, "Failed to reload monster spawns from database for map {Map}.", gameMap.Definition.Name);
                await player.ShowBlueMessageAsync("[Respawn] Failed to read spawns from database.").ConfigureAwait(false);
                return;
            }

            // Remove all existing automatic monsters across the full 256x256 map (center 128,128 radius 200 covers all corners).
            var existingMonsters = gameMap.GetAttackablesInRange(new Point(128, 128), 200)
                .OfType<Monster>()
                .Where(m => m.Definition.ObjectKind == NpcObjectKind.Monster
                            && m.SpawnArea.SpawnTrigger == SpawnTrigger.Automatic)
                .ToList();

            var removed = 0;
            foreach (var monster in existingMonsters)
            {
                try
                {
                    await gameMap.RemoveAsync(monster).ConfigureAwait(false);
                    await monster.DisposeAsync().ConfigureAwait(false);
                    removed++;
                }
                catch (Exception ex)
                {
                    player.Logger.LogWarning(ex, "Error removing monster {Monster} during /respawn.", monster);
                }
            }

            var monsterDefsById = player.GameContext.Configuration.Monsters
                .ToDictionary(m => m.GetId());

            var spawned = 0;
            var spotCount = 0;
            foreach (var entry in dbSpawns)
            {
                if (!monsterDefsById.TryGetValue(entry.MonsterDefinitionId, out var monsterDef)
                    || !monsterDef.IsActive
                    || monsterDef.ObjectKind != NpcObjectKind.Monster)
                {
                    continue;
                }

                var area = new MonsterSpawnArea
                {
                    GameMap = gameMap.Definition,
                    MonsterDefinition = monsterDef,
                    X1 = entry.X1,
                    Y1 = entry.Y1,
                    X2 = entry.X2,
                    Y2 = entry.Y2,
                    Direction = (Direction)entry.Direction,
                    Quantity = entry.Quantity,
                    SpawnTrigger = SpawnTrigger.Automatic,
                    RespawnDelayOverride = entry.RespawnDelayOverride,
                };

                spotCount++;
                for (var i = 0; i < entry.Quantity; i++)
                {
                    var intelligence = CreateIntelligence(monsterDef, gameMap);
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
                    spawned++;
                }
            }

            await player.ShowBlueMessageAsync(
                $"[Respawn] {gameMap.Definition.Name}: {removed} removed, {spawned} spawned ({spotCount} spots).").ConfigureAwait(false);
        }
        finally
        {
            RespawnsInProgress.TryRemove(gameMap.MapId, out _);
        }
    }

    private static INpcIntelligence CreateIntelligence(MonsterDefinition monsterDef, GameMap gameMap)
    {
        if (!string.IsNullOrWhiteSpace(monsterDef.IntelligenceTypeName)
            && NpcIntelligenceFactory.Create(monsterDef.IntelligenceTypeName, gameMap) is { } configured)
        {
            return configured;
        }

        return new BasicMonsterIntelligence();
    }

    /// <summary>
    /// Represents a monster spawn entry reloaded from PostgreSQL.
    /// </summary>
    /// <param name="MonsterDefinitionId">The monster definition unique identifier.</param>
    /// <param name="MonsterNumber">The monster definition number.</param>
    /// <param name="X1">Left X coordinate.</param>
    /// <param name="Y1">Top Y coordinate.</param>
    /// <param name="X2">Right X coordinate.</param>
    /// <param name="Y2">Bottom Y coordinate.</param>
    /// <param name="Direction">The facing direction.</param>
    /// <param name="Quantity">The number of monsters to spawn.</param>
    /// <param name="RespawnDelay">The respawn delay of the monster definition.</param>
    /// <param name="RespawnDelayOverride">The optional spawn-area respawn delay override.</param>
    public sealed record RespawnEntry(
        Guid MonsterDefinitionId,
        short MonsterNumber,
        byte X1,
        byte Y1,
        byte X2,
        byte Y2,
        byte Direction,
        short Quantity,
        TimeSpan RespawnDelay,
        TimeSpan? RespawnDelayOverride = null);
}
