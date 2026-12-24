// <copyright file="VeyloraBossAnnouncerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Announces major boss kills and invasion events globally to all players in their selected language (TR/EN/ES/PT).
/// </summary>
[PlugIn]
[Display(Name = "Veylora Boss & Invasion Announcer", Description = "Broadcasts localized golden server announcements when major bosses are slain or invasions start/end.")]
[Guid("F2C6E8B3-4D85-4A29-8B32-7F9C5D3E8003")]
public class VeyloraBossAnnouncerPlugIn : IAttackableGotKilledPlugIn, IInvasionStartedPlugIn, IInvasionEndedPlugIn
{
    private static readonly HashSet<short> BossMonsterNumbers =
    [
        275, // Kundun
        459, // Selupan
        561, // Medusa
        504, // Gayion The Gladiator
        361, // Nightmare
        349, // Balgass
        295, // Erohim
        59,  // Zaikan
        135, // White Wizard
        309, // Hell Maine
        362, // Maya (Hand Left)
        363, // Maya (Hand Right)
        364, // Maya
        18,  // Gorgon
        25,  // Ice Queen
        43,  // Golden Budge Dragon
        44,  // Red Dragon
        49,  // Hydra
        53,  // Golden Titan
        54,  // Golden Soldier
        63,  // Death Beam Knight
        67,  // Metal Balrog
        76,  // Dark Phoenix Shield
        77,  // Dark Phoenix
        78,  // Golden Goblin
        79,  // Golden Dragon
        80,  // Golden Lizard King (+4 Weekly)
        82,  // Golden Tantallos (+5 Weekly)
    ];

    private static readonly Dictionary<short, int> BossRewards = new()
    {
        [275] = 250, // Kundun
        [459] = 250, // Selupan
        [561] = 250, // Medusa
        [504] = 150, // Gayion The Gladiator
        [349] = 150, // Balgass
        [361] = 150, // Nightmare
        [295] = 150, // Erohim
        [362] = 40,  // Maya (Hand Left)
        [363] = 40,  // Maya (Hand Right)
        [364] = 50,  // Maya
        [309] = 50,  // Hell Maine
        [80] = 400,  // Golden Lizard King (+4 Weekly)
        [82] = 500,  // Golden Tantallos (+5 Weekly)
        [18] = 1,    // Gorgon
        [25] = 1,    // Ice Queen
        [43] = 1,    // Golden Budge Dragon
        [44] = 1,    // Red Dragon
        [49] = 1,    // Hydra
        [53] = 1,    // Golden Titan
        [54] = 1,    // Golden Soldier
        [59] = 1,    // Zaikan
        [63] = 1,    // Death Beam Knight
        [67] = 1,    // Metal Balrog
        [76] = 1,    // Dark Phoenix Shield
        [77] = 1,    // Dark Phoenix
        [78] = 1,    // Golden Goblin
        [79] = 1,    // Golden Dragon
        [135] = 1,   // White Wizard
    };

    /// <inheritdoc />
    public async ValueTask AttackableGotKilledAsync(IAttackable killed, IAttacker? killer)
    {
        if (killed is not Monster monster)
        {
            return;
        }

        var monsterDef = monster.Definition;
        if (monsterDef is null)
        {
            return;
        }

        if (!BossMonsterNumbers.Contains(monsterDef.Number))
        {
            return;
        }

        Player? player = killer switch
        {
            Player p => p,
            _ => null,
        };

        if (player?.SelectedCharacter is not { } character)
        {
            return;
        }

        var designation = monsterDef.Designation.ToString() ?? string.Empty;
        var cleanName = designation.Split("||")[0].Trim();
        var mapRaw = monster.CurrentMap?.Definition?.Name.ToString() ?? "Unknown Map";
        var mapName = mapRaw.Split("||")[0].Trim();

        if (player.Account is { } account && BossRewards.TryGetValue(monsterDef.Number, out var rewardGp))
        {
            await player.RunPersistenceExclusiveAsync(() =>
            {
                account.GoblinPoints = (int)Math.Min((long)account.GoblinPoints + rewardGp, int.MaxValue);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

            var killerLang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
            var rewardMsg = killerLang switch
            {
                "tr" => $"[BOSS ODULU] +{rewardGp} Goblin Point (GP) kazandiniz!",
                "ru" => $"[НАГРАДА ЗА БОССА] Вы получили +{rewardGp} Goblin Points (GP)!",
                "pl" => $"[NAGRODA ZA BOSSA] Otrzymałeś +{rewardGp} Goblin Points (GP)!",
                "es" => $"[RECOMPENSA JEFE] +{rewardGp} Goblin Points (GP) ganados!",
                "pt" => $"[RECOMPENSA CHEFE] +{rewardGp} Goblin Points (GP) ganhos!",
                _ => $"[BOSS REWARD] You earned +{rewardGp} Goblin Points (GP)!",
            };
            await player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(rewardMsg, MessageType.BlueNormal)).ConfigureAwait(false);
        }

        var gameContext = player.GameContext;
        if (gameContext is not null)
        {
            await BroadcastLocalizedAsync(
                gameContext,
                lang =>
                {
                    var (sender, msg) = lang switch
                    {
                        "tr" => ("[SISTEM]", $"[BOSS] {cleanName}, {character.Name} tarafindan katledildi! ({mapName})"),
                        "ru" => ("[СИСТЕМА]", $"[БОСС] {cleanName} повержен игроком {character.Name}! ({mapName})"),
                        "pl" => ("[SYSTEM]", $"[BOSS] {cleanName} został pokonany przez {character.Name}! ({mapName})"),
                        "es" => ("[SISTEMA]", $"[JEFE] {cleanName} ha sido derrotado por {character.Name}! ({mapName})"),
                        "pt" => ("[SISTEMA]", $"[CHEFE] {cleanName} foi derrotado por {character.Name}! ({mapName})"),
                        _ => ("[SYSTEM]", $"[BOSS] {cleanName} has been slain by {character.Name}! ({mapName})"),
                    };
                    return (sender, msg);
                },
                MessageType.GoldenCenter,
                ChatMessageType.GlobalNotification).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask InvasionStartedAsync(IGameContext gameContext, IPeriodicTaskPlugIn invasion, IReadOnlyCollection<GameMapDefinition> maps)
    {
        var typeName = invasion.GetType().Name;
        var mapNames = maps.Count > 0
            ? string.Join(", ", maps.Select(m => (m.Name.ToString() ?? "Map").Split("||")[0].Trim()))
            : "Lorencia, Noria, Devias";

        await BroadcastLocalizedAsync(
            gameContext,
            lang =>
            {
                var invName = GetInvasionName(typeName, lang);
                return lang switch
                {
                    "tr" => ("[ISTILA]", $"[ISTILA] {invName} basladi! (Harita: {mapNames})"),
                    "ru" => ("[ВТОРЖЕНИЕ]", $"[ВТОРЖЕНИЕ] {invName} началось! (Карта: {mapNames})"),
                    "pl" => ("[INWAZJA]", $"[INWAZJA] {invName} rozpoczęła się! (Mapa: {mapNames})"),
                    "es" => ("[INVASION]", $"[INVASION] {invName} ha comenzado! (Mapa: {mapNames})"),
                    "pt" => ("[INVASAO]", $"[INVASAO] {invName} comecou! (Mapa: {mapNames})"),
                    _ => ("[INVASION]", $"[INVASION] {invName} has started! (Map: {mapNames})"),
                };
            },
            MessageType.GoldenCenter,
            ChatMessageType.GlobalNotification).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask InvasionEndedAsync(IGameContext gameContext, IPeriodicTaskPlugIn invasion, IReadOnlyCollection<GameMapDefinition> maps)
    {
        var typeName = invasion.GetType().Name;

        await BroadcastLocalizedAsync(
            gameContext,
            lang =>
            {
                var invName = GetInvasionName(typeName, lang);
                return lang switch
                {
                    "tr" => ("[ISTILA]", $"[ISTILA] {invName} sona erdi!"),
                    "ru" => ("[ВТОРЖЕНИЕ]", $"[ВТОРЖЕНИЕ] {invName} завершилось!"),
                    "pl" => ("[INWAZJA]", $"[INWAZJA] {invName} zakończyła się!"),
                    "es" => ("[INVASION]", $"[INVASION] {invName} ha terminado!"),
                    "pt" => ("[INVASAO]", $"[INVASAO] {invName} terminou!"),
                    _ => ("[INVASION]", $"[INVASION] {invName} has ended!"),
                };
            },
            MessageType.GoldenCenter,
            ChatMessageType.GlobalNotification).ConfigureAwait(false);
    }

    private static string GetInvasionName(string typeName, string lang)
    {
        if (typeName.Contains("Golden", StringComparison.OrdinalIgnoreCase))
        {
            return lang switch
            {
                "tr" => "Altin Ejderha (Golden Invasion)",
                "ru" => "Золотое вторжение (Golden Invasion)",
                "pl" => "Złota Inwazja (Golden Invasion)",
                "es" => "Invasion Dorada (Golden Invasion)",
                "pt" => "Invasao Dourada (Golden Invasion)",
                _ => "Golden Invasion",
            };
        }

        if (typeName.Contains("RedDragon", StringComparison.OrdinalIgnoreCase))
        {
            return lang switch
            {
                "tr" => "Kirmizi Ejderha (Red Dragon Attack)",
                "ru" => "Атака Красного Дракона (Red Dragon)",
                "pl" => "Atak Czerwonego Smoka (Red Dragon)",
                "es" => "Ataque del Dragon Rojo (Red Dragon)",
                "pt" => "Ataque do Dragao Vermelho (Red Dragon)",
                _ => "Red Dragon Attack",
            };
        }

        if (typeName.Contains("WhiteWizard", StringComparison.OrdinalIgnoreCase))
        {
            return lang switch
            {
                "tr" => "Beyaz Buyucu (White Wizard Attack)",
                "ru" => "Атака Белого Волшебника (White Wizard)",
                "pl" => "Atak Białego Czarodzieja (White Wizard)",
                "es" => "Ataque del Mago Blanco (White Wizard)",
                "pt" => "Ataque do Mago Branco (White Wizard)",
                _ => "White Wizard Attack",
            };
        }

        return typeName.Replace("PlugIn", string.Empty);
    }

    private static async ValueTask BroadcastLocalizedAsync(
        IGameContext gameContext,
        Func<string, (string Sender, string Message)> formatter,
        MessageType messageType,
        ChatMessageType chatType)
    {
        await gameContext.ForEachPlayerAsync(async p =>
        {
            var lang = p.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
            var (_, message) = formatter(lang);
            await p.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(message, messageType)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
