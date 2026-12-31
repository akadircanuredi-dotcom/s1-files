// <copyright file="VeyloraCustomWingsCrafting.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// [VEYLORA-CUSTOM] Modular wing crafting handlers for Bug #82 (2nd, 2.5, and 3rd level wings).
namespace MUnique.OpenMU.GameLogic.PlayerActions.Craftings;

using MUnique.OpenMU.DataModel.Configuration.ItemCrafting;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlayerActions.Items;
using MUnique.OpenMU.GameLogic.Views.NPC;

/// <summary>
/// Specifies the catalyst item requirement for a custom wing crafting recipe.
/// </summary>
public enum VeyloraWingCatalystRequirement
{
    /// <summary>
    /// Any excellent item.
    /// </summary>
    ExcellentAny = 0,

    /// <summary>
    /// An excellent item requiring character level 380 or higher.
    /// </summary>
    ExcellentLevel380 = 1,

    /// <summary>
    /// Any ancient item.
    /// </summary>
    AncientAny = 2,
}

/// <summary>
/// Base crafting handler for Veylora custom wing recipes (2nd, 2.5, and 3rd level wings).
/// Supports both loose jewels and packed jewel bundles (lvl 0 = 10, lvl 1 = 20, lvl 2 = 30).
/// </summary>
public abstract class VeyloraCustomWingsCraftingBase : SimpleItemCraftingHandler
{
    private const byte TalismanOfLuckGroup = 14;
    private const short TalismanOfLuckNumber = 53;
    private const int MaximumTalismans = 10;

    private const byte LooseBlessGroup = 14;
    private const short LooseBlessNumber = 13;
    private const byte PackedBlessGroup = 12;
    private const short PackedBlessNumber = 30;

    private const byte LooseSoulGroup = 14;
    private const short LooseSoulNumber = 14;
    private const byte PackedSoulGroup = 12;
    private const short PackedSoulNumber = 31;

    private const byte LooseCreationGroup = 14;
    private const short LooseCreationNumber = 22;
    private const byte PackedCreationGroup = 12;
    private const short PackedCreationNumber = 137;

    private const byte LooseLifeGroup = 14;
    private const short LooseLifeNumber = 16;
    private const byte PackedLifeGroup = 12;
    private const short PackedLifeNumber = 136;

    private const byte LooseChaosGroup = 12;
    private const short LooseChaosNumber = 15;
    private const byte PackedChaosGroup = 12;
    private const short PackedChaosNumber = 141;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraCustomWingsCraftingBase"/> class.
    /// </summary>
    /// <param name="settings">The settings.</param>
    protected VeyloraCustomWingsCraftingBase(SimpleCraftingSettings settings)
        : base(settings)
    {
        this.Settings = settings;
    }

    /// <summary>
    /// Gets the crafting settings configured in the database.
    /// </summary>
    protected SimpleCraftingSettings Settings { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Runs once per combination request.
    /// </remarks>
    protected override bool ChecksOnlyItsSettings => false;

    /// <summary>
    /// Gets the allowed input wing item definitions (Group, Number).
    /// </summary>
    protected abstract IReadOnlySet<(byte Group, short Number)> AllowedInputWings { get; }

    /// <summary>
    /// Gets the required Jewel of Bless count.
    /// </summary>
    protected abstract int RequiredBless { get; }

    /// <summary>
    /// Gets the required Jewel of Soul count.
    /// </summary>
    protected abstract int RequiredSoul { get; }

    /// <summary>
    /// Gets the required Jewel of Creation count.
    /// </summary>
    protected abstract int RequiredCreation { get; }

    /// <summary>
    /// Gets the required Jewel of Life count.
    /// </summary>
    protected abstract int RequiredLife { get; }

    /// <summary>
    /// Gets the required Jewel of Chaos count.
    /// </summary>
    protected abstract int RequiredChaos { get; }

    /// <summary>
    /// Gets an optional extra catalyst item (Group, Number, Level), such as Loch's Feather or Crest of Monarch.
    /// </summary>
    protected virtual (byte Group, short Number, byte Level)? RequiredExtraCatalyst => null;

    /// <summary>
    /// Gets the required catalyst item category.
    /// </summary>
    protected abstract VeyloraWingCatalystRequirement Catalyst { get; }

    /// <inheritdoc />
    public override CraftingResult? TryGetRequiredItems(Player player, out IList<CraftingRequiredItemLink> items, out byte successRateByItems)
    {
        items = new List<CraftingRequiredItemLink>();
        successRateByItems = 0;

        var remaining = player.TemporaryStorage?.Items.ToList() ?? new List<Item>();
        if (remaining.Count == 0)
        {
            return CraftingResult.LackingMixItems;
        }

        // 1. Input wing (exactly 1).
        var matchedWings = remaining
            .Where(i => i.Definition is not null && this.AllowedInputWings.Contains((i.Definition.Group, i.Definition.Number)))
            .ToList();
        if (matchedWings.Count == 0)
        {
            return CraftingResult.LackingMixItems;
        }

        if (matchedWings.Count > 1)
        {
            return CraftingResult.TooManyItems;
        }

        var inputWing = matchedWings[0];
        remaining.Remove(inputWing);

        var consumed = new List<Item> { inputWing };

        // 2. Jewels (both loose and packed bundles accepted).
        var jewelCheck = CheckJewel(remaining, consumed, LooseBlessGroup, LooseBlessNumber, PackedBlessGroup, PackedBlessNumber, this.RequiredBless)
                         ?? CheckJewel(remaining, consumed, LooseSoulGroup, LooseSoulNumber, PackedSoulGroup, PackedSoulNumber, this.RequiredSoul)
                         ?? CheckJewel(remaining, consumed, LooseCreationGroup, LooseCreationNumber, PackedCreationGroup, PackedCreationNumber, this.RequiredCreation)
                         ?? CheckJewel(remaining, consumed, LooseLifeGroup, LooseLifeNumber, PackedLifeGroup, PackedLifeNumber, this.RequiredLife)
                         ?? CheckJewel(remaining, consumed, LooseChaosGroup, LooseChaosNumber, PackedChaosGroup, PackedChaosNumber, this.RequiredChaos);
        if (jewelCheck is not null)
        {
            return jewelCheck;
        }

        // 3. Optional Talisman of Luck (0..10).
        var talismans = remaining
            .Where(i => i.Definition is { Group: TalismanOfLuckGroup, Number: TalismanOfLuckNumber })
            .ToList();
        var talismanCount = talismans.Sum(GetLooseItemCount);
        if (talismanCount > MaximumTalismans)
        {
            return CraftingResult.TooManyItems;
        }

        foreach (var talisman in talismans)
        {
            remaining.Remove(talisman);
            consumed.Add(talisman);
        }

        // 4. Optional fixed extra catalyst (e.g. Loch's Feather for 2nd wings, Crest of Monarch for Cape of Lord).
        if (this.RequiredExtraCatalyst is var (eg, en, el))
        {
            var matchedExtras = remaining
                .Where(i => i.Definition is not null && i.Definition.Group == eg && i.Definition.Number == en && i.Level == el)
                .ToList();
            if (matchedExtras.Count == 0)
            {
                return CraftingResult.LackingMixItems;
            }

            if (matchedExtras.Count > 1)
            {
                return CraftingResult.TooManyItems;
            }

            var extraItem = matchedExtras[0];
            remaining.Remove(extraItem);
            consumed.Add(extraItem);
        }

        // 5. Catalyst item (exactly 1).
        var matchedCatalysts = remaining
            .Where(this.MatchesCatalyst)
            .ToList();
        if (matchedCatalysts.Count == 0)
        {
            return CraftingResult.LackingMixItems;
        }

        if (matchedCatalysts.Count > 1)
        {
            return CraftingResult.TooManyItems;
        }

        var catalystItem = matchedCatalysts[0];
        remaining.Remove(catalystItem);
        consumed.Add(catalystItem);

        // 5. Reject any extra/unrecognized items.
        if (remaining.Count > 0)
        {
            return CraftingResult.IncorrectMixItems;
        }

        var requirement = new TransientItemCraftingRequiredItem
        {
            MinimumAmount = 1,
            MaximumAmount = 0,
            SuccessResult = MixResult.Disappear,
            FailResult = MixResult.Disappear,
        };
        items.Add(new CraftingRequiredItemLink(consumed, requirement));

        var maxRate = this.Settings.MaximumSuccessPercent > 0 ? this.Settings.MaximumSuccessPercent : 100;
        var rawRate = this.Settings.SuccessPercent + (inputWing.Level * 2) + (catalystItem.Level * 2) + talismanCount;
        successRateByItems = (byte)Math.Clamp(rawRate, 1, Math.Min(100, maxRate));
        return null;
    }

    /// <inheritdoc />
    protected override byte GetSuccessRateOfRun(Player player, IList<CraftingRequiredItemLink> itemsOfRun, byte successRateOfAllRuns)
    {
        return successRateOfAllRuns;
    }

    /// <inheritdoc />
    protected override void AddRandomItemOption(Item resultItem, Player player, byte successRate)
    {
        var options = resultItem.Definition!.PossibleItemOptions
            .Where(o => o.PossibleOptions.Any(p => p.OptionType == ItemOptionTypes.Option))
            .ToList();
        if (options.Count == 0)
        {
            return;
        }

        (int chance, int level) = Rand.NextInt(0, 3) switch
        {
            0 => (20, 1),
            1 => (10, 2),
            _ => (4, 3),
        };

        if (!Rand.NextRandomBool(chance))
        {
            return;
        }

        var chosenGroup = options.Count > 1 ? options[Rand.NextInt(0, Math.Min(2, options.Count))] : options[0];
        var chosenOption = chosenGroup.PossibleOptions.FirstOrDefault();
        if (chosenOption is null)
        {
            return;
        }

        var link = player.PersistenceContext.CreateNew<ItemOptionLink>();
        link.Level = level;
        link.ItemOption = chosenOption;
        resultItem.ItemOptions.Add(link);
    }

    private static int GetLooseItemCount(Item item)
    {
        return item.IsStackable() ? Math.Max(1, (int)item.Durability) : 1;
    }

    private static CraftingResult? CheckJewel(
        List<Item> remaining,
        List<Item> consumed,
        byte looseGroup,
        short looseNumber,
        byte packedGroup,
        short packedNumber,
        int requiredCount)
    {
        var matched = new List<Item>();
        var total = 0;

        foreach (var item in remaining)
        {
            if (item.Definition is null)
            {
                continue;
            }

            if (item.Definition.Group == looseGroup && item.Definition.Number == looseNumber)
            {
                matched.Add(item);
                total += GetLooseItemCount(item);
            }
            else if (item.Definition.Group == packedGroup && item.Definition.Number == packedNumber)
            {
                matched.Add(item);
                total += (item.Level + 1) * 10;
            }
        }

        if (requiredCount == 0)
        {
            return total > 0 ? CraftingResult.IncorrectMixItems : null;
        }

        if (total < requiredCount)
        {
            return CraftingResult.LackingMixItems;
        }

        if (total > requiredCount)
        {
            return CraftingResult.TooManyItems;
        }

        foreach (var item in matched)
        {
            remaining.Remove(item);
            consumed.Add(item);
        }

        return null;
    }

    private bool MatchesCatalyst(Item item)
    {
        if (item.Definition is null)
        {
            return false;
        }

        return this.Catalyst switch
        {
            VeyloraWingCatalystRequirement.ExcellentAny => item.IsExcellent(),
            VeyloraWingCatalystRequirement.ExcellentLevel380 => item.IsExcellent()
                && item.Definition.Requirements.Any(r => r.Attribute == Stats.Level && r.MinimumValue >= 380),
            VeyloraWingCatalystRequirement.AncientAny => item.IsAncient(),
            _ => false,
        };
    }
}

/// <summary>
/// Crafting handler for 2nd level wings:
/// 1st lvl wing + 10 Bless + 10 Soul + 10 Creation + 10 Chaos + 1 Excellent item.
/// </summary>
public sealed class VeyloraSecondWingsCrafting : VeyloraCustomWingsCraftingBase
{
    private static readonly HashSet<(byte Group, short Number)> InputWings =
    [
        (12, 0),  // Wings of Elf
        (12, 1),  // Wings of Heaven
        (12, 2),  // Wings of Satan
        (12, 41), // Wings of Curse
    ];

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraSecondWingsCrafting"/> class.
    /// </summary>
    /// <param name="settings">The settings.</param>
    public VeyloraSecondWingsCrafting(SimpleCraftingSettings settings)
        : base(settings)
    {
    }

    /// <inheritdoc />
    protected override IReadOnlySet<(byte Group, short Number)> AllowedInputWings => InputWings;

    /// <inheritdoc />
    protected override int RequiredBless => 10;

    /// <inheritdoc />
    protected override int RequiredSoul => 10;

    /// <inheritdoc />
    protected override int RequiredCreation => 10;

    /// <inheritdoc />
    protected override int RequiredLife => 0;

    /// <inheritdoc />
    protected override int RequiredChaos => 10;

    /// <inheritdoc />
    protected override (byte Group, short Number, byte Level)? RequiredExtraCatalyst => (13, 14, 0); // Loch's Feather

    /// <inheritdoc />
    protected override VeyloraWingCatalystRequirement Catalyst => VeyloraWingCatalystRequirement.ExcellentAny;
}

/// <summary>
/// Crafting handler for Cape of Lord:
/// 1st lvl wing + 10 Bless + 10 Soul + 10 Creation + 10 Chaos + Crest of Monarch + 1 Excellent item.
/// </summary>
public sealed class VeyloraCapeOfLordCrafting : VeyloraCustomWingsCraftingBase
{
    private static readonly HashSet<(byte Group, short Number)> InputWings =
    [
        (12, 0),  // Wings of Elf
        (12, 1),  // Wings of Heaven
        (12, 2),  // Wings of Satan
        (12, 41), // Wings of Curse
    ];

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraCapeOfLordCrafting"/> class.
    /// </summary>
    /// <param name="settings">The settings.</param>
    public VeyloraCapeOfLordCrafting(SimpleCraftingSettings settings)
        : base(settings)
    {
    }

    /// <inheritdoc />
    protected override IReadOnlySet<(byte Group, short Number)> AllowedInputWings => InputWings;

    /// <inheritdoc />
    protected override int RequiredBless => 10;

    /// <inheritdoc />
    protected override int RequiredSoul => 10;

    /// <inheritdoc />
    protected override int RequiredCreation => 10;

    /// <inheritdoc />
    protected override int RequiredLife => 0;

    /// <inheritdoc />
    protected override int RequiredChaos => 10;

    /// <inheritdoc />
    protected override (byte Group, short Number, byte Level)? RequiredExtraCatalyst => (13, 14, 1); // Crest of Monarch

    /// <inheritdoc />
    protected override VeyloraWingCatalystRequirement Catalyst => VeyloraWingCatalystRequirement.ExcellentAny;
}

/// <summary>
/// Crafting handler for 2.5 level wings:
/// 2nd lvl wing (incl. Cape of Lord) + 30 Bless + 30 Soul + 30 Creation + 30 Life + 30 Chaos + 1 Excellent 380-level item.
/// </summary>
public sealed class VeyloraTwoPointFiveWingsCrafting : VeyloraCustomWingsCraftingBase
{
    private static readonly HashSet<(byte Group, short Number)> InputWings =
    [
        (12, 3),  // Wings of Spirits
        (12, 4),  // Wings of Soul
        (12, 5),  // Wings of Dragon
        (12, 6),  // Wings of Darkness
        (13, 30), // Cape of Lord
    ];

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraTwoPointFiveWingsCrafting"/> class.
    /// </summary>
    /// <param name="settings">The settings.</param>
    public VeyloraTwoPointFiveWingsCrafting(SimpleCraftingSettings settings)
        : base(settings)
    {
    }

    /// <inheritdoc />
    protected override IReadOnlySet<(byte Group, short Number)> AllowedInputWings => InputWings;

    /// <inheritdoc />
    protected override int RequiredBless => 30;

    /// <inheritdoc />
    protected override int RequiredSoul => 30;

    /// <inheritdoc />
    protected override int RequiredCreation => 30;

    /// <inheritdoc />
    protected override int RequiredLife => 30;

    /// <inheritdoc />
    protected override int RequiredChaos => 30;

    /// <inheritdoc />
    protected override VeyloraWingCatalystRequirement Catalyst => VeyloraWingCatalystRequirement.ExcellentLevel380;
}

/// <summary>
/// Crafting handler for 3rd level wings:
/// 2.5 lvl wing + 90 Bless + 90 Soul + 90 Creation + 30 Chaos + 1 Ancient item.
/// </summary>
public sealed class VeyloraThirdWingsCrafting : VeyloraCustomWingsCraftingBase
{
    private static readonly HashSet<(byte Group, short Number)> InputWings =
    [
        (12, 262), // Cloak of Death
        (12, 263), // Wings of Chaos
        (12, 264), // Wings of Magic
        (12, 265), // Wings of Life
    ];

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraThirdWingsCrafting"/> class.
    /// </summary>
    /// <param name="settings">The settings.</param>
    public VeyloraThirdWingsCrafting(SimpleCraftingSettings settings)
        : base(settings)
    {
    }

    /// <inheritdoc />
    protected override IReadOnlySet<(byte Group, short Number)> AllowedInputWings => InputWings;

    /// <inheritdoc />
    protected override int RequiredBless => 90;

    /// <inheritdoc />
    protected override int RequiredSoul => 90;

    /// <inheritdoc />
    protected override int RequiredCreation => 90;

    /// <inheritdoc />
    protected override int RequiredLife => 0;

    /// <inheritdoc />
    protected override int RequiredChaos => 30;

    /// <inheritdoc />
    protected override VeyloraWingCatalystRequirement Catalyst => VeyloraWingCatalystRequirement.AncientAny;

    /// <inheritdoc />
    protected override void AddRandomItemOption(Item resultItem, Player player, byte successRate)
    {
        var options = resultItem.Definition!.PossibleItemOptions
            .Where(o => o.PossibleOptions.Any(p => p.OptionType == ItemOptionTypes.Option))
            .ToList();
        if (options.Count == 0)
        {
            return;
        }

        (int chance1, int level) = Rand.NextInt(0, 4) switch
        {
            0 => (0, 0),
            1 => (12, 1),
            2 => (6, 2),
            _ => (3, 3),
        };

        if (!Rand.NextRandomBool(chance1))
        {
            return;
        }

        (int chance2, int preferredIndex) = Rand.NextRandomBool()
            ? (40, 1)
            : (30, 2);

        var targetIndex = Rand.NextRandomBool(chance2) && preferredIndex < options.Count ? preferredIndex : 0;
        var chosenOption = options[targetIndex].PossibleOptions.FirstOrDefault();
        if (chosenOption is null)
        {
            return;
        }

        var link = player.PersistenceContext.CreateNew<ItemOptionLink>();
        link.Level = level;
        link.ItemOption = chosenOption;
        resultItem.ItemOptions.Add(link);
    }

    /// <inheritdoc />
    protected override void AddRandomExcellentOptions(Item resultItem, Player player)
    {
        var wingOption = resultItem.Definition!.PossibleItemOptions
            .FirstOrDefault(o => o.PossibleOptions.Any(p => p.OptionType == ItemOptionTypes.Wing));
        if (wingOption is null || wingOption.PossibleOptions.Count == 0)
        {
            return;
        }

        (int chance, int typeIndex) = Rand.NextInt(0, 4) switch
        {
            0 => (4, 0), // Ignore def
            1 => (2, 1), // 5% full reflect
            2 => (7, 2), // 5% HP restore
            _ => (7, 3), // 5% mana restore
        };

        if (typeIndex >= wingOption.PossibleOptions.Count || !Rand.NextRandomBool(chance))
        {
            return;
        }

        var link = player.PersistenceContext.CreateNew<ItemOptionLink>();
        link.ItemOption = wingOption.PossibleOptions.ElementAt(typeIndex);
        resultItem.ItemOptions.Add(link);
    }
}
