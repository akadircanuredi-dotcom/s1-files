// <copyright file="CombatHandler.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Offline;

using System.Collections.Frozen;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.NPC;

/// <summary>
/// Veylora custom skill cooldown tracking and bodyguard target selection for <see cref="CombatHandler"/>.
/// </summary>
public sealed partial class CombatHandler
{
    /// <summary>
    /// Official cast delays (ms) matching client Skills.json so offline players and bots respect
    /// cooldowns on delayed skills (e.g. Summoner Pollution/Explosion/Requiem/Weakness/Innovation).
    /// </summary>
    private static readonly FrozenDictionary<short, int> SkillCooldownMilliseconds = new Dictionary<short, int>
    {
        [62] = 10000,  // Earthshake
        [63] = 30000,  // Summon
        [65] = 5000,   // Electric Spike
        [76] = 1500,   // Plasma Storm
        [217] = 5000,  // Damage Reflection
        [218] = 5000,  // Berserker
        [221] = 4000,  // Weakness
        [222] = 4000,  // Innovation
        [223] = 4000,  // Explosion
        [224] = 4000,  // Requiem
        [225] = 4000,  // Pollution
        [262] = 700,   // Chain Drive
        [264] = 700,   // Dragon Roar
        [265] = 3000,  // Dragon Slasher
        [270] = 1200,  // Phoenix Shot
        [344] = 10000, // Blood Storm
        [346] = 10000, // Blood Storm Strengthener
        [425] = 3000,  // Cure
        [426] = 10000, // Party Healing
        [427] = 10000, // Poison Arrow
        [429] = 10000, // Party Healing Strengthener
        [430] = 3000,  // Bless
        [433] = 3000,  // Bless Strengthener
        [434] = 10000, // Poison Arrow Strengthener
        [459] = 4000,  // Weakness Strengthener
        [460] = 4000,  // Innovation Strengthener
        [461] = 10000, // Blind
        [463] = 10000, // Blind Strengthener
        [469] = 5000,  // Berserker Strengthener
        [470] = 5000,  // Berserker Proficiency
        [472] = 5000,  // Berserker Mastery
        [495] = 10000, // Earth Prison
        [497] = 10000, // Earth Prison Strengthener
        [512] = 10000, // Earthshake Strengthener
        [516] = 10000, // Earthshake Mastery
        [519] = 5000,  // Electric Spark Strengthener
        [521] = 60000, // Iron Defense
        [524] = 60000, // Iron Defense Strengthener
        [558] = 700,   // Chain Drive Strengthener
        [560] = 700,   // Dragon Roar Strengthener
        [561] = 700,   // Dragon Roar Mastery
        [562] = 700,   // Chain Drive Mastery
        [564] = 3000,  // Dragon Slasher Strengthener
        [565] = 120000,// Blood Howling
        [566] = 3000,  // Dragon Slasher Mastery
        [567] = 120000,// Blood Howling Strengthener
    }.ToFrozenDictionary();

    /// <summary>
    /// Scales /offlevel attack cooldown ticks based on the character's actual AttackSpeed / MagicSpeed stat
    /// so low-speed characters do not attack faster than real gameplay (500ms per tick).
    /// </summary>
    /// <returns>The cooldown in AI ticks (<c>3</c>=1.5s, <c>2</c>=1.0s, <c>1</c>=0.5s).</returns>
    private int GetVeyloraAttackCooldownTicks()
    {
        var attrs = this._player.Attributes;
        var attackSpeed = attrs?[Stats.AttackSpeed] ?? 0f;
        var magicSpeed = attrs?[Stats.MagicSpeed] ?? 0f;
        var speed = Math.Max(attackSpeed, magicSpeed);
        if (speed < 60f)
        {
            return 3;
        }

        if (speed < 180f)
        {
            return 2;
        }

        return 1;
    }

    private readonly Dictionary<short, DateTime> _skillNextCastUtc = new();

    private bool IsSkillOnCooldown(short skillNumber)
    {
        return this._skillNextCastUtc.TryGetValue(skillNumber, out var nextCastUtc)
               && DateTime.UtcNow < nextCastUtc;
    }

    private void RecordSkillCast(short skillNumber)
    {
        if (SkillCooldownMilliseconds.TryGetValue(skillNumber, out var cooldownMs) && cooldownMs > 0)
        {
            this._skillNextCastUtc[skillNumber] = DateTime.UtcNow.AddMilliseconds(cooldownMs);
        }
    }

    private bool IsBodyguardOrOwnerInSafezone()
    {
        if (this._player is MUnique.OpenMU.GameLogic.PlugIns.Bodyguard.IVeyloraBodyguard bodyguard
            && (this._player.IsAtSafezone() || bodyguard.Owner.IsAtSafezone()))
        {
            this._currentTarget = null;
            return true;
        }

        return false;
    }

    private bool TrySelectBodyguardTarget(List<IAttackable> targets)
    {
        if (this._player is not MUnique.OpenMU.GameLogic.PlugIns.Bodyguard.IVeyloraBodyguard guard)
        {
            return false;
        }

        if (guard.Owner.LastAttackedTarget.TryGetTarget(out var ownerTarget)
            && ownerTarget is Monster ownerTargetMonster
            && ReferenceEquals(ownerTargetMonster.CurrentMap, this._player.CurrentMap)
            && this.IsMonsterAttackable(ownerTargetMonster)
            && ownerTargetMonster.IsInRange(guard.Owner.Position, this.HuntingRange + 4))
        {
            this._currentTarget = ownerTargetMonster;
        }
        else if (targets.OfType<Monster>().Where(m => m.IsTargetingPlayer(guard.Owner)).OrderBy(m => m.GetDistanceTo(guard.Owner)).FirstOrDefault() is { } attackerOfOwner)
        {
            this._currentTarget = attackerOfOwner;
        }
        else if (this._currentTarget is null)
        {
            this._currentTarget = targets
                .Where(m => m.Id != this._unreachableTargetId || DateTime.UtcNow >= this._unreachableTargetUntilUtc)
                .OrderBy(m => m.GetDistanceTo(guard.Owner))
                .FirstOrDefault();
        }

        return true;
    }
}
