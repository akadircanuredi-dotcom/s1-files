// <copyright file="VeyloraBodyguardGearService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Synchronizes a rented bodyguard's level, normal (0-reset) stats, class skills,
/// and temporary <c>+0..+3</c> normal equipment with its owner's character level.
/// </summary>
public static class VeyloraBodyguardGearService
{
    private const byte ArmorGroupHelm = 7;
    private const byte ArmorGroupChest = 8;
    private const byte ArmorGroupPants = 9;
    private const byte ArmorGroupGloves = 10;
    private const byte ArmorGroupBoots = 11;
    private const byte BowGroup = 4;
    private const byte StaffGroup = 5;

    /// <summary>
    /// Supported Season 6 class definitions mapped to canonical codes and base <see cref="CharacterClass.Number"/>.
    /// </summary>
    public static readonly IReadOnlyList<BodyguardClassSpec> SupportedClasses =
    [
        new("BK", "Blade / Dark Knight", 4, false, (30, 30, 25, 15, 0), [41, 43, 42]),
        new("SM", "Dark / Soul Master", 0, false, (10, 25, 10, 55, 0), [9, 39, 14]),
        new("ELF", "Fairy / Muse Elf", 8, false, (15, 45, 10, 30, 0), [24, 235, 26, 27, 28]),
        new("MG", "Magic Gladiator", 12, true, (35, 30, 15, 20, 0), [56, 55, 9]),
        new("DL", "Dark Lord", 16, true, (30, 25, 15, 20, 10), [61, 62, 65]),
        new("SUM", "Summoner", 20, false, (10, 25, 15, 50, 0), [215, 223, 214, 217]),
        new("RF", "Rage Fighter", 24, true, (35, 30, 25, 10, 0), [262, 263, 260]),
    ];

    /// <summary>
    /// Resolves a user-entered class token (<c>bk</c>, <c>dk</c>, <c>sm</c>, <c>elf</c>, <c>mg</c>, <c>dl</c>, <c>sum</c>, <c>rf</c>)
    /// to its <see cref="BodyguardClassSpec"/>.
    /// </summary>
    public static BodyguardClassSpec? ResolveClassSpec(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var normalized = token.Trim().ToUpperInvariant() switch
        {
            "DK" => "BK",
            "DW" => "SM",
            "FE" => "ELF",
            "SUMM" or "SMN" => "SUM",
            var other => other,
        };

        return SupportedClasses.FirstOrDefault(c => c.Code.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Calculates total level-up stat points (strictly 0 reset stats) and balanced per-stat allocation.
    /// </summary>
    public static (int Strength, int Agility, int Vitality, int Energy, int Leadership) ComputeStats(
        BodyguardClassSpec spec,
        CharacterClass characterClass,
        int level,
        int minStr = 0,
        int minAgi = 0,
        int minVit = 0,
        int minEne = 0,
        int minCmd = 0)
    {
        var clampedLevel = Math.Clamp(level, 1, 400);
        var baseStr = GetBaseStat(characterClass, Stats.BaseStrength, 20);
        var baseAgi = GetBaseStat(characterClass, Stats.BaseAgility, 20);
        var baseVit = GetBaseStat(characterClass, Stats.BaseVitality, 20);
        var baseEne = GetBaseStat(characterClass, Stats.BaseEnergy, 15);
        var baseCmd = characterClass.StatAttributes.Any(a => a.Attribute == Stats.BaseLeadership)
            ? GetBaseStat(characterClass, Stats.BaseLeadership, 15)
            : 0;

        var totalBudget = (int)((clampedLevel - 1) * (spec.SevenPointsPerLevel ? 7 : 5) * 1.40);

        // Reserve points needed beyond base stats so gear & skills always meet requirements.
        var reqStr = Math.Max(0, minStr - baseStr);
        var reqAgi = Math.Max(0, minAgi - baseAgi);
        var reqVit = Math.Max(0, minVit - baseVit);
        var reqEne = Math.Max(0, minEne - baseEne);
        var reqCmd = baseCmd > 0 ? Math.Max(0, minCmd - baseCmd) : 0;

        var reserved = reqStr + reqAgi + reqVit + reqEne + reqCmd;
        if (reserved > totalBudget)
        {
            // Scale down proportionally if requirements exceed level budget (shouldn't happen with level-appropriate gear).
            var scale = totalBudget / (double)reserved;
            reqStr = (int)(reqStr * scale);
            reqAgi = (int)(reqAgi * scale);
            reqVit = (int)(reqVit * scale);
            reqEne = (int)(reqEne * scale);
            reqCmd = (int)(reqCmd * scale);
            reserved = reqStr + reqAgi + reqVit + reqEne + reqCmd;
        }

        var remaining = Math.Max(0, totalBudget - reserved);
        var (wStr, wAgi, wVit, wEne, wCmd) = spec.StatWeights;
        var weightSum = wStr + wAgi + wVit + wEne + wCmd;

        var addStr = reqStr + (remaining * wStr / weightSum);
        var addAgi = reqAgi + (remaining * wAgi / weightSum);
        var addVit = reqVit + (remaining * wVit / weightSum);
        var addEne = reqEne + (remaining * wEne / weightSum);
        var addCmd = baseCmd > 0 ? reqCmd + (remaining * wCmd / weightSum) : 0;

        // Assign any integer rounding remainder to the primary combat stat.
        var spent = addStr + addAgi + addVit + addEne + addCmd;
        var leftover = Math.Max(0, totalBudget - spent);
        if (spec.Code is "SM" or "SUM")
        {
            addEne += leftover;
        }
        else if (spec.Code == "ELF")
        {
            addAgi += leftover;
        }
        else
        {
            addStr += leftover;
        }

        // Balance cap for Elf Energy so Greater Defense/Damage & Heal stay supportive, never OP.
        if (spec.Code == "ELF" && baseEne + addEne > 900)
        {
            var excess = (baseEne + addEne) - 900;
            addEne -= excess;
            addAgi += excess;
        }

        return (baseStr + addStr, baseAgi + addAgi, baseVit + addVit, baseEne + addEne, baseCmd > 0 ? baseCmd + addCmd : 0);
    }

    /// <summary>
    /// Computes the normal item upgrade level (<c>+2</c> to <c>+7</c>) for a given character level.
    /// </summary>
    public static byte GetTargetItemLevel(int level) => Math.Clamp(level, 1, 400) switch
    {
        < 60 => 2,
        < 160 => 4,
        < 280 => 6,
        _ => 7,
    };

    /// <summary>
    /// Selects and applies level-synced stats, skills, and temporary <c>+0..+3</c> normal equipment on the bodyguard.
    /// </summary>
    public static async ValueTask ApplyLevelStatsAndGearAsync(
        Player bot,
        BodyguardClassSpec spec,
        GameConfiguration configuration,
        int targetLevel,
        bool isFullInit = false)
    {
        if (bot.SelectedCharacter is not { } character
            || character.CharacterClass is not { } charClass
            || bot.Attributes is not { } attributes)
        {
            return;
        }

        var clampedLevel = Math.Clamp(targetLevel, 1, 400);
        var itemLevel = GetTargetItemLevel(clampedLevel);

        // Pick best affordable normal weapon and armor set (drop level <= min(targetLevel, 220) so normal items stay balanced).
        var maxDropLevel = Math.Max(1, Math.Min(clampedLevel, 220));
        var weapon = ChooseWeapon(configuration, charClass, spec, maxDropLevel);
        var armorPieces = ChooseArmorSet(configuration, charClass, maxDropLevel);

        int reqStr = 0, reqAgi = 0, reqVit = 0, reqEne = 0, reqCmd = 0;
        void AccumulateRequirements(ItemDefinition? def)
        {
            if (def is null)
            {
                return;
            }

            var probe = new TemporaryItem { Definition = def, Level = itemLevel };
            foreach (var (attr, req) in probe.GetRequirements(configuration))
            {
                if (attr == Stats.BaseStrength)
                {
                    reqStr = Math.Max(reqStr, req);
                }
                else if (attr == Stats.BaseAgility)
                {
                    reqAgi = Math.Max(reqAgi, req);
                }
                else if (attr == Stats.BaseVitality)
                {
                    reqVit = Math.Max(reqVit, req);
                }
                else if (attr == Stats.BaseEnergy)
                {
                    reqEne = Math.Max(reqEne, req);
                }
                else if (attr == Stats.BaseLeadership)
                {
                    reqCmd = Math.Max(reqCmd, req);
                }
            }
        }

        AccumulateRequirements(weapon);
        foreach (var piece in armorPieces.Values)
        {
            AccumulateRequirements(piece);
        }

        var (str, agi, vit, ene, cmd) = ComputeStats(spec, charClass, clampedLevel, reqStr, reqAgi, reqVit, reqEne, reqCmd);

        attributes[Stats.Level] = clampedLevel;
        attributes[Stats.MasterLevel] = 0;
        attributes[Stats.Resets] = 0;
        character.LevelUpPoints = 0;
        attributes[Stats.BaseStrength] = str;
        attributes[Stats.BaseAgility] = agi;
        attributes[Stats.BaseVitality] = vit;
        attributes[Stats.BaseEnergy] = ene;
        if (charClass.StatAttributes.Any(a => a.Attribute == Stats.BaseLeadership))
        {
            attributes[Stats.BaseLeadership] = cmd;
        }

        // Sync skills eligible at current level.
        if (bot.SkillList is SkillList skillList)
        {
            foreach (var skillNum in spec.SkillNumbers)
            {
                var skillDef = configuration.Skills.FirstOrDefault(s => s.Number == skillNum);
                if (skillDef is null || !skillDef.QualifiedCharacters.Contains(charClass))
                {
                    continue;
                }

                // Require energy/level fit only through skill scroll/orb if present, or gentle level gates for top skills.
                var minLevel = skillNum switch
                {
                    9 or 41 or 24 or 56 or 61 or 215 or 262 => 10,
                    39 or 43 or 235 or 55 or 214 or 263 => 60,
                    14 or 42 or 62 or 65 or 223 or 217 => 120,
                    _ => 1,
                };

                if (clampedLevel >= minLevel && !skillList.ContainsSkill((ushort)skillNum))
                {
                    await skillList.AddInMemorySkillAsync(skillDef).ConfigureAwait(false);
                }
            }
        }

        // Sync temporary +0..+3 normal equipment cleanly (no wings, no rings/pendants, no exc/anc/socket/harmony).
        if (bot.Inventory is { } inventory)
        {
            var existingLevel = character.Inventory?.Items.FirstOrDefault(i => i.ItemSlot < InventoryConstants.EquippableSlotsCount)?.Level ?? 255;
            if (isFullInit || existingLevel != itemLevel || DesiredGearChanged(inventory, weapon, armorPieces))
            {
                foreach (var oldItem in inventory.Items.Where(i => i.ItemSlot < InventoryConstants.EquippableSlotsCount).ToList())
                {
                    await inventory.RemoveItemAsync(oldItem).ConfigureAwait(false);
                }

                if (weapon is not null)
                {
                    if (weapon.Group == BowGroup)
                    {
                        await AddTempEquippedItemAsync(inventory, InventoryConstants.RightHandSlot, weapon, itemLevel).ConfigureAwait(false);
                        var isCrossbow = weapon.Number is >= 8 and <= 14 or 16 or 18;
                        var ammoNumber = (short)(isCrossbow ? 7 : 15);
                        var ammoDef = configuration.Items.FirstOrDefault(d => d.Group == BowGroup && d.Number == ammoNumber);
                        if (ammoDef is not null)
                        {
                            await AddTempEquippedItemAsync(inventory, InventoryConstants.LeftHandSlot, ammoDef, 0, durability: 255).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await AddTempEquippedItemAsync(inventory, InventoryConstants.LeftHandSlot, weapon, itemLevel).ConfigureAwait(false);
                    }
                }

                foreach (var (slot, def) in armorPieces)
                {
                    await AddTempEquippedItemAsync(inventory, slot, def, itemLevel).ConfigureAwait(false);
                }

                // Add potions in backpack for MU Helper HealingHandler (never dropped/traded because IsTemplatePlayer).
                await EnsurePotionStackAsync(inventory, configuration, 3, InventoryConstants.EquippableSlotsCount).ConfigureAwait(false);
                await EnsurePotionStackAsync(inventory, configuration, 6, (byte)(InventoryConstants.EquippableSlotsCount + 1)).ConfigureAwait(false);

                attributes[Stats.AmmunitionAmount] = (float)(inventory.EquippedAmmunitionItem?.Durability ?? 0);
            }
        }

        // Keep vitals full on level-up/init.
        attributes[Stats.CurrentHealth] = attributes[Stats.MaximumHealth];
        attributes[Stats.CurrentMana] = attributes[Stats.MaximumMana];
        attributes[Stats.CurrentAbility] = attributes[Stats.MaximumAbility];
        attributes[Stats.CurrentShield] = attributes[Stats.MaximumShield];
    }

    /// <summary>
    /// Creates a pure in-memory template <see cref="Account"/> and <see cref="Character"/> for a bodyguard.
    /// </summary>
    public static (Account Account, Character Character) CreateInMemoryEntities(
        GameConfiguration configuration,
        BodyguardClassSpec spec,
        string botName,
        int level,
        GameMapDefinition homeMap,
        Point position)
    {
        var charClass = configuration.CharacterClasses.FirstOrDefault(c => c.Number == spec.ClassNumber)
            ?? throw new InvalidOperationException($"CharacterClass {spec.ClassNumber} not found in configuration.");

        var inventoryStorage = new BodyguardItemStorage();
        var character = new BodyguardCharacter
        {
            Name = botName,
            CharacterClass = charClass,
            CurrentMap = homeMap,
            PositionX = position.X,
            PositionY = position.Y,
            Inventory = inventoryStorage,
            CharacterSlot = 0,
            CreateDate = DateTime.UtcNow,
        };

        // Populate initial skills & normal +2..+7 gear before SetupCharacterAsync so first spawn already displays equipped gear.
        var maxDropLevel = Math.Max(1, Math.Min(Math.Clamp(level, 1, 400), 220));
        var itemLevel = GetTargetItemLevel(level);
        var weapon = ChooseWeapon(configuration, charClass, spec, maxDropLevel);
        var armorPieces = ChooseArmorSet(configuration, charClass, maxDropLevel);

        int reqStr = 0, reqAgi = 0, reqVit = 0, reqEne = 0, reqCmd = 0;
        void AccumulateReq(ItemDefinition? def)
        {
            if (def is null)
            {
                return;
            }

            var probe = new TemporaryItem { Definition = def, Level = itemLevel };
            foreach (var (attr, req) in probe.GetRequirements(configuration))
            {
                if (attr == Stats.BaseStrength) reqStr = Math.Max(reqStr, req);
                else if (attr == Stats.BaseAgility) reqAgi = Math.Max(reqAgi, req);
                else if (attr == Stats.BaseVitality) reqVit = Math.Max(reqVit, req);
                else if (attr == Stats.BaseEnergy) reqEne = Math.Max(reqEne, req);
                else if (attr == Stats.BaseLeadership) reqCmd = Math.Max(reqCmd, req);
            }
        }

        AccumulateReq(weapon);
        foreach (var piece in armorPieces.Values)
        {
            AccumulateReq(piece);
        }

        var (str, agi, vit, ene, cmd) = ComputeStats(spec, charClass, level, reqStr, reqAgi, reqVit, reqEne, reqCmd);

        foreach (var baseAttr in charClass.StatAttributes)
        {
            var val = baseAttr.BaseValue;
            if (baseAttr.Attribute == Stats.BaseStrength) val = str;
            else if (baseAttr.Attribute == Stats.BaseAgility) val = agi;
            else if (baseAttr.Attribute == Stats.BaseVitality) val = vit;
            else if (baseAttr.Attribute == Stats.BaseEnergy) val = ene;
            else if (baseAttr.Attribute == Stats.BaseLeadership) val = cmd;
            else if (baseAttr.Attribute == Stats.Level) val = Math.Clamp(level, 1, 400);
            else if (baseAttr.Attribute == Stats.Resets || baseAttr.Attribute == Stats.MasterLevel) val = 0;

            character.Attributes.Add(new StatAttribute(baseAttr.Attribute!, val));
        }

        if (!character.Attributes.Any(a => a.Definition == Stats.Level))
        {
            character.Attributes.Add(new StatAttribute(Stats.Level, Math.Clamp(level, 1, 400)));
        }

        var clampedLevel = Math.Clamp(level, 1, 400);
        foreach (var skillNum in spec.SkillNumbers)
        {
            var skillDef = configuration.Skills.FirstOrDefault(s => s.Number == skillNum);
            if (skillDef is null || !skillDef.QualifiedCharacters.Contains(charClass))
            {
                continue;
            }

            if (clampedLevel >= GetMinLevelForSkill(skillNum))
            {
                character.LearnedSkills.Add(new SkillEntry { Skill = skillDef, Level = 0 });
            }
        }

        if (weapon is not null)
        {
            if (weapon.Group == BowGroup)
            {
                inventoryStorage.Items.Add(new TemporaryItem { Definition = weapon, ItemSlot = InventoryConstants.RightHandSlot, Level = itemLevel, Durability = weapon.Durability });
                var isCrossbow = weapon.Number is >= 8 and <= 14 or 16 or 18;
                var ammoNumber = (short)(isCrossbow ? 7 : 15);
                if (configuration.Items.FirstOrDefault(d => d.Group == BowGroup && d.Number == ammoNumber) is { } ammoDef)
                {
                    inventoryStorage.Items.Add(new TemporaryItem { Definition = ammoDef, ItemSlot = InventoryConstants.LeftHandSlot, Level = 0, Durability = 255 });
                }
            }
            else
            {
                inventoryStorage.Items.Add(new TemporaryItem { Definition = weapon, ItemSlot = InventoryConstants.LeftHandSlot, Level = itemLevel, Durability = weapon.Durability });
            }
        }

        foreach (var (slot, def) in armorPieces)
        {
            inventoryStorage.Items.Add(new TemporaryItem { Definition = def, ItemSlot = slot, Level = itemLevel, Durability = def.Durability });
        }

        if (configuration.Items.FirstOrDefault(d => d.Group == 14 && d.Number == 3) is { } healPotionDef)
        {
            inventoryStorage.Items.Add(new TemporaryItem { Definition = healPotionDef, ItemSlot = InventoryConstants.EquippableSlotsCount, Durability = 50 });
        }

        if (configuration.Items.FirstOrDefault(d => d.Group == 14 && d.Number == 6) is { } manaPotionDef)
        {
            inventoryStorage.Items.Add(new TemporaryItem { Definition = manaPotionDef, ItemSlot = (byte)(InventoryConstants.EquippableSlotsCount + 1), Durability = 50 });
        }

        var account = new BodyguardAccount
        {
            LoginName = $"__bg_{botName}",
            IsTemplate = true,
            IsBot = false,
            State = AccountState.Normal,
        };
        account.Characters.Add(character);
        return (account, character);
    }

    private static int GetMinLevelForSkill(short skillNum) => skillNum switch
    {
        9 or 41 or 24 or 56 or 61 or 215 or 262 => 10,
        39 or 43 or 235 or 55 or 214 or 263 => 60,
        14 or 42 or 62 or 65 or 223 or 217 => 120,
        _ => 1,
    };

    private static bool DesiredGearChanged(IInventoryStorage inventory, ItemDefinition? weapon, Dictionary<byte, ItemDefinition> armorPieces)
    {
        var currentWeapon = inventory.GetItem(weapon?.Group == BowGroup ? InventoryConstants.RightHandSlot : InventoryConstants.LeftHandSlot);
        if (weapon is not null && !Equals(currentWeapon?.Definition, weapon))
        {
            return true;
        }

        foreach (var (slot, def) in armorPieces)
        {
            if (!Equals(inventory.GetItem(slot)?.Definition, def))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNormalDropItem(ItemDefinition d)
    {
        var name = d.Name.ValueInNeutralLanguage;
        return !name.Contains("Archangel", StringComparison.OrdinalIgnoreCase)
               && !name.Contains("Chaos ", StringComparison.OrdinalIgnoreCase);
    }

    private static ItemDefinition? ChooseWeapon(GameConfiguration configuration, CharacterClass charClass, BodyguardClassSpec spec, int maxDropLevel)
    {
        bool IsPreferredGroup(ItemDefinition d) => spec.Code switch
        {
            "SM" or "SUM" => d.Group == StaffGroup,
            "ELF" => d.Group == BowGroup && !d.IsAmmunition,
            "DL" => d.Group == 2, // Scepters/Maces
            "RF" => d.Group == 0 && d.Number is >= 32 and <= 35, // RF Sacred/Storm/Piercing/Phoenix gloves
            _ => d.Group <= 3 && !(d.Group == 2 && d.Number >= 8), // Swords/Axes/Maces/Spears (not DL scepters)
        };

        return configuration.Items
            .Where(d => IsPreferredGroup(d)
                && IsNormalDropItem(d)
                && !d.IsAmmunition
                && d.DropLevel <= maxDropLevel
                && d.QualifiedCharacters.Contains(charClass))
            .OrderByDescending(d => d.DropLevel)
            .FirstOrDefault()
            ?? configuration.Items
                .Where(d => d.Group <= StaffGroup
                    && IsNormalDropItem(d)
                    && !d.IsAmmunition
                    && d.QualifiedCharacters.Contains(charClass))
                .OrderBy(d => d.DropLevel)
                .FirstOrDefault();
    }

    private static Dictionary<byte, ItemDefinition> ChooseArmorSet(GameConfiguration configuration, CharacterClass charClass, int maxDropLevel)
    {
        var result = new Dictionary<byte, ItemDefinition>();
        var chest = configuration.Items
            .Where(d => d.Group == ArmorGroupChest
                && IsNormalDropItem(d)
                && d.DropLevel <= maxDropLevel
                && d.QualifiedCharacters.Contains(charClass))
            .OrderByDescending(d => d.DropLevel)
            .FirstOrDefault()
            ?? configuration.Items
                .Where(d => d.Group == ArmorGroupChest && d.QualifiedCharacters.Contains(charClass))
                .OrderBy(d => d.DropLevel)
                .FirstOrDefault();

        if (chest is null)
        {
            return result;
        }

        var setNum = chest.Number;
        void TryAdd(byte slot, byte group)
        {
            var def = configuration.Items.FirstOrDefault(d => d.Group == group && d.Number == setNum);
            if (def is not null && def.QualifiedCharacters.Contains(charClass))
            {
                result[slot] = def;
            }
        }

        TryAdd(InventoryConstants.HelmSlot, ArmorGroupHelm);
        result[InventoryConstants.ArmorSlot] = chest;
        TryAdd(InventoryConstants.PantsSlot, ArmorGroupPants);
        TryAdd(InventoryConstants.GlovesSlot, ArmorGroupGloves);
        TryAdd(InventoryConstants.BootsSlot, ArmorGroupBoots);
        return result;
    }

    private static async ValueTask AddTempEquippedItemAsync(IInventoryStorage inventory, byte slot, ItemDefinition definition, byte level, double? durability = null)
    {
        var item = new TemporaryItem
        {
            Definition = definition,
            ItemSlot = slot,
            Level = level,
            Durability = durability ?? definition.Durability,
            SocketCount = 0,
            HasSkill = false,
        };
        await inventory.AddItemAsync(item).ConfigureAwait(false);
    }

    private static async ValueTask EnsurePotionStackAsync(IInventoryStorage inventory, GameConfiguration configuration, short potionNumber, byte slot)
    {
        if (inventory.GetItem(slot) is { } existing && existing.Definition?.Group == 14 && existing.Definition.Number == potionNumber)
        {
            existing.Durability = 50;
            return;
        }

        if (configuration.Items.FirstOrDefault(d => d.Group == 14 && d.Number == potionNumber) is { } def)
        {
            var potion = new TemporaryItem
            {
                Definition = def,
                ItemSlot = slot,
                Durability = 50,
            };
            await inventory.AddItemAsync(potion).ConfigureAwait(false);
        }
    }

    private static int GetBaseStat(CharacterClass charClass, AttributeDefinition attr, int fallback)
    {
        return (int)(charClass.StatAttributes.FirstOrDefault(s => s.Attribute == attr)?.BaseValue ?? fallback);
    }

    /// <summary>Class metadata for a supported bodyguard class.</summary>
    public sealed record BodyguardClassSpec(
        string Code,
        string DisplayName,
        byte ClassNumber,
        bool SevenPointsPerLevel,
        (int Str, int Agi, int Vit, int Ene, int Cmd) StatWeights,
        short[] SkillNumbers);

    private sealed class BodyguardAccount : Account
    {
        public BodyguardAccount()
        {
            this.UnlockedCharacterClasses = new List<CharacterClass>();
            this.Characters = new List<Character>();
            this.Attributes = new List<StatAttribute>();
            this.AttributeGrants = new List<AccountAttributeGrant>();
        }
    }

    private sealed class BodyguardCharacter : Character
    {
        public BodyguardCharacter()
        {
            this.Attributes = new List<StatAttribute>();
            this.Letters = new List<LetterHeader>();
            this.LearnedSkills = new List<SkillEntry>();
            this.DropItemGroups = new List<DropItemGroup>();
            this.QuestStates = new List<CharacterQuestState>();
            this.WaitingItems = new List<WaitingItem>();
        }
    }

    private sealed class BodyguardItemStorage : ItemStorage
    {
        public BodyguardItemStorage()
        {
            this.Items = new List<Item>();
        }
    }
}
