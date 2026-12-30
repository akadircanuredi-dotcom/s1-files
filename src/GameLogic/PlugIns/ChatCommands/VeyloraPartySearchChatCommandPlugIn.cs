// <copyright file="VeyloraPartySearchChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles <c>/partysearch</c> to list open parties.
/// </summary>
[Guid("F2C4A9D3-6E92-4B38-8D43-2C3E4F5A6B04")]
[PlugIn]
[Display(Name = "Veylora PartySearch Command", Description = "Lists active parties looking for members.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraPartySearchChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/partysearch";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var listings = VeyloraPartySearchRegistry.GetActiveListings();
        if (listings.Count == 0)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Su anda acik parti ilani yok. Acmak icin: /setparty [sifre]",
                "ru" => "[Party Search] Сейчас нет открытых групп. Создать: /setparty [пароль]",
                "es" => "[Party Search] No hay grupos abiertos. Crea uno con: /setparty [clave]",
                "pt" => "[Party Search] Nenhuma party aberta agora. Crie com: /setparty [senha]",
                _ => "[Party Search] No open parties right now. Create one with: /setparty [password]",
            }).ConfigureAwait(false);
            return;
        }

        await player.ShowBlueMessageAsync(lang switch
        {
            "tr" => $"[Party Search] Aktif Partiler ({listings.Count}):",
            "ru" => $"[Party Search] Активные группы ({listings.Count}):",
            "es" => $"[Party Search] Grupos Activos ({listings.Count}):",
            "pt" => $"[Party Search] Partys Ativas ({listings.Count}):",
            _ => $"[Party Search] Active Parties ({listings.Count}):",
        }).ConfigureAwait(false);
        foreach (var item in listings.Take(10))
        {
            var activeMaster = (item.Party.PartyMaster as Player) ?? item.Master;
            var mapName = activeMaster.CurrentMap?.Definition.Name.GetTranslation(player.Culture) ?? "Unknown";
            var lockTag = item.Password is null
                ? lang switch
                {
                    "tr" => "Acik",
                    "ru" => "Открыта",
                    "es" => "Abierto",
                    "pt" => "Aberta",
                    _ => "Open",
                }
                : lang switch
                {
                    "tr" => "Sifreli",
                    "ru" => "С паролем",
                    "es" => "Con clave",
                    "pt" => "Com senha",
                    _ => "Password",
                };
            await player.ShowBlueMessageAsync(
                $"- {item.Master.Name} ({item.Party.PartyList.Count}/{item.Party.MaxPartySize}) | {mapName} | {lockTag} -> /joinparty {item.Master.Name}").ConfigureAwait(false);
        }
    }
}
