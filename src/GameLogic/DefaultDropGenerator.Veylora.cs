// <copyright file="DefaultDropGenerator.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic;

using MUnique.OpenMU.GameLogic.Attributes;

/// <summary>
/// Veylora Arena drop filtering and monster-level scaled zen drops for <see cref="DefaultDropGenerator"/>.
/// </summary>
public partial class DefaultDropGenerator
{
    private static bool IsArenaBlockedDrop(Item item)
    {
        if (item.Definition is not { } def)
        {
            return false;
        }

        // Block Jewels (Chaos 12:15; Bless 14:13, Soul 14:14, Life 14:16, Creation 14:22, Guardian 14:31, Gemstone 14:41, Harmony 14:42)
        // and Loch's Feather / Crest of Monarch (13:14) on Arena only.
        return (def.Group == 12 && def.Number == 15)
               || (def.Group == 14 && def.Number is 13 or 14 or 16 or 22 or 31 or 41 or 42)
               || (def.Group == 13 && def.Number == 14);
    }

    private uint CalculateMoneyDrop(MonsterDefinition monster)
    {
        var monsterLevel = 0;
        try
        {
            var levelAttr = monster.Attributes?.FirstOrDefault(a => a.AttributeDefinition == Stats.Level);
            monsterLevel = levelAttr is not null ? (int)levelAttr.Value : (int)monster[Stats.Level];
        }
        catch
        {
            monsterLevel = 1;
        }

        if (monsterLevel <= 0)
        {
            monsterLevel = 1;
        }

        double baseZen;
        if (monsterLevel <= 10)
        {
            baseZen = 10 + (monsterLevel * 2);
        }
        else if (monsterLevel <= 30)
        {
            baseZen = 30 + ((monsterLevel - 10) * 5);
        }
        else if (monsterLevel <= 60)
        {
            baseZen = 130 + ((monsterLevel - 30) * 12);
        }
        else if (monsterLevel <= 90)
        {
            baseZen = 490 + ((monsterLevel - 60) * 20);
        }
        else if (monsterLevel <= 120)
        {
            baseZen = 1090 + ((monsterLevel - 90) * 35);
        }
        else
        {
            baseZen = 2140 + ((monsterLevel - 120) * 50);
        }

        var variance = 0.80 + (this._randomizer.NextDouble() * 0.40);
        return (uint)Math.Max(1, Math.Round(baseZen * 4.0 * variance));
    }
}
