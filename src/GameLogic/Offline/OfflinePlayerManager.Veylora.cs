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
    /// Persistent <c>/offlevel</c> session record used to restore offline leveling characters after server restarts.
    /// </summary>
    public readonly record struct PersistedOfflevelSession(
        string LoginName,
        string CharacterName,
        int ServerId,
        DateTime ExpiresAtUtc,
        string? PartyNote,
        string? PartyPassword);

    /// <summary>
    /// Gets or sets an optional callback that persists an active <c>/offlevel</c> session to PostgreSQL.
    /// </summary>
    public static Func<PersistedOfflevelSession, CancellationToken, Task>? OfflevelSessionSaver { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that removes a stopped/expired <c>/offlevel</c> session from PostgreSQL.
    /// </summary>
    public static Func<string, CancellationToken, Task>? OfflevelSessionRemover { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that loads non-expired <c>/offlevel</c> sessions for a game server ID.
    /// </summary>
    public static Func<int, CancellationToken, Task<IReadOnlyList<PersistedOfflevelSession>>>? OfflevelSessionsLoader { get; set; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> RestoreScheduledServers = new();

    /// <summary>
    /// Schedules a single delayed auto-restore of persisted <c>/offlevel</c> sessions for the given game server context.
    /// </summary>
    public static void NotifyGameContextReady(IGameContext gameContext, int serverId)
    {
        if (OfflevelSessionsLoader is null || !RestoreScheduledServers.TryAdd(serverId, 1))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
                await gameContext.OfflinePlayerManager.RestorePersistedSessionsAsync(gameContext, serverId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                gameContext.LoggerFactory.CreateLogger<OfflinePlayerManager>()
                    .LogWarning(ex, "Unexpected error while auto-restoring /offlevel sessions for server {ServerId}.", serverId);
            }
        });
    }

    /// <summary>
    /// Restores non-expired persisted <c>/offlevel</c> sessions for <paramref name="serverId"/>.
    /// </summary>
    public async Task RestorePersistedSessionsAsync(IGameContext gameContext, int serverId, CancellationToken cancellationToken = default)
    {
        if (OfflevelSessionsLoader is null)
        {
            return;
        }

        var logger = gameContext.LoggerFactory.CreateLogger<OfflinePlayerManager>();
        IReadOnlyList<PersistedOfflevelSession> sessions;
        try
        {
            sessions = await OfflevelSessionsLoader(serverId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load persisted /offlevel sessions for server {ServerId}.", serverId);
            return;
        }

        if (sessions.Count == 0)
        {
            return;
        }

        var restored = 0;
        foreach (var session in sessions)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var remaining = session.ExpiresAtUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                await this.RemovePersistedOfflevelSessionAsync(session.LoginName).ConfigureAwait(false);
                continue;
            }

            if (this._activePlayers.ContainsKey(session.LoginName)
                || gameContext.GetPlayerByCharacterName(session.CharacterName) is not null)
            {
                continue;
            }

            var sentinel = new OfflinePlayer(gameContext);
            if (!this._activePlayers.TryAdd(session.LoginName, sentinel))
            {
                await sentinel.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            try
            {
                if (!await sentinel.InitializeAsync(session.LoginName, session.CharacterName, startIntelligence: true).ConfigureAwait(false))
                {
                    await this.RemoveAndDisposeAsync(session.LoginName, sentinel).ConfigureAwait(false);
                    await this.RemovePersistedOfflevelSessionAsync(session.LoginName).ConfigureAwait(false);
                    continue;
                }

                if (session.PartyNote is not null || session.PartyPassword is not null)
                {
                    if (sentinel.Party is null)
                    {
                        var newParty = sentinel.GameContext.PartyManager.CreateParty();
                        await newParty.AddAsync(sentinel).ConfigureAwait(false);
                    }

                    if (sentinel.Party is not null)
                    {
                        MUnique.OpenMU.GameLogic.PlugIns.ChatCommands.VeyloraPartySearchRegistry.Register(
                            sentinel.Party,
                            sentinel,
                            session.PartyPassword);
                    }
                }

                this.StartVeyloraSessionExpiryTimer(session.LoginName, sentinel, remaining);
                restored++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to restore /offlevel session for {CharacterName} ({LoginName}).", session.CharacterName, session.LoginName);
                await this.RemoveAndDisposeAsync(session.LoginName, sentinel).ConfigureAwait(false);
            }
        }

        if (restored > 0)
        {
            logger.LogInformation("Auto-restored {Count} persisted /offlevel session(s) on server {ServerId}.", restored, serverId);
        }
    }

    private async ValueTask SavePersistedOfflevelSessionAsync(PersistedOfflevelSession session, ILogger logger)
    {
        if (OfflevelSessionSaver is null)
        {
            return;
        }

        try
        {
            await OfflevelSessionSaver(session, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist /offlevel session for {LoginName}.", session.LoginName);
        }
    }

    private async ValueTask RemovePersistedOfflevelSessionAsync(string loginName)
    {
        if (OfflevelSessionRemover is null)
        {
            return;
        }

        try
        {
            await OfflevelSessionRemover(loginName, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Swallow transient DB failure during cleanup.
        }
    }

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
