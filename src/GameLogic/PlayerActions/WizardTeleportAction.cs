// <copyright file="WizardTeleportAction.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions;

using System.Buffers.Binary;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.Views.World;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Action to warp to another place through a gate.
/// </summary>
public class WizardTeleportAction
{
    private const ushort TeleportSkillId = 6;
    private const ushort TeleportTargetSkillId = 15;

    private static readonly short[] PreventingMagicEffects =
    {
        0x39, // Stone
        0x3D, // Stun
        0x48, // Sleep
        0x92, // Freeze2
        0x93, // Earth Binds
    };

    /// <summary>
    /// Tries to teleport to the specified target with the teleport skill.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="target">The target.</param>
    public async ValueTask TryTeleportWithSkillAsync(Player player, Point target)
    {
        if (!player.IsAtSafezone()
            && player.IsActive()
            && player.SkillList?.GetSkill(TeleportSkillId) is { } skillEntry
            && skillEntry.Skill is { } skill
            && player.CurrentMap!.Terrain.WalkMap[target.X, target.Y]
            && !player.CurrentMap.Terrain.SafezoneMap[target.X, target.Y]
            && player.IsInRange(target, skill.Range)
            && CanPlayerBeTeleported(player)
            && !IsTeleportPreventedByPlugIns(player, target)
            && await player.TryConsumeForSkillAsync(skillEntry).ConfigureAwait(false))
        {
            _ = Task.Run(() => player.TeleportAsync(target, skill));
        }
        else
        {
            await player.InvokeViewPlugInAsync<ITeleportPlugIn>(p => p.ShowTeleportedAsync(player.Position)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tries to teleport the target with the 'Teleport Ally' skill.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="targetId">The target identifier.</param>
    /// <param name="target">The target.</param>
    public async ValueTask TryTeleportTargetWithSkillAsync(Player player, ushort targetId, Point target)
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

    private static bool CanPlayerBeTeleported(Player player)
    {
        return !player.MagicEffectList.ContainsAnyEffect(PreventingMagicEffects);
    }

    private static bool IsTeleportPreventedByPlugIns(Player player, Point target)
    {
        if (player.GameContext.PlugInManager.GetPlugInPoint<IPlayerTeleportRestrictionPlugIn>() is not { } plugInPoint)
        {
            return false;
        }

        var eventArgs = new CancelEventArgs();
        plugInPoint.CheckTeleport(player, target, eventArgs);
        return eventArgs.Cancel;
    }
}
