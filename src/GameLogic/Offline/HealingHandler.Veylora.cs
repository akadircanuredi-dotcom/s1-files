// <copyright file="HealingHandler.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Offline;

using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Views.World;

/// <summary>
/// Veylora bodyguard cooldown, buff-slot heal detection, and party heal extensions for <see cref="HealingHandler"/>.
/// </summary>
public sealed partial class HealingHandler
{
    private async ValueTask<bool> PerformVeyloraSelfHealingAsync()
    {
        var healSkill = this.FindHealthRegenerationSkill();
        if (healSkill is not null && (this._config!.AutoHeal || this.HasHealInBuffSlots(healSkill)))
        {
            var bodyguard = this._player as MUnique.OpenMU.GameLogic.PlugIns.Bodyguard.VeyloraBodyguardPlayer;
            if (bodyguard is null || DateTime.UtcNow >= bodyguard.NextElfHealUtc)
            {
                var threshold = this._config.HealThresholdPercent > 0 ? this._config.HealThresholdPercent : 80;
                if (this.IsHealthBelowThreshold(this._player, threshold))
                {
                    if (bodyguard is not null)
                    {
                        bodyguard.NextElfHealUtc = DateTime.UtcNow.AddSeconds(Math.Max(1, bodyguard.Configuration.ElfHealCooldownSeconds));
                    }

                    await this._player.ForEachWorldObserverAsync<IShowSkillAnimationPlugIn>(
                        p => p.ShowSkillAnimationAsync(this._player, this._player, healSkill.Skill!, true),
                        includeThis: true).ConfigureAwait(false);
                    await this._player.ApplyRegenerationAsync(this._player, healSkill).ConfigureAwait(false);
                    return true;
                }
            }
        }

        return false;
    }

    private async ValueTask PerformVeyloraPartyHealingAsync()
    {
        var healSkill = this.FindHealthRegenerationSkill();
        IEnumerable<IPartyMember>? members = this._player is PlugIns.Bodyguard.IVeyloraBodyguard guard
            ? (guard.Owner.Party?.PartyList ?? (IEnumerable<IPartyMember>)[guard.Owner])
            : this._player.Party?.PartyList;
        if (healSkill is null || members is null)
        {
            return;
        }

        bool canHealParty = this._config!.AutoHealParty
            || (this._config.SupportParty && (this._config.AutoHeal || this.HasHealInBuffSlots(healSkill)));
        if (!canHealParty)
        {
            return;
        }

        var threshold = this._config.HealPartyThresholdPercent > 0
            ? this._config.HealPartyThresholdPercent
            : (this._config.HealThresholdPercent > 0 ? this._config.HealThresholdPercent : 80);
        var healRange = Math.Max(this._config.HuntingRange, healSkill.Skill!.Range + 2);

        var bodyguard = this._player as MUnique.OpenMU.GameLogic.PlugIns.Bodyguard.VeyloraBodyguardPlayer;
        if (bodyguard is not null && DateTime.UtcNow < bodyguard.NextElfHealUtc)
        {
            return;
        }

        foreach (var member in members.OfType<Player>())
        {
            if (member == this._player)
            {
                continue;
            }

            if (!member.IsActive() || !this._player.IsInRange(member, healRange))
            {
                continue;
            }

            if (this.IsHealthBelowThreshold(member, threshold))
            {
                if (bodyguard is not null)
                {
                    bodyguard.NextElfHealUtc = DateTime.UtcNow.AddSeconds(Math.Max(1, bodyguard.Configuration.ElfHealCooldownSeconds));
                }

                await this._player.ForEachWorldObserverAsync<IShowSkillAnimationPlugIn>(
                    p => p.ShowSkillAnimationAsync(this._player, member, healSkill.Skill!, true),
                    includeThis: true).ConfigureAwait(false);

                await member.ApplyRegenerationAsync(this._player, healSkill).ConfigureAwait(false);
                if (bodyguard is not null)
                {
                    return;
                }
            }
        }
    }

    private SkillEntry? FindHealthRegenerationSkill()
    {
        return this._player.SkillList?.Skills.FirstOrDefault(
            s => s.Skill?.SkillType == SkillType.Regeneration
                 && s.Skill.MagicEffectDef?.PowerUpDefinitions.Any(p => p.TargetAttribute == Stats.CurrentHealth) == true);
    }

    private bool HasHealInBuffSlots(SkillEntry healSkill)
    {
        if (healSkill.Skill is not { } skill)
        {
            return false;
        }

        int number = skill.Number;
        return this._config!.BuffSkill0Id == number
               || this._config.BuffSkill1Id == number
               || this._config.BuffSkill2Id == number;
    }
}
