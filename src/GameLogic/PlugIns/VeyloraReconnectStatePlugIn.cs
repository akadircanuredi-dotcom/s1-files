// <copyright file="VeyloraReconnectStatePlugIn.cs" company="MUnique">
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
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;
using MUnique.OpenMU.GameLogic.Views.World;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Preserves active timed buffs and MU Helper running state across disconnects and reconnects.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Reconnect Buff & Helper Restore", Description = "Preserves active timed buffs and MU Helper active state when reconnecting within 15 minutes.")]
[Guid("7F3E21B0-94D8-4C62-8A1F-3E5B9C7D1A45")]
public sealed class VeyloraReconnectStatePlugIn : IPlayerStateChangedPlugIn
{
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PersistentMuHelperWindow = TimeSpan.FromMinutes(30);
    private const short MuHelperActiveSentinelEffectNumber = 32767;
    private static readonly TimeSpan MinRemainingDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinPersistentDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxTrackedBuffDuration = TimeSpan.FromDays(365);
    private static readonly ConcurrentDictionary<Guid, SavedReconnectState> SavedStates = new();

    /// <summary>
    /// Gets or sets the database callback that persists unexpired active buffs for a character.
    /// </summary>
    public static Func<Guid, IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)>, CancellationToken, Task>? PersistentBuffSaver { get; set; }

    /// <summary>
    /// Gets or sets the database callback that loads unexpired active buffs for a character.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)>>>? PersistentBuffLoader { get; set; }

    /// <summary>
    /// Captures the player's active buffs and MU Helper state before world teardown clears them.
    /// </summary>
    /// <param name="player">The player being removed from the world.</param>
    public static void CapturePlayerState(Player player)
    {
        if (player is IVeyloraBodyguard || player.SelectedCharacter is not { } character || player.CurrentMap is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var wasMuHelperActive = (player.Attributes?[Stats.IsMuHelperActive] ?? 0) > 0;
        var capturedEffects = new List<SavedEffect>();

        foreach (var effect in player.MagicEffectList.GetActiveEffectsSnapshot())
        {
            if (effect.IsDisposed || effect.IsDisposing)
            {
                continue;
            }

            if (effect.Definition.Number <= 0 || effect.Definition.Number == 18)
            {
                continue;
            }

            if (effect.Duration > MaxTrackedBuffDuration || effect.TimeLeft <= MinRemainingDuration)
            {
                continue;
            }

            var isDebuff = effect.PowerUpElements.Any(p =>
                p.Target == Stats.IsIced
                || p.Target == Stats.IsFrozen
                || p.Target == Stats.IsPoisoned
                || p.Target == Stats.IsStunned
                || p.Target == Stats.IsInvisible);
            if (isDebuff)
            {
                continue;
            }

            var powerUps = effect.PowerUpElements
                .Select(p => new SavedPowerUp(p.Element.Value, p.Element.AggregateType, p.Target))
                .ToArray();
            capturedEffects.Add(new SavedEffect(effect.Definition, effect.TimeLeft, powerUps));
        }

        if (capturedEffects.Count == 0 && !wasMuHelperActive)
        {
            SavedStates.TryRemove(character.Id, out _);
        }
        else
        {
            SavedStates[character.Id] = new SavedReconnectState(now, wasMuHelperActive, capturedEffects);
        }

        if (PersistentBuffSaver is { } saver)
        {
            var persistentList = capturedEffects
                .Where(e => e.TimeLeft >= MinPersistentDuration)
                .Select(e => (e.Definition.Number, now.Add(e.TimeLeft)))
                .ToList();
            if (wasMuHelperActive)
            {
                persistentList.Add((MuHelperActiveSentinelEffectNumber, now.Add(PersistentMuHelperWindow)));
            }

            _ = PersistBuffsSafeAsync(saver, character.Id, persistentList, player);
        }
    }

    /// <inheritdoc />
    public async ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (currentState != PlayerState.EnteredWorld || previousState == PlayerState.EnteredWorld)
        {
            return;
        }

        if (player is IVeyloraBodyguard || player.SelectedCharacter is not { } character)
        {
            return;
        }

        var restoredEffectIds = new HashSet<short>();
        var restoreMuHelper = false;
        if (SavedStates.TryRemove(character.Id, out var state) && (DateTime.UtcNow - state.SavedAtUtc) <= ReconnectWindow)
        {
            var elapsed = DateTime.UtcNow - state.SavedAtUtc;
            foreach (var saved in state.Effects)
            {
                if (saved.Definition.Number == 18 || saved.PowerUps.Any(p => p.Target == Stats.IsInvisible))
                {
                    continue;
                }

                var remaining = saved.TimeLeft - elapsed;
                if (remaining <= MinRemainingDuration)
                {
                    continue;
                }

                if (player.MagicEffectList.ContainsEffect(saved.Definition.Number)
                    || (saved.Definition.SubType != 0 && player.MagicEffectList.TryGetActiveEffectOfSubType(saved.Definition.SubType) is not null))
                {
                    continue;
                }

                var elements = saved.PowerUps
                    .Select(p => new MagicEffect.ElementWithTarget(new SimpleElement(p.Value, p.AggregateType), p.Target))
                    .ToArray();
                var restored = new MagicEffect(remaining, saved.Definition, elements);
                await player.MagicEffectList.AddEffectAsync(restored).ConfigureAwait(false);
                restoredEffectIds.Add(saved.Definition.Number);
            }

            restoreMuHelper = state.WasMuHelperActive;
        }
        else if (PersistentBuffLoader is { } loader && player.Attributes is { } attributes)
        {
            IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)> persisted;
            try
            {
                persisted = await loader(character.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogDebug(ex, "Failed loading persistent buffs for {Player}.", player);
                persisted = [];
            }

            var nowUtc = DateTime.UtcNow;
            foreach (var (effectNumber, expiresAt) in persisted)
            {
                if (effectNumber == MuHelperActiveSentinelEffectNumber)
                {
                    if (expiresAt > nowUtc)
                    {
                        restoreMuHelper = true;
                    }

                    continue;
                }

                if (effectNumber == 18)
                {
                    continue;
                }

                var remaining = expiresAt - nowUtc;
                if (remaining <= MinRemainingDuration)
                {
                    continue;
                }

                var effectDef = player.GameContext.Configuration.MagicEffects.FirstOrDefault(e => e.Number == effectNumber);
                if (effectDef is null
                    || player.MagicEffectList.ContainsEffect(effectDef.Number)
                    || (effectDef.SubType != 0 && player.MagicEffectList.TryGetActiveEffectOfSubType(effectDef.SubType) is not null))
                {
                    continue;
                }

                var boosts = effectDef.PowerUpDefinitions
                    .Where(def => def.Boost is not null && def.TargetAttribute is not null)
                    .Select(def => new MagicEffect.ElementWithTarget(attributes.CreateElement(def), def.TargetAttribute!))
                    .ToArray();
                if (boosts.Length == 0)
                {
                    continue;
                }

                var restored = new MagicEffect(remaining, effectDef, boosts);
                await player.MagicEffectList.AddEffectAsync(restored).ConfigureAwait(false);
                restoredEffectIds.Add(effectDef.Number);
            }
        }

        if (restoredEffectIds.Count > 0 || restoreMuHelper)
        {
            _ = RestorePostLoadAsync(player, restoredEffectIds, restoreMuHelper);
        }
    }

    private static async Task PersistBuffsSafeAsync(
        Func<Guid, IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)>, CancellationToken, Task> saver,
        Guid characterId,
        IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)> buffs,
        Player player)
    {
        try
        {
            await saver(characterId, buffs, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed saving persistent buffs for {Player}.", player);
        }
    }

    /// <summary>
    /// Re-sends active buff effect packets/icons to the player's client (e.g. after map change/warp or slow reconnect load).
    /// </summary>
    /// <param name="player">The player.</param>
    public static async ValueTask ResendActiveBuffIconsAsync(Player player)
    {
        if (player is IVeyloraBodyguard || !player.IsConnected || player.SelectedCharacter is null)
        {
            return;
        }

        foreach (var effect in player.MagicEffectList.GetActiveEffectsSnapshot())
        {
            if (effect.IsDisposed || effect.IsDisposing || effect.Definition.Number <= 0)
            {
                continue;
            }

            await player.InvokeViewPlugInAsync<IActivateMagicEffectPlugIn>(p => p.ActivateMagicEffectAsync(effect, player)).ConfigureAwait(false);
        }
    }

    private static async Task RestorePostLoadAsync(Player player, HashSet<short> restoredEffectIds, bool restoreMuHelper)
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false);

            if (!player.IsConnected || player.PlayerState.CurrentState != PlayerState.EnteredWorld || player.SelectedCharacter is null)
            {
                return;
            }

            // Re-send buff icons once the client has finished loading the map scene.
            foreach (var effectId in restoredEffectIds)
            {
                if (player.MagicEffectList.TryGetEffect(effectId, out var activeEffect))
                {
                    await player.InvokeViewPlugInAsync<IActivateMagicEffectPlugIn>(p => p.ActivateMagicEffectAsync(activeEffect, player)).ConfigureAwait(false);
                }
            }

            if (restoreMuHelper
                && player.IsAlive
                && !player.IsAtSafezone()
                && (player.Attributes?[Stats.IsMuHelperActive] ?? 0) <= 0)
            {
                await player.MuHelper.TryStartAsync().ConfigureAwait(false);
            }

            await Task.Delay(2500).ConfigureAwait(false);
            if (!player.IsConnected || player.PlayerState.CurrentState != PlayerState.EnteredWorld || player.SelectedCharacter is null)
            {
                return;
            }

            await ResendActiveBuffIconsAsync(player).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed post-reconnect restore for {Player}.", player);
        }
    }

    private sealed record SavedPowerUp(float Value, AggregateType AggregateType, AttributeDefinition Target);

    private sealed record SavedEffect(MagicEffectDefinition Definition, TimeSpan TimeLeft, SavedPowerUp[] PowerUps);

    private sealed record SavedReconnectState(DateTime SavedAtUtc, bool WasMuHelperActive, List<SavedEffect> Effects);
}
