// <copyright file="SpeedHackViolationRecorder.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.DataModel.Configuration;

/// <summary>
/// Records speed hack warnings and applies the configured sanction.
/// </summary>
internal sealed class SpeedHackViolationRecorder
{
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="SpeedHackViolationRecorder"/> class.
    /// </summary>
    /// <param name="timeProvider">The time provider.</param>
    public SpeedHackViolationRecorder(TimeProvider timeProvider)
    {
        this._timeProvider = timeProvider;
    }

    /// <summary>
    /// Gets the warning count for the player.
    /// </summary>
    /// <param name="state">The player state.</param>
    /// <returns>The warning count.</returns>
    public int GetWarningCount(SpeedHackState state)
    {
        lock (state.Lock)
        {
            return state.AlertTimes.Count;
        }
    }

    /// <summary>
    /// Clears the alert debounce for the player.
    /// </summary>
    /// <param name="state">The player state.</param>
    public void ResetDebounce(SpeedHackState state)
    {
        lock (state.Lock)
        {
            state.LastAlertTimestamp = null;
        }
    }

    /// <summary>
    /// Records a warning and applies the configured sanction.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="state">The player state.</param>
    /// <param name="config">The configuration.</param>
    /// <param name="severity">The severity which was detected.</param>
    /// <returns>The task.</returns>
    public async ValueTask RecordAsync(Player player, SpeedHackState state, SpeedHackDetectConfiguration config, SpeedHackViolationSeverity severity)
    {
        var now = this._timeProvider.GetTimestamp();
        ViolationPolicy.Sanction sanction;
        int warningCount;
        lock (state.Lock)
        {
            // Isolated blips within the debounce window are dropped for every severity, so a
            // single burst can neither flood the log nor fill the warning history.
            var sinceLastAlert = state.LastAlertTimestamp is { } lastAlertTimestamp
                ? this._timeProvider.GetElapsedTime(lastAlertTimestamp, now)
                : TimeSpan.MaxValue;
            if (sinceLastAlert < TimeSpan.FromSeconds(config.AlertDebounceSeconds))
            {
                return;
            }

            state.LastAlertTimestamp = now;
            state.AlertTimes.Enqueue(now);

            while (state.AlertTimes.Count > 0
                   && this._timeProvider.GetElapsedTime(state.AlertTimes.Peek(), now) > TimeSpan.FromHours(config.WarningHistoryHours))
            {
                state.AlertTimes.Dequeue();
            }

            warningCount = state.AlertTimes.Count;
            player.Logger.LogWarning("Speedhack warning issued for player {0}. Total warnings in last hour: {1}", player.Name, warningCount);
            sanction = ViolationPolicy.DecideSanction(config, warningCount, CanPunish(player), player.Account is not null);
            if (sanction.BanAccount && player.Account is { } account)
            {
                player.Logger.LogError("Player {0} exceeded speedhack warning limit. Banning account {1} and disconnecting.", player.Name, account.LoginName);
                AccountBan.Set(account, AccountState.Banned, null, "Exceeded the limit of speedhack warnings.", nameof(SpeedHackViolationRecorder));
                VeyloraGuardService.LogSecurityEvent(player, "SPEEDHACK", "CRITICAL", $"Exceeded max warnings ({warningCount}); account banned.");
            }
            else if (sanction.DisconnectPlayer)
            {
                VeyloraGuardService.LogSecurityEvent(player, "SPEEDHACK", "HIGH", $"Exceeded max warnings ({warningCount}); disconnected.");
            }
            else if (sanction.WarnPlayer && warningCount >= 3)
            {
                VeyloraGuardService.LogSecurityEvent(player, "SPEEDHACK", "WARN", $"Speedhack warnings reached {warningCount}/{config.MaxWarnings}.");
            }
        }

        if (VeyloraPunishmentService.EnforceBans)
        {
            await VeyloraPunishmentService.ReportAsync(player, "SPEEDHACK", $"Speedhack warning {warningCount}/{config.MaxWarnings} (severity={severity}).").ConfigureAwait(false);
        }
        else
        {
            VeyloraPunishmentService.Evaluate(player.Account?.LoginName ?? ("ip:" + ((player as IHasIpAddress)?.IpAddress ?? "?")), "SPEEDHACK", this._timeProvider.GetUtcNow().UtcDateTime);
        }

        if (sanction.BanAccount)
        {
            await player.SaveProgressAsync().ConfigureAwait(false);
        }

        if (sanction.BanAccount || sanction.DisconnectPlayer)
        {
            await player.DisconnectAsync().ConfigureAwait(false);
        }
        else if (sanction.WarnPlayer)
        {
            await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.SpeedHackWarning)).ConfigureAwait(false);
        }
        else
        {
            // Do nothing if no actions are required.
        }
    }

    private static bool CanPunish(Player player) =>
        player.Account?.State is not (AccountState.Spectator or AccountState.GameMaster or AccountState.GameMasterInvisible)
        && player.SelectedCharacter?.CharacterStatus is not CharacterStatus.GameMaster;
}
