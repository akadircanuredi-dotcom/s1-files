// <copyright file="VeyloraInventorySealPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlugIns.PeriodicTasks;
using MUnique.OpenMU.GameLogic.Views.Inventory;
using MUnique.OpenMU.GameLogic.Views.World;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Automatically activates Seal of Wealth / Ascension buffs when the seal item is in the player's inventory,
/// and keeps the buff active and visible across logins, character switches, and map warps.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Inventory Seal Activator", Description = "Automatically activates Seal of Wealth / Ascension buffs when the seal item is in the player's inventory.")]
[Guid("C9F4A1E2-8D53-4B76-A321-6E9B4D2C8018")]
public class VeyloraInventorySealPlugIn : IPeriodicTaskPlugIn, IPlayerStateChangedPlugIn
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private static readonly ConditionalWeakTable<Player, ConcurrentDictionary<byte, MagicEffect>> PluginAppliedEffects = new();
    private static readonly ConditionalWeakTable<Player, StrongBox<int>> LastSyncedMapNumbers = new();

    private readonly PerServerSchedule _schedule = new();

    /// <inheritdoc />
    public ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (currentState == PlayerState.CharacterSelection || currentState.IsDisconnectedOrFinished())
        {
            LastSyncedMapNumbers.Remove(player);
            PluginAppliedEffects.Remove(player);
            return ValueTask.CompletedTask;
        }

        if (currentState == PlayerState.EnteredWorld)
        {
            return SyncPlayerSealsAsync(player, forceResend: true);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask ExecuteTaskAsync(GameContext gameContext)
    {
        if (!this._schedule.TryStartRun(gameContext, CheckInterval))
        {
            return;
        }

        var players = await gameContext.GetPlayersAsync().ConfigureAwait(false);
        foreach (var player in players)
        {
            await SyncPlayerSealsAsync(player).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Synchronizes inventory Seal effects for <paramref name="player"/>, re-sending icon packets on map change or when <paramref name="forceResend"/> is <c>true</c>.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="forceResend">When <c>true</c>, forces re-sending active Seal icon packets to the player's client.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal static async ValueTask SyncPlayerSealsAsync(Player player, bool forceResend = false)
    {
        if (!player.IsConnected || !player.IsAlive || player.SelectedCharacter is null || player.Inventory is null || player.Attributes is null)
        {
            return;
        }

        try
        {
            var hasSealItem = false;
            foreach (var invItem in player.Inventory.Items)
            {
                if (IsValidInventorySeal(invItem))
                {
                    hasSealItem = true;
                    break;
                }
            }

            if (!hasSealItem)
            {
                return;
            }

            var currentMapNumber = (int?)(player.CurrentMap?.Definition?.Number) ?? -1;
            var mapBox = LastSyncedMapNumbers.GetValue(player, static _ => new StrongBox<int>(-1));
            var mapChanged = currentMapNumber >= 0 && mapBox.Value != currentMapNumber;
            if (currentMapNumber >= 0)
            {
                mapBox.Value = currentMapNumber;
            }

            var appliedByUs = PluginAppliedEffects.GetOrCreateValue(player);
            foreach (var item in player.Inventory.Items.ToList())
            {
                if (!IsValidInventorySeal(item))
                {
                    continue;
                }

                await ActivateAndConsumeSealItemAsync(player, item, appliedByUs, forceResend || mapChanged).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Unexpected error activating inventory seal effect for {Player}.", player);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="item"/> is an active, non-expired inventory Seal item managed by this plugin.
    /// </summary>
    /// <param name="item">The inventory item.</param>
    /// <returns><c>true</c> if the item is a valid Seal item; otherwise <c>false</c>.</returns>
    internal static bool IsValidInventorySeal(Item item)
    {
        return item.Durability > 0
            && !item.IsExpired(DateTime.UtcNow)
            && item.Definition is { Group: 13, Number: 43 or 44 or 45 or 62 or 63 or 93 or 94 or 104 or 105 or 116, ConsumeEffect: not null };
    }

    /// <summary>
    /// Ensures a Seal buff from a time-limited inventory Seal is active immediately (e.g. if right-clicked) with full remaining duration.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="item">The timed Seal item in inventory.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal static async ValueTask EnsureTimedInventorySealActiveAsync(Player player, Item item)
    {
        if (player.Attributes is null || !IsValidInventorySeal(item))
        {
            return;
        }

        var appliedByUs = PluginAppliedEffects.GetOrCreateValue(player);
        await ActivateAndConsumeSealItemAsync(player, item, appliedByUs, forceResend: true).ConfigureAwait(false);
    }

    private static async ValueTask ActivateAndConsumeSealItemAsync(
        Player player,
        Item item,
        ConcurrentDictionary<byte, MagicEffect> appliedByUs,
        bool forceResend)
    {
        if (player.Inventory is null || item.Definition?.ConsumeEffect is not { } effectDef)
        {
            return;
        }

        var existingEffect = player.MagicEffectList.TryGetActiveEffectOfSubType(effectDef.SubType);
        if (existingEffect is not null && item.ExpiresAt is { } expiresAt)
        {
            var remaining = expiresAt - DateTime.UtcNow;
            if (existingEffect.TimeLeft >= remaining - TimeSpan.FromMinutes(2))
            {
                if (forceResend)
                {
                    await player.InvokeViewPlugInAsync<IActivateMagicEffectPlugIn>(p => p.ActivateMagicEffectAsync(existingEffect, player)).ConfigureAwait(false);
                }

                await RemoveConsumedSealItemAsync(player, item).ConfigureAwait(false);
                return;
            }
        }

        if (await ActivateOrRefreshSealEffectAsync(player, item, effectDef, appliedByUs).ConfigureAwait(false))
        {
            await RemoveConsumedSealItemAsync(player, item).ConfigureAwait(false);
        }
    }

    private static async ValueTask RemoveConsumedSealItemAsync(Player player, Item item)
    {
        if (player.Inventory is null)
        {
            return;
        }

        var slot = item.ItemSlot;
        await player.Inventory.RemoveItemAsync(item).ConfigureAwait(false);
        await player.InvokeViewPlugInAsync<IItemRemovedPlugIn>(p => p.RemoveItemAsync(slot)).ConfigureAwait(false);
        await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
    }

    private static async ValueTask<bool> ActivateOrRefreshSealEffectAsync(
        Player player,
        Item item,
        MagicEffectDefinition effectDef,
        ConcurrentDictionary<byte, MagicEffect> appliedByUs)
    {
        if (player.Attributes is null)
        {
            return false;
        }

        var boosts = effectDef.PowerUpDefinitions
            .Where(def => def.Boost is not null && def.TargetAttribute is not null)
            .Select(def => new MagicEffect.ElementWithTarget(player.Attributes.CreateElement(def), def.TargetAttribute!))
            .ToArray();

        if (boosts.Length == 0)
        {
            return false;
        }

        double durationSeconds;
        if (item.ExpiresAt is { } expiresAt)
        {
            durationSeconds = Math.Max(60.0, (expiresAt - DateTime.UtcNow).TotalSeconds);
        }
        else
        {
            durationSeconds = effectDef.Duration?.ConstantValue.Value is > 0
                ? effectDef.Duration.ConstantValue.Value
                : 1800.0;
        }

        var effect = new MagicEffect(TimeSpan.FromSeconds(durationSeconds), effectDef, boosts!);
        await player.MagicEffectList.AddEffectAsync(effect).ConfigureAwait(false);
        appliedByUs[effectDef.SubType] = effect;
        VeyloraReconnectStatePlugIn.CapturePlayerState(player);
        return true;
    }

    /// <inheritdoc />
    public void ForceStart()
    {
        this._schedule.ForceStart();
    }
}
