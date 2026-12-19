// <copyright file="VeyloraRequestModeChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Request handling mode set by <c>/re on</c>, <c>/re off</c>, or <c>/re auto</c>.
/// </summary>
public enum VeyloraRequestMode
{
    /// <summary>
    /// Normal request prompt (default).
    /// </summary>
    On = 0,

    /// <summary>
    /// Rejects incoming party requests automatically.
    /// </summary>
    Off = 1,

    /// <summary>
    /// Automatically accepts incoming party requests.
    /// </summary>
    Auto = 2,
}

/// <summary>
/// Handles the <c>/re on</c>, <c>/re off</c>, and <c>/re auto</c> commands for party request handling.
/// </summary>
[Guid("B7D3E1A9-4C82-4F5E-8A19-3E6C9B1D7020")]
[PlugIn]
[Display(Name = "Veylora Request Mode Command", Description = "Lets players configure incoming party requests with /re on, /re off, and /re auto.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraRequestModeChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/re";

    private static readonly ConcurrentDictionary<Guid, VeyloraRequestMode> Modes = new();

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <summary>
    /// Gets the active request mode for the specified player.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns>The active <see cref="VeyloraRequestMode"/>.</returns>
    public static VeyloraRequestMode GetMode(Player player)
    {
        if (player.SelectedCharacter is { } character && Modes.TryGetValue(character.Id, out var mode))
        {
            return mode;
        }

        return VeyloraRequestMode.On;
    }

    /// <summary>
    /// Sets the active request mode for the specified player.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="mode">The request mode.</param>
    public static void SetMode(Player player, VeyloraRequestMode mode)
    {
        if (player.SelectedCharacter is { } character)
        {
            Modes[character.Id] = mode;
        }
    }

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty;
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();

        switch (arg)
        {
            case "on":
                SetMode(player, VeyloraRequestMode.On);
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => "[Veylora] Istekler acildi (/re on).",
                    "ru" => "[Veylora] Запросы включены (/re on).",
                    _ => "[Veylora] Requests enabled (/re on).",
                }).ConfigureAwait(false);
                break;

            case "off":
                SetMode(player, VeyloraRequestMode.Off);
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => "[Veylora] Parti istekleri kapatildi (/re off).",
                    "ru" => "[Veylora] Запросы в party отключены (/re off).",
                    _ => "[Veylora] Party requests disabled (/re off).",
                }).ConfigureAwait(false);
                break;

            case "auto":
                SetMode(player, VeyloraRequestMode.Auto);
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => "[Veylora] Otomatik parti kabul acildi (/re auto).",
                    "ru" => "[Veylora] Автопринятие party включено (/re auto).",
                    _ => "[Veylora] Auto-accept party enabled (/re auto).",
                }).ConfigureAwait(false);
                break;

            default:
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => "Kullanim: /re on | /re off | /re auto",
                    "ru" => "Использование: /re on | /re off | /re auto",
                    _ => "Usage: /re on | /re off | /re auto",
                }).ConfigureAwait(false);
                break;
        }
    }
}
