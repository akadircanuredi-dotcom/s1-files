// <copyright file="OfflinePlayerManager.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Offline;

using System.Threading;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.MuHelper;
using MUnique.OpenMU.GameLogic.Views.Login;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Manages active <see cref="OfflinePlayer"/> sessions.
/// </summary>
public sealed class OfflinePlayerManager
{
    private static readonly TimeSpan NormalDailyLimit = TimeSpan.FromHours(6);
    private static readonly TimeSpan Vip1DailyLimit = TimeSpan.FromHours(12);
    private static readonly TimeSpan Vip2DailyLimit = TimeSpan.FromHours(24);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OfflinePlayer> _activePlayers =
        new(StringComparer.OrdinalIgnoreCase);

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
    /// Gets a snapshot of all currently active offline players.
    /// </summary>
    public IReadOnlyCollection<OfflinePlayer> OfflinePlayers
        => this._activePlayers.Values.ToList();

    /// <summary>
    /// Starts an offline player session by replacing the real player with a copy.
    /// </summary>
    /// <param name="realPlayer">The real player who typed the command.</param>
    /// <param name="loginName">The pre-validated account login name.</param>
    /// <returns><c>true</c> if the offline session was started successfully.</returns>
    public async ValueTask<bool> StartAsync(Player realPlayer, string loginName)
    {
        var characterName = realPlayer.SelectedCharacter?.Name;

        if (string.IsNullOrEmpty(characterName))
        {
            return false;
        }

        var (_, remaining) = await this.GetRemainingDailyTimeAsync(realPlayer, loginName).ConfigureAwait(false);
        if (remaining <= TimeSpan.Zero)
        {
            return false;
        }

        var sentinel = new OfflinePlayer(realPlayer.GameContext);

        // Pause any rented bodyguard before transitioning to /offlevel so they never farm simultaneously.
        await MUnique.OpenMU.GameLogic.PlugIns.Bodyguard.VeyloraBodyguardManager.Instance.HandleOwnerDisconnectedAsync(realPlayer).ConfigureAwait(false);

        // Atomically claim the slot to prevent racing during initialization.
        if (!this._activePlayers.TryAdd(loginName, sentinel))
        {
            await sentinel.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        if (!this.TryChargeInitialZenCost(realPlayer))
        {
            await this.RemoveAndDisposeAsync(loginName, sentinel).ConfigureAwait(false);
            return false;
        }

        try
        {
            await this.TransitionToOfflineAsync(realPlayer).ConfigureAwait(false);

            if (!await sentinel.InitializeAsync(loginName, characterName).ConfigureAwait(false))
            {
                await this.RemoveAndDisposeAsync(loginName, sentinel).ConfigureAwait(false);
                return false;
            }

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

            return true;
        }
        catch
        {
            await this.RemoveAndDisposeAsync(loginName, sentinel).ConfigureAwait(false);
            throw;
        }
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

    /// <summary>
    /// Stops and removes the offline session for the given account if one exists.
    /// </summary>
    /// <param name="loginName">The account login name.</param>
    public async ValueTask StopAsync(string loginName)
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

        if (!this._activePlayers.TryRemove(loginName, out var offlinePlayer))
        {
            // The session might have been started and stopped outside the manager (e.g. in tests).
            return;
        }

        try
        {
            await offlinePlayer.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            offlinePlayer.Logger.LogError(ex, "Error stopping offline player session for {0}.", loginName);
        }
        finally
        {
            await offlinePlayer.GameContext.RemovePlayerAsync(offlinePlayer).ConfigureAwait(false);
            await offlinePlayer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns whether an offline player session is currently active for <paramref name="loginName"/>.
    /// </summary>
    /// <param name="loginName">The account login name.</param>
    public bool IsActive(string loginName) => this._activePlayers.ContainsKey(loginName);

    /// <summary>
    /// Tries to get the active offline player for the given account login name.
    /// </summary>
    /// <param name="loginName">The account login name.</param>
    /// <param name="player">The offline player, if found.</param>
    /// <returns><c>true</c> if an active session exists; otherwise <c>false</c>.</returns>
    public bool TryGetPlayer(string loginName, out OfflinePlayer? player)
        => this._activePlayers.TryGetValue(loginName, out player);

    /// <summary>
    /// Adds an offline player session which was started outside of the manager.
    /// </summary>
    /// <param name="loginName">The account login name.</param>
    /// <param name="offlinePlayer">The offline player.</param>
    /// <returns><c>true</c> if the account had no active session yet.</returns>
    /// <remarks>
    /// For tests: a session which is started by <see cref="StartAsync"/> needs a player in the game,
    /// with its account and character loaded.
    /// </remarks>
    internal bool TryAdd(string loginName, OfflinePlayer offlinePlayer)
        => this._activePlayers.TryAdd(loginName, offlinePlayer);

    private async ValueTask TransitionToOfflineAsync(Player realPlayer)
    {
        await this.LogOffFromLoginServerAsync(realPlayer).ConfigureAwait(false);

        // Send a close-game packet so the client exits cleanly without auto-reconnecting.
        // DisconnectAsync will then fire PlayerDisconnected, which triggers
        // RemovePlayerAsync (player list cleanup) and OnPlayerDisconnectedAsync (dispose).
        await realPlayer.InvokeViewPlugInAsync<ILogoutPlugIn>(p => p.LogoutAsync(LogoutType.CloseGame)).ConfigureAwait(false);

        await realPlayer.DisconnectAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Calculates and deducts the initial Zen cost for starting an offline player session.
    /// The cost is based on the first MuHelper cost stage multiplied by the player's total level.
    /// </summary>
    /// <param name="player">The player to charge.</param>
    /// <returns><c>true</c> if the cost was successfully charged or no cost applies; otherwise <c>false</c>.</returns>
    private bool TryChargeInitialZenCost(Player player)
    {
        var initialCost = this.CalculateInitialZenCost(player);

        return initialCost <= 0 || player.TryRemoveMoney(initialCost);
    }

    /// <summary>
    /// Calculates the initial Zen cost for the given player based on the MuHelper configuration
    /// and the player's combined normal and master level.
    /// </summary>
    /// <param name="player">The player for whom to calculate the cost.</param>
    /// <returns>The Zen amount to charge; 0 if no cost applies.</returns>
    private int CalculateInitialZenCost(Player player)
    {
        var config = player.GameContext.FeaturePlugIns.GetPlugIn<MuHelperFeaturePlugIn>()?.Configuration
                     ?? new MuHelperConfiguration();

        var costPerStage = config.CostPerStage.FirstOrDefault();
        if (costPerStage <= 0)
        {
            return 0;
        }

        var totalLevel = player.Level + (int)(player.Attributes?[Stats.MasterLevel] ?? 0);

        return costPerStage * totalLevel;
    }

    /// <summary>
    /// Attempts to log the player off from the login server so the account slot is freed
    /// for reconnection while the ghost session is running. Failures are logged and swallowed
    /// because the offline session can still proceed without this step.
    /// </summary>
    /// <param name="player">The player being transitioned to offline.</param>
    private async ValueTask LogOffFromLoginServerAsync(Player player)
    {
        // The registration is released here, so that the following disconnect of the player doesn't log off again.
        if (player.GameContext is not IGameServerContext gsCtx
            || player.ReleaseLoginServerRegistration() is not { } loginName)
        {
            return;
        }

        try
        {
            await gsCtx.LoginServer.LogOffAsync(loginName, gsCtx.Id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogWarning(ex, "Could not log off from login server during offline player start.");
        }
    }

    /// <summary>
    /// Removes the sentinel entry from the active players dictionary and disposes the ghost.
    /// Used when startup fails before the ghost is fully initialized. The ghost is already part of the
    /// game context when the failure happened after <see cref="Player.SetSelectedCharacterAsync"/> was
    /// reached, and it is never disconnected on this path - the disposal takes it out of the player
    /// list (see <see cref="Player.DisposeAsyncCore"/>).
    /// </summary>
    /// <param name="loginName">The account login name.</param>
    /// <param name="sentinel">The ghost player to dispose.</param>
    private async ValueTask RemoveAndDisposeAsync(string loginName, OfflinePlayer sentinel)
    {
        this._activePlayers.TryRemove(loginName, out _);
        await sentinel.DisposeAsync().ConfigureAwait(false);
    }
}