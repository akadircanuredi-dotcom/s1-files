// <copyright file="VeyloraSeason1MiniGamesUpdatePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Persistence.Initialization.Updates;

using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Fixes Season 1 Blood Castle &amp; Devil Square mismatches without adding extra custom rewards:
/// replaces Season 4/6 Lucky Coin rewards in Devil Square 1-6 with Jewel of Chaos and locks DS7/BC8 to level 400.
/// </summary>
[PlugIn]
[Display(Name = PlugInName, Description = PlugInDescription)]
[Guid("9A4D62B8-1C7E-4F3A-8B55-2E9D4C1A7F31")]
public class VeyloraSeason1MiniGamesUpdatePlugIn : UpdatePlugInBase
{
    /// <summary>
    /// The plugin display name.
    /// </summary>
    internal const string PlugInName = "Fix Season 1 Blood Castle & Devil Square levels and Lucky Coin rewards";

    /// <summary>
    /// The plugin description.
    /// </summary>
    internal const string PlugInDescription = "Replaces DS 1-6 Lucky Coin reward with Jewel of Chaos and sets DS7/BC8 minimum level to 400.";

    /// <inheritdoc />
    public override string DataInitializationKey => VersionSeasonSix.DataInitialization.Id;

    /// <inheritdoc />
    public override string Name => PlugInName;

    /// <inheritdoc />
    public override string Description => PlugInDescription;

    /// <inheritdoc />
    public override bool IsMandatory => true;

    /// <inheritdoc />
    public override DateTime CreatedAt => new(2026, 12, 28, 6, 0, 0, DateTimeKind.Utc);

    /// <inheritdoc />
    protected override ValueTask ApplyAsync(IContext context, GameConfiguration gameConfiguration)
    {
        var chaosJewel = gameConfiguration.Items.FirstOrDefault(i => i.Group == 12 && i.Number == 15);
        DropItemGroup? s1ChaosDropGroup = null;

        foreach (var miniGame in gameConfiguration.MiniGameDefinitions)
        {
            if (miniGame.Type == MiniGameType.DevilSquare && miniGame.GameLevel is >= 1 and <= 6 && chaosJewel is not null)
            {
                foreach (var reward in miniGame.Rewards)
                {
                    var isLuckyCoin = reward.ItemReward is { } drop &&
                        ((drop.Description.ValueInNeutralLanguage?.Contains("Lucky Coin", StringComparison.OrdinalIgnoreCase) ?? false)
                         || drop.PossibleItems.Any(i => i.Group == 14 && i.Number == 100));
                    if (!isLuckyCoin)
                    {
                        continue;
                    }

                    if (s1ChaosDropGroup is null)
                    {
                        s1ChaosDropGroup = context.CreateNew<DropItemGroup>();
                        s1ChaosDropGroup.Description = "Jewel of Chaos Reward (Devil Square S1)";
                        s1ChaosDropGroup.Chance = 1.0;
                        s1ChaosDropGroup.ItemType = SpecialItemType.None;
                        s1ChaosDropGroup.PossibleItems.Add(chaosJewel);
                        gameConfiguration.DropItemGroups.Add(s1ChaosDropGroup);
                    }

                    reward.ItemReward = s1ChaosDropGroup;
                }
            }
            else if ((miniGame.Type == MiniGameType.DevilSquare && miniGame.GameLevel == 7)
                     || (miniGame.Type == MiniGameType.BloodCastle && miniGame.GameLevel == 8))
            {
                miniGame.MinimumCharacterLevel = 400;
                miniGame.MaximumCharacterLevel = 400;
                miniGame.MinimumSpecialCharacterLevel = 400;
                miniGame.MaximumSpecialCharacterLevel = 400;
            }
        }

        return ValueTask.CompletedTask;
    }
}
