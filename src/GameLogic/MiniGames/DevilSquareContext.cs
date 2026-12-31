// <copyright file="DevilSquareContext.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.MiniGames;

using System.Collections.Concurrent;
using System.Threading;
// [VEYLORA-CUSTOM START: Monster level scaling for Devil Square scoring]
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.NPC;
// [VEYLORA-CUSTOM END]
using Nito.Disposables.Internals;

/// <summary>
/// The context of a devil square game.
/// </summary>
public sealed class DevilSquareContext : MiniGameContext
{
    // [VEYLORA-CUSTOM START: Dynamic near-player respawns in Devil Square (#85)]
    private const int MaxDynamicMonstersOnMap = 280;
    private static readonly TimeSpan NearPlayerRespawnDelay = TimeSpan.FromMilliseconds(1200);
    private int _dynamicMonsterCount;
    // [VEYLORA-CUSTOM END]

    private readonly ConcurrentDictionary<string, PlayerGameState> _gameStates = new();

    private IReadOnlyCollection<(string Name, int Score, int BonusExp, int BonusMoney)>? _highScoreTable;

    /// <summary>
    /// Initializes a new instance of the <see cref="DevilSquareContext"/> class.
    /// </summary>
    /// <param name="key">The key of this context.</param>
    /// <param name="definition">The definition of the mini game.</param>
    /// <param name="gameContext">The game context, to which this game belongs.</param>
    /// <param name="mapInitializer">The map initializer, which is used when the event starts.</param>
    public DevilSquareContext(MiniGameMapKey key, MiniGameDefinition definition, IGameContext gameContext, IMapInitializer mapInitializer)
        : base(key, definition, gameContext, mapInitializer)
    {
    }

    /// <inheritdoc />
    protected override void OnMonsterDied(object? sender, DeathInformation e)
    {
        base.OnMonsterDied(sender, e);

        if (this._gameStates.TryGetValue(e.KillerName, out var state))
        {
            // [VEYLORA-CUSTOM START: Scale Devil Square score by killed monster level (bosses yield higher score)]
            var monsterLevel = sender is AttackableNpcBase npc ? (int)npc.Attributes[Stats.Level] : 0;
            state.AddScore(Math.Max(this.Definition.GameLevel, monsterLevel / 2));
            // [VEYLORA-CUSTOM END]

            // [VEYLORA-CUSTOM START: Fast near-player monster respawn scaling with kill rate (#85)]
            if (this.IsEventRunning
                && sender is Monster killedMonster
                && killedMonster.SpawnArea is { } origArea
                && killedMonster.Definition is { } mobDef
                && state.Player.CurrentMap == this.Map)
            {
                var killerPlayer = state.Player;
                var ct = this.GameEndedToken;
                if (Interlocked.Increment(ref this._dynamicMonsterCount) <= MaxDynamicMonstersOnMap)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(NearPlayerRespawnDelay, ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested || !this.IsEventRunning || killerPlayer.CurrentMap != this.Map)
                            {
                                return;
                            }

                            var p = killerPlayer.Position;
                            var minX = Math.Min(origArea.X1, origArea.X2);
                            var maxX = Math.Max(origArea.X1, origArea.X2);
                            var minY = Math.Min(origArea.Y1, origArea.Y2);
                            var maxY = Math.Max(origArea.Y1, origArea.Y2);

                            byte spawnX = (byte)Math.Clamp(p.X + Rand.NextInt(-6, 7), minX, maxX);
                            byte spawnY = (byte)Math.Clamp(p.Y + Rand.NextInt(-6, 7), minY, maxY);
                            if (this.Map.Terrain is { } terrain)
                            {
                                for (var tries = 0; tries < 8; tries++)
                                {
                                    var tx = (byte)Math.Clamp(p.X + Rand.NextInt(-7, 8), minX, maxX);
                                    var ty = (byte)Math.Clamp(p.Y + Rand.NextInt(-7, 8), minY, maxY);
                                    if (terrain.WalkMap[tx, ty])
                                    {
                                        spawnX = tx;
                                        spawnY = ty;
                                        break;
                                    }
                                }
                            }

                            var area = new MonsterSpawnArea
                            {
                                GameMap = this.Map.Definition,
                                MonsterDefinition = mobDef,
                                X1 = spawnX,
                                Y1 = spawnY,
                                X2 = spawnX,
                                Y2 = spawnY,
                                Quantity = 1,
                                SpawnTrigger = SpawnTrigger.OnceAtEventStart,
                            };
                            var intelligence = new BasicMonsterIntelligence();
                            var monster = new Monster(area, mobDef, this.Map, this.DropGenerator, intelligence, this.GameContext.PlugInManager, this.GameContext.PathFinderPool, this);
                            monster.Initialize();
                            await this.Map.AddAsync(monster).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch
                        {
                        }
                        finally
                        {
                            Interlocked.Decrement(ref this._dynamicMonsterCount);
                        }
                    }, ct);
                }
                else
                {
                    Interlocked.Decrement(ref this._dynamicMonsterCount);
                }
            }
            // [VEYLORA-CUSTOM END]

            // todo add money? -> in the original servers, in DS drops no money!
        }
    }

    /// <inheritdoc />
    protected override async ValueTask OnGameStartAsync(ICollection<Player> players)
    {
        foreach (var player in players)
        {
            this._gameStates.TryAdd(player.Name, new PlayerGameState(player));
        }

        await base.OnGameStartAsync(players).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask GameEndedAsync(ICollection<Player> finishers)
    {
        var sortedFinishers = finishers
            .Select(this.GetGameStateOfFinisher)
            .WhereNotNull()
            .OrderByDescending(state => state.Score)
            .ToList();

        var scoreList = new List<(string Name, int Score, int BonusExp, int BonusMoney)>();
        int rank = 0;
        foreach (var state in sortedFinishers)
        {
            rank++;
            state.Rank = rank;
            var (bonusScore, givenMoney) = await this.GiveRewardsAndGetBonusScoreAsync(state.Player, rank, sortedFinishers.Count).ConfigureAwait(false);
            state.AddScore(bonusScore);
            scoreList.Add((
                state.Player.Name,
                state.Score,
                this.Definition.Rewards.FirstOrDefault(r => r.RewardType == MiniGameRewardType.Experience && r.IsApplicableToRank(rank, sortedFinishers.Count))?.RewardAmount ?? 0,
                givenMoney));
        }

        this._highScoreTable = scoreList.AsReadOnly();

        await this.SaveRankingAsync(sortedFinishers.Select(state => (state.Rank, state.Player.SelectedCharacter!, state.Score))).ConfigureAwait(false);
        await base.GameEndedAsync(finishers).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask ShowScoreAsync(Player player)
    {
        if (this._highScoreTable is { } table
            && this._gameStates.TryGetValue(player.Name, out var state))
        {
            await player.InvokeViewPlugInAsync<IMiniGameScoreTableViewPlugin>(p => p.ShowScoreTableAsync((byte)state.Rank, table)).ConfigureAwait(false);
        }
    }

    private PlayerGameState? GetGameStateOfFinisher(Player finisher)
    {
        if (!this._gameStates.TryGetValue(finisher.Name, out var state))
        {
            return null;
        }

        // The score is kept by the character name, so it's kept when the player rejoined the game
        // after it lost its connection. The rewards must be given to its current player object, though.
        state.Player = finisher;
        return state;
    }

    private sealed class PlayerGameState
    {
        private int _score;

        public PlayerGameState(Player player)
        {
            if (player.SelectedCharacter?.CharacterClass is null)
            {
                throw new InvalidOperationException($"The player '{player}' is in the wrong state");
            }

            this.Player = player;
        }

        /// <summary>
        /// Gets or sets the player of the character. It's replaced by the new player
        /// object of the same character, when it rejoined the game after it lost its connection.
        /// </summary>
        public Player Player { get; set; }

        public int Score => this._score;

        public int Rank { get; set; }

        public void AddScore(int value)
        {
            Interlocked.Add(ref this._score, value);
        }
    }
}