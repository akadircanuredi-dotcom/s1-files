// <copyright file="VeyloraResetQuestChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Resets the Game Master's Quest Master progression back to quest #1 via <c>/resetquest</c>.
/// </summary>
[Guid("C4F8A219-8E51-4B37-9D14-7A6E2C5F2372")]
[PlugIn]
[Display(Name = "Veylora GM Reset Quest Command", Description = "Resets the player's Quest Master progress back to stage #1 via /resetquest.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraResetQuestChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/resetquest";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc />
    public ValueTask HandleCommandAsync(Player player, string command)
    {
        return VeyloraQuestNpcPlugIn.ResetQuestProgressAsync(player);
    }
}
