// <copyright file="VeyloraInvasionTrackerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Pathfinding;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Tracks live Golden Invasion and Field Boss counts and syncs them to clients via <c>[INV_SYNC]</c>.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Invasion & Boss Tracker", Description = "Sends live Golden Invasion and Field Boss alive counts to clients via [INV_SYNC].")]
[Guid("B8E3A140-6C2F-4D91-9A55-2F7E4C81D045")]
public sealed class VeyloraInvasionTrackerPlugIn : IPlayerStateChangedPlugIn, IAttackableGotKilledPlugIn, IInvasionStartedPlugIn, IInvasionEndedPlugIn
{
    private const string SyncPrefix = "[INV_SYNC]";
    private const int MaxPayloadLength = 225;
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(10);

    private static readonly (short Number, string Name)[] TrackedMonsters =
    [
        (43, "G.Budge"),
        (78, "G.Goblin"),
        (53, "G.Titan"),
        (54, "G.Soldier"),
        (79, "G.Dragon"),
        (80, "G.Lizard"),
        (82, "G.Tantalos"),
        (83, "G.Wheel"),
        (25, "Ice Queen"),
        (18, "Gorgon"),
        (49, "Hydra"),
        (67, "M.Balrog"),
        (59, "Zaikan"),
        (63, "D.Beam"),
        (77, "D.Phoenix"),
        (44, "Red Dragon"),
        (135, "W.Wizard"),
    ];

    private static readonly HashSet<short> TrackedNumbers = TrackedMonsters.Select(m => m.Number).ToHashSet();
    private static readonly ConcurrentDictionary<IGameContext, ConcurrentDictionary<short, int>> PeakCountsByContext = new();
    private static readonly ConcurrentDictionary<IGameContext, string> LastPayloadByContext = new();
    private static readonly ConcurrentDictionary<IGameContext, byte> ActiveSyncLoops = new();

    /// <inheritdoc />
    public async ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (currentState != PlayerState.EnteredWorld || previousState == PlayerState.EnteredWorld)
        {
            return;
        }

        if (player.IsTemplatePlayer || player.GameContext is not { } gameContext)
        {
            return;
        }

        EnsureSyncLoopStarted(gameContext);
        var payload = await BuildPayloadAsync(gameContext).ConfigureAwait(false);
        LastPayloadByContext[gameContext] = payload;
        await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(payload, MessageType.BlueNormal)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask AttackableGotKilledAsync(IAttackable killed, IAttacker? killer)
    {
        if (killed is not Monster monster || monster.Definition is not { } def || !TrackedNumbers.Contains(def.Number))
        {
            return;
        }

        if (killer is not Player player || player.GameContext is not { } gameContext)
        {
            return;
        }

        EnsureSyncLoopStarted(gameContext);
        await BroadcastSyncAsync(gameContext).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask InvasionStartedAsync(IGameContext gameContext, IPeriodicTaskPlugIn invasion, IReadOnlyCollection<GameMapDefinition> maps)
    {
        EnsureSyncLoopStarted(gameContext);
        return BroadcastSyncAsync(gameContext);
    }

    /// <inheritdoc />
    public ValueTask InvasionEndedAsync(IGameContext gameContext, IPeriodicTaskPlugIn invasion, IReadOnlyCollection<GameMapDefinition> maps)
    {
        EnsureSyncLoopStarted(gameContext);
        return BroadcastSyncAsync(gameContext);
    }

    private static void EnsureSyncLoopStarted(IGameContext gameContext)
    {
        if (!ActiveSyncLoops.TryAdd(gameContext, 1))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(SyncInterval);
                while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
                {
                    try
                    {
                        var payload = await BuildPayloadAsync(gameContext).ConfigureAwait(false);
                        var previous = LastPayloadByContext.GetValueOrDefault(gameContext);
                        if (string.Equals(previous, payload, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        LastPayloadByContext[gameContext] = payload;
                        await gameContext.ForEachPlayerAsync(async p =>
                        {
                            if (p.PlayerState.CurrentState == PlayerState.EnteredWorld)
                            {
                                await p.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(payload, MessageType.BlueNormal)).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore transient iteration errors and retry on next tick.
                    }
                }
            }
            finally
            {
                ActiveSyncLoops.TryRemove(gameContext, out _);
            }
        });
    }

    private static async ValueTask BroadcastSyncAsync(IGameContext gameContext)
    {
        var payload = await BuildPayloadAsync(gameContext).ConfigureAwait(false);
        LastPayloadByContext[gameContext] = payload;
        await gameContext.ForEachPlayerAsync(async p =>
        {
            if (p.PlayerState.CurrentState == PlayerState.EnteredWorld)
            {
                await p.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(payload, MessageType.BlueNormal)).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private static async ValueTask<string> BuildPayloadAsync(IGameContext gameContext)
    {
        var peakCounts = PeakCountsByContext.GetOrAdd(gameContext, _ => new ConcurrentDictionary<short, int>());
        var counts = new Dictionary<short, int>();
        var maps = await gameContext.GetMapsAsync().ConfigureAwait(false);
        foreach (var map in maps)
        {
            foreach (var attackable in map.GetAttackablesInRange(new Point(128, 128), 255))
            {
                if (attackable is Monster m && m.IsAlive && m.Definition is { } def && TrackedNumbers.Contains(def.Number))
                {
                    counts[def.Number] = counts.GetValueOrDefault(def.Number) + 1;
                }
            }
        }

        var entries = new List<(string Name, int Alive, int Total)>();
        foreach (var (number, name) in TrackedMonsters)
        {
            var alive = counts.GetValueOrDefault(number);
            var peak = peakCounts.AddOrUpdate(number, alive, (_, existing) => alive > existing ? alive : existing);
            var total = Math.Max(peak, alive);
            if (total > 0)
            {
                entries.Add((name, alive, total));
            }
        }

        // Prioritize alive monsters first so active invasions always appear even if list grows.
        entries.Sort((a, b) =>
        {
            var aHas = a.Alive > 0 ? 1 : 0;
            var bHas = b.Alive > 0 ? 1 : 0;
            if (aHas != bHas)
            {
                return bHas.CompareTo(aHas);
            }

            return string.Compare(a.Name, b.Name, StringComparison.Ordinal);
        });

        var sb = new System.Text.StringBuilder(SyncPrefix);
        foreach (var (name, alive, total) in entries)
        {
            var part = $"{name}:{alive}/{total};";
            if (sb.Length + part.Length > MaxPayloadLength)
            {
                break;
            }

            sb.Append(part);
        }

        return sb.ToString();
    }
}
