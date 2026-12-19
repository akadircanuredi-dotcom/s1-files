// <copyright file="VeyloraDynamicExpPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Applies reset-based Dynamic EXP scaling and Top-10 Catch-Up EXP bonuses for non-bot players.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Dynamic EXP & Catch-Up", Description = "Scales EXP smoothly by reset count and grants automatic Catch-Up EXP to newer players behind the Top-10 average.")]
[Guid("E1A4B7C2-8D31-4F90-9A15-6B2C3D4E5F10")]
public class VeyloraDynamicExpPlugIn : IPlayerStateChangedPlugIn
{
    private static readonly ConditionalWeakTable<Player, DynamicExpState> AppliedBonuses = new();
    private static readonly SemaphoreSlim CacheLock = new(1, 1);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

    private static double _cachedTopTenAvg;
    private static DateTime _cacheExpiresAtUtc = DateTime.MinValue;

    /// <summary>
    /// Gets or sets a value indicating whether Dynamic EXP &amp; Catch-Up is enabled.
    /// </summary>
    public static bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional DB callback returning the Top-10 players' average reset count.
    /// </summary>
    public static Func<CancellationToken, Task<double>>? TopTenAverageResetsProvider { get; set; }

    /// <summary>
    /// Gets or sets an optional callback returning a character's Grand Reset count.
    /// Falls back to <see cref="OfflinePlayerManager.GrandResetCountProvider"/> if unset.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<int>>? GrandResetCountProvider { get; set; }

    /// <summary>
    /// Clears the cached Top-10 average reset count.
    /// </summary>
    public static void InvalidateTopTenCache()
    {
        _cacheExpiresAtUtc = DateTime.MinValue;
        _cachedTopTenAvg = 0d;
    }

    /// <summary>
    /// Computes Dynamic EXP and Catch-Up multipliers cleanly from reset stats.
    /// </summary>
    /// <param name="resets">The character's current reset count.</param>
    /// <param name="grandResets">The character's current Grand Reset count.</param>
    /// <param name="topTenAverageResets">The server's Top-10 average reset count.</param>
    /// <returns>The breakdown of dynamic and catch-up EXP multipliers.</returns>
    public static ExpRateBreakdown Calculate(int resets, int grandResets, double topTenAverageResets)
    {
        var safeResets = Math.Max(0, resets);
        var safeGrandResets = Math.Max(0, grandResets);
        var safeTopAvg = Math.Max(0d, topTenAverageResets);

        var (dynamicPct, dynamicMult) = safeResets switch
        {
            <= 10 => (100, 1.00f),
            <= 25 => (85, 0.85f),
            <= 45 => (70, 0.70f),
            <= 60 => (55, 0.55f),
            _ => (45, 0.45f),
        };

        var catchUpPct = 0;
        if (safeGrandResets == 0 && safeTopAvg >= 10.0)
        {
            var gap = safeTopAvg - safeResets;
            if (gap >= 5.0)
            {
                catchUpPct = Math.Min(100, (int)Math.Floor(gap) * 5);
            }
        }

        var catchUpMult = 1.0f + (catchUpPct / 100.0f);
        var totalMult = dynamicMult * catchUpMult;
        return new ExpRateBreakdown(safeResets, safeGrandResets, safeTopAvg, dynamicPct, dynamicMult, catchUpPct, catchUpMult, totalMult);
    }

    /// <summary>
    /// Queries the cached Top-10 average reset count from <see cref="TopTenAverageResetsProvider"/>.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The average reset count among the Top 10 characters.</returns>
    public static async Task<double> GetTopTenAverageResetsAsync(CancellationToken cancellationToken = default)
    {
        if (TopTenAverageResetsProvider is not { } provider)
        {
            return 0d;
        }

        var now = DateTime.UtcNow;
        if (now < _cacheExpiresAtUtc)
        {
            return _cachedTopTenAvg;
        }

        await CacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow < _cacheExpiresAtUtc)
            {
                return _cachedTopTenAvg;
            }

            var avg = await provider(cancellationToken).ConfigureAwait(false);
            _cachedTopTenAvg = Math.Max(0d, avg);
            _cacheExpiresAtUtc = DateTime.UtcNow.Add(CacheDuration);
            return _cachedTopTenAvg;
        }
        finally
        {
            CacheLock.Release();
        }
    }

    /// <summary>
    /// Returns the live Dynamic EXP &amp; Catch-Up breakdown for a player without modifying attributes.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The breakdown, or <c>null</c> if the player is not eligible.</returns>
    public static async ValueTask<ExpRateBreakdown?> GetBreakdownForPlayerAsync(Player player, CancellationToken cancellationToken = default)
    {
        if (player.SelectedCharacter is not { } character || player.Attributes is null || player.Account is null || player.Account.IsBot)
        {
            return null;
        }

        var resets = (int)player.Attributes[Stats.Resets];
        var grandResets = 0;
        try
        {
            if (GrandResetCountProvider is { } customGrProvider)
            {
                grandResets = await customGrProvider(character.Id, cancellationToken).ConfigureAwait(false);
            }
            else if (OfflinePlayerManager.GrandResetCountProvider is { } offlineGrProvider)
            {
                grandResets = await offlineGrProvider(character.Id, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed to query Grand Resets for Dynamic EXP for {Player}.", player);
        }

        var topTenAvg = 0d;
        try
        {
            topTenAvg = await GetTopTenAverageResetsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed to query Top-10 average resets for Dynamic EXP for {Player}.", player);
        }

        return Calculate(resets, grandResets, topTenAvg);
    }

    /// <summary>
    /// Recomputes and applies the Dynamic EXP &amp; Catch-Up multiplier for an online player (e.g. on login or right after reset).
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="notify">Whether to notify the player in chat.</param>
    /// <param name="onlyNotifyIfChangedFromBase">If true, only sends chat notice when multiplier differs from 1.0x.</param>
    public static async ValueTask RefreshPlayerBonusAsync(Player player, bool notify = true, bool onlyNotifyIfChangedFromBase = false)
    {
        if (!IsEnabled)
        {
            RemoveExistingBonus(player);
            return;
        }

        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld
            || player.Account is null
            || player.Account.IsBot
            || player.SelectedCharacter is null
            || player.Attributes is null)
        {
            return;
        }

        var breakdownOpt = await GetBreakdownForPlayerAsync(player).ConfigureAwait(false);
        if (breakdownOpt is not { } breakdown)
        {
            return;
        }

        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld || player.Attributes is null)
        {
            return;
        }

        RemoveExistingBonus(player);

        var element = new SimpleElement(breakdown.TotalMultiplier, AggregateType.Multiplicate);
        player.Attributes.AddElement(element, Stats.ExperienceRate);
        player.Attributes.AddElement(element, Stats.MasterExperienceRate);
        AppliedBonuses.AddOrUpdate(player, new DynamicExpState(element));

        if (!notify)
        {
            return;
        }

        if (onlyNotifyIfChangedFromBase && MathF.Abs(breakdown.TotalMultiplier - 1.0f) < 0.001f)
        {
            return;
        }

        var msg = FormatStatusMessage(player, breakdown);
        await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(msg, MessageType.BlueNormal)).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes any applied Dynamic EXP element from the player's attributes.
    /// </summary>
    /// <param name="player">The player.</param>
    public static void RemoveExistingBonus(Player player)
    {
        if (!AppliedBonuses.TryGetValue(player, out var existing))
        {
            return;
        }

        if (player.Attributes is { } attributes)
        {
            attributes.RemoveElement(existing.ExpElement, Stats.ExperienceRate);
            attributes.RemoveElement(existing.ExpElement, Stats.MasterExperienceRate);
        }

        AppliedBonuses.Remove(player);
    }

    /// <inheritdoc />
    public async ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (currentState == PlayerState.CharacterSelection || currentState.IsDisconnectedOrFinished())
        {
            RemoveExistingBonus(player);
            return;
        }

        if (currentState != PlayerState.EnteredWorld || AppliedBonuses.TryGetValue(player, out _))
        {
            return;
        }

        await RefreshPlayerBonusAsync(player, notify: true, onlyNotifyIfChangedFromBase: true).ConfigureAwait(false);
    }

    private static string FormatStatusMessage(Player player, ExpRateBreakdown breakdown)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var effectivePct = (int)MathF.Round(breakdown.TotalMultiplier * 100f);
        var topAvgStr = breakdown.TopTenAverageResets.ToString("0.0", CultureInfo.InvariantCulture);

        if (breakdown.CatchUpBonusPercent > 0)
        {
            return lang switch
            {
                "tr" => $"[Dynamic EXP] RR:{breakdown.Resets} (%{breakdown.DynamicPercent}) + Yetisme:+%{breakdown.CatchUpBonusPercent} (Top10:{topAvgStr}) => Toplam %{effectivePct}",
                "es" => $"[EXP Dinamica] RR:{breakdown.Resets} ({breakdown.DynamicPercent}%) + Alcance:+{breakdown.CatchUpBonusPercent}% (Top10:{topAvgStr}) => Total {effectivePct}%",
                "pt" => $"[EXP Dinamica] RR:{breakdown.Resets} ({breakdown.DynamicPercent}%) + Alcance:+{breakdown.CatchUpBonusPercent}% (Top10:{topAvgStr}) => Total {effectivePct}%",
                "ru" => $"[Dynamic EXP] RR:{breakdown.Resets} ({breakdown.DynamicPercent}%) + Догон:+{breakdown.CatchUpBonusPercent}% (Top10:{topAvgStr}) => Итого {effectivePct}%",
                _ => $"[Dynamic EXP] RR:{breakdown.Resets} ({breakdown.DynamicPercent}%) + Catch-Up:+{breakdown.CatchUpBonusPercent}% (Top10:{topAvgStr}) => Total {effectivePct}%",
            };
        }

        return lang switch
        {
            "tr" => $"[Dynamic EXP] RR:{breakdown.Resets} => Oran: %{effectivePct} (Top10 ort: {topAvgStr})",
            "es" => $"[EXP Dinamica] RR:{breakdown.Resets} => Tasa: {effectivePct}% (Top10 prom: {topAvgStr})",
            "pt" => $"[EXP Dinamica] RR:{breakdown.Resets} => Taxa: {effectivePct}% (Top10 med: {topAvgStr})",
            "ru" => $"[Dynamic EXP] RR:{breakdown.Resets} => Рейт: {effectivePct}% (Топ10 ср: {topAvgStr})",
            _ => $"[Dynamic EXP] RR:{breakdown.Resets} => Rate: {effectivePct}% (Top10 avg: {topAvgStr})",
        };
    }

    /// <summary>
    /// Represents the computed Dynamic EXP and Catch-Up breakdown for a character.
    /// </summary>
    public readonly record struct ExpRateBreakdown(
        int Resets,
        int GrandResets,
        double TopTenAverageResets,
        int DynamicPercent,
        float DynamicMultiplier,
        int CatchUpBonusPercent,
        float CatchUpMultiplier,
        float TotalMultiplier);

    private sealed record DynamicExpState(SimpleElement ExpElement);
}
