// <copyright file="ResetCharacterNpcPlugin.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Resets;

using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.Attributes; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands; // [VEYLORA-CUSTOM]
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Action to reset a character.
/// </summary>
[Guid("08953BE6-DABF-49CC-A500-FDB9DC2C4D80")]
[PlugIn]
[Display(Name = nameof(PlugInResources.ResetCharacterNpcPlugin_Name), Description = nameof(PlugInResources.ResetCharacterNpcPlugin_Description), ResourceType = typeof(PlugInResources))]
public class ResetCharacterNpcPlugin : NpcTalkPlugInBase
{
    /// <summary>
    /// The number of 'Leo the Helper', which is the default reset NPC.
    /// </summary>
    internal const short LeoTheHelperNumber = 371;

    /// <inheritdoc />
    public override short DefaultNpcNumber => LeoTheHelperNumber;

    /// <inheritdoc />
    protected override async ValueTask PlayerTalksToConfiguredNpcAsync(Player player, NonPlayerCharacter npc, NpcTalkEventArgs eventArgs)
    {
        eventArgs.HasBeenHandled = true;
        // [VEYLORA-CUSTOM START: Trigger Grand Reset automatically at 70 resets via Reset NPC]
        if (player.Attributes is { } attributes && (int)attributes[Stats.Resets] >= 70)
        {
            player.OpenedNpc = null;
            await player.PlayerState.TryAdvanceToAsync(PlayerState.EnteredWorld).ConfigureAwait(false);
            var grandReset = new VeyloraGrandResetChatCommandPlugIn();
            await grandReset.HandleCommandAsync(player, "/grandreset").ConfigureAwait(false);
            return;
        }
        // [VEYLORA-CUSTOM END]

        var resetAction = new ResetCharacterAction(player, npc);
        await resetAction.ResetCharacterAsync().ConfigureAwait(false);
    }
}