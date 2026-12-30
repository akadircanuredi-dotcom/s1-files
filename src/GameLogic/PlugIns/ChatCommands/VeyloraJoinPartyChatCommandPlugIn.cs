// <copyright file="VeyloraJoinPartyChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.PlayerActions.Party;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles <c>/joinparty &lt;master&gt; [password]</c> to join an advertised party.
/// </summary>
[Guid("F3C5A0D4-7E93-4B39-8D44-3C4E5F6A7B05")]
[PlugIn]
[Display(Name = "Veylora JoinParty Command", Description = "Joins a party listed in Party Search.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraJoinPartyChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/joinparty";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (player.Party is not null)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Zaten bir partidesiniz. Once mevcut partiden cikin.",
                "ru" => "[Party Search] Вы уже в группе. Сначала выйдите из текущей группы.",
                "es" => "[Party Search] Ya estas en un grupo. Sal de tu grupo actual primero.",
                "pt" => "[Party Search] Voce ja esta em uma party. Saia da atual primeiro.",
                _ => "[Party Search] You are already in a party. Leave your current party first.",
            }).ConfigureAwait(false);
            return;
        }

        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld || !player.IsAlive)
        {
            return;
        }

        if (player.CurrentMiniGame?.Definition.AllowParty is false)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Bu etkinlikte parti kurulamaz.",
                "ru" => "[Party Search] На этом ивенте нельзя создавать группу.",
                "es" => "[Party Search] No se puede formar grupo en este evento.",
                "pt" => "[Party Search] Nao e possivel formar party neste evento.",
                _ => "[Party Search] Parties are not allowed in this event.",
            }).ConfigureAwait(false);
            return;
        }

        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Kullanim: /joinparty <lider_adi> [sifre]",
                "ru" => "[Party Search] Использование: /joinparty <лидер> [пароль]",
                "es" => "[Party Search] Uso: /joinparty <lider> [clave]",
                "pt" => "[Party Search] Uso: /joinparty <lider> [senha]",
                _ => "[Party Search] Usage: /joinparty <leader> [password]",
            }).ConfigureAwait(false);
            return;
        }

        var masterName = parts[1].Trim();
        var password = parts.Length > 2 ? parts[2].Trim() : string.Empty;

        if (!VeyloraPartySearchRegistry.TryGet(masterName, out var listing) || listing is null)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => $"[Party Search] '{masterName}' icin aktif parti ilani bulunamadi.",
                "ru" => $"[Party Search] Активная группа для '{masterName}' не найдена.",
                "es" => $"[Party Search] No hay grupo activo para '{masterName}'.",
                "pt" => $"[Party Search] Nenhuma party ativa encontrada para '{masterName}'.",
                _ => $"[Party Search] No active party found for '{masterName}'.",
            }).ConfigureAwait(false);
            return;
        }

        if (listing.Password is not null && !string.Equals(listing.Password, password, StringComparison.Ordinal))
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Hatali parti sifresi!",
                "ru" => "[Party Search] Неверный пароль группы!",
                "es" => "[Party Search] Contrasena de grupo incorrecta!",
                "pt" => "[Party Search] Senha da party incorreta!",
                _ => "[Party Search] Wrong party password!",
            }).ConfigureAwait(false);
            return;
        }

        // [VEYLORA-CUSTOM START: Resolve live or /offlevel OfflinePlayer master (#68)]
        var currentMaster = (listing.Party.PartyMaster as Player) ?? listing.Master;
        if (currentMaster.CurrentMiniGame?.Definition.AllowParty is false
            || await PartyRequestAction.IsPartyDeniedAsync(player, currentMaster).ConfigureAwait(false))
        // [VEYLORA-CUSTOM END]
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Su anda bu partiye katilamazsiniz.",
                "ru" => "[Party Search] Сейчас нельзя вступить в эту группу.",
                "es" => "[Party Search] No puedes unirte a este grupo ahora.",
                "pt" => "[Party Search] Nao e possivel entrar nesta party agora.",
                _ => "[Party Search] Cannot join this party right now.",
            }).ConfigureAwait(false);
            return;
        }

        if (!await listing.Party.AddAsync(player).ConfigureAwait(false))
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Party Search] Parti dolu veya katilim basarisiz.",
                "ru" => "[Party Search] Группа заполнена или не удалось войти.",
                "es" => "[Party Search] El grupo esta lleno o fallo al unirse.",
                "pt" => "[Party Search] A party esta cheia ou falhou ao entrar.",
                _ => "[Party Search] Party is full or failed to join.",
            }).ConfigureAwait(false);
            return;
        }

        await player.ShowBlueMessageAsync(lang switch
        {
            "tr" => $"[Party Search] '{listing.Master.Name}' partisine katildiniz!",
            "ru" => $"[Party Search] Вы вступили в группу '{listing.Master.Name}'!",
            "es" => $"[Party Search] Te uniste al grupo de '{listing.Master.Name}'!",
            "pt" => $"[Party Search] Voce entrou na party de '{listing.Master.Name}'!",
            _ => $"[Party Search] You joined '{listing.Master.Name}'s party!",
        }).ConfigureAwait(false);
        var masterLang = currentMaster.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        await currentMaster.ShowBlueMessageAsync(masterLang switch
        {
            "tr" => $"[Party Search] '{player.Name}' partinize katildi ({listing.Party.PartyList.Count}/{listing.Party.MaxPartySize}).",
            "ru" => $"[Party Search] '{player.Name}' вступил(а) в вашу группу ({listing.Party.PartyList.Count}/{listing.Party.MaxPartySize}).",
            "es" => $"[Party Search] '{player.Name}' se unio a tu grupo ({listing.Party.PartyList.Count}/{listing.Party.MaxPartySize}).",
            "pt" => $"[Party Search] '{player.Name}' entrou na sua party ({listing.Party.PartyList.Count}/{listing.Party.MaxPartySize}).",
            _ => $"[Party Search] '{player.Name}' joined your party ({listing.Party.PartyList.Count}/{listing.Party.MaxPartySize}).",
        }).ConfigureAwait(false);
    }
}
