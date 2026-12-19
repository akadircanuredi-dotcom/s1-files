// <copyright file="VeyloraVipBonusPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Applies Silver/Gold VIP EXP and Chaos Machine crafting bonuses from <c>data."AccountVip"</c>.
/// </summary>
[PlugIn]
[Display(Name = "Veylora VIP Bonus", Description = "Applies Silver/Gold VIP EXP and Chaos Machine crafting bonuses from data.AccountVip.")]
[Guid("A4E9C2D1-7B34-4F88-9E12-5C6D8A1B3F04")]
public class VeyloraVipBonusPlugIn : IPlayerStateChangedPlugIn
{
    private static readonly ConditionalWeakTable<Player, VipBonusState> AppliedBonuses = new();

    /// <summary>
    /// Gets or sets an optional callback that returns the active <c>VipType</c> for an account ID, or <c>null</c> if none.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<string?>>? VipTierProvider { get; set; }

    /// <inheritdoc />
    public async ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (currentState == PlayerState.CharacterSelection || currentState.IsDisconnectedOrFinished())
        {
            RemoveExistingBonuses(player);
            return;
        }

        if (currentState != PlayerState.EnteredWorld || AppliedBonuses.TryGetValue(player, out _))
        {
            return;
        }

        if (VipTierProvider is null || player.IsTemplatePlayer || player.Account is null || player.Attributes is null)
        {
            return;
        }

        string? vipType;
        try
        {
            vipType = await VipTierProvider(player.Account.GetId(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed to query VIP tier for player {Player}.", player);
            return;
        }

        if (string.IsNullOrWhiteSpace(vipType))
        {
            return;
        }

        var tier = vipType.Trim().ToLowerInvariant();
        var (vipLevel, expMult, craftBonus, label) = tier switch
        {
            "gold" => (2f, 1.40f, 10f, "GOLD VIP"),
            "silver" or "vip" => (1f, 1.20f, 5f, "SILVER VIP"),
            _ => (0f, 0f, 0f, string.Empty),
        };

        if (vipLevel <= 0f
            || player.PlayerState.CurrentState != PlayerState.EnteredWorld
            || player.Attributes is null)
        {
            return;
        }

        RemoveExistingBonuses(player);

        var state = new VipBonusState(
            new SimpleElement(vipLevel, AggregateType.AddRaw),
            new SimpleElement(expMult, AggregateType.Multiplicate),
            new SimpleElement(craftBonus, AggregateType.AddRaw));

        player.Attributes.AddElement(state.VipElement, Stats.IsVip);
        player.Attributes.AddElement(state.ExpElement, Stats.ExperienceRate);
        player.Attributes.AddElement(state.ExpElement, Stats.MasterExperienceRate);
        player.Attributes.AddElement(state.CraftElement, Stats.CraftingBonusPercentage);
        AppliedBonuses.AddOrUpdate(player, state);

        var expPct = (int)MathF.Round((expMult - 1f) * 100f);
        var craftPct = (int)MathF.Round(craftBonus);
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var msg = lang switch
        {
            "tr" => $"[{label}] Aktif! (+%{expPct} EXP, +%{craftPct} Chaos Machine)",
            "es" => $"[{label}] Activo! (+{expPct}% EXP, +{craftPct}% Chaos Machine)",
            "pt" => $"[{label}] Ativo! (+{expPct}% EXP, +{craftPct}% Chaos Machine)",
            "ru" => $"[{label}] Активен! (+{expPct}% EXP, +{craftPct}% Chaos Machine)",
            _ => $"[{label}] Active! (+{expPct}% EXP, +{craftPct}% Chaos Machine)",
        };

        await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(msg, MessageType.BlueNormal)).ConfigureAwait(false);
    }

    private static void RemoveExistingBonuses(Player player)
    {
        if (!AppliedBonuses.TryGetValue(player, out var existing))
        {
            return;
        }

        if (player.Attributes is { } attributes)
        {
            attributes.RemoveElement(existing.VipElement, Stats.IsVip);
            attributes.RemoveElement(existing.ExpElement, Stats.ExperienceRate);
            attributes.RemoveElement(existing.ExpElement, Stats.MasterExperienceRate);
            attributes.RemoveElement(existing.CraftElement, Stats.CraftingBonusPercentage);
        }

        AppliedBonuses.Remove(player);
    }

    private sealed record VipBonusState(
        SimpleElement VipElement,
        SimpleElement ExpElement,
        SimpleElement CraftElement);
}
