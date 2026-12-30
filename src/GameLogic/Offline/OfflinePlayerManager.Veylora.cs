// <copyright file="OfflinePlayerManager.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Offline;

using System.Threading;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Veylora custom extensions for <see cref="OfflinePlayerManager"/> (VIP daily limits, timers, off-trade, and DB callbacks).
/// </summary>
public sealed partial class OfflinePlayerManager
{
    private static readonly TimeSpan NormalDailyLimit = TimeSpan.FromHours(10);
    private static readonly TimeSpan Vip1DailyLimit = TimeSpan.FromHours(15);
    private static readonly TimeSpan Vip2DailyLimit = TimeSpan.FromHours(30);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateOnly Day, TimeSpan Used)> _dailyUsage =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime StartedUtc, CancellationTokenSource Cts)> _sessionTimers =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets an optional callback that checks whether an account ID has active VIP membership.
    /// </summary>
    public static Func<Guid, CancellationToken, ValueTask<bool>>? VipAccountChecker { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that returns the active <c>VipType</c> (<c>"gold"</c>, <c>"silver"</c>, etc.) for an account ID.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<string?>>? VipTierProvider { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that increments and returns the character grand reset count.
    /// </summary>
    public static Func<Guid, CancellationToken, ValueTask<int>>? GrandResetRecorder { get; set; }

    /// <summary>
    /// Gets or sets an optional provider that returns the current Grand Reset count for a character.
    /// </summary>
    public static Func<Guid, CancellationToken, ValueTask<int>>? GrandResetCountProvider { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that loads a character's progressive quest state.
    /// </summary>
    public static Func<Guid, CancellationToken, ValueTask<(int QuestIndex, int CurrentKills, bool IsActive)>>? QuestProgressLoader { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that saves a character's progressive quest state.
    /// </summary>
    public static Func<Guid, int, int, bool, CancellationToken, ValueTask>? QuestProgressSaver { get; set; }

    /// <summary>
    /// Computes the player's VIP tier (<c>0</c>=Free, <c>1</c>=VIP1, <c>2</c>=VIP2), daily limit, and remaining <c>/offlevel</c> time today.
    /// </summary>
    public async ValueTask<(int VipTier, TimeSpan Limit, TimeSpan Remaining)> GetDailyLimitInfoAsync(Player player, string loginName)
    {
        var vipTier = 0;
        if (player.Account is { } acc)
        {
            if (VipTierProvider is not null)
            {
                try
                {
                    var tierStr = await VipTierProvider(acc.GetId(), CancellationToken.None).ConfigureAwait(false);
                    vipTier = tierStr?.Trim().ToLowerInvariant() switch
                    {
                        "gold" => 2,
                        "silver" or "vip" => 1,
                        _ => 0,
                    };
                }
                catch
                {
                    vipTier = 0;
                }
            }
            else if (VipAccountChecker is not null)
            {
                try
                {
                    if (await VipAccountChecker(acc.GetId(), CancellationToken.None).ConfigureAwait(false))
                    {
                        vipTier = 1;
                    }
                }
                catch
                {
                    vipTier = 0;
                }
            }
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
        var limit = vipTier switch
        {
            2 => Vip2DailyLimit,
            1 => Vip1DailyLimit,
            _ => NormalDailyLimit,
        };
        var used = this._dailyUsage.TryGetValue(loginName, out var entry) && entry.Day == today ? entry.Used : TimeSpan.Zero;
        var remaining = limit - used;
        return (vipTier, limit, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }

    /// <summary>
    /// Computes whether the player is VIP and how much daily <c>/offlevel</c> time remains today.
    /// </summary>
    public async ValueTask<(bool IsVip, TimeSpan Remaining)> GetRemainingDailyTimeAsync(Player player, string loginName)
    {
        var (vipTier, _, remaining) = await this.GetDailyLimitInfoAsync(player, loginName).ConfigureAwait(false);
        return (vipTier > 0, remaining);
    }

    /// <summary>
    /// Starts an offline personal store session without MU Helper combat or daily offlevel time consumption.
    /// </summary>
    public async ValueTask<bool> StartOffTradeAsync(Player realPlayer, string loginName)
    {
        var characterName = realPlayer.SelectedCharacter?.Name;
        var storeName = realPlayer.SelectedCharacter?.StoreName;
        if (string.IsNullOrEmpty(characterName) || string.IsNullOrWhiteSpace(storeName))
        {
            return false;
        }

        var sentinel = new OfflinePlayer(realPlayer.GameContext);
        if (!this._activePlayers.TryAdd(loginName, sentinel))
        {
            await sentinel.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        try
        {
            await this.TransitionToOfflineAsync(realPlayer).ConfigureAwait(false);

            if (!await sentinel.InitializeAsync(loginName, characterName, startIntelligence: false).ConfigureAwait(false))
            {
                await this.RemoveAndDisposeAsync(loginName, sentinel).ConfigureAwait(false);
                return false;
            }

            await new MUnique.OpenMU.GameLogic.PlayerActions.PlayerStore.OpenStoreAction().OpenStoreAsync(sentinel, storeName).ConfigureAwait(false);
            await sentinel.SaveProgressAsync().ConfigureAwait(false);
            return true;
        }
        catch
        {
            await this.RemoveAndDisposeAsync(loginName, sentinel).ConfigureAwait(false);
            throw;
        }
    }

    private void StartVeyloraSessionExpiryTimer(string loginName, Player realPlayer, TimeSpan remaining)
    {
        var cts = new CancellationTokenSource();
        var startedUtc = DateTime.UtcNow;
        this._sessionTimers[loginName] = (startedUtc, cts);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(remaining, cts.Token).ConfigureAwait(false);
                await this.StopAsync(loginName).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped early when player reconnected.
            }
            catch (Exception ex)
            {
                realPlayer.Logger.LogWarning(ex, "Unexpected error stopping expired offline session for {LoginName}.", loginName);
            }
        });
    }

    private async ValueTask StopVeyloraSessionTimerAsync(string loginName)
    {
        if (this._sessionTimers.TryRemove(loginName, out var timerInfo))
        {
            await timerInfo.Cts.CancelAsync().ConfigureAwait(false);
            timerInfo.Cts.Dispose();
            var elapsed = DateTime.UtcNow - timerInfo.StartedUtc;
            if (elapsed > TimeSpan.Zero)
            {
                var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3));
                this._dailyUsage.AddOrUpdate(
                    loginName,
                    _ => (today, elapsed),
                    (_, prev) => prev.Day == today ? (today, prev.Used + elapsed) : (today, elapsed));
            }
        }
    }
}
