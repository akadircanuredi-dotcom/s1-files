// <copyright file="VeyloraBodyguardPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using System.ComponentModel;
using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.PlugIns.PeriodicTasks;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Integrates rented bodyguard ticks, login/logout DC handling, and PvP immunity into OpenMU.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Rented Bodyguard", Description = "Manages /rent bodyguard bots, timers, DC grace recovery, and PvP immunity.")]
[Guid("D7A2F491-3C8E-4A95-B81D-6E3F0B5A91C2")]
public sealed class VeyloraBodyguardPlugIn :
    IPeriodicTaskPlugIn,
    IPlayerStateChangedPlugIn,
    IPlayerAttackRestrictionPlugIn,
    ISupportCustomConfiguration<VeyloraBodyguardConfiguration>,
    ISupportDefaultCustomConfiguration
{
    private static readonly TimeSpan TaskInterval = TimeSpan.FromSeconds(5);
    private readonly PerServerSchedule _schedule = new();

    /// <summary>Gets or sets the plugin configuration (editable in AdminPanel).</summary>
    public VeyloraBodyguardConfiguration? Configuration { get; set; }

    /// <inheritdoc />
    public object CreateDefaultConfig() => new VeyloraBodyguardConfiguration();

    /// <inheritdoc />
    public void ForceStart() => this._schedule.ForceStart();

    /// <inheritdoc />
    public async ValueTask ExecuteTaskAsync(GameContext gameContext)
    {
        if (this.Configuration is { } cfg)
        {
            VeyloraBodyguardManager.Instance.Configuration = cfg;
        }

        if (!this._schedule.TryStartRun(gameContext, TaskInterval))
        {
            return;
        }

        await VeyloraBodyguardManager.Instance.OnPeriodicTickAsync(gameContext).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask PlayerStateChangedAsync(Player player, State previousState, State currentState)
    {
        if (player is IVeyloraBodyguard)
        {
            return;
        }

        if (this.Configuration is { } cfg)
        {
            VeyloraBodyguardManager.Instance.Configuration = cfg;
        }

        if (currentState == PlayerState.CharacterSelection || currentState.IsDisconnectedOrFinished())
        {
            await VeyloraBodyguardManager.Instance.HandleOwnerDisconnectedAsync(player).ConfigureAwait(false);
            return;
        }

        if (currentState == PlayerState.EnteredWorld && previousState != PlayerState.EnteredWorld)
        {
            var msg = await VeyloraBodyguardManager.Instance.ResumeRentalAsync(player, autoOnEnterWorld: true).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(msg))
            {
                await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(msg, MessageType.BlueNormal)).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public void CheckAttack(Player attacker, Player target, CancelEventArgs eventArgs)
    {
        // Bodyguards never engage in PvP and cannot be targeted/killed by other players.
        if (attacker is IVeyloraBodyguard || target is IVeyloraBodyguard)
        {
            eventArgs.Cancel = true;
        }
    }
}
