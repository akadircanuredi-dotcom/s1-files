// <copyright file="VeyloraJewelBankChatCommands.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Displays the account's Jewel Bank balances via <c>/jbank</c>.
/// </summary>
[Guid("E2B5C8D3-9F42-4A11-8B26-7C3D4E5F6A10")]
[PlugIn]
[Display(Name = "Veylora Jewel Bank Show Command", Description = "Shows the account Jewel Bank balances via /jbank.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraJewelBankShowCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/jbank";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && string.Equals(parts[1], "auto", StringComparison.OrdinalIgnoreCase))
        {
            bool? mode = parts.Length >= 3
                ? parts[2].ToLowerInvariant() switch
                {
                    "on" or "1" or "true" => true,
                    "off" or "0" or "false" => false,
                    _ => null,
                }
                : null;
            return VeyloraJewelBankService.SetAutoDepositPreferenceAsync(player, mode);
        }

        var silent = command.IndexOf("sync", StringComparison.OrdinalIgnoreCase) >= 0;
        return VeyloraJewelBankService.ShowBalancesAsync(player, silentChat: silent);
    }
}

/// <summary>
/// Deposits jewels from inventory into the account's Jewel Bank via <c>/jdeposit &lt;all|jewel&gt; [count]</c>.
/// </summary>
[Guid("E2B5C8D3-9F42-4A11-8B26-7C3D4E5F6A11")]
[PlugIn]
[Display(Name = "Veylora Jewel Bank Deposit Command", Description = "Deposits single (+0) jewels into the Jewel Bank via /jdeposit.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraJewelBankDepositCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/jdeposit";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            var usage = lang switch
            {
                "tr" => "[Jewel Bank] /jdeposit <all|zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> [adet]",
                "ru" => "[Jewel Bank] /jdeposit <all|zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> [кол-во]",
                "es" => "[Jewel Bank] /jdeposit <all|zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> [cant]",
                "pt" => "[Jewel Bank] /jdeposit <all|zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> [qtd]",
                _ => "[Jewel Bank] /jdeposit <all|zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> [count]",
            };
            await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(usage, MessageType.BlueNormal)).ConfigureAwait(false);
            return;
        }

        var target = parts[1].Trim();
        int? maxCount = null;
        if (parts.Length >= 3)
        {
            if (!int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            {
                var badNum = lang switch
                {
                    "tr" => "[Jewel Bank] Gecersiz adet. Ornek: /jdeposit bless 10",
                    "ru" => "[Jewel Bank] Неверное количество. Пример: /jdeposit bless 10",
                    "es" => "[Jewel Bank] Cantidad invalida. Ejemplo: /jdeposit bless 10",
                    "pt" => "[Jewel Bank] Quantidade invalida. Exemplo: /jdeposit bless 10",
                    _ => "[Jewel Bank] Invalid amount. Example: /jdeposit bless 10",
                };
                await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(badNum, MessageType.BlueNormal)).ConfigureAwait(false);
                return;
            }

            maxCount = parsed;
        }

        await VeyloraJewelBankService.DepositFromInventoryAsync(player, target, maxCount).ConfigureAwait(false);
    }
}

/// <summary>
/// Withdraws jewels from the account's Jewel Bank into inventory via <c>/jwithdraw &lt;jewel&gt; &lt;count&gt;</c>.
/// </summary>
[Guid("E2B5C8D3-9F42-4A11-8B26-7C3D4E5F6A12")]
[PlugIn]
[Display(Name = "Veylora Jewel Bank Withdraw Command", Description = "Withdraws jewels from the Jewel Bank into inventory via /jwithdraw.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraJewelBankWithdrawCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/jwithdraw";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            var usage = lang switch
            {
                "tr" => "[Jewel Bank] /jwithdraw <zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> <adet>",
                "ru" => "[Jewel Bank] /jwithdraw <zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> <кол-во>",
                "es" => "[Jewel Bank] /jwithdraw <zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> <cant>",
                "pt" => "[Jewel Bank] /jwithdraw <zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> <qtd>",
                _ => "[Jewel Bank] /jwithdraw <zen|bless|soul|chaos|life|imp|angel|boxluck|luckycoin...> <count>",
            };
            await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(usage, MessageType.BlueNormal)).ConfigureAwait(false);
            return;
        }

        var jewel = parts[1].Trim();
        var count = 1;
        if (parts.Length >= 3)
        {
            if (!int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
            {
                var badNum = lang switch
                {
                    "tr" => "[Jewel Bank] Gecersiz adet. Ornek: /jwithdraw bless 5",
                    "ru" => "[Jewel Bank] Неверное количество. Пример: /jwithdraw bless 5",
                    "es" => "[Jewel Bank] Cantidad invalida. Ejemplo: /jwithdraw bless 5",
                    "pt" => "[Jewel Bank] Quantidade invalida. Exemplo: /jwithdraw bless 5",
                    _ => "[Jewel Bank] Invalid amount. Example: /jwithdraw bless 5",
                };
                await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(badNum, MessageType.BlueNormal)).ConfigureAwait(false);
                return;
            }
        }

        await VeyloraJewelBankService.WithdrawToInventoryAsync(player, jewel, count).ConfigureAwait(false);
    }
}
