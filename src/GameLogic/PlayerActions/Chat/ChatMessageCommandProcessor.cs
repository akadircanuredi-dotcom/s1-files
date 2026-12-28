// <copyright file="ChatMessageCommandProcessor.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions.Chat;

using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

/// <summary>
/// A chat message processor which handles chat commands.
/// </summary>
public class ChatMessageCommandProcessor : IChatMessageProcessor
{
    /// <inheritdoc />
    public async ValueTask ProcessMessageAsync(Player sender, (string Message, string PlayerName) content)
    {
        var commandKey = content.Message.Split(' ').First();
        var commandHandler = sender.GameContext.PlugInManager.GetStrategy<IChatCommandPlugIn>(commandKey);
        if (commandHandler is null)
        {
            return;
        }

        if (sender.SelectedCharacter!.CharacterStatus < commandHandler.MinCharacterStatusRequirement)
        {
            sender.Logger.LogWarning($"{sender.Name} is trying to execute {commandKey} command without meeting the requirements");
            return;
        }

        // [VEYLORA-CUSTOM START: Audit log all GM chat commands]
        if (commandHandler.MinCharacterStatusRequirement >= CharacterStatus.GameMaster)
        {
            var sanitized = content.Message.Replace('\r', ' ').Replace('\n', ' ');
            if (sanitized.Length > 180)
            {
                sanitized = sanitized[..180];
            }

            MUnique.OpenMU.GameLogic.PlugIns.VeyloraGuardService.LogGmAuditEvent(sender, "GM_COMMAND", $"cmd={commandKey} args={sanitized}");
        }
        // [VEYLORA-CUSTOM END]

        await commandHandler.HandleCommandAsync(sender, content.Message).ConfigureAwait(false);
    }
}