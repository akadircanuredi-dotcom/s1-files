// <copyright file="VeyloraPartyLeaderChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles <c>/partyleader &lt;player&gt;</c> to transfer party leadership to another party member.
/// </summary>
[Guid("D1E4A7C2-8B93-4F65-91A2-4C8E7B2D5F06")]
[PlugIn]
[Display(Name = "Veylora Party Leader Command", Description = "Lets the party leader transfer leadership to another member in the same party.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraPartyLeaderChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/partyleader";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (player.Party is not { } party || party.PartyMaster != player)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => "[Party] Только лидер группы может передать лидерство.",
                "tr" => "[Party] Liderligi sadece parti lideri devredebilir.",
                _ => "[Party] Only the party leader can transfer leadership.",
            }).ConfigureAwait(false);
            return;
        }

        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => "[Party] Использование: /partyleader <ник>",
                "tr" => "[Party] Kullanim: /partyleader <oyuncu>",
                _ => "[Party] Usage: /partyleader <player>",
            }).ConfigureAwait(false);
            return;
        }

        var targetName = parts[1];
        var targetMember = party.PartyList.FirstOrDefault(m => string.Equals(m.Name, targetName, StringComparison.OrdinalIgnoreCase));
        if (targetMember is null || targetMember == player)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => $"[Party] Игрок '{targetName}' не найден в вашей группе.",
                "tr" => $"[Party] '{targetName}' partinizde bulunamadi.",
                _ => $"[Party] Player '{targetName}' was not found in your party.",
            }).ConfigureAwait(false);
            return;
        }

        var prevPassword = VeyloraPartySearchRegistry.TryGet(player.Name, out var listing) ? listing?.Password : null;
        if (!await party.ChangeMasterAsync(targetMember).ConfigureAwait(false))
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => "[Party] Не удалось передать лидерство (игрок должен быть в сети).",
                "tr" => "[Party] Liderlik devredilemedi (oyuncu cevrimici olmali).",
                _ => "[Party] Could not transfer leadership (target must be connected).",
            }).ConfigureAwait(false);
            return;
        }

        VeyloraPartySearchRegistry.Remove(player.Name);
        if (listing is not null && targetMember is Player newMasterPlayer)
        {
            VeyloraPartySearchRegistry.Register(party, newMasterPlayer, prevPassword);
        }

        await player.ShowBlueMessageAsync(lang switch
        {
            "ru" => $"[Party] Лидерство передано игроку {targetMember.Name}.",
            "tr" => $"[Party] Liderlik {targetMember.Name} oyuncusuna devredildi.",
            _ => $"[Party] Leadership transferred to {targetMember.Name}.",
        }).ConfigureAwait(false);
    }
}
