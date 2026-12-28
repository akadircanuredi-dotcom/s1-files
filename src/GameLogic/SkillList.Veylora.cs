// <copyright file="SkillList.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic;

using MUnique.OpenMU.DataModel;

/// <summary>
/// Veylora built-in pet mount skills and in-memory skill helpers for <see cref="SkillList"/>.
/// </summary>
public sealed partial class SkillList
{
    /// <summary>
    /// Adds a learned skill entry without creating an EF-tracked entity (used for in-memory template players).
    /// </summary>
    /// <param name="skill">The skill definition to add.</param>
    internal async ValueTask AddInMemorySkillAsync(Skill skill)
    {
        if (this.ContainsSkill(skill.Number.ToUnsigned()))
        {
            return;
        }

        var skillEntry = new SkillEntry
        {
            Skill = skill,
            Level = 0,
        };
        await this.AddLearnedSkillAsync(skillEntry).ConfigureAwait(false);
    }

    private static bool GrantsItemSkill(Item item) =>
        item.HasSkill || item.ItemSlot == InventoryConstants.PetSlot;
}
