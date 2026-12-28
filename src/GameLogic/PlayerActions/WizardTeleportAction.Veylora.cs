// <copyright file="WizardTeleportAction.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions;

using System.Buffers.Binary;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Veylora diagnostic logging, reversed-endian fallback, and extended range handling for <see cref="WizardTeleportAction"/>.
/// </summary>
public partial class WizardTeleportAction
{
    private async ValueTask TryTeleportTargetWithSkillVeyloraAsync(Player player, ushort targetId, Point target)
    {
        if (player.IsAtSafezone())
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: caster is in safezone.", player.Name);
            return;
        }

        if (!player.IsActive())
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: caster is not active.", player.Name);
            return;
        }

        if (player.SkillList?.GetSkill(TeleportTargetSkillId) is not { Skill: { } skill } skillEntry)
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: missing skill {SkillId}.", player.Name, TeleportTargetSkillId);
            return;
        }

        if (player.Party is null)
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: caster is not in a party.", player.Name);
            return;
        }

        if (player.CurrentMap is not { } map || !map.Terrain.WalkMap[target.X, target.Y] || map.Terrain.SafezoneMap[target.X, target.Y])
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: target ({X},{Y}) is unwalkable or in safezone.", player.Name, target.X, target.Y);
            return;
        }

        var targetPlayer = await player.GetObservingPlayerWithIdAsync(targetId).ConfigureAwait(false);
        if (targetPlayer is null)
        {
            var reversedId = BinaryPrimitives.ReverseEndianness(targetId);
            targetPlayer = await player.GetObservingPlayerWithIdAsync(reversedId).ConfigureAwait(false);
            if (targetPlayer is not null)
            {
                player.Logger.LogWarning("[TeleportAlly] Resolved target {Target} using reversed endianness (raw={RawId}, reversed={ReversedId}).", targetPlayer.Name, targetId, reversedId);
            }
        }

        if (targetPlayer is null)
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: targetId={TargetId} (reversed={ReversedId}) not found in observing players.", player.Name, targetId, BinaryPrimitives.ReverseEndianness(targetId));
            return;
        }

        if (targetPlayer.Party != player.Party)
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: target {Target} is not in the same party.", player.Name, targetPlayer.Name);
            return;
        }

        if (!targetPlayer.IsActive())
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: target {Target} is not active.", player.Name, targetPlayer.Name);
            return;
        }

        if (!CanPlayerBeTeleported(targetPlayer))
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: target {Target} has a preventing magic effect.", player.Name, targetPlayer.Name);
            return;
        }

        var maxRange = Math.Max(skill.Range + 1, 15);
        if (!targetPlayer.IsInRange(target, maxRange))
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: target {Target} at ({TX},{TY}) is out of range ({MaxRange}) from ({X},{Y}).", player.Name, targetPlayer.Name, targetPlayer.Position.X, targetPlayer.Position.Y, maxRange, target.X, target.Y);
            return;
        }

        if (IsTeleportPreventedByPlugIns(targetPlayer, target))
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: teleport of {Target} to ({X},{Y}) was blocked by plugin.", player.Name, targetPlayer.Name, target.X, target.Y);
            return;
        }

        if (!await player.TryConsumeForSkillAsync(skillEntry).ConfigureAwait(false))
        {
            player.Logger.LogWarning("[TeleportAlly] Rejected for {Player}: failed to consume mana/AG for skill {SkillId}.", player.Name, TeleportTargetSkillId);
            return;
        }

        _ = Task.Run(() => targetPlayer.TeleportAsync(target, skill));
    }
}
