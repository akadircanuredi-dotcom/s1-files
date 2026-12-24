// <copyright file="VeyloraBossDropService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.Linq;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;

/// <summary>
/// Custom Season 1 boss and invasion drop tables (Bug #35).
/// Called directly from <see cref="DefaultDropGenerator"/> so boss kills never double-drop.
/// </summary>
public static class VeyloraBossDropService
{
    private const uint FiveMillionZen = 5_000_000;
    private const byte MaxPotionStack = 255;

    private readonly record struct ItemSpec(byte Group, short Number, byte Level = 0, byte? Durability = null);

    private static readonly ItemSpec[] Jewels =
    [
        new(14, 13), // Jewel of Bless
        new(14, 14), // Jewel of Soul
        new(12, 15), // Jewel of Chaos
        new(14, 16), // Jewel of Life
        new(14, 22), // Jewel of Creation
    ];

    private static readonly ItemSpec[] IceQueenSetItems =
    [
        // Eclipse Set (DW): Helm, Armor, Pants, Gloves, Boots
        new(7, 35), new(8, 35), new(9, 35), new(10, 35), new(11, 35),
        // Ashcrow Set (DK): Helm, Armor, Pants, Gloves, Boots
        new(7, 34), new(8, 34), new(9, 34), new(10, 34), new(11, 34),
        // Iris Set (Elf): Helm, Armor, Pants, Gloves, Boots
        new(7, 36), new(8, 36), new(9, 36), new(10, 36), new(11, 36),
        // Valiant Set (MG): Armor, Pants, Gloves, Boots
        new(8, 37), new(9, 37), new(10, 37), new(11, 37),
        // Glorious Set (DL): Helm, Armor, Pants, Gloves, Boots
        new(7, 38), new(8, 38), new(9, 38), new(10, 38), new(11, 38),
    ];

    private static readonly ItemSpec[] GorgonWeapons =
    [
        new(5, 8),  // Staff of Destruction
        new(0, 16), // Sword of Destruction
        new(4, 22), // Albatross Bow
        new(0, 25), // Sword Dancer
        new(2, 15), // Shining Scepter
    ];

    private static readonly ItemSpec[] HydraItems =
    [
        new(13, 14, 0), // Loch's Feather
        new(13, 14, 1), // Crest of Monarch
        new(14, 13),    // Bless
        new(14, 14),    // Soul
        new(12, 15),    // Chaos
        new(14, 16),    // Life
        new(14, 22),    // Creation
    ];

    private static readonly ItemSpec[] ChaosWeapons =
    [
        new(2, 6, 4), // Chaos Dragon Axe +4
        new(4, 6, 4), // Chaos Nature Bow +4
        new(5, 7, 4), // Chaos Lightning Staff +4
    ];

    private static readonly ItemSpec[] ZaikanSetItems =
    [
        // Grand Soul (SM)
        new(7, 18), new(8, 18), new(9, 18), new(10, 18), new(11, 18),
        // Black Dragon (BK)
        new(7, 16), new(8, 16), new(9, 16), new(10, 16), new(11, 16),
        // Dark Phoenix (BK)
        new(7, 17), new(8, 17), new(9, 17), new(10, 17), new(11, 17),
        // Divine (Elf)
        new(7, 19), new(8, 19), new(9, 19), new(10, 19), new(11, 19),
        // Thunder Hawk (MG)
        new(8, 20), new(9, 20), new(10, 20), new(11, 20),
        // Dark Steel (DL)
        new(7, 27), new(8, 27), new(9, 27), new(10, 27), new(11, 27),
    ];

    private static readonly ItemSpec[] DeathBeamKnightWeaponsAndShields =
    [
        new(0, 17), // Dark Breaker
        new(3, 10), // Dragon Spear
        new(4, 17), // Celestial Bow
        new(4, 16), // Saint Crossbow
        new(5, 9),  // Dragon Soul Staff
        new(5, 13), // Platina Staff
        new(2, 11), // Lord Scepter
        new(0, 18), // Thunder Blade
        new(0, 31), // Rune Blade
        new(6, 21), // Cross Shield
        new(6, 16), // Elemental Shield
        new(6, 15), // Grand Soul Shield
        new(6, 13), // Dragon Shield
        new(6, 11), // Serpent Shield
    ];

    private static readonly ItemSpec[] DarkPhoenixWeapons =
    [
        new(5, 11), // Staff of Kundun
        new(0, 20), // Knight Blade
        new(4, 20), // Arrow Viper Bow
        new(4, 19), // Great Reign Crossbow
        new(0, 21), // Dark Reign Blade
        new(2, 12), // Great Lord Scepter
    ];

    private static readonly ItemSpec[] DarkPhoenixShieldSetItems =
    [
        // Dark Soul (SM)
        new(7, 22), new(8, 22), new(9, 22), new(10, 22), new(11, 22),
        // Great Dragon (BK)
        new(7, 21), new(8, 21), new(9, 21), new(10, 21), new(11, 21),
        // Red Spirit (Elf)
        new(7, 24), new(8, 24), new(9, 24), new(10, 24), new(11, 24),
        // Hurricane (MG)
        new(8, 23), new(9, 23), new(10, 23), new(11, 23),
        // Dark Master (DL)
        new(7, 28), new(8, 28), new(9, 28), new(10, 28), new(11, 28),
    ];

    private static readonly ItemSpec[] MiniGoldenRarePetsAndRings =
    [
        new(13, 80, 0, 255),  // Pet Panda
        new(13, 123, 0, 255), // Pet Skeleton
        new(13, 76, 0, 255),  // Panda Transformation Ring
        new(13, 122, 0, 255), // Skeleton Transformation Ring
    ];

    private static readonly ItemSpec[] GorgonPool = [.. Jewels, .. GorgonWeapons];
    private static readonly ItemSpec[] DeathBeamKnightPool = [.. Jewels, .. DeathBeamKnightWeaponsAndShields];

    /// <summary>
    /// Attempts to generate custom boss/invasion drops for the specified monster.
    /// Returns <c>true</c> if the monster is managed by this service (even if only money dropped).
    /// </summary>
    public static bool TryGenerateDrops(
        MonsterDefinition monster,
        GameConfiguration config,
        IRandomizer randomizer,
        out IEnumerable<Item> items,
        out uint? money)
    {
        items = [];
        money = null;

        var list = new List<Item>(4);
        uint totalMoney = 0;

        switch (monster.Number)
        {
            case 25: // Ice Queen — 3 random set items, +luck 20%
                for (var i = 0; i < 3; i++)
                {
                    var spec = IceQueenSetItems[randomizer.NextInt(0, IceQueenSetItems.Length)];
                    var item = CreateItem(config, spec);
                    if (item is not null)
                    {
                        if (randomizer.NextRandomBool(20))
                        {
                            AddLuck(item);
                        }

                        list.Add(item);
                    }
                }

                break;

            case 18: // Gorgon — 3 random items (Jewels + Weapons); weapon: +luck+skill 10%, else +skill 20% or +luck 20%
                for (var i = 0; i < 3; i++)
                {
                    var spec = GorgonPool[randomizer.NextInt(0, GorgonPool.Length)];
                    var item = CreateItem(config, spec);
                    if (item is not null)
                    {
                        if (IsEquipment(spec))
                        {
                            var roll = randomizer.NextInt(0, 100);
                            if (roll < 10)
                            {
                                AddLuck(item);
                                AddSkill(item);
                            }
                            else if (roll < 30)
                            {
                                AddSkill(item);
                            }
                            else if (roll < 50)
                            {
                                AddLuck(item);
                            }
                        }

                        list.Add(item);
                    }
                }

                break;

            case 49: // Hydra — 3 random items (Feather / Crest / Jewels)
                for (var i = 0; i < 3; i++)
                {
                    var spec = HydraItems[randomizer.NextInt(0, HydraItems.Length)];
                    if (CreateItem(config, spec) is { } item)
                    {
                        list.Add(item);
                    }
                }

                break;

            case 67: // Metal Balrog — 1 random Chaos Weapon (+4+add / +4+luck+add / +4+luck+skill+add) or Jewel
                {
                    var chaosCount = ChaosWeapons.Length;
                    var idx = randomizer.NextInt(0, chaosCount + Jewels.Length);
                    if (idx < chaosCount)
                    {
                        var item = CreateItem(config, ChaosWeapons[idx]);
                        if (item is not null)
                        {
                            var tier = randomizer.NextInt(0, 3);
                            AddAdditionalOption(item, randomizer);
                            if (tier >= 1)
                            {
                                AddLuck(item);
                            }

                            if (tier >= 2)
                            {
                                AddSkill(item);
                            }

                            list.Add(item);
                        }
                    }
                    else if (CreateItem(config, Jewels[idx - chaosCount]) is { } jewel)
                    {
                        list.Add(jewel);
                    }
                }

                break;

            case 59: // Zaikan — 3 random set items: +luck 35%, +luck+add 15%, no luck 50%
                for (var i = 0; i < 3; i++)
                {
                    var spec = ZaikanSetItems[randomizer.NextInt(0, ZaikanSetItems.Length)];
                    var item = CreateItem(config, spec);
                    if (item is not null)
                    {
                        var roll = randomizer.NextInt(0, 100);
                        if (roll < 35)
                        {
                            AddLuck(item);
                        }
                        else if (roll < 50)
                        {
                            AddLuck(item);
                            AddAdditionalOption(item, randomizer);
                        }

                        list.Add(item);
                    }
                }

                break;

            case 63: // Death Beam Knight — Weapon/Shield (+luck 100% / +skill+luck 50% / +skill+luck+add 30%) or Jewel
                {
                    var spec = DeathBeamKnightPool[randomizer.NextInt(0, DeathBeamKnightPool.Length)];
                    var item = CreateItem(config, spec);
                    if (item is not null)
                    {
                        if (IsEquipment(spec))
                        {
                            AddLuck(item);
                            var roll = randomizer.NextInt(0, 100);
                            if (roll < 30)
                            {
                                AddSkill(item);
                                AddAdditionalOption(item, randomizer);
                            }
                            else if (roll < 50)
                            {
                                AddSkill(item);
                            }
                        }

                        list.Add(item);
                    }
                }

                break;

            case 77: // Dark Phoenix — 1 Weapon (+luck 70%, +skill+luck 50%, +skill+luck+add 30%) + 1 Set item (+luck 50%, merged from Dark Phoenix Shield 76)
                {
                    var wSpec = DarkPhoenixWeapons[randomizer.NextInt(0, DarkPhoenixWeapons.Length)];
                    var weapon = CreateItem(config, wSpec);
                    if (weapon is not null)
                    {
                        var roll = randomizer.NextInt(0, 100);
                        if (roll < 30)
                        {
                            AddLuck(weapon);
                            AddSkill(weapon);
                            AddAdditionalOption(weapon, randomizer);
                        }
                        else if (roll < 50)
                        {
                            AddLuck(weapon);
                            AddSkill(weapon);
                        }
                        else if (roll < 70)
                        {
                            AddLuck(weapon);
                        }

                        list.Add(weapon);
                    }

                    var sSpec = DarkPhoenixShieldSetItems[randomizer.NextInt(0, DarkPhoenixShieldSetItems.Length)];
                    var setItem = CreateItem(config, sSpec);
                    if (setItem is not null)
                    {
                        if (randomizer.NextRandomBool(50))
                        {
                            AddLuck(setItem);
                        }

                        list.Add(setItem);
                    }
                }

                break;

            case 76: // Dark Phoenix Shield — Set item, +luck 50%
                {
                    var spec = DarkPhoenixShieldSetItems[randomizer.NextInt(0, DarkPhoenixShieldSetItems.Length)];
                    var item = CreateItem(config, spec);
                    if (item is not null)
                    {
                        if (randomizer.NextRandomBool(50))
                        {
                            AddLuck(item);
                        }

                        list.Add(item);
                    }
                }

                break;

            case 44: // Red Dragon — 3 random drops from: Jewel / 5kk Zen / Large Heal+0(255) / Large Mana+0(255)
                for (var i = 0; i < 3; i++)
                {
                    var choice = randomizer.NextInt(0, 4);
                    switch (choice)
                    {
                        case 0: // Jewel
                            if (CreateItem(config, Jewels[randomizer.NextInt(0, Jewels.Length)]) is { } jewel)
                            {
                                list.Add(jewel);
                            }

                            break;
                        case 1: // 5,000,000 Zen
                            totalMoney += FiveMillionZen;
                            break;
                        case 2: // Large Healing Potion +0 (255)
                            if (CreateItem(config, new(14, 3, 0, MaxPotionStack)) is { } heal)
                            {
                                list.Add(heal);
                            }

                            break;
                        default: // Large Mana Potion +0 (255)
                            if (CreateItem(config, new(14, 6, 0, MaxPotionStack)) is { } mana)
                            {
                                list.Add(mana);
                            }

                            break;
                    }
                }

                break;

            case 135: // White Wizard — Wizard's Ring
                if (CreateItem(config, new(13, 20, 0)) is { } wizardRing)
                {
                    list.Add(wizardRing);
                }

                break;

            case 136: // Destructive Ogre Soldier — 1x Large Healing Potion +0 (255)
                if (CreateItem(config, new(14, 3, 0, MaxPotionStack)) is { } ogreHeal)
                {
                    list.Add(ogreHeal);
                }

                break;

            case 137: // Destructive Ogre Archer — 1x Large Mana Potion +0 (255)
                if (CreateItem(config, new(14, 6, 0, MaxPotionStack)) is { } ogreMana)
                {
                    list.Add(ogreMana);
                }

                break;

            case 43: // Golden Budge Dragon — Box of Luck
                if (CreateItem(config, new(14, 11, 0)) is { } boxLuck)
                {
                    list.Add(boxLuck);
                }

                break;

            case 78: // Golden Goblin — Box of Kundun +1
                if (CreateItem(config, new(14, 11, 8)) is { } box1)
                {
                    list.Add(box1);
                }

                break;

            case 53: // Golden Titan — Box of Kundun +2
                if (CreateItem(config, new(14, 11, 9)) is { } box2)
                {
                    list.Add(box2);
                }

                break;

            case 54: // Golden Soldier (Mini Golden Soldier) — 1 item: 3% Panda/Skeleton pet/ring, else Zen 5kk or Jewel
                if (randomizer.NextRandomBool(3))
                {
                    var spec = MiniGoldenRarePetsAndRings[randomizer.NextInt(0, MiniGoldenRarePetsAndRings.Length)];
                    if (CreateItem(config, spec) is { } rareItem)
                    {
                        list.Add(rareItem);
                    }
                }
                else if (randomizer.NextRandomBool(50))
                {
                    totalMoney += FiveMillionZen;
                }
                else if (CreateItem(config, Jewels[randomizer.NextInt(0, Jewels.Length)]) is { } soldierJewel)
                {
                    list.Add(soldierJewel);
                }

                break;

            case 79: // Golden Dragon — Box of Kundun +3
                if (CreateItem(config, new(14, 11, 10)) is { } box3)
                {
                    list.Add(box3);
                }

                break;

            case 80: // Golden Lizard King (Weekly) — Box of Kundun +4
                if (CreateItem(config, new(14, 11, 11)) is { } box4)
                {
                    list.Add(box4);
                }

                break;

            case 82: // Golden Tantallos (Weekly) — Box of Kundun +5
                if (CreateItem(config, new(14, 11, 12)) is { } box5)
                {
                    list.Add(box5);
                }

                break;

            default:
                return false;
        }

        items = list;
        money = totalMoney > 0 ? totalMoney : null;
        return true;
    }

    private static bool IsEquipment(ItemSpec spec) => spec.Group <= 11;

    private static Item? CreateItem(GameConfiguration config, ItemSpec spec)
    {
        var def = config.Items.FirstOrDefault(i => i.Group == spec.Group && i.Number == spec.Number);
        if (def is null || !def.IsActive)
        {
            return null;
        }

        var item = new TemporaryItem
        {
            Definition = def,
            Level = Math.Min(spec.Level, def.MaximumItemLevel),
        };

        item.Durability = spec.Durability ?? item.GetMaximumDurabilityOfOnePiece();
        return item;
    }

    private static void AddLuck(Item item)
    {
        var luck = item.Definition?.PossibleItemOptions
            .Where(o => o.PossibleOptions.Any(po => Equals(po.OptionType, ItemOptionTypes.Luck)))
            .SelectMany(o => o.PossibleOptions)
            .FirstOrDefault(po => Equals(po.OptionType, ItemOptionTypes.Luck));

        if (luck is not null && item.ItemOptions.All(l => !Equals(l.ItemOption?.OptionType, ItemOptionTypes.Luck)))
        {
            item.ItemOptions.Add(new ItemOptionLink { ItemOption = luck, Level = 0 });
        }
    }

    private static void AddSkill(Item item)
    {
        if (item.CanHaveSkill())
        {
            item.HasSkill = true;
        }
    }

    private static void AddAdditionalOption(Item item, IRandomizer randomizer)
    {
        var opt = item.Definition?.PossibleItemOptions
            .Where(o => o.PossibleOptions.Any(po => Equals(po.OptionType, ItemOptionTypes.Option)))
            .SelectMany(o => o.PossibleOptions)
            .Where(po => Equals(po.OptionType, ItemOptionTypes.Option))
            .SelectRandom(randomizer);

        if (opt is null || item.ItemOptions.Any(l => Equals(l.ItemOption?.OptionType, ItemOptionTypes.Option)))
        {
            return;
        }

        var maxLevel = opt.LevelDependentOptions.Count > 0
            ? Math.Min(4, opt.LevelDependentOptions.Max(ldo => ldo.Level))
            : 1;
        var level = randomizer.NextInt(1, Math.Max(1, maxLevel) + 1);
        item.ItemOptions.Add(new ItemOptionLink { ItemOption = opt, Level = level });
    }
}
