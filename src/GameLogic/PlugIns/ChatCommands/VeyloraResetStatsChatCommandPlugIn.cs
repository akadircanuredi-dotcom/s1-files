// <copyright file="VeyloraResetStatsChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlayerActions;
using MUnique.OpenMU.GameLogic.Views.Login;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles the <c>/resetstats</c> chat command to reset allocated stats back to base values and refund points.
/// </summary>
[Guid("E8B2F5C3-4D74-4A29-9C6F-1A2B3C4D5E03")]
[PlugIn]
[Display(Name = "Veylora Reset Stats Command", Description = "Resets allocated character stats back to base values and refunds points.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraResetStatsChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/resetstats";

    private static readonly AttributeDefinition[] ResettableStats =
    [
        Stats.BaseStrength,
        Stats.BaseAgility,
        Stats.BaseVitality,
        Stats.BaseEnergy,
        Stats.BaseLeadership,
    ];

    private readonly LogoutAction _logoutAction = new();

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.SelectedCharacter is not { } character || player.Attributes is null)
        {
            return;
        }

        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld || player.CurrentMiniGame is not null)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Veylora MU] Ticaret, NPC veya etkinlik sirasinda stat sifirlanamaz.",
                "ru" => "[Veylora MU] Нельзя сбросить статы во время торговли, диалога с NPC или ивента.",
                _ => "[Veylora MU] Cannot reset stats while trading, in an NPC dialog, or in an event.",
            }).ConfigureAwait(false);
            return;
        }

        var statDefs = character.CharacterClass?.StatAttributes;
        if (statDefs is null)
        {
            return;
        }

        var refunded = 0;
        foreach (var stat in ResettableStats)
        {
            var baseAttr = statDefs.FirstOrDefault(s => s.Attribute == stat);
            if (baseAttr is null)
            {
                continue;
            }

            var diff = (int)player.Attributes[stat] - (int)baseAttr.BaseValue;
            if (diff > 0)
            {
                player.Attributes[stat] = baseAttr.BaseValue;
                refunded += diff;
            }
        }

        if (refunded <= 0)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Veylora MU] Statlariniz zaten baslangic degerlerinde.",
                "ru" => "[Veylora MU] Ваши статы уже на базовых значениях.",
                _ => "[Veylora MU] Your stats are already at base values.",
            }).ConfigureAwait(false);
            return;
        }

        character.LevelUpPoints += refunded;
        await player.SaveProgressAsync().ConfigureAwait(false);

        await player.ShowBlueMessageAsync(lang switch
        {
            "tr" => $"[Veylora MU] Statlar sifirlandi! {refunded} puan iade edildi.",
            "ru" => $"[Veylora MU] Статы сброшены! Возвращено очков: {refunded}.",
            _ => $"[Veylora MU] Stats reset! Refunded {refunded} points.",
        }).ConfigureAwait(false);

        await this._logoutAction.LogoutAsync(player, LogoutType.BackToCharacterSelection).ConfigureAwait(false);
    }
}
