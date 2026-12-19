// <copyright file="VeyloraOffTradeChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles the <c>/offtrade</c> chat command so players can keep their personal store open offline.
/// </summary>
[Guid("D7A9E4B1-2C63-4F18-9A5E-8B3C4D5E6F01")]
[PlugIn]
[Display(Name = "Veylora OffTrade Command", Description = "Allows players to leave their personal store open offline with /offtrade.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraOffTradeChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/offtrade";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public ValueTask HandleCommandAsync(Player player, string command)
    {
        return ExecuteAsync(player, Command);
    }

    /// <summary>
    /// Executes offline personal store activation for <c>/offtrade</c> or <c>/offstore</c>.
    /// </summary>
    /// <param name="player">The requesting player.</param>
    /// <param name="usedCommand">The command name invoked by the player.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal static async ValueTask ExecuteAsync(Player player, string usedCommand)
    {
        if (player.SelectedCharacter is not { } character)
        {
            return;
        }

        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld)
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] Ticaret, kasa veya NPC acikken {usedCommand} kullanilamaz.",
                "ru" => $"[Veylora MU] Нельзя использовать {usedCommand} при открытом Trade, сундуке или NPC.",
                "es" => $"[Veylora MU] No puedes usar {usedCommand} con Trade, Baul o NPC abiertos.",
                "pt" => $"[Veylora MU] Nao pode usar {usedCommand} com Trade, Bau ou NPC abertos.",
                _ => $"[Veylora MU] Cannot use {usedCommand} while Trade, Vault, or NPC is open.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (!player.IsAlive)
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] Oluyken {usedCommand} baslatilamaz.",
                "ru" => $"[Veylora MU] Нельзя запустить {usedCommand}, пока персонаж мёртв.",
                "es" => $"[Veylora MU] No puedes iniciar {usedCommand} estando muerto.",
                "pt" => $"[Veylora MU] Nao e possivel iniciar {usedCommand} estando morto.",
                _ => $"[Veylora MU] Cannot start {usedCommand} while dead.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (player.CurrentMap is not { } map)
        {
            return;
        }

        if (map.Definition.Number is not (0 or 3 or 79))
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] {usedCommand} yalnizca Lorencia, Noria ve LorenMarket guvenli bolgelerinde kullanilabilir.",
                "ru" => $"[Veylora MU] {usedCommand} работает только в SafeZone городов Lorencia, Noria и LorenMarket.",
                "es" => $"[Veylora MU] {usedCommand} solo funciona en SafeZone de Lorencia, Noria o LorenMarket.",
                "pt" => $"[Veylora MU] {usedCommand} so funciona na SafeZone de Lorencia, Noria ou LorenMarket.",
                _ => $"[Veylora MU] {usedCommand} can only be used in Lorencia, Noria, or LorenMarket.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var pos = player.Position;
        if (!map.Terrain.SafezoneMap[pos.X, pos.Y])
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] {usedCommand} icin sehir ici guvenli bolgede (SafeZone) olmalisiniz.",
                "ru" => $"[Veylora MU] Для {usedCommand} нужно находиться внутри SafeZone города.",
                "es" => $"[Veylora MU] Debes estar en la zona segura (SafeZone) para usar {usedCommand}.",
                "pt" => $"[Veylora MU] Voce deve estar na SafeZone para usar {usedCommand}.",
                _ => $"[Veylora MU] You must be inside a town SafeZone to use {usedCommand}.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (player.CurrentMiniGame is not null)
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] Mini-game icinde {usedCommand} kullanilamaz.",
                "ru" => $"[Veylora MU] Нельзя использовать {usedCommand} во время ивента.",
                "es" => $"[Veylora MU] No se puede usar {usedCommand} dentro de un evento.",
                "pt" => $"[Veylora MU] Nao pode usar {usedCommand} dentro de um evento.",
                _ => $"[Veylora MU] Cannot use {usedCommand} inside a mini-game.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (!(player.ShopStorage?.StoreOpen ?? false) || string.IsNullOrWhiteSpace(character.StoreName))
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] Once Kisisel Pazarinizi (Personal Store) acip esya koymalisiniz.",
                "ru" => $"[Veylora MU] Сначала откройте Personal Store и укажите название магазина.",
                "es" => $"[Veylora MU] Primero debes abrir tu Tienda Personal (Personal Store).",
                "pt" => $"[Veylora MU] Primeiro voce precisa abrir sua Loja Pessoal (Personal Store).",
                _ => $"[Veylora MU] Please open your Personal Store first before using {usedCommand}.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        var loginName = player.Account?.LoginName;
        if (loginName is null)
        {
            return;
        }

        var manager = player.GameContext.OfflinePlayerManager;
        if (manager.IsActive(loginName))
        {
            var msg = lang switch
            {
                "tr" => "[Veylora MU] Hesabinizda zaten aktif bir offline oturum var.",
                "ru" => "[Veylora MU] На вашем аккаунте уже активна офлайн-сессия.",
                "es" => "[Veylora MU] Ya tienes una sesion offline activa en esta cuenta.",
                "pt" => "[Veylora MU] Ja existe uma sessao offline ativa nesta conta.",
                _ => "[Veylora MU] Your account already has an active offline session.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }

        if (!await manager.StartOffTradeAsync(player, loginName).ConfigureAwait(false))
        {
            var msg = lang switch
            {
                "tr" => $"[Veylora MU] {usedCommand} baslatilamadi.",
                "ru" => $"[Veylora MU] Не удалось запустить {usedCommand}.",
                "es" => $"[Veylora MU] No se pudo iniciar {usedCommand}.",
                "pt" => $"[Veylora MU] Nao foi possivel iniciar {usedCommand}.",
                _ => $"[Veylora MU] Failed to start {usedCommand}.",
            };
            await SendMsgAsync(player, msg).ConfigureAwait(false);
            return;
        }
    }

    private static ValueTask SendMsgAsync(Player player, string text)
    {
        return player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(text, MessageType.BlueNormal));
    }
}

/// <summary>
/// Handles the <c>/offstore</c> alias for <see cref="VeyloraOffTradeChatCommandPlugIn"/>.
/// </summary>
[Guid("D7A9E4B1-2C63-4F18-9A5E-8B3C4D5E6F02")]
[PlugIn]
[Display(Name = "Veylora OffStore Command", Description = "Alias for /offtrade allowing players to keep their personal store open offline via /offstore.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraOffStoreChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/offstore";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public ValueTask HandleCommandAsync(Player player, string command)
    {
        return VeyloraOffTradeChatCommandPlugIn.ExecuteAsync(player, Command);
    }
}
