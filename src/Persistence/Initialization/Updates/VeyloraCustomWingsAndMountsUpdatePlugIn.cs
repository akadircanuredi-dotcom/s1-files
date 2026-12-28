// <copyright file="VeyloraCustomWingsAndMountsUpdatePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Persistence.Initialization.Updates;

using System.Runtime.InteropServices;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.DataModel.Attributes;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Persistence.Initialization.CharacterClasses;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Idempotently adds Veylora custom Level 4 / Special wings (12-414..422) and custom mounts (13-200, 13-201).
/// </summary>
[PlugIn]
[Display(Name = PlugInName, Description = PlugInDescription)]
[Guid("7F3E2A91-6C48-4B1D-9E52-3A8D1C4F6B20")]
public class VeyloraCustomWingsAndMountsUpdatePlugIn : UpdatePlugInBase
{
    /// <summary>
    /// The plugin display name.
    /// </summary>
    internal const string PlugInName = "Add Veylora custom wings (12-414..422) and mounts (13-200..201)";

    /// <summary>
    /// The plugin description.
    /// </summary>
    internal const string PlugInDescription = "Creates ItemDefinitions for the 8 Lv.4 wings, Wings of Power, Ghost Horse, and Shining Tail.";

    /// <inheritdoc />
    public override string DataInitializationKey => VersionSeasonSix.DataInitialization.Id;

    /// <inheritdoc />
    public override string Name => PlugInName;

    /// <inheritdoc />
    public override string Description => PlugInDescription;

    /// <inheritdoc />
    public override bool IsMandatory => true;

    /// <inheritdoc />
    public override DateTime CreatedAt => new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);

    /// <inheritdoc />
    protected override ValueTask ApplyAsync(IContext context, GameConfiguration gameConfiguration)
    {
        var wingTemplate = gameConfiguration.Items.FirstOrDefault(i => i.Group == 12 && i.Number == 36);
        var mountTemplate = gameConfiguration.Items.FirstOrDefault(i => i.Group == 13 && i.Number == 37);
        if (wingTemplate is null || mountTemplate is null)
        {
            return ValueTask.CompletedTask;
        }

        EnsureCustomWing(context, gameConfiguration, wingTemplate, 414, "Wings of Elysium", 4, 3, 75, 400, CharacterClasses.GrandMaster);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 415, "Wings of Flame God", 4, 3, 75, 400, CharacterClasses.BladeMaster);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 416, "Wing of Celestial Body", 4, 3, 75, 400, CharacterClasses.HighElf);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 417, "Wings of Annihilation", 4, 3, 75, 400, CharacterClasses.DuelMaster);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 418, "Cloak of Dominator", 4, 3, 75, 400, CharacterClasses.LordEmperor);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 419, "Wings of Other World", 4, 3, 75, 400, CharacterClasses.DimensionMaster);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 420, "Cloak of Judgment", 4, 3, 75, 400, CharacterClasses.FistMaster);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 421, "Cloak of Isolation", 4, 3, 75, 400, CharacterClasses.AllMasters);
        EnsureCustomWing(context, gameConfiguration, wingTemplate, 422, "Wings of Power", 4, 3, 85, 400, CharacterClasses.AllMasters);

        EnsureCustomMount(context, gameConfiguration, mountTemplate, 200, "Ghost Horse");
        EnsureCustomMount(context, gameConfiguration, mountTemplate, 201, "Shining Tail");

        return ValueTask.CompletedTask;
    }

    private static void EnsureCustomWing(
        IContext context,
        GameConfiguration gameConfiguration,
        ItemDefinition template,
        short number,
        string name,
        byte width,
        byte height,
        int defense,
        int levelRequirement,
        CharacterClasses characterClasses)
    {
        if (gameConfiguration.Items.Any(i => i.Group == 12 && i.Number == number))
        {
            return;
        }

        var wing = context.CreateNew<ItemDefinition>();
        wing.Group = 12;
        wing.Number = number;
        wing.Name = new LocalizedString(name);
        wing.Width = width;
        wing.Height = height;
        wing.Durability = 220;
        wing.DropLevel = 150;
        wing.MaximumItemLevel = 15;
        wing.DropsFromMonsters = false;
        wing.ItemSlot = template.ItemSlot;
        wing.SetGuid(wing.Group, wing.Number);

        var levelAttribute = gameConfiguration.Attributes.FirstOrDefault(a => a.Id == Stats.Level.Id);
        if (levelAttribute is not null && levelRequirement > 0)
        {
            var req = context.CreateNew<AttributeRequirement>();
            req.Attribute = levelAttribute;
            req.MinimumValue = levelRequirement;
            wing.Requirements.Add(req);
        }

        foreach (var srcPowerUp in template.BasePowerUpAttributes)
        {
            if (srcPowerUp.TargetAttribute is null)
            {
                continue;
            }

            var powerUp = context.CreateNew<ItemBasePowerUpDefinition>();
            powerUp.TargetAttribute = srcPowerUp.TargetAttribute;
            powerUp.AggregateType = srcPowerUp.AggregateType;
            powerUp.BonusPerLevelTable = srcPowerUp.BonusPerLevelTable;

            if (srcPowerUp.TargetAttribute.Id == Stats.DefenseBase.Id)
            {
                powerUp.BaseValue = defense;
            }
            else if (srcPowerUp.TargetAttribute.Id == Stats.AttackDamageIncrease.Id)
            {
                powerUp.BaseValue = Math.Max(srcPowerUp.BaseValue, 1.45f);
            }
            else if (srcPowerUp.TargetAttribute.Id == Stats.DamageReceiveDecrement.Id)
            {
                powerUp.BaseValue = Math.Min(srcPowerUp.BaseValue, 0.55f);
            }
            else
            {
                powerUp.BaseValue = srcPowerUp.BaseValue;
            }

            wing.BasePowerUpAttributes.Add(powerUp);
        }

        foreach (var opt in template.PossibleItemOptions)
        {
            wing.PossibleItemOptions.Add(opt);
        }

        foreach (var characterClass in gameConfiguration.DetermineCharacterClasses(characterClasses, ignoreMissing: true))
        {
            wing.QualifiedCharacters.Add(characterClass);
        }

        gameConfiguration.Items.Add(wing);
    }

    private static void EnsureCustomMount(
        IContext context,
        GameConfiguration gameConfiguration,
        ItemDefinition template,
        short number,
        string name)
    {
        if (gameConfiguration.Items.Any(i => i.Group == 13 && i.Number == number))
        {
            return;
        }

        var mount = context.CreateNew<ItemDefinition>();
        mount.Group = 13;
        mount.Number = number;
        mount.Name = new LocalizedString(name);
        mount.Width = 2;
        mount.Height = 2;
        mount.Durability = 255;
        mount.DropLevel = 150;
        mount.MaximumItemLevel = 0;
        mount.DropsFromMonsters = false;
        mount.ItemSlot = template.ItemSlot;
        mount.SetGuid(mount.Group, mount.Number);

        var levelAttribute = gameConfiguration.Attributes.FirstOrDefault(a => a.Id == Stats.Level.Id);
        if (levelAttribute is not null)
        {
            var req = context.CreateNew<AttributeRequirement>();
            req.Attribute = levelAttribute;
            req.MinimumValue = 300;
            mount.Requirements.Add(req);
        }

        foreach (var srcPowerUp in template.BasePowerUpAttributes)
        {
            if (srcPowerUp.TargetAttribute is null)
            {
                continue;
            }

            if (srcPowerUp.TargetAttribute.Id == Stats.MovementSpeed.Id ||
                srcPowerUp.TargetAttribute.Id == Stats.MovementSpeedUnderwater.Id ||
                srcPowerUp.TargetAttribute.Id == Stats.CanFly.Id)
            {
                var powerUp = context.CreateNew<ItemBasePowerUpDefinition>();
                powerUp.TargetAttribute = srcPowerUp.TargetAttribute;
                powerUp.AggregateType = srcPowerUp.AggregateType;
                powerUp.BaseValue = srcPowerUp.BaseValue;
                mount.BasePowerUpAttributes.Add(powerUp);
            }
        }

        // Match Horn of Fenrir & MuMain Group13_Helper.json: 1st-class DW/DK/Elf/Summoner excluded.
        var qualifiedClasses = CharacterClasses.All
            & ~CharacterClasses.DarkWizard
            & ~CharacterClasses.DarkKnight
            & ~CharacterClasses.FairyElf
            & ~CharacterClasses.Summoner;
        foreach (var characterClass in gameConfiguration.DetermineCharacterClasses(qualifiedClasses, ignoreMissing: true))
        {
            mount.QualifiedCharacters.Add(characterClass);
        }

        gameConfiguration.Items.Add(mount);
    }
}
