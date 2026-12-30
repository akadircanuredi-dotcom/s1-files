// <copyright file="VeyloraQuestNpcPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.Pet;
using MUnique.OpenMU.GameLogic.PlayerActions;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.GameLogic.Views.Character;
using MUnique.OpenMU.GameLogic.Views.Inventory;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Progressive 64-stage map-by-map hunt reward system handled by NPC 372 (Quest Master) in Lorencia (133, 126).
/// </summary>
[PlugIn]
[Display(Name = "Veylora Quest Master NPC", Description = "Provides a 64-stage Season 1 map-by-map progressive hunting quest chain (including Kalima 1-5) at NPC 372 in Lorencia (133, 126) with GP, Zen, Jewels, Pet Panda, EXP Buff, and Box of Kundun rewards.")]
[Guid("A7D4E912-6C38-4F15-9B21-7E5C8A3D0372")]
public sealed class VeyloraQuestNpcPlugIn : IPlayerTalkToNpcPlugIn, IAttackableGotKilledPlugIn
{
    private const short QuestMasterNpcNumber = 372;
    private const bool TestMode = false;

    private static readonly ConcurrentDictionary<Guid, CharacterQuestState> States = new();

    /// <summary>
    /// Gets or sets a DB delegate that grants or extends VIP days in <c>data."AccountVip"</c>.
    /// </summary>
    public static Func<Guid, string, int, CancellationToken, Task>? GrantVipDaysAsync { get; set; }

    private static readonly QuestStage[] Quests =
    [
        // Lorencia (1-8)
        new(1, [3], "Spider", "Lorencia", 300, 10, 0, 500_000, []),
        new(2, [2], "Budge Dragon", "Lorencia", 300, 10, 0, 500_000, []),
        new(3, [0], "Bull Fighter", "Lorencia", 300, 10, 0, 750_000, []),
        new(4, [1], "Hound", "Lorencia", 300, 10, 0, 1_000_000, []),
        new(5, [4], "Elite Bull Fighter", "Lorencia", 350, 10, 0, 1_250_000, []),
        new(6, [6], "Lich", "Lorencia", 350, 10, 0, 1_500_000, []),
        new(7, [7], "Giant", "Lorencia", 350, 10, 0, 1_750_000, []),
        new(8, [14], "Skeleton Warrior", "Lorencia", 350, 10, 0, 2_000_000, []),

        // Noria (9-16)
        new(9, [26], "Goblin", "Noria", 300, 10, 0, 2_250_000, []),
        new(10, [27], "Chain Scorpion", "Noria", 300, 10, 0, 2_500_000, []),
        new(11, [30], "Forest Monster", "Noria", 300, 10, 0, 2_750_000, [new(14, 4, 0, 3, "Small Mana Potion (255)", 0, 255)]),
        new(12, [31], "Agon", "Noria", 500, 10, 0, 3_000_000, [new(13, 0, 0, 1, "Guardian Angel")]),
        new(13, [28], "Beetle Monster", "Noria", 500, 10, 0, 3_250_000, [new(14, 1, 0, 3, "Small Healing Potion (255)", 0, 255)]),
        new(14, [33], "Elite Goblin", "Noria", 500, 10, 0, 3_500_000, [new(13, 1, 0, 1, "Imp")]),
        new(15, [29], "Hunter", "Noria", 500, 10, 0, 3_750_000, [new(14, 1, 0, 3, "Small Healing Potion (255)", 0, 255)]),
        new(16, [32], "Stone Golem", "Noria", 500, 10, 0, 4_000_000, [new(14, 4, 0, 3, "Small Mana Potion (255)", 0, 255)]),

        // Devias (17-22)
        new(17, [24], "Worm", "Devias", 500, 15, 1, 6_500_000, []),
        new(18, [22], "Ice Monster", "Devias", 500, 15, 0, 7_000_000, []),
        new(19, [23], "Hommerd", "Devias", 500, 15, 0, 7_500_000, []),
        new(20, [21], "Assassin", "Devias", 600, 15, 0, 8_000_000, []),
        new(21, [19], "Yeti", "Devias", 600, 15, 0, 10_500_000, [], RewardVipTier: "SILVER", RewardVipDays: 3),
        new(22, [20], "Elite Yeti", "Devias", 3000, 30, 1, 30_000_000, [new(14, 16, 0, 1, "Jewel of Life"), new(14, 13, 0, 1, "Jewel of Bless"), new(14, 14, 0, 1, "Jewel of Soul"), new(12, 15, 0, 1, "Jewel of Chaos")]),

        // Dungeon (23-32)
        new(23, [12, 532], "Larva", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 4, 0, 3, "Small Mana Potion (255)", 0, 255)]),
        new(24, [11], "Ghost", "Dungeon", 2000, 20, 0, 15_000_000, [new(13, 0, 0, 1, "Guardian Angel")]),
        new(25, [15], "Skeleton Archer", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 1, 0, 3, "Small Healing Potion (255)", 0, 255)]),
        new(26, [16], "Elite Skeleton", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 22, 0, 1, "Jewel of Creation")]),
        new(27, [17], "Cyclops", "Dungeon", 2000, 20, 0, 15_000_000, [new(13, 1, 0, 1, "Imp")]),
        new(28, [13], "Hell Spider", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 13, 0, 1, "Jewel of Bless")]),
        new(29, [5], "Hell Hound", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 22, 0, 1, "Jewel of Creation")]),
        new(30, [9], "Thunder Lich", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 14, 0, 1, "Jewel of Soul")]),
        new(31, [10], "Dark Knight", "Dungeon", 2000, 20, 0, 15_000_000, [new(14, 13, 0, 1, "Jewel of Bless")]),
        new(32, [8], "Poison Bull", "Dungeon", 2000, 20, 1, 15_000_000, [new(14, 22, 0, 1, "Jewel of Creation")]),

        // Kalima+1 (33) - All Kalima 1 monsters (map 24)
        new(33, [144, 145, 146, 147, 148, 149, 160, 161], "Kalima 1 Monsters", "Kalima 1", 2000, 25, 1, 18_000_000, [new(0, 0, 0, 1, "Random Jewel", IsRandomJewel: true)]),

        // Atlans (34-40)
        new(34, [45], "Bahamut", "Atlans", 2500, 30, 1, 20_000_000, [new(12, 15, 0, 1, "Jewel of Chaos")]),
        new(35, [46], "Vepar", "Atlans", 2500, 30, 0, 20_000_000, [new(14, 16, 0, 1, "Jewel of Life")]),
        new(36, [47], "Valkyrie", "Atlans", 2500, 30, 0, 20_000_000, [new(14, 13, 0, 1, "Jewel of Bless")]),
        new(37, [51], "Great Bahamut", "Atlans", 2500, 30, 0, 20_000_000, [new(14, 14, 0, 1, "Jewel of Soul")]),
        new(38, [52], "Silver Valkyrie", "Atlans", 2500, 30, 0, 20_000_000, [new(14, 22, 0, 1, "Jewel of Creation")]),
        new(39, [50], "Sea Worm", "Atlans", 2500, 30, 0, 20_000_000, [new(14, 16, 0, 1, "Jewel of Life")]),
        new(40, [48], "Lizard King", "Atlans", 2500, 30, 1, 20_000_000, [new(13, 44, 0, 1, "Seal of Wealth (72h)", 72)]),

        // Kalima+2 (41) - All Kalima 2 monsters (map 25)
        new(41, [174, 175, 176, 177, 178, 179, 180, 181], "Kalima 2 Monsters", "Kalima 2", 3500, 35, 1, 15_000_000, [new(0, 0, 0, 1, "Random Jewel", IsRandomJewel: true)]),

        // Lost Tower (42-49)
        new(42, [36], "Shadow", "Lost Tower", 5000, 40, 1, 25_000_000, [new(14, 13, 0, 1, "Jewel of Bless")]),
        new(43, [39], "Poison Shadow", "Lost Tower", 5000, 40, 1, 25_000_000, [new(12, 15, 0, 1, "Jewel of Chaos")]),
        new(44, [34], "Cursed Wizard", "Lost Tower", 5000, 40, 1, 25_000_000, [new(14, 14, 0, 1, "Jewel of Soul")]),
        new(45, [41], "Death Cow", "Lost Tower", 5000, 40, 1, 25_000_000, [new(14, 13, 0, 1, "Jewel of Bless")]),
        new(46, [37], "Devil", "Lost Tower", 5000, 40, 1, 25_000_000, [new(14, 16, 0, 1, "Jewel of Life")]),
        new(47, [40], "Death Knight", "Lost Tower", 5000, 40, 1, 25_000_000, [new(13, 20, 0, 1, "Wizard's Ring (72h)", 72)]),
        new(48, [35], "Death Gorgon", "Lost Tower", 9000, 40, 2, 25_000_000, [new(14, 11, 8, 3, "Box of Kundun +1"), new(13, 76, 0, 1, "Panda Ring (96h)", 96)]),
        new(49, [38], "Balrog", "Lost Tower", 9000, 40, 2, 35_000_000, [new(14, 11, 0, 3, "Box of Luck"), new(13, 80, 0, 1, "Pet Panda (72h)", 72)]),

        // Kalima+3 (50) - All Kalima 3 monsters (map 26)
        new(50, [182, 183, 184, 185, 186, 187, 188, 189], "Kalima 3 Monsters", "Kalima 3", 9500, 70, 2, 40_000_000, [new(0, 0, 0, 1, "Random Jewel", IsRandomJewel: true)]),

        // Tarkan (51-55)
        new(51, [62], "Mutant", "Tarkan", 10000, 100, 2, 50_000_000, [new(14, 11, 9, 3, "Box of Kundun +2"), new(14, 13, 0, 3, "Jewel of Bless")]),
        new(52, [60], "Bloody Wolf", "Tarkan", 10000, 100, 2, 50_000_000, [new(13, 14, 0, 3, "Loch's Feather"), new(14, 22, 0, 10, "Jewel of Creation"), new(12, 15, 0, 10, "Jewel of Chaos")]),
        new(53, [57], "Iron Wheel", "Tarkan", 10000, 100, 2, 50_000_000, [new(14, 14, 0, 3, "Jewel of Soul"), new(14, 13, 0, 2, "Jewel of Bless")]),
        new(54, [58], "Tantallos", "Tarkan", 10000, 100, 2, 50_000_000, [new(13, 14, 1, 3, "Crest of Monarch"), new(14, 11, 9, 3, "Box of Kundun +2")]),
        new(55, [61], "Beam Knight", "Tarkan", 10000, 100, 2, 50_000_000, [new(14, 16, 0, 3, "Jewel of Life"), new(14, 13, 0, 3, "Jewel of Bless")]),

        // Kalima+4 (56) - All Kalima 4 monsters (map 27)
        new(56, [190, 191, 192, 193, 194, 195, 196, 197], "Kalima 4 Monsters", "Kalima 4", 12500, 125, 3, 55_000_000, [new(0, 0, 0, 1, "Random Jewel", IsRandomJewel: true), new(14, 11, 0, 1, "Box of Luck"), new(14, 11, 8, 3, "Box of Kundun +1"), new(14, 11, 9, 3, "Box of Kundun +2"), new(14, 11, 10, 3, "Box of Kundun +3"), new(13, 14, 0, 3, "Loch's Feather")]),

        // Icarus (57-63) - Packed 30x jewels (ItemLevel 2)
        new(57, [69], "Alquamos", "Icarus", 15000, 150, 3, 60_000_000, [new(12, 141, 2, 1, "Packed Chaos (30)"), new(12, 30, 2, 1, "Packed Bless (30)")]),
        new(58, [71], "Mega Crust", "Icarus", 16000, 160, 4, 70_000_000, [new(12, 31, 2, 1, "Packed Soul (30)"), new(12, 137, 2, 1, "Packed Creation (30)")]),
        new(59, [70], "Queen Rainer", "Icarus", 17000, 170, 5, 80_000_000, [new(12, 136, 2, 1, "Packed Life (30)"), new(14, 11, 10, 5, "Box of Kundun +3")]),
        new(60, [73], "Drakan", "Icarus", 18000, 180, 6, 90_000_000, [new(12, 136, 2, 1, "Packed Life (30)"), new(12, 141, 2, 1, "Packed Chaos (30)")]),
        new(61, [74], "Alpha Crust", "Icarus", 19000, 190, 7, 100_000_000, [new(14, 11, 10, 10, "Box of Kundun +3"), new(12, 136, 2, 1, "Packed Life (30)")]),
        new(62, [72], "Phantom Knight", "Icarus", 20000, 200, 8, 110_000_000, [new(12, 136, 2, 2, "Packed Life (30)"), new(12, 30, 2, 2, "Packed Bless (30)")]),
        new(63, [75], "Great Drakan", "Icarus", 21000, 210, 9, 120_000_000, [new(14, 11, 11, 10, "Box of Kundun +4"), new(12, 31, 2, 3, "Packed Soul (30)"), new(12, 30, 2, 3, "Packed Bless (30)")]),

        // Kalima+5 (64) - All Kalima 5 monsters (map 28)
        new(64, [260, 261, 262, 263, 264, 265, 266, 267], "Kalima 5 Monsters", "Kalima 5", 50000, 250, 15, 150_000_000, [new(14, 11, 12, 5, "Box of Kundun +5"), new(12, 31, 2, 3, "Packed Soul (30)"), new(12, 30, 2, 3, "Packed Bless (30)")]),
    ];

    /// <summary>
    /// Returns the explicit stat point reward for a given quest stage.
    /// </summary>
    /// <param name="questNumber">The 1-based quest stage number.</param>
    /// <returns>The stat point reward.</returns>
    public static int GetStatReward(int questNumber)
    {
        var clamped = Math.Clamp(questNumber, 1, Quests.Length);
        return Quests[clamped - 1].RewardStats;
    }

    /// <summary>
    /// Returns total permanent bonus stat points earned from completed Quest Master stages for a character.
    /// </summary>
    /// <param name="characterId">The character identifier.</param>
    /// <returns>Total permanent bonus stats earned across completed quests.</returns>
    public static async ValueTask<int> GetQuestBonusStatsAsync(Guid characterId)
    {
        var state = await GetOrLoadStateAsync(characterId).ConfigureAwait(false);
        if (state is null)
        {
            return 0;
        }

        var completedCount = Math.Clamp(state.QuestIndex - 1, 0, Quests.Length);
        var total = 0;
        for (var i = 1; i <= completedCount; i++)
        {
            total += GetStatReward(i);
        }

        return total;
    }

    private static int GetRequiredKills(QuestStage quest) => TestMode ? 1 : quest.RequiredKills;

    /// <summary>
    /// Gets a player's current quest summary for the <c>/quest</c> command.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns>A localized status string.</returns>
    public static async ValueTask<string> BuildStatusSummaryAsync(Player player)
    {
        if (player.SelectedCharacter is not { } character)
        {
            return string.Empty;
        }

        var state = await GetOrLoadStateAsync(character.Id).ConfigureAwait(false);
        var lang = GetLang(player);
        if (state is null)
        {
            return lang switch
            {
                "ru" => "[QUEST] Ошибка чтения прогресса заданий.",
                "tr" => "[QUEST] Gorev verisi okunamadi, lutfen tekrar deneyin.",
                _ => "[QUEST] Failed to load quest progress.",
            };
        }
        if (state.QuestIndex > Quests.Length)
        {
            return lang switch
            {
                "ru" => $"[QUEST] Все {Quests.Length} заданий Quest Master пройдены!",
                "tr" => $"[QUEST] Tum {Quests.Length} Quest Master gorevi tamamlandi!",
                _ => $"[QUEST] All {Quests.Length} Quest Master stages are complete!",
            };
        }

        var quest = Quests[state.QuestIndex - 1];
        var requiredKills = GetRequiredKills(quest);
        if (!state.IsActive)
        {
            return lang switch
            {
                "ru" => $"[QUEST #{quest.Number}/{Quests.Length}] Подойдите к Quest Master в Lorencia (133, 126), чтобы взять задание: {requiredKills}x {quest.TargetName} ({quest.MapName}).",
                "tr" => $"[QUEST #{quest.Number}/{Quests.Length}] Gorevi almak icin Lorencia (133, 126) Quest Master NPC'sine tiklayin: {requiredKills}x {quest.TargetName} ({quest.MapName}).",
                _ => $"[QUEST #{quest.Number}/{Quests.Length}] Talk to Quest Master in Lorencia (133, 126) to start: {requiredKills}x {quest.TargetName} ({quest.MapName}).",
            };
        }

        var rewardSummary = FormatRewardSummary(quest, character.CharacterClass);
        if (state.CurrentKills >= requiredKills)
        {
            return lang switch
            {
                "ru" => $"[QUEST #{quest.Number}/{Quests.Length}] Выполнено ({state.CurrentKills}/{requiredKills})! Награда: {rewardSummary}. Сдайте в Lorencia (133, 126).",
                "tr" => $"[QUEST #{quest.Number}/{Quests.Length}] Tamamlandi ({state.CurrentKills}/{requiredKills})! Odul: {rewardSummary}. Lorencia (133, 126)'dan teslim alin.",
                _ => $"[QUEST #{quest.Number}/{Quests.Length}] Complete ({state.CurrentKills}/{requiredKills})! Reward: {rewardSummary}. Turn in at Lorencia (133, 126).",
            };
        }

        return lang switch
        {
            "ru" => $"[QUEST #{quest.Number}/{Quests.Length}] Цель: {quest.TargetName} ({quest.MapName}) — {state.CurrentKills}/{requiredKills} | Награда: {rewardSummary}",
            "tr" => $"[QUEST #{quest.Number}/{Quests.Length}] Hedef: {quest.TargetName} ({quest.MapName}) — {state.CurrentKills}/{requiredKills} | Odul: {rewardSummary}",
            _ => $"[QUEST #{quest.Number}/{Quests.Length}] Target: {quest.TargetName} ({quest.MapName}) — {state.CurrentKills}/{requiredKills} | Reward: {rewardSummary}",
        };
    }

    /// <summary>
    /// Resets a character's progressive quest state back to stage #1 (used by the GM <c>/resetquest</c> command).
    /// </summary>
    /// <param name="player">The GM player executing the reset.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous operation.</returns>
    public static async ValueTask ResetQuestProgressAsync(Player player)
    {
        if (player.SelectedCharacter is not { } character)
        {
            return;
        }

        var state = States.GetOrAdd(character.Id, _ => new CharacterQuestState());
        lock (state.SyncRoot)
        {
            state.QuestIndex = 1;
            state.CurrentKills = 0;
            state.IsActive = false;
        }

        var lang = GetLang(player);
        if (!await SaveStateAsync(character.Id, state).ConfigureAwait(false))
        {
            await player.ShowBlueMessageAsync("[QUEST] Gorev sifirlama kaydedilemedi, lutfen tekrar deneyin.").ConfigureAwait(false);
            return;
        }

        await player.ShowBlueMessageAsync(lang switch
        {
            "ru" => "[QUEST] Прогресс заданий сброшен до #1 (Spider). Используйте /quest или NPC Quest Master.",
            "tr" => "[QUEST] Gorev ilerlemesi #1 (Spider) asamasina sifirlandi. /quest yazin veya Quest Master NPC'sine tiklayin.",
            _ => "[QUEST] Quest progress has been reset to #1 (Spider). Type /quest or talk to Quest Master.",
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts a new quest, shows current progress, or claims rewards and grants the next quest.
    /// Shared by NPC 372 and the <c>/quest</c> command.
    /// </summary>
    /// <param name="player">The player interacting with Quest Master.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous operation.</returns>
    public static async ValueTask InteractWithQuestMasterAsync(Player player)
    {
        if (player.SelectedCharacter is not { } character || player.Account?.IsBot == true)
        {
            return;
        }

        var state = await GetOrLoadStateAsync(character.Id).ConfigureAwait(false);
        var lang = GetLang(player);
        if (state is null)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => "[QUEST] Ошибка чтения прогресса заданий, попробуйте позже.",
                "tr" => "[QUEST] Gorev verisi okunamadi, lutfen tekrar deneyin.",
                _ => "[QUEST] Failed to load quest progress, please try again.",
            }).ConfigureAwait(false);
            return;
        }

        if (state.QuestIndex > Quests.Length)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => $"[QUEST] Вы уже прошли все {Quests.Length} заданий Quest Master!",
                "tr" => $"[QUEST] Tum {Quests.Length} Quest Master gorevini tamamladiniz!",
                _ => $"[QUEST] You have completed all {Quests.Length} Quest Master stages!",
            }).ConfigureAwait(false);
            return;
        }

        var quest = Quests[state.QuestIndex - 1];
        var requiredKills = GetRequiredKills(quest);

        if (!state.IsActive)
        {
            state.IsActive = true;
            state.CurrentKills = 0;
            if (!await SaveStateAsync(character.Id, state).ConfigureAwait(false))
            {
                state.IsActive = false;
                await player.ShowBlueMessageAsync("[QUEST] Gorev kaydedilemedi, lutfen tekrar deneyin.").ConfigureAwait(false);
                return;
            }

            await SendQuestAcceptedMessageAsync(player, quest, lang).ConfigureAwait(false);
            return;
        }

        if (state.CurrentKills < requiredKills)
        {
            await SendQuestStatusMessageAsync(player, quest, state.CurrentKills, lang).ConfigureAwait(false);
            return;
        }

        await CompleteQuestAndGrantRewardsAsync(player, character, state, quest, lang).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask PlayerTalksToNpcAsync(Player player, NonPlayerCharacter npc, NpcTalkEventArgs eventArgs)
    {
        if (npc.Definition.Number != QuestMasterNpcNumber || player.SelectedCharacter is null)
        {
            return;
        }

        eventArgs.HasBeenHandled = true;
        await InteractWithQuestMasterAsync(player).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask AttackableGotKilledAsync(IAttackable killed, IAttacker? killer)
    {
        var killerPlayer = killer switch
        {
            Bodyguard.IVeyloraBodyguard bodyguard => bodyguard.Owner,
            Player p => p,
            AttackerSurrogate surrogate when surrogate.Owner is Player owner => owner,
            _ => null,
        };
        if (killed is not Monster monster || monster.Definition is not { } monsterDef || killerPlayer is null)
        {
            return;
        }

        var monsterNumber = monsterDef.Number;
        if (killerPlayer.IsTemplatePlayer || killerPlayer.Account?.IsBot == true || killerPlayer.SelectedCharacter is not { } character)
        {
            return;
        }

        var state = await GetOrLoadStateAsync(character.Id).ConfigureAwait(false);
        if (state is null || !state.IsActive || state.QuestIndex < 1 || state.QuestIndex > Quests.Length)
        {
            return;
        }

        var quest = Quests[state.QuestIndex - 1];
        if (!quest.TargetMonsterNumbers.Contains(monsterNumber))
        {
            return;
        }

        var requiredKills = GetRequiredKills(quest);
        int updatedKills;
        bool justCompleted;
        lock (state.SyncRoot)
        {
            if (state.CurrentKills >= requiredKills)
            {
                return;
            }

            state.CurrentKills++;
            updatedKills = state.CurrentKills;
            justCompleted = updatedKills >= requiredKills;
        }

        if (justCompleted || updatedKills % 5 == 0 || requiredKills <= 5)
        {
            _ = await SaveStateAsync(character.Id, state).ConfigureAwait(false);
        }

        var lang = GetLang(killerPlayer);
        if (justCompleted)
        {
            await killerPlayer.ShowBlueMessageAsync(lang switch
            {
                "ru" => $"[QUEST #{quest.Number}] Задание выполнено ({updatedKills}/{requiredKills})! Напишите /quest или сдайте в Lorencia (133, 126).",
                "tr" => $"[QUEST #{quest.Number}] Gorev tamamlandi ({updatedKills}/{requiredKills})! Odul icin /quest yazin veya Lorencia (133, 126)'dan alin.",
                _ => $"[QUEST #{quest.Number}] Complete ({updatedKills}/{requiredKills})! Type /quest or turn in at Lorencia (133, 126).",
            }).ConfigureAwait(false);
        }
        else if (updatedKills % 5 == 0 || requiredKills <= 5 || updatedKills == 1)
        {
            await killerPlayer.ShowBlueMessageAsync(lang switch
            {
                "ru" => $"[QUEST #{quest.Number}] {quest.TargetName}: {updatedKills}/{requiredKills}",
                "tr" => $"[QUEST #{quest.Number}] {quest.TargetName}: {updatedKills}/{requiredKills}",
                _ => $"[QUEST #{quest.Number}] {quest.TargetName}: {updatedKills}/{requiredKills}",
            }).ConfigureAwait(false);
        }
    }

    private static async ValueTask<CharacterQuestState?> GetOrLoadStateAsync(Guid characterId)
    {
        if (States.TryGetValue(characterId, out var existing))
        {
            return existing;
        }

        var loaded = (QuestIndex: 1, CurrentKills: 0, IsActive: false);
        if (OfflinePlayerManager.QuestProgressLoader is { } loader)
        {
            try
            {
                loaded = await loader(characterId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Never cache a default state on DB read error so real progress is not overwritten.
                return null;
            }
        }

        var created = new CharacterQuestState
        {
            QuestIndex = Math.Clamp(loaded.QuestIndex, 1, Quests.Length + 1),
            CurrentKills = Math.Max(0, loaded.CurrentKills),
            IsActive = loaded.IsActive,
        };

        return States.GetOrAdd(characterId, created);
    }

    private static async ValueTask<bool> SaveStateAsync(Guid characterId, CharacterQuestState state)
    {
        if (OfflinePlayerManager.QuestProgressSaver is { } saver)
        {
            try
            {
                await saver(characterId, state.QuestIndex, state.CurrentKills, state.IsActive, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private static string GetLang(Player player) => player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();

    private const int LostTowerQuestStart = 42;
    private const int IcarusNewJewelQuestStart = 57;
    private const int GearRewardDurationHours = 72;

    private static readonly QuestRewardItem[] RandomJewelPool =
    [
        new(12, 15, 0, 1, "Jewel of Chaos"),
        new(14, 13, 0, 1, "Jewel of Bless"),
        new(14, 14, 0, 1, "Jewel of Soul"),
        new(14, 16, 0, 1, "Jewel of Life"),
        new(14, 22, 0, 1, "Jewel of Creation"),
    ];

    private static readonly QuestRewardItem LuckyCoinReward = new(14, 100, 0, 1, "Lucky Coin", 0, 1);

    private static readonly QuestRewardItem[] IcarusNewJewels =
    [
        new(14, 220, 0, 3, "Jewel of Luck"),
        new(14, 221, 0, 3, "Jewel of Option"),
        new(14, 222, 0, 3, "Jewel of Reoption"),
        new(14, 223, 0, 3, "Jewel of Ancient"),
        new(14, 224, 0, 3, "Jewel of Excellent"),
        new(14, 13, 0, 3, "Jewel of Bless"),
        new(14, 226, 0, 3, "Jewel of GReset"),
        new(14, 227, 0, 3, "Jewel of Wings"),
        new(14, 228, 0, 3, "Jewel of RPW Option"),
        new(14, 229, 0, 3, "Jewel of RP Excellent"),
        new(14, 230, 0, 3, "Jewel of Level"),
        new(14, 231, 0, 3, "Jewel of RPW Level"),
    ];

    private static (QuestRewardItem[] SetParts, QuestRewardItem Weapon)? GetClassLostTowerLoadout(CharacterClass? characterClass)
    {
        if (characterClass is null)
        {
            return null;
        }

        return characterClass.Number switch
        {
            0 or 2 or 3 => (
                [
                    new(7, 3, 11, 1, "Legendary Helm +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 3, 11, 1, "Legendary Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 3, 11, 1, "Legendary Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 3, 11, 1, "Legendary Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 3, 11, 1, "Legendary Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(5, 5, 11, 1, "Legendary Staff +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            4 or 6 or 7 => (
                [
                    new(7, 1, 11, 1, "Dragon Helm +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 1, 11, 1, "Dragon Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 1, 11, 1, "Dragon Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 1, 11, 1, "Dragon Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 1, 11, 1, "Dragon Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(0, 16, 11, 1, "Sword of Destruction +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            8 or 10 or 11 => (
                [
                    new(7, 14, 11, 1, "Guardian Helm +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 14, 11, 1, "Guardian Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 14, 11, 1, "Guardian Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 14, 11, 1, "Guardian Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 14, 11, 1, "Guardian Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(4, 5, 11, 1, "Silver Bow +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            12 or 13 => (
                [
                    new(8, 15, 11, 1, "Storm Crow Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 15, 11, 1, "Storm Crow Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 15, 11, 1, "Storm Crow Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 15, 11, 1, "Storm Crow Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(0, 31, 11, 1, "Rune Blade +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            16 or 17 => (
                [
                    new(7, 26, 11, 1, "Adamantine Mask +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 26, 11, 1, "Adamantine Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 26, 11, 1, "Adamantine Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 26, 11, 1, "Adamantine Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 26, 11, 1, "Adamantine Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(2, 10, 11, 1, "Great Scepter +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            20 or 22 or 23 => (
                [
                    new(7, 40, 11, 1, "Red Wing Helm +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 40, 11, 1, "Red Wing Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 40, 11, 1, "Red Wing Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(10, 40, 11, 1, "Red Wing Gloves +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 40, 11, 1, "Red Wing Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(5, 16, 11, 1, "Red Wing Stick +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            24 or 25 => (
                [
                    new(7, 59, 11, 1, "Sacred Helm +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(8, 59, 11, 1, "Sacred Armor +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(9, 59, 11, 1, "Sacred Pants +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                    new(11, 59, 11, 1, "Sacred Boots +11+L (3d)", GearRewardDurationHours, HasLuck: true),
                ],
                new(0, 32, 11, 1, "Sacred Glove +11+L (3d)", GearRewardDurationHours, HasLuck: true)),
            _ => null,
        };
    }

    private static IReadOnlyList<QuestRewardItem> GetEffectiveRewardItems(QuestStage quest, CharacterClass? characterClass)
    {
        if (quest.Number is 52 or 56 && characterClass is { Number: 16 or 17 })
        {
            return quest.RewardItems
                .Select(r => r.Group == 13 && r.Number == 14 && r.ItemLevel == 0
                    ? r with { ItemLevel = 1, Label = "Crest of Monarch" }
                    : r)
                .ToArray();
        }

        return quest.RewardItems;
    }

    private static IReadOnlyList<QuestRewardItem> ResolveRewardItems(IReadOnlyList<QuestRewardItem> rewards)
    {
        if (!rewards.Any(r => r.IsRandomJewel))
        {
            return rewards;
        }

        var resolved = new List<QuestRewardItem>(rewards.Count);
        foreach (var reward in rewards)
        {
            if (reward.IsRandomJewel)
            {
                for (var i = 0; i < reward.Count; i++)
                {
                    resolved.Add(RandomJewelPool[Random.Shared.Next(RandomJewelPool.Length)]);
                }
            }
            else
            {
                resolved.Add(reward);
            }
        }

        return resolved;
    }

    private static string FormatRewardSummary(QuestStage quest, CharacterClass? characterClass, IReadOnlyList<QuestRewardItem>? overrideItems = null)
    {
        var parts = new List<string>
        {
            $"+{GetStatReward(quest.Number)} Stat",
            $"+{quest.RewardGp} GP",
            $"{quest.RewardZen:N0} Zen",
        };
        foreach (var item in overrideItems ?? GetEffectiveRewardItems(quest, characterClass))
        {
            parts.Add($"{item.Count}x {item.Label}");
        }

        if (!string.IsNullOrEmpty(quest.RewardVipTier) && quest.RewardVipDays > 0)
        {
            parts.Add($"{quest.RewardVipDays}d {quest.RewardVipTier} VIP");
        }

        if (!string.IsNullOrEmpty(quest.RewardBuffLabel))
        {
            parts.Add(quest.RewardBuffLabel);
        }

        return string.Join(" + ", parts);
    }

    private static ValueTask SendQuestAcceptedMessageAsync(Player player, QuestStage quest, string lang)
    {
        var rewardSummary = FormatRewardSummary(quest, player.SelectedCharacter?.CharacterClass);
        var requiredKills = GetRequiredKills(quest);
        return player.ShowBlueMessageAsync(lang switch
        {
            "ru" => $"[QUEST #{quest.Number}/{Quests.Length}] Принято! Убить: {requiredKills}x {quest.TargetName} ({quest.MapName}). Награда: {rewardSummary}",
            "tr" => $"[QUEST #{quest.Number}/{Quests.Length}] Alindi! Hedef: {requiredKills}x {quest.TargetName} ({quest.MapName}). Odul: {rewardSummary}",
            _ => $"[QUEST #{quest.Number}/{Quests.Length}] Accepted! Hunt: {requiredKills}x {quest.TargetName} ({quest.MapName}). Reward: {rewardSummary}",
        });
    }

    private static ValueTask SendQuestStatusMessageAsync(Player player, QuestStage quest, int kills, string lang)
    {
        var requiredKills = GetRequiredKills(quest);
        var rewardSummary = FormatRewardSummary(quest, player.SelectedCharacter?.CharacterClass);
        return player.ShowBlueMessageAsync(lang switch
        {
            "ru" => $"[QUEST #{quest.Number}/{Quests.Length}] В процессе: {quest.TargetName} ({quest.MapName}) — {kills}/{requiredKills} | Награда: {rewardSummary}",
            "tr" => $"[QUEST #{quest.Number}/{Quests.Length}] Devam ediyor: {quest.TargetName} ({quest.MapName}) — {kills}/{requiredKills} | Odul: {rewardSummary}",
            _ => $"[QUEST #{quest.Number}/{Quests.Length}] In progress: {quest.TargetName} ({quest.MapName}) — {kills}/{requiredKills} | Reward: {rewardSummary}",
        });
    }

    private static async ValueTask CompleteQuestAndGrantRewardsAsync(Player player, Character character, CharacterQuestState state, QuestStage quest, string lang)
    {
        var effectiveRewards = ResolveRewardItems(GetEffectiveRewardItems(quest, character.CharacterClass));
        var totalRewardItems = effectiveRewards.Sum(r => r.Count);
        if (totalRewardItems > 0 && (player.Inventory is null || player.Inventory.FreeSlots.Count() < totalRewardItems))
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "ru" => $"[QUEST #{quest.Number}] Освободите минимум {totalRewardItems} ячеек в инвентаре для награды!",
                "tr" => $"[QUEST #{quest.Number}] Odul icin envanterinizde en az {totalRewardItems} bos kare acin!",
                _ => $"[QUEST #{quest.Number}] Free at least {totalRewardItems} inventory slots to claim your reward!",
            }).ConfigureAwait(false);
            return;
        }

        var requiredKills = GetRequiredKills(quest);
        int prevIndex;
        int prevKills;
        bool prevActive;
        lock (state.SyncRoot)
        {
            if (state.QuestIndex != quest.Number || state.CurrentKills < requiredKills)
            {
                return;
            }

            prevIndex = state.QuestIndex;
            prevKills = state.CurrentKills;
            prevActive = state.IsActive;
            state.QuestIndex = quest.Number + 1;
            state.CurrentKills = 0;
            state.IsActive = state.QuestIndex <= Quests.Length;
        }

        if (!await SaveStateAsync(character.Id, state).ConfigureAwait(false))
        {
            lock (state.SyncRoot)
            {
                state.QuestIndex = prevIndex;
                state.CurrentKills = prevKills;
                state.IsActive = prevActive;
            }

            await player.ShowBlueMessageAsync("[QUEST] Veritabani hatasi nedeniyle odul verilemedi, lutfen tekrar deneyin.").ConfigureAwait(false);
            return;
        }

        var createdItems = new List<Item>();
        if (totalRewardItems > 0 && player.Inventory is { } inventory)
        {
            foreach (var reward in effectiveRewards)
            {
                var def = player.GameContext.Configuration.Items.FirstOrDefault(i => i.Group == reward.Group && i.Number == reward.Number);
                if (def is null)
                {
                    continue;
                }

                for (var i = 0; i < reward.Count; i++)
                {
                    var item = player.PersistenceContext.CreateNew<Item>();
                    item.Definition = def;
                    item.Level = reward.ItemLevel;
                    item.Durability = reward.OverrideDurability ?? (def.Durability > 0 ? def.Durability : (byte)1);
                    if (reward.DurationHours > 0)
                    {
                        item.ExpiresAt = DateTime.UtcNow.AddHours(reward.DurationHours);
                    }

                    if (reward.HasLuck)
                    {
                        var luckOption = def.PossibleItemOptions
                            .SelectMany(o => o.PossibleOptions)
                            .FirstOrDefault(o => o.OptionType == ItemOptionTypes.Luck);
                        if (luckOption is not null)
                        {
                            var link = player.PersistenceContext.CreateNew<ItemOptionLink>();
                            link.ItemOption = luckOption;
                            item.ItemOptions.Add(link);
                        }
                    }
                    if (!await inventory.AddItemAsync(item).ConfigureAwait(false))
                    {
                        await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
                        foreach (var added in createdItems)
                        {
                            await inventory.RemoveItemAsync(added).ConfigureAwait(false);
                            await player.PersistenceContext.DeleteAsync(added).ConfigureAwait(false);
                        }

                        lock (state.SyncRoot)
                        {
                            state.QuestIndex = prevIndex;
                            state.CurrentKills = prevKills;
                            state.IsActive = prevActive;
                        }

                        await SaveStateAsync(character.Id, state).ConfigureAwait(false);
                        await player.ShowBlueMessageAsync(lang switch
                        {
                            "ru" => $"[QUEST #{quest.Number}] Недостаточно места в инвентаре!",
                            "tr" => $"[QUEST #{quest.Number}] Envanterde yeterli yer yok!",
                            _ => $"[QUEST #{quest.Number}] Not enough space in inventory!",
                        }).ConfigureAwait(false);
                        return;
                    }

                    createdItems.Add(item);
                }
            }

            foreach (var item in createdItems)
            {
                await player.InvokeViewPlugInAsync<IItemAppearPlugIn>(p => p.ItemAppearAsync(item)).ConfigureAwait(false);
            }
        }

        var statReward = GetStatReward(quest.Number);
        if (statReward > 0)
        {
            character.LevelUpPoints += statReward;
            await player.InvokeViewPlugInAsync<IUpdateLevelPlugIn>(p => p.UpdateLevelAsync()).ConfigureAwait(false);
        }

        if (player.Account is { } account && quest.RewardGp > 0)
        {
            await player.RunPersistenceExclusiveAsync(() =>
            {
                account.GoblinPoints = (int)Math.Min((long)account.GoblinPoints + quest.RewardGp, int.MaxValue);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }

        var maxMoney = player.GameContext.Configuration.MaximumInventoryMoney;
        var zenSpace = Math.Max(0, maxMoney - player.Money);
        var zenToGrant = Math.Min(quest.RewardZen, zenSpace);
        if (zenToGrant > 0 && player.TryAddMoney(zenToGrant))
        {
            await player.InvokeViewPlugInAsync<IUpdateMoneyPlugIn>(p => p.UpdateMoneyAsync()).ConfigureAwait(false);
        }

        if (player.Account is { } vipAccount
            && !string.IsNullOrEmpty(quest.RewardVipTier)
            && quest.RewardVipDays > 0
            && GrantVipDaysAsync is { } grantVip)
        {
            try
            {
                await grantVip(vipAccount.GetId(), quest.RewardVipTier, quest.RewardVipDays, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogWarning(ex, "Failed to grant {Days}d {Tier} VIP for quest #{Quest} to {Account}.", quest.RewardVipDays, quest.RewardVipTier, quest.Number, vipAccount.LoginName);
            }
        }

        if (quest.RewardBuffEffectNumber is { } effectNumber
            && quest.RewardBuffHours > 0
            && player.Attributes is { } attributes
            && player.GameContext.Configuration.MagicEffects.FirstOrDefault(e => e.Number == effectNumber) is { } effectDef)
        {
            if (player.MagicEffectList.TryGetActiveEffectOfSubType(effectDef.SubType) is { } existingEffect)
            {
                await existingEffect.DisposeAsync().ConfigureAwait(false);
            }

            var boosts = effectDef.PowerUpDefinitions
                .Where(def => def.Boost is not null && def.TargetAttribute is not null)
                .Select(def => new MagicEffect.ElementWithTarget(attributes.CreateElement(def), def.TargetAttribute!))
                .ToArray();
            if (boosts.Length > 0)
            {
                var effect = new MagicEffect(TimeSpan.FromHours(quest.RewardBuffHours), effectDef, boosts);
                await player.MagicEffectList.AddEffectAsync(effect).ConfigureAwait(false);
            }
        }

        await player.ForEachWorldObserverAsync<IShowItemDropEffectPlugIn>(p => p.ShowEffectAsync(ItemDropEffect.Fireworks, player.Position), true).ConfigureAwait(false);

        await player.SaveProgressAsync().ConfigureAwait(false);

        var rewardText = FormatRewardSummary(quest, character.CharacterClass, effectiveRewards);
        await player.ShowBlueMessageAsync(lang switch
        {
            "ru" => $"[QUEST #{quest.Number}] Награда получена: {rewardText}!",
            "tr" => $"[QUEST #{quest.Number}] Odul alindi: {rewardText}!",
            _ => $"[QUEST #{quest.Number}] Reward claimed: {rewardText}!",
        }).ConfigureAwait(false);

        if (quest.Number == Quests.Length)
        {
            var announce = $"[QUEST MASTER] {character.Name} completed all {Quests.Length} quests!";
            await player.GameContext.SendGlobalMessageAsync(announce, MessageType.GoldenCenter).ConfigureAwait(false);
            return;
        }

        var nextQuest = Quests[state.QuestIndex - 1];
        await SendQuestAcceptedMessageAsync(player, nextQuest, lang).ConfigureAwait(false);
    }

    private sealed record QuestRewardItem(byte Group, short Number, byte ItemLevel, int Count, string Label, int DurationHours = 0, byte? OverrideDurability = null, bool HasLuck = false, bool IsRandomJewel = false);

    private sealed record QuestStage(
        int Number,
        short[] TargetMonsterNumbers,
        string TargetName,
        string MapName,
        int RequiredKills,
        int RewardStats,
        int RewardGp,
        int RewardZen,
        QuestRewardItem[] RewardItems,
        short? RewardBuffEffectNumber = null,
        int RewardBuffHours = 0,
        string? RewardBuffLabel = null,
        string? RewardVipTier = null,
        int RewardVipDays = 0);

    private sealed class CharacterQuestState
    {
        public object SyncRoot { get; } = new();

        public int QuestIndex { get; set; }

        public int CurrentKills { get; set; }

        public bool IsActive { get; set; }
    }
}
