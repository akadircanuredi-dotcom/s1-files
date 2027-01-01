// <copyright file="VeyloraRentChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Chat command <c>/rent</c> allowing players to hire, inspect, resume, or dismiss a level-synced bodyguard bot.
/// </summary>
[Guid("F18C3D24-7A91-4E53-9B20-4C6D8E1A5F33")]
[PlugIn]
[Display(Name = "Veylora Rent Bodyguard Command", Description = "Allows players to rent a level-synced bodyguard bot via /rent.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraRentChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/rent";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.SelectedCharacter is null || player.Account is null)
        {
            return;
        }

        var manager = VeyloraBodyguardManager.Instance;
        var cfg = manager.Configuration;
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var parsed = VeyloraBodyguardManager.ParseRentCommand(command, cfg.MaxHoursPerRental);

        switch (parsed.Action)
        {
            case VeyloraBodyguardManager.RentCommandAction.ShowHelp:
                await ShowHelpAsync(player, manager, cfg, lang).ConfigureAwait(false);
                return;

            case VeyloraBodyguardManager.RentCommandAction.Stop:
            {
                var stopMsg = await manager.StopRentalByCommandAsync(player).ConfigureAwait(false);
                await SendBlueAsync(player, stopMsg).ConfigureAwait(false);
                return;
            }

            case VeyloraBodyguardManager.RentCommandAction.Resume:
            {
                var resumeMsg = await manager.ResumeRentalAsync(player, autoOnEnterWorld: false).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(resumeMsg))
                {
                    await SendBlueAsync(player, resumeMsg).ConfigureAwait(false);
                }

                return;
            }

            case VeyloraBodyguardManager.RentCommandAction.MissingCurrency:
            {
                var hours = parsed.Hours;
                var cls = parsed.ClassSpec!.Code.ToLowerInvariant();
                var wcCost = cfg.WCoinPerHour * hours;
                var gpCost = cfg.GoblinPointsPerHour * hours;
                var vipTier = await VeyloraBodyguardManager.GetAccountVipTierAsync(player.Account.GetId()).ConfigureAwait(false);
                var dailyFreeMin = cfg.GetDailyFreeMinutes(vipTier);
                var usage = await manager.GetDailyUsageAsync(player.Account.GetId()).ConfigureAwait(false);
                var freeLeftMin = Math.Max(0, dailyFreeMin - (usage.VipUsedSeconds / 60));

                var line1 = lang switch
                {
                    "tr" => $"[Bodyguard] Para birimi secilmedigi icin odeme alinmadi ({cls.ToUpperInvariant()} {hours}s):",
                    "es" => $"[Bodyguard] Elige moneda, no se cobro nada ({cls.ToUpperInvariant()} {hours}h):",
                    "pt" => $"[Bodyguard] Escolha a moeda, nada foi cobrado ({cls.ToUpperInvariant()} {hours}h):",
                    "ru" => $"[Bodyguard] Валюта не указана, списание не выполнено ({cls.ToUpperInvariant()} {hours}ч):",
                    _ => $"[Bodyguard] Specify currency, no payment taken ({cls.ToUpperInvariant()} {hours}h):",
                };
                var line2 = $"/rent {cls} {hours} wc ({wcCost} WCoin) | /rent {cls} {hours} gp ({gpCost} GP) | /rent {cls} {hours} free ({freeLeftMin}/{dailyFreeMin}m)";
                await SendBlueAsync(player, line1).ConfigureAwait(false);
                await SendBlueAsync(player, line2).ConfigureAwait(false);
                return;
            }

            case VeyloraBodyguardManager.RentCommandAction.InvalidArgs:
            {
                var errMsg = parsed.ErrorCode switch
                {
                    "invalid_hours" => lang switch
                    {
                        "tr" => $"[Bodyguard] Sure 1 ile {cfg.MaxHoursPerRental} saat arasinda olmalidir.",
                        "ru" => $"[Bodyguard] Длительность должна быть от 1 до {cfg.MaxHoursPerRental} ч.",
                        _ => $"[Bodyguard] Duration must be between 1 and {cfg.MaxHoursPerRental} hours.",
                    },
                    "invalid_currency" => lang switch
                    {
                        "tr" => "[Bodyguard] Gecersiz odeme turu! Kullanilabilir: wc, gp, vip",
                        "ru" => "[Bodyguard] Неверная валюта! Доступно: wc, gp, vip",
                        _ => "[Bodyguard] Invalid currency! Valid options: wc, gp, vip",
                    },
                    _ => lang switch
                    {
                        "tr" => "[Bodyguard] Gecersiz sinif! Siniflar: bk, sm, elf, mg, dl, sum, rf",
                        "ru" => "[Bodyguard] Неверный класс! Доступно: bk, sm, elf, mg, dl, sum, rf",
                        _ => "[Bodyguard] Invalid class! Valid: bk, sm, elf, mg, dl, sum, rf",
                    },
                };
                await SendBlueAsync(player, errMsg).ConfigureAwait(false);
                return;
            }

            case VeyloraBodyguardManager.RentCommandAction.Start:
            {
                var (_, msg) = await manager.StartRentalAsync(player, parsed.ClassSpec!, parsed.Hours, parsed.Currency!).ConfigureAwait(false);
                await SendBlueAsync(player, msg).ConfigureAwait(false);
                return;
            }
        }
    }

    private static async ValueTask ShowHelpAsync(Player player, VeyloraBodyguardManager manager, VeyloraBodyguardConfiguration cfg, string lang)
    {
        var accountId = player.Account!.GetId();
        var vipTier = await VeyloraBodyguardManager.GetAccountVipTierAsync(accountId).ConfigureAwait(false);
        var dailyFreeMin = cfg.GetDailyFreeMinutes(vipTier);
        var usage = await manager.GetDailyUsageAsync(accountId).ConfigureAwait(false);
        var freeLeftMin = Math.Max(0, dailyFreeMin - (usage.VipUsedSeconds / 60));

        var line1 = lang switch
        {
            "tr" => "[Bodyguard] Siniflar: bk, sm, elf, mg, dl, sum, rf | Max 3 saat | /rent stop | /rent resume",
            "es" => "[Bodyguard] Clases: bk, sm, elf, mg, dl, sum, rf | Max 3h | /rent stop | /rent resume",
            "pt" => "[Bodyguard] Classes: bk, sm, elf, mg, dl, sum, rf | Max 3h | /rent stop | /rent resume",
            "ru" => "[Bodyguard] Классы: bk, sm, elf, mg, dl, sum, rf | Макс 3ч | /rent stop | /rent resume",
            _ => "[Bodyguard] Classes: bk, sm, elf, mg, dl, sum, rf | Max 3h | /rent stop | /rent resume",
        };
        var line2 = lang switch
        {
            "tr" => $"[Bodyguard] Kullanim: /rent <sinif> [1-3] <wc|gp|free|vip> | 1s={cfg.WCoinPerHour} WC / {cfg.GoblinPointsPerHour} GP | Gunluk ucretsiz: {freeLeftMin}/{dailyFreeMin} dk",
            "ru" => $"[Bodyguard] Пример: /rent bk 1 free | 1ч={cfg.WCoinPerHour} WC / {cfg.GoblinPointsPerHour} GP | Бесплатно сегодня: {freeLeftMin}/{dailyFreeMin} мин",
            _ => $"[Bodyguard] Usage: /rent <class> [1-3] <wc|gp|free|vip> | 1h={cfg.WCoinPerHour} WC / {cfg.GoblinPointsPerHour} GP | Daily free: {freeLeftMin}/{dailyFreeMin}m",
        };

        await SendBlueAsync(player, line1).ConfigureAwait(false);
        await SendBlueAsync(player, line2).ConfigureAwait(false);
    }

    private static ValueTask SendBlueAsync(Player player, string message)
        => player.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(message, MessageType.BlueNormal));
}
