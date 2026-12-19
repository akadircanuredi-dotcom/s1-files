// <copyright file="VeyloraExpInfoChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Shows the player's active Dynamic EXP, Catch-Up bonus, and effective server EXP rate via <c>/expinfo</c>.
/// </summary>
[Guid("E1A4B7C2-8D31-4F90-9A15-6B2C3D4E5F11")]
[PlugIn]
[Display(Name = "Veylora EXP Info Command", Description = "Shows Dynamic EXP, Catch-Up bonus, and effective EXP rate via /expinfo.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraExpInfoChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/expinfo";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.SelectedCharacter is null || player.Attributes is null)
        {
            return;
        }

        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (!VeyloraDynamicExpPlugIn.IsEnabled)
        {
            var disabledMsg = lang switch
            {
                "tr" => "[Dynamic EXP] Su anda pasif. Sabit sunucu orani aktif.",
                "ru" => "[Dynamic EXP] Сейчас отключен. Работает стандартный рейт.",
                _ => "[Dynamic EXP] Currently disabled. Standard server rate active.",
            };
            await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(disabledMsg, MessageType.BlueNormal)).ConfigureAwait(false);
            return;
        }

        var breakdownOpt = await VeyloraDynamicExpPlugIn.GetBreakdownForPlayerAsync(player).ConfigureAwait(false);
        if (breakdownOpt is not { } b)
        {
            return;
        }

        var baseRate = player.GameContext.ExperienceRate;
        var baseMasterRate = player.GameContext.MasterExperienceRate;
        var charMult = player.Attributes[Stats.ExperienceRate] + player.Attributes[Stats.BonusExperienceRate];
        var charMasterMult = player.Attributes[Stats.MasterExperienceRate] + player.Attributes[Stats.BonusExperienceRate];
        var effectiveExp = (baseRate * charMult).ToString("0.##", CultureInfo.InvariantCulture);
        var effectiveMasterExp = (baseMasterRate * charMasterMult).ToString("0.##", CultureInfo.InvariantCulture);
        var topAvgStr = b.TopTenAverageResets.ToString("0.0", CultureInfo.InvariantCulture);

        var line1 = lang switch
        {
            "tr" => $"[EXP Bilgi] RR:{b.Resets} GR:{b.GrandResets} | Dinamik:%{b.DynamicPercent} | Yetisme:+%{b.CatchUpBonusPercent} (Top10:{topAvgStr})",
            "es" => $"[Info EXP] RR:{b.Resets} GR:{b.GrandResets} | Dinamica:{b.DynamicPercent}% | Alcance:+{b.CatchUpBonusPercent}% (Top10:{topAvgStr})",
            "pt" => $"[Info EXP] RR:{b.Resets} GR:{b.GrandResets} | Dinamica:{b.DynamicPercent}% | Alcance:+{b.CatchUpBonusPercent}% (Top10:{topAvgStr})",
            "ru" => $"[Инфо EXP] RR:{b.Resets} GR:{b.GrandResets} | Динам:{b.DynamicPercent}% | Догон:+{b.CatchUpBonusPercent}% (Топ10:{topAvgStr})",
            _ => $"[EXP Info] RR:{b.Resets} GR:{b.GrandResets} | Dynamic:{b.DynamicPercent}% | Catch-Up:+{b.CatchUpBonusPercent}% (Top10:{topAvgStr})",
        };

        var line2 = lang switch
        {
            "tr" => $"[EXP Bilgi] Aktif Normal EXP: {effectiveExp}x | Master EXP: {effectiveMasterExp}x (VIP/Buff dahil)",
            "es" => $"[Info EXP] EXP Normal Actual: {effectiveExp}x | Master EXP: {effectiveMasterExp}x (incl. VIP)",
            "pt" => $"[Info EXP] EXP Normal Atual: {effectiveExp}x | Master EXP: {effectiveMasterExp}x (incl. VIP)",
            "ru" => $"[Инфо EXP] Текущий EXP: {effectiveExp}x | Master EXP: {effectiveMasterExp}x (с VIP)",
            _ => $"[EXP Info] Effective Normal EXP: {effectiveExp}x | Master EXP: {effectiveMasterExp}x (incl. VIP/Buffs)",
        };

        await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(line1, MessageType.BlueNormal)).ConfigureAwait(false);
        await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(line2, MessageType.BlueNormal)).ConfigureAwait(false);
    }
}
