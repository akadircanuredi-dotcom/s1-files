// <copyright file="ApplyMagicEffectConsumeHandlerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions.ItemConsumeActions;

using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlugIns; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.GameLogic.Views; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.Interfaces; // [VEYLORA-CUSTOM]

/// <summary>
/// <see cref="IItemConsumeHandlerPlugIn"/> for <see cref="Item"/>s which have a defined <see cref="ItemDefinition.ConsumeEffect"/>.
/// </summary>
public class ApplyMagicEffectConsumeHandlerPlugIn : BaseConsumeHandlerPlugIn
{
    /// <inheritdoc />
    public override ItemIdentifier Key => new(0xFF, 0xFF);

    /// <inheritdoc />
    public override async ValueTask<bool> ConsumeItemAsync(Player player, Item item, Item? targetItem, FruitUsage fruitUsage)
    {
        if (item.Definition?.ConsumeEffect is not { } effectDefinition)
        {
            return false;
        }

        return await this.ConsumeItemCoreAsync(player, item, targetItem, fruitUsage, effectDefinition).ConfigureAwait(false);
    }

    /// <summary>
    /// Consumes the item at the specified slot with the specified effect and reduces its durability by one.
    /// If the durability has reached 0, the item is getting destroyed.
    /// If a target slot is specified, the consumption targets the item on this slot (e.g. upgrade of an item by a jewel).
    /// </summary>
    /// <param name="player">The player which is consuming.</param>
    /// <param name="item">The item which gets consumed.</param>
    /// <param name="targetItem">The item which is the target of the consumption (e.g. upgrade target of a jewel).</param>
    /// <param name="fruitUsage">In case the item is a fruit, this parameter defines how the fruit should be used.</param>
    /// <param name="effectDefinition">The effect definition.</param>
    /// <returns>
    /// The success of the consumption.
    /// </returns>
    protected async ValueTask<bool> ConsumeItemCoreAsync(Player player, Item item, Item? targetItem, FruitUsage fruitUsage, MagicEffectDefinition effectDefinition)
    {
        // [VEYLORA-CUSTOM START: Activate timed inventory seal directly in buff bar (#89)]
        if (item.IsTimeLimited() && !item.IsExpired(DateTime.UtcNow) && VeyloraInventorySealPlugIn.IsValidInventorySeal(item))
        {
            // Activate timed Seal directly in top buff bar and consume it from inventory (#89).
            await VeyloraInventorySealPlugIn.EnsureTimedInventorySealActiveAsync(player, item).ConfigureAwait(false);
            return true;
        }
        // [VEYLORA-CUSTOM END]

        if (!effectDefinition.PowerUpDefinitions.Any()
            || effectDefinition.Duration?.ConstantValue.Value is not { } durationInSeconds)
        {
            return false;
        }

        // [VEYLORA-CUSTOM START: Derive effect duration from item ExpiresAt]
        if (item.IsTimeLimited() && item.ExpiresAt is { } expiresAt)
        {
            durationInSeconds = (float)Math.Max(60.0, (expiresAt - DateTime.UtcNow).TotalSeconds);
        }
        // [VEYLORA-CUSTOM END]

        if (player.MagicEffectList.TryGetActiveEffectOfSubType(effectDefinition.SubType) is { } existingEffect)
        {
            await existingEffect.DisposeAsync().ConfigureAwait(false);
        }

        var boosts = effectDefinition.PowerUpDefinitions
            .Where(def => def.Boost is not null && def.TargetAttribute is not null)
            .Select(def => new MagicEffect.ElementWithTarget(player.Attributes!.CreateElement(def), def.TargetAttribute!))
            .ToArray();
        if (boosts.Length == 0)
        {
            return false;
        }

        if (!await base.ConsumeItemAsync(player, item, targetItem, fruitUsage).ConfigureAwait(false))
        {
            return false;
        }

        var effect = new MagicEffect(TimeSpan.FromSeconds(durationInSeconds), effectDefinition, boosts!);
        await player.MagicEffectList.AddEffectAsync(effect).ConfigureAwait(false);
        VeyloraReconnectStatePlugIn.CapturePlayerState(player); // [VEYLORA-CUSTOM: Persist active buff state]
        return true;
    }
}