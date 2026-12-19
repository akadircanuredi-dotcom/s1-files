// <copyright file="VeyloraBodyguardController.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using System.Threading;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Controls a <see cref="VeyloraBodyguardPlayer"/> so it tightly follows its owner across maps,
/// returns to town/safezone, syncs level/stats/gear, and pauses on forbidden event maps.
/// </summary>
internal sealed class VeyloraBodyguardController : AsyncDisposable
{
    private const int FollowWalkDistance = 7;
    private const int FollowWarpDistance = 16;

    private readonly VeyloraBodyguardPlayer _bot;
    private readonly CancellationTokenSource _cts = new();
    private readonly PeriodicTimer _timer = new(TimeSpan.FromMilliseconds(500));
    private Task? _loopTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraBodyguardController"/> class.
    /// </summary>
    public VeyloraBodyguardController(VeyloraBodyguardPlayer bot)
    {
        this._bot = bot;
    }

    /// <summary>Starts the follow/sync loop.</summary>
    public void Start()
    {
        this._loopTask = this.RunAsync(this._cts.Token);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        this._timer.Dispose();
        await this._cts.CancelAsync().ConfigureAwait(false);
        if (this._loopTask is { } task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch (Exception ex)
            {
                this._bot.Logger.LogDebug(ex, "Bodyguard controller loop exited with exception for {Name}.", this._bot.Name);
            }
        }

        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this._cts.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await this._timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await this.TickAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        catch (Exception ex)
        {
            this._bot.Logger.LogDebug(ex, "Unexpected error in bodyguard controller for {Name}.", this._bot.Name);
        }
    }

    private async ValueTask TickAsync(CancellationToken cancellationToken)
    {
        var owner = this._bot.Owner;
        if (!owner.IsConnected || owner.SelectedCharacter is null)
        {
            await VeyloraBodyguardManager.Instance.HandleOwnerDisconnectedAsync(owner).ConfigureAwait(false);
            return;
        }

        if (this._bot.PlayerState.CurrentState != PlayerState.EnteredWorld || !this._bot.IsAlive)
        {
            return;
        }

        if (owner.CurrentMap is not { } ownerMap || !owner.IsAlive)
        {
            return;
        }

        // Check event/forbidden map restriction.
        if (VeyloraBodyguardManager.IsMapForbiddenForBodyguard(owner, this._bot.Configuration))
        {
            await VeyloraBodyguardManager.Instance.ParkForForbiddenMapAsync(owner, ownerMap.Definition.Name).ConfigureAwait(false);
            return;
        }

        // Ensure level, stats, and +0..+3 normal gear stay synced with owner's level (0 resets).
        var ownerLevel = Math.Clamp((int)(owner.Attributes?[Stats.Level] ?? 1), 1, 400);
        if (ownerLevel != this._bot.LastSyncedLevel)
        {
            this._bot.LastSyncedLevel = ownerLevel;
            var targetLevel = ownerLevel;
            this._bot.PendingBotActions.Enqueue(async () =>
            {
                await VeyloraBodyguardGearService.ApplyLevelStatsAndGearAsync(
                    this._bot,
                    this._bot.ClassSpec,
                    this._bot.GameContext.Configuration,
                    targetLevel).ConfigureAwait(false);
                await this._bot.ForEachWorldObserverAsync<Views.World.INewPlayersInScopePlugIn>(
                    p => p.NewPlayersInScopeAsync(this._bot.GetAsEnumerable(), false),
                    false).ConfigureAwait(false);
            });
        }

        // Follow owner across maps.
        if (!ReferenceEquals(this._bot.CurrentMap, ownerMap))
        {
            await this.WarpNearOwnerAsync(ownerMap, owner.Position).ConfigureAwait(false);
            return;
        }

        this._bot.HuntingOrigin = owner.Position;

        var dist = this._bot.GetDistanceTo(owner.Position);
        var ownerInSafezone = owner.IsAtSafezone();
        if (ownerInSafezone)
        {
            if (dist > 3 && !this._bot.IsWalking)
            {
                if (dist > FollowWarpDistance)
                {
                    await this.WarpNearOwnerAsync(ownerMap, owner.Position).ConfigureAwait(false);
                }
                else
                {
                    await this.WalkTowardAsync(ownerMap, owner.Position).ConfigureAwait(false);
                }
            }

            return;
        }

        if (dist > FollowWarpDistance)
        {
            await this.WarpNearOwnerAsync(ownerMap, owner.Position).ConfigureAwait(false);
        }
        else if (dist > FollowWalkDistance && !this._bot.IsWalking)
        {
            await this.WalkTowardAsync(ownerMap, owner.Position).ConfigureAwait(false);
        }

        // Keep HP/Mana topped up on potions if needed without touching owner economy.
        if (this._bot.Inventory?.GetItem(InventoryConstants.EquippableSlotsCount) is { Durability: < 10 } healPot)
        {
            healPot.Durability = 50;
        }

        if (this._bot.Inventory?.GetItem((byte)(InventoryConstants.EquippableSlotsCount + 1)) is { Durability: < 10 } manaPot)
        {
            manaPot.Durability = 50;
        }
    }

    private async ValueTask WarpNearOwnerAsync(GameMap targetMap, Point ownerPos)
    {
        var dest = FindWalkablePointNear(targetMap, ownerPos);
        var gate = new ExitGate
        {
            Map = targetMap.Definition,
            X1 = dest.X,
            X2 = dest.X,
            Y1 = dest.Y,
            Y2 = dest.Y,
        };
        await this._bot.WarpToAsync(gate).ConfigureAwait(false);
        this._bot.HuntingOrigin = ownerPos;
    }

    private async ValueTask WalkTowardAsync(GameMap map, Point ownerPos)
    {
        var dest = FindWalkablePointNear(map, ownerPos);
        var pathFinder = await this._bot.GameContext.PathFinderPool.GetAsync().ConfigureAwait(false);
        IList<PathResultNode>? steps;
        try
        {
            pathFinder.ResetPathFinder();
            steps = pathFinder.FindPath(this._bot.Position, dest, map.Terrain.AIgrid, false);
        }
        finally
        {
            this._bot.GameContext.PathFinderPool.Return(pathFinder);
        }

        if (steps is { Count: > 0 })
        {
            var walkingSteps = new WalkingStep[Math.Min(steps.Count, 16)];
            var prev = this._bot.Position;
            for (int i = 0; i < walkingSteps.Length; i++)
            {
                var node = steps[i];
                var next = new Point(node.X, node.Y);
                walkingSteps[i] = new WalkingStep
                {
                    From = prev,
                    To = next,
                    Direction = prev.GetDirectionTo(next),
                };
                prev = next;
            }

            await this._bot.WalkToAsync(prev, walkingSteps).ConfigureAwait(false);
        }
    }

    internal static Point FindWalkablePointNear(GameMap map, Point center)
    {
        var offsets = new (int dx, int dy)[]
        {
            (1, 0), (-1, 0), (0, 1), (0, -1),
            (1, 1), (-1, -1), (1, -1), (-1, 1),
            (2, 0), (-2, 0), (0, 2), (0, -2),
        };

        foreach (var (dx, dy) in offsets)
        {
            var x = (byte)Math.Clamp(center.X + dx, 0, 255);
            var y = (byte)Math.Clamp(center.Y + dy, 0, 255);
            if (map.Terrain.WalkMap[x, y])
            {
                return new Point(x, y);
            }
        }

        return center;
    }
}
