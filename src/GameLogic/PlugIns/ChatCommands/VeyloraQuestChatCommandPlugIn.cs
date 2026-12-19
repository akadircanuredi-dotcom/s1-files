// <copyright file="VeyloraQuestChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Accepts, displays progress for, or turns in the player's current Quest Master task via <c>/quest</c>.
/// </summary>
[Guid("B9E5F123-7D49-4A26-8C32-6F4D9B2E1372")]
[PlugIn]
[Display(Name = "Veylora Quest Status Command", Description = "Accepts, tracks, and claims Quest Master tasks via /quest.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraQuestChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/quest";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public ValueTask HandleCommandAsync(Player player, string command)
    {
        return VeyloraQuestNpcPlugIn.InteractWithQuestMasterAsync(player);
    }
}
