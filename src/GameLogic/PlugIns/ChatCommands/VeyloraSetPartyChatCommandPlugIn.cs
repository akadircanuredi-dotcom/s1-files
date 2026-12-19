// <copyright file="VeyloraSetPartyChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles <c>/setparty [password|off]</c> to advertise a party in <c>/partysearch</c>.
/// </summary>
[Guid("F1C3A8D2-5E91-4B37-8D42-1C2E3F4A5B03")]
[PlugIn]
[Display(Name = "Veylora SetParty Command", Description = "Registers or unregisters a party in the Party Search list.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraSetPartyChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/setparty";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase))
        {
            VeyloraPartySearchRegistry.Remove(player.Name);
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Partiniz arama listesinden kaldirildi.",
                "ru" => "[Party Search] Ваша группа удалена из списка поиска.",
                "es" => "[Party Search] Tu grupo fue eliminado de la lista.",
                "pt" => "[Party Search] Sua party foi removida da lista.",
                _ => "[Party Search] Your party has been removed from the search list.",
            }).ConfigureAwait(false);
            return;
        }

        if (player.Party is null)
        {
            var newParty = player.GameContext.PartyManager.CreateParty();
            await newParty.AddAsync(player).ConfigureAwait(false);
        }

        if (player.Party is not { } party || !ReferenceEquals(party.PartyMaster, player))
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Sadece Parti Lideri (Party Master) /setparty kullanabilir.",
                "ru" => "[Party Search] Только лидер группы (Party Master) может использовать /setparty.",
                "es" => "[Party Search] Solo el lider del grupo puede usar /setparty.",
                "pt" => "[Party Search] Apenas o lider da party pode usar /setparty.",
                _ => "[Party Search] Only the Party Master can use /setparty.",
            }).ConfigureAwait(false);
            return;
        }

        if (party.PartyList.Count >= party.MaxPartySize)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Partiniz zaten dolu (5/5).",
                "ru" => "[Party Search] Ваша группа уже заполнена (5/5).",
                "es" => "[Party Search] Tu grupo ya esta lleno (5/5).",
                "pt" => "[Party Search] Sua party ja esta cheia (5/5).",
                _ => "[Party Search] Your party is already full (5/5).",
            }).ConfigureAwait(false);
            return;
        }

        var password = string.IsNullOrEmpty(arg) ? null : arg;
        VeyloraPartySearchRegistry.Register(party, player, password);

        var status = password is null
            ? lang switch
            {
                "tr" => "Sifresiz (Acik)",
                "ru" => "Без пароля (Открыта)",
                "es" => "Sin clave (Abierto)",
                "pt" => "Sem senha (Aberta)",
                _ => "No password (Open)",
            }
            : lang switch
            {
                "tr" => $"Sifreli ({password})",
                "ru" => $"С паролем ({password})",
                "es" => $"Con clave ({password})",
                "pt" => $"Com senha ({password})",
                _ => $"Password ({password})",
            };
        await player.ShowBlueMessageAsync(lang switch
        {
            "tr" => $"[Party Search] Partiniz listeye eklendi! [{status}] -> /joinparty {player.Name}",
            "ru" => $"[Party Search] Группа добавлена в список! [{status}] -> /joinparty {player.Name}",
            "es" => $"[Party Search] Grupo publicado! [{status}] -> /joinparty {player.Name}",
            "pt" => $"[Party Search] Party publicada na lista! [{status}] -> /joinparty {player.Name}",
            _ => $"[Party Search] Party listed! [{status}] -> /joinparty {player.Name}",
        }).ConfigureAwait(false);
    }
}
