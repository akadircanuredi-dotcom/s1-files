// <copyright file="PartyRequestAction.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions.Party;

using System.ComponentModel;
using MUnique.OpenMU.GameLogic.Attributes; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.GameLogic.MuHelper;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.GameLogic.Views.Party;

/// <summary>
/// The party request action.
/// </summary>
public class PartyRequestAction
{
    /// <summary>
    /// Handles the party request from the <paramref name="player"/> to <paramref name="toRequest"/>.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="toRequest">The player which receives the request.</param>
    public async ValueTask HandlePartyRequestAsync(Player player, Player toRequest)
    {
        if (player.CurrentMiniGame?.Definition.AllowParty is false)
        {
            await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.PartyNotPossibleDuringEvent)).ConfigureAwait(false);
            return;
        }

        if (await IsPartyDeniedAsync(player, toRequest).ConfigureAwait(false))
        {
            return;
        }

        // [VEYLORA-CUSTOM START: Respect /re off mode]
        if (VeyloraRequestModeChatCommandPlugIn.GetMode(toRequest) == VeyloraRequestMode.Off)
        {
            await player.ShowBlueMessageAsync($"{toRequest.Name}: /re off").ConfigureAwait(false);
            return;
        }
        // [VEYLORA-CUSTOM END]

        if (toRequest.Party != null || toRequest.LastPartyRequester != null)
        {
            if (await TryAutoAcceptIntoExistingPartyAsync(player, toRequest).ConfigureAwait(false))
            {
                return;
            }

            await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.PlayerIsAlreadyInParty), toRequest.Name).ConfigureAwait(false);
            return;
        }

        if (player.Party != null && !Equals(player.Party.PartyMaster, player))
        {
            await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.YouAreNotPartyMaster)).ConfigureAwait(false);
            return;
        }

        if (toRequest is Offline.OfflinePlayer)
        {
            if (await PartyRequestHandler.TryAutoAcceptPartyRequestAsync(toRequest, player).ConfigureAwait(false))
            {
                return;
            }

            // [VEYLORA-CUSTOM START: Allow /re auto to accept party requests while in /offlevel]
            if (VeyloraRequestModeChatCommandPlugIn.GetMode(toRequest) == VeyloraRequestMode.Auto
                && toRequest.Party is null
                && toRequest.LastPartyRequester is null)
            {
                bool accepted;
                if (player.Party != null)
                {
                    accepted = await player.Party.AddAsync(toRequest).ConfigureAwait(false);
                }
                else
                {
                    var party = toRequest.GameContext.PartyManager.CreateParty();
                    accepted = await party.AddAsync(player).ConfigureAwait(false)
                        && await party.AddAsync(toRequest).ConfigureAwait(false);
                }

                if (accepted)
                {
                    return;
                }
            }
            // [VEYLORA-CUSTOM END]

            await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.PlayerIsAlreadyInParty), toRequest.Name).ConfigureAwait(false);
            return;
        }

        PartyInvitation invitation;
        await using (var context = await toRequest.PlayerState.TryBeginAdvanceToAsync(
            PlayerState.PartyRequest,
            () => player.IsAlive
                && toRequest.IsAlive
                && !player.IsInteractionBlocked
                && !toRequest.IsInteractionBlocked
                && !ReferenceEquals(player, toRequest)
                && toRequest.Party is null
                && toRequest.LastPartyRequester is null).ConfigureAwait(false))
        {
            if (!context.Allowed)
            {
                return;
            }

            invitation = toRequest.BeginPartyInvitation(player);
        }

        await SendPartyRequestAsync(invitation).ConfigureAwait(false);

        if (!player.IsAlive || !toRequest.IsAlive)
        {
            await invitation.ClearIfCurrentAsync().ConfigureAwait(false);
            return;
        }

        await player.ShowLocalizedBlueMessageAsync(nameof(PlayerMessage.RequestedPlayerForParty), toRequest.Name).ConfigureAwait(false);
    }

    /// <summary>
    /// Determines whether a <see cref="IPartyRequestingPlugIn"/> denies the party between the players.
    /// </summary>
    /// <param name="requester">The player which requested the party.</param>
    /// <param name="target">The requested player.</param>
    /// <returns><c>true</c>, if the party is denied; otherwise, <c>false</c>.</returns>
    internal static async ValueTask<bool> IsPartyDeniedAsync(Player requester, Player target)
    {
        // [VEYLORA-CUSTOM START: Enforce max 100 level difference in party (#66)]
        if (requester.SelectedCharacter != null && target.SelectedCharacter != null
            && requester.Attributes is { } reqAttrs && target.Attributes is { } tgtAttrs)
        {
            var reqLevel = (int)reqAttrs[Stats.Level];
            var tgtLevel = (int)tgtAttrs[Stats.Level];
            if (Math.Abs(reqLevel - tgtLevel) > 100)
            {
                await requester.ShowBlueMessageAsync($"Party level difference cannot exceed 100 levels (Lv.{reqLevel} vs Lv.{tgtLevel}).").ConfigureAwait(false);
                return true;
            }

            if (target.Party is { } targetParty)
            {
                foreach (var member in targetParty.PartyList.OfType<Player>())
                {
                    if (member.Attributes is { } memAttrs && Math.Abs(reqLevel - (int)memAttrs[Stats.Level]) > 100)
                    {
                        var memLevel = (int)memAttrs[Stats.Level];
                        await requester.ShowBlueMessageAsync($"Party level difference cannot exceed 100 levels (Lv.{reqLevel} vs {member.Name} Lv.{memLevel}).").ConfigureAwait(false);
                        return true;
                    }
                }
            }
        }
        // [VEYLORA-CUSTOM END]

        if (requester.GameContext.PlugInManager.GetPlugInPoint<IPartyRequestingPlugIn>() is not { } plugInPoint)
        {
            return false;
        }

        var eventArgs = new CancelEventArgs();
        await plugInPoint.PartyRequestingAsync(requester, target, eventArgs).ConfigureAwait(false);
        return eventArgs.Cancel;
    }

    private static async ValueTask SendPartyRequestAsync(PartyInvitation invitation)
    {
        if (!invitation.IsCurrent)
        {
            return;
        }

        // [VEYLORA-CUSTOM START: Respect /re auto mode]
        if (VeyloraRequestModeChatCommandPlugIn.GetMode(invitation.Recipient) == VeyloraRequestMode.Auto)
        {
            await new PartyResponseAction().HandleResponseAsync(invitation.Recipient, true).ConfigureAwait(false);
            return;
        }
        // [VEYLORA-CUSTOM END]

        if (await PartyRequestHandler.TryAutoAcceptPartyRequestAsync(invitation.Recipient, invitation.Requester).ConfigureAwait(false))
        {
            return;
        }

        await invitation.TryPresentAsync(() => invitation.Recipient.InvokeViewPlugInAsync<IShowPartyRequestPlugIn>(
            p => p.ShowPartyRequestAsync(invitation.Requester))).ConfigureAwait(false);
    }

    /// <summary>
    /// Tries to auto-accept a request to a player who is already in a party, e.g. a server-side bot
    /// or an offline party master. A bot member leaves its party for a living player.
    /// </summary>
    private static async ValueTask<bool> TryAutoAcceptIntoExistingPartyAsync(Player requester, Player target)
    {
        var isBot = target.Account?.IsBot == true;
        if (target.Party is null || (!isBot && !Equals(target.Party.PartyMaster, target)))
        {
            return false;
        }

        if (await PartyRequestHandler.TryAutoAcceptPartyRequestAsync(target, requester).ConfigureAwait(false))
        {
            return true;
        }

        // [VEYLORA-CUSTOM START: Also auto-accept party join when target has /re auto]
        return requester.Party is null
            && VeyloraRequestModeChatCommandPlugIn.GetMode(target) == VeyloraRequestMode.Auto
            && await target.Party.AddAsync(requester).ConfigureAwait(false);
        // [VEYLORA-CUSTOM END]
    }
}