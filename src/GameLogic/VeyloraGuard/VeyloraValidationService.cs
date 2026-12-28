// <copyright file="VeyloraValidationService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Server-authoritative validation helpers extending <see cref="VeyloraGuardService"/>,
/// <see cref="SpeedHackDetectPlugIn"/>, <see cref="PlayerMovement"/>, and <see cref="SkillHitValidator"/>.
/// Reports violations to <see cref="VeyloraPunishmentService"/> while keeping all thresholds lenient
/// and log-only unless <c>VEYLORA_ENFORCE_PUNISHMENT=true</c>.
/// </summary>
public static class VeyloraValidationService
{
    private const double MinAutoPotWindowMinutes = 2.0;
    private const double AutoPotMaxMeanIntervalMs = 1500.0;
    private const double BotMaxMeanIntervalMs = 5000.0;
    private const double DebounceDefaultSeconds = 5.0;
    private const double BotAlertDebounceMinutes = 30.0;
    private const double AutoPotAlertDebounceMinutes = 15.0;
    private const double EconomyAlertDebounceMinutes = 30.0;
    private const int MaxIntervalHistory = 80;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> GlobalAlertDebounce = new(StringComparer.Ordinal);

    /// <summary>
    /// Authorizes legitimate server-initiated teleportation, warping, or skill-based movement for a player.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="duration">How long the jump allowance remains active.</param>
    public static void AuthorizeTeleport(Player player, TimeSpan duration)
    {
        var state = VeyloraGuardService.GetState(player);
        var until = DateTime.UtcNow + duration;
        lock (state.SyncLock)
        {
            if (state.AuthorizedTeleportUntilUtc < until)
            {
                state.AuthorizedTeleportUntilUtc = until;
            }
        }
    }

    /// <summary>
    /// Resets tracked last valid position after a legitimate map transition or spawn.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="nowUtc">Optional reference UTC time (defaults to <see cref="DateTime.UtcNow"/>).</param>
    public static void ResetPositionTracking(Player player, DateTime? nowUtc = null)
    {
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            state.LastValidMapId = player.CurrentMap?.MapId;
            state.LastValidPosition = player.Position;
            state.HasLastValidPosition = true;
            state.WalkPacketDistanceInWindow = 0;
            state.WalkPacketWindowStartUtc = nowUtc ?? DateTime.UtcNow;
            state.LastWasInSafezone = player.IsAtSafezone();
        }
    }

    /// <summary>
    /// Records a verified walkable position as the player's last valid position.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="position">The accepted position.</param>
    public static void RecordPositionAccepted(Player player, Point position)
    {
        if (player.CurrentMap is not { } map)
        {
            return;
        }

        if (!map.Terrain.WalkMap[position.X, position.Y])
        {
            return;
        }

        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            state.LastValidMapId = map.MapId;
            state.LastValidPosition = position;
            state.HasLastValidPosition = true;
        }
    }

    /// <summary>
    /// Validates a walk request for step limits, window distance, blocked tiles, incapacitated state,
    /// and unexplained position jumps.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="steps">The requested walk steps.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns><c>true</c> if the walk request is allowed; otherwise, <c>false</c> (caller should rubber-band).</returns>
    public static async ValueTask<bool> ValidateWalkRequestAsync(Player player, ReadOnlyMemory<WalkingStep> steps, DateTime nowUtc)
    {
        if (player is Offline.OfflinePlayer || steps.IsEmpty || player.CurrentMap is not { } map)
        {
            return true;
        }

        if (IsIncapacitatedOrDead(player, out var statusReason))
        {
            await ReportDebouncedAsync(player, "MOVE_HACK", $"walk_{statusReason}", $"Walk request while {statusReason} at {player.Position}.", nowUtc).ConfigureAwait(false);
            return false;
        }

        var span = steps.Span;
        if (span.Length > VeyloraValidationSettings.MaxWalkStepsPerPacket)
        {
            await ReportDebouncedAsync(
                player,
                "MOVE_HACK",
                "walk_steps",
                $"Walk packet step count {span.Length} exceeds limit {VeyloraValidationSettings.MaxWalkStepsPerPacket}.",
                nowUtc).ConfigureAwait(false);
            return false;
        }

        double totalDistance = 0;
        var maxStepDist = VeyloraValidationSettings.MaxStepDistance;
        Point? blockedFirstTile = null;
        byte blockedFirstAttr = 0;
        for (int i = 0; i < span.Length; i++)
        {
            var step = span[i];
            var dist = step.From.EuclideanDistanceTo(step.To);
            if (dist > maxStepDist)
            {
                await ReportDebouncedAsync(
                    player,
                    "MOVE_HACK",
                    "step_distance",
                    $"Step distance {dist:F2} ({step.From}->{step.To}) exceeds limit {maxStepDist:F2}.",
                    nowUtc).ConfigureAwait(false);
                return false;
            }

            if (i == 0 && !map.Terrain.WalkMap[step.To.X, step.To.Y])
            {
                // Log-only so 1-tile client/server terrain differences don't freeze movement.
                blockedFirstTile = step.To;
                blockedFirstAttr = map.Terrain.AttributeMap[step.To.X, step.To.Y];
            }

            totalDistance += dist;
        }

        var hasBlockedWall = HasBlockedPathViolation(map.Terrain, span, out var blockedTile, out var blockedAttr);
        if (blockedFirstTile is { } bfTile)
        {
            await ReportDebouncedAsync(
                player,
                "MOVE_HACK",
                "blocked_first",
                $"First walk step enters blocked tile {bfTile} (attr=0x{blockedFirstAttr:X2}).",
                nowUtc).ConfigureAwait(false);
        }

        if (hasBlockedWall)
        {
            // Log-only so PlayerMovement.WalkToAsync can truncate paths up to closed gates/walls
            // (e.g. Castle Siege gates) without falsely rubber-banding the player before the gate.
            await ReportDebouncedAsync(
                player,
                "MOVE_HACK",
                "blocked_wall",
                $"Walk path crosses wall tile {blockedTile} (attr=0x{blockedAttr:X2}).",
                nowUtc).ConfigureAwait(false);
        }

        string? violationCategory = null;
        string? violationKey = null;
        string? violationDetails = null;
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            var startPoint = steps.Span[0].From;
            if (!player.IsTeleporting && nowUtc > state.AuthorizedTeleportUntilUtc)
            {
                var startJumpDist = startPoint.EuclideanDistanceTo(player.Position);
                var maxJump = VeyloraValidationSettings.MaxUnexplainedJumpTiles;
                if (startJumpDist > maxJump)
                {
                    violationCategory = "TELEPORT_HACK";
                    violationKey = "unexplained_start_jump";
                    violationDetails = $"Walk start jump {startJumpDist:F1} tiles ({player.Position}->{startPoint}) without skill/gate/warp.";
                }
            }

            if (violationCategory is null)
            {
                var window = TimeSpan.FromSeconds(VeyloraValidationSettings.WalkWindowSeconds);
                if (state.WalkPacketWindowStartUtc == default || (nowUtc - state.WalkPacketWindowStartUtc) >= window)
                {
                    state.WalkPacketWindowStartUtc = nowUtc;
                    state.WalkPacketDistanceInWindow = totalDistance;
                }
                else
                {
                    state.WalkPacketDistanceInWindow += totalDistance;
                    if (state.WalkPacketDistanceInWindow > VeyloraValidationSettings.MaxWalkTilesPerWindow)
                    {
                        violationCategory = "MOVE_HACK";
                        violationKey = "walk_window_distance";
                        violationDetails = $"Walk packet distance {state.WalkPacketDistanceInWindow:F1} tiles in {VeyloraValidationSettings.WalkWindowSeconds}s exceeds {VeyloraValidationSettings.MaxWalkTilesPerWindow:F1}.";
                        state.WalkPacketDistanceInWindow = 0;
                        state.WalkPacketWindowStartUtc = nowUtc;
                    }
                }
            }
        }

        if (violationCategory is not null && violationKey is not null && violationDetails is not null)
        {
            await ReportDebouncedAsync(player, violationCategory, violationKey, violationDetails, nowUtc).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Gets the last valid walkable position tracked for the player on the current map.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns>The last valid position, if known on the current map.</returns>
    public static Point? GetLastValidPosition(Player player)
    {
        var mapId = player.CurrentMap?.MapId;
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            if (state.HasLastValidPosition && state.LastValidMapId == mapId)
            {
                return state.LastValidPosition;
            }
        }

        return null;
    }

    /// <summary>
    /// Records an incapacitated (dead, frozen, stunned, or asleep) walk request.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="reason">The status reason.</param>
    public static async ValueTask RecordIncapacitatedWalkAsync(Player player, string reason)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        await ReportDebouncedAsync(player, "MOVE_HACK", $"walk_{reason}", $"Walk request while {reason} at {player.Position}.", DateTime.UtcNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a blocked first walk step attempt.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="blockedPoint">The blocked coordinate.</param>
    public static async ValueTask RecordBlockedWalkAsync(Player player, Point blockedPoint)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        var attr = player.CurrentMap?.Terrain.AttributeMap[blockedPoint.X, blockedPoint.Y] ?? 0;
        await ReportDebouncedAsync(
            player,
            "MOVE_HACK",
            "blocked_walk",
            $"Walk request into non-walkable tile {blockedPoint} (attr=0x{attr:X2}) from {player.Position}.",
            DateTime.UtcNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Detects rapid safezone entry/exit ping-ponging (safezone abuse).
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="destination">The destination tile.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns><c>true</c> if the move should be rejected (only when enforcement is active).</returns>
    public static async ValueTask<bool> CheckSafezoneEntryAbuseAsync(Player player, Point destination, DateTime nowUtc)
    {
        if (player is Offline.OfflinePlayer || player.CurrentMap is not { } map)
        {
            return false;
        }

        var nowInSafezone = map.Terrain.SafezoneMap[destination.X, destination.Y];
        bool exceeded = false;
        int entries = 0;
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            var wasInSafezone = state.LastWasInSafezone;
            state.LastWasInSafezone = nowInSafezone;
            if (!wasInSafezone && nowInSafezone)
            {
                var window = TimeSpan.FromSeconds(VeyloraValidationSettings.SafezoneAbuseWindowSeconds);
                if (state.SafezoneEntryWindowStartUtc == default || (nowUtc - state.SafezoneEntryWindowStartUtc) >= window)
                {
                    state.SafezoneEntryWindowStartUtc = nowUtc;
                    state.SafezoneEntryCount = 1;
                }
                else
                {
                    state.SafezoneEntryCount++;
                    entries = state.SafezoneEntryCount;
                    if (entries >= VeyloraValidationSettings.SafezoneAbuseMaxEntries)
                    {
                        exceeded = true;
                        state.SafezoneEntryCount = 0;
                        state.SafezoneEntryWindowStartUtc = nowUtc;
                    }
                }
            }
        }

        if (!exceeded)
        {
            return false;
        }

        await ReportDebouncedAsync(
            player,
            "MOVE_HACK",
            "safezone_abuse",
            $"Rapid safezone re-entry ({entries}x in {VeyloraValidationSettings.SafezoneAbuseWindowSeconds}s) at {destination}.",
            nowUtc).ConfigureAwait(false);
        return VeyloraPunishmentService.EnforceBans;
    }

    /// <summary>
    /// Validates per-skill minimum cooldown interval.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="skill">The skill being used.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns><c>true</c> if allowed; otherwise, <c>false</c> (only blocks when enforcement is active).</returns>
    public static async ValueTask<bool> CheckSkillCooldownAsync(Player player, Skill skill, DateTime nowUtc)
    {
        if (player is Offline.OfflinePlayer)
        {
            return true;
        }

        var skillId = unchecked((ushort)skill.Number);
        var cooldownMs = VeyloraValidationSettings.GetSkillCooldownMs(skillId);
        if (cooldownMs <= 0)
        {
            return true;
        }

        double elapsedMs = double.MaxValue;
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            if (state.SkillLastUsedUtc.TryGetValue(skillId, out var last))
            {
                elapsedMs = (nowUtc - last).TotalMilliseconds;
            }

            if (elapsedMs >= cooldownMs)
            {
                state.SkillLastUsedUtc[skillId] = nowUtc;
                return true;
            }
        }

        await ReportDebouncedAsync(
            player,
            "SKILL_COOLDOWN",
            $"cooldown_{skillId}",
            $"Skill {skillId} ({skill.Name}) used after {elapsedMs:F0}ms (min cooldown {cooldownMs}ms).",
            nowUtc).ConfigureAwait(false);
        return !VeyloraPunishmentService.EnforceBans;
    }

    /// <summary>
    /// Checks whether a player is qualified for a skill and has a weapon when required.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="skill">The skill.</param>
    /// <returns><c>true</c> if allowed; otherwise, <c>false</c>.</returns>
    public static async ValueTask<bool> CheckRequiredWeaponAndClassAsync(Player player, Skill skill)
    {
        if (player is Offline.OfflinePlayer || player.Attributes is not { } attributes)
        {
            return true;
        }

        if (skill.MovesToTarget && attributes[Stats.EquippedWeaponCount] == 0)
        {
            await ReportDebouncedAsync(
                player,
                "ATTACK_INVALID",
                $"missing_weapon_{skill.Number}",
                $"Skill {skill.Number} ({skill.Name}) requires an equipped weapon.",
                DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        if (skill.QualifiedCharacters is { Count: > 0 } qualified
            && player.SelectedCharacter?.CharacterClass is { } charClass
            && !qualified.Contains(charClass))
        {
            await ReportDebouncedAsync(
                player,
                "ATTACK_INVALID",
                $"class_mismatch_{skill.Number}",
                $"Class {charClass.Name} is not qualified for skill {skill.Number} ({skill.Name}).",
                DateTime.UtcNow).ConfigureAwait(false);
            return !VeyloraPunishmentService.EnforceBans;
        }

        return true;
    }

    /// <summary>
    /// Records an attempt to cast an unlearned or invalid skill.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="skillId">The skill identifier.</param>
    /// <param name="reason">The reason.</param>
    public static async ValueTask RecordInvalidSkillAsync(Player player, ushort skillId, string reason)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        await ReportDebouncedAsync(
            player,
            "ATTACK_INVALID",
            $"invalid_skill_{reason}",
            $"Invalid skill cast skillId={skillId} reason={reason}.",
            DateTime.UtcNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Records an out-of-range attack or skill request.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="skillId">The skill id, or <c>null</c> for melee.</param>
    /// <param name="distance">The measured distance.</param>
    /// <param name="maxAllowed">The maximum allowed distance.</param>
    public static async ValueTask RecordOutOfRangeAttackAsync(Player player, ushort? skillId, double distance, double maxAllowed)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        await ReportDebouncedAsync(
            player,
            "ATTACK_RANGE",
            $"range_{skillId?.ToString() ?? "melee"}",
            $"Out-of-range attack (skill={skillId?.ToString() ?? "melee"}, distance={distance:F1}, max={maxAllowed:F1}).",
            DateTime.UtcNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks regular-hit range using weapon-aware bounds (melee vs bow/crossbow).
    /// </summary>
    /// <param name="player">The attacker.</param>
    /// <param name="target">The target.</param>
    /// <returns><c>true</c> if allowed; otherwise, <c>false</c> (only blocks when enforcement is active).</returns>
    public static async ValueTask<bool> CheckMeleeRangeAsync(Player player, IAttackable target)
    {
        if (player is Offline.OfflinePlayer)
        {
            return true;
        }

        var isRangedWeapon = player.Inventory?.EquippedItems.Any(i => i.Definition?.Group == 4) == true
            || (player.Attributes?[Stats.AmmunitionAmount] ?? 0) > 0;
        var maxRange = isRangedWeapon
            ? VeyloraValidationSettings.RangedMeleeMaxRange
            : VeyloraValidationSettings.MeleeMaxRange;
        var distance = player.Position.EuclideanDistanceTo(target.Position);
        if (distance <= maxRange)
        {
            return true;
        }

        await RecordOutOfRangeAttackAsync(player, null, distance, maxRange).ConfigureAwait(false);
        return !VeyloraPunishmentService.EnforceBans;
    }

    /// <summary>
    /// Checks whether a wall blocks line of sight between attacker and target.
    /// </summary>
    /// <param name="player">The attacker.</param>
    /// <param name="targetPosition">The target position.</param>
    /// <param name="context">The call-site label.</param>
    /// <returns><c>true</c> if allowed; otherwise, <c>false</c> (only blocks when enforcement is active).</returns>
    public static async ValueTask<bool> CheckLineOfSightAsync(Player player, Point targetPosition, string context)
    {
        if (!VeyloraValidationSettings.CheckLineOfSight || player is Offline.OfflinePlayer || player.CurrentMap is not { } map)
        {
            return true;
        }

        if (map.Terrain.HasLineOfSight(player.Position, targetPosition))
        {
            return true;
        }

        await ReportDebouncedAsync(
            player,
            "ATTACK_INVALID",
            $"los_{context}",
            $"Attack through wall ({context}): {player.Position} -> {targetPosition} on map {map.MapId}.",
            DateTime.UtcNow).ConfigureAwait(false);
        return !VeyloraPunishmentService.EnforceBans;
    }

    /// <summary>
    /// Records an invalid skill hit packet validation failure (e.g. replay counter or missing animation).
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="skillId">The skill identifier.</param>
    /// <param name="reason">The reason.</param>
    public static async ValueTask RecordSkillHitViolationAsync(Player player, ushort skillId, string reason)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        await ReportDebouncedAsync(
            player,
            "SKILL_HACK",
            $"hit_{reason}",
            $"Invalid area skill hit skillId={skillId} reason={reason}.",
            DateTime.UtcNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Classifies a consumable item into a rate-limit bucket.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The bucket name and whether it is a healing/mana/shield potion.</returns>
    public static (string Bucket, bool IsPotion) ClassifyConsumable(Item item)
    {
        var def = item.Definition;
        if (def is null)
        {
            return ("other", false);
        }

        if (def.Group == 14)
        {
            return def.Number switch
            {
                0 or 1 or 2 or 3 or 70 => ("hp_potion", true),
                4 or 5 or 6 or 71 => ("mp_potion", true),
                35 or 36 or 37 or 133 => ("sd_potion", true),
                38 or 39 or 40 => ("complex_potion", true),
                8 => ("antidote", false),
                9 => ("alcohol", false),
                13 or 14 or 16 or 22 or 31 or 42 => ("jewel", false),
                _ => ("consumable", false),
            };
        }

        if (def.Group == 15)
        {
            return ("scroll", false);
        }

        if (def.Group == 12 && def.Number is 15 or 30 or 31)
        {
            return ("jewel", false);
        }

        return ("other", false);
    }

    /// <summary>
    /// Validates item consumption: rejects consuming while dead, enforces per-type rate limits,
    /// and flags robotic auto-pot cadence patterns for GM review.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="item">The item being consumed.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns><c>true</c> if consumption is allowed; otherwise, <c>false</c>.</returns>
    public static async ValueTask<bool> CheckConsumeRequestAsync(Player player, Item item, DateTime nowUtc)
    {
        if (player is Offline.OfflinePlayer)
        {
            return true;
        }

        if (!player.IsAlive)
        {
            await ReportDebouncedAsync(
                player,
                "POTION_RATE",
                "consume_dead",
                $"Attempted to consume {item.Definition?.Name} while dead.",
                nowUtc).ConfigureAwait(false);
            return false;
        }

        var (bucket, isPotion) = ClassifyConsumable(item);
        var maxPerSec = isPotion
            ? VeyloraValidationSettings.PotionMaxPerSecond
            : VeyloraValidationSettings.ConsumableMaxPerSecond;

        bool rateExceeded = false;
        int countInWindow = 0;
        bool autoPotDetected = false;
        double autoPotMeanMs = 0;
        double autoPotStdDevMs = 0;

        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            if (!state.ConsumeTrackers.TryGetValue(bucket, out var tracker))
            {
                tracker = new VeyloraGuardService.ConsumeTracker();
                state.ConsumeTrackers[bucket] = tracker;
            }

            while (tracker.Timestamps.Count > 0 && (nowUtc - tracker.Timestamps.Peek()).TotalSeconds >= 1.0)
            {
                tracker.Timestamps.Dequeue();
            }

            tracker.Timestamps.Enqueue(nowUtc);
            countInWindow = tracker.Timestamps.Count;
            if (countInWindow > maxPerSec)
            {
                rateExceeded = true;
            }

            if (isPotion && (player.Attributes?[Stats.IsMuHelperActive] ?? 0) <= 0)
            {
                if (tracker.LastUseUtc != default)
                {
                    var intervalMs = (nowUtc - tracker.LastUseUtc).TotalMilliseconds;
                    if (intervalMs > 10 && intervalMs <= MinAutoPotWindowMinutes * 60_000.0)
                    {
                        tracker.IntervalsMs.Enqueue(intervalMs);
                        while (tracker.IntervalsMs.Count > VeyloraValidationSettings.AutoPotMinSamples)
                        {
                            tracker.IntervalsMs.Dequeue();
                        }

                        if (tracker.IntervalsMs.Count >= VeyloraValidationSettings.AutoPotMinSamples)
                        {
                            var (mean, stdDev) = ComputeMeanAndStdDev(tracker.IntervalsMs);
                            if (mean < AutoPotMaxMeanIntervalMs && stdDev <= VeyloraValidationSettings.AutoPotMaxStdDevMs)
                            {
                                autoPotDetected = true;
                                autoPotMeanMs = mean;
                                autoPotStdDevMs = stdDev;
                                tracker.IntervalsMs.Clear();
                            }
                        }
                    }
                    else if (intervalMs > MinAutoPotWindowMinutes * 60_000.0)
                    {
                        tracker.IntervalsMs.Clear();
                    }
                }

                tracker.LastUseUtc = nowUtc;
            }
        }

        await RecordActionForBotHeuristicAsync(player, nowUtc).ConfigureAwait(false);

        if (autoPotDetected)
        {
            await ReportDebouncedAsync(
                player,
                "AUTO_POT",
                $"autopot_{bucket}",
                $"Auto-pot cadence pattern ({bucket}): mean={autoPotMeanMs:F1}ms, stddev={autoPotStdDevMs:F1}ms over {VeyloraValidationSettings.AutoPotMinSamples} uses.",
                nowUtc,
                TimeSpan.FromMinutes(AutoPotAlertDebounceMinutes)).ConfigureAwait(false);
        }

        if (rateExceeded)
        {
            await ReportDebouncedAsync(
                player,
                "POTION_RATE",
                $"rate_{bucket}",
                $"Consumable rate exceeded ({bucket}): {countInWindow}/{maxPerSec} per second.",
                nowUtc).ConfigureAwait(false);
            return !VeyloraPunishmentService.EnforceBans;
        }

        return true;
    }

    /// <summary>
    /// Feeds a combat or consumable action timestamp into the bot heuristic detector.
    /// Long uninterrupted sessions with identical repeating action cadence are flagged for GM review only.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    public static async ValueTask RecordActionForBotHeuristicAsync(Player player, DateTime nowUtc)
    {
        if (player is Offline.OfflinePlayer)
        {
            return;
        }

        bool flagged = false;
        double sessionMinutes = 0;
        string patternDesc = string.Empty;

        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            var idleReset = TimeSpan.FromSeconds(VeyloraValidationSettings.BotIdleResetSeconds);
            if (state.BotSessionStartUtc == default || (state.BotLastActionUtc != default && (nowUtc - state.BotLastActionUtc) > idleReset))
            {
                state.BotSessionStartUtc = nowUtc;
                state.BotActionIntervalsMs.Clear();
                state.BotLastActionUtc = nowUtc;
                return;
            }

            var intervalMs = (nowUtc - state.BotLastActionUtc).TotalMilliseconds;
            state.BotLastActionUtc = nowUtc;
            if (intervalMs < 50)
            {
                return;
            }

            state.BotActionIntervalsMs.Enqueue(intervalMs);
            while (state.BotActionIntervalsMs.Count > MaxIntervalHistory)
            {
                state.BotActionIntervalsMs.Dequeue();
            }

            sessionMinutes = (nowUtc - state.BotSessionStartUtc).TotalMinutes;
            if (sessionMinutes >= VeyloraValidationSettings.BotMinSessionMinutes
                && state.BotActionIntervalsMs.Count >= VeyloraValidationSettings.BotMinSamples)
            {
                var intervals = state.BotActionIntervalsMs.ToArray();
                if (TryDetectRepeatingCadence(intervals, VeyloraValidationSettings.BotMaxStdDevMs, BotMaxMeanIntervalMs, out patternDesc))
                {
                    flagged = true;
                    state.BotActionIntervalsMs.Clear();
                }
            }
        }

        if (flagged)
        {
            await ReportDebouncedAsync(
                player,
                "BOT_HEURISTIC",
                "bot_cadence",
                $"Long uninterrupted session ({sessionMinutes:F0} min) with repeating action cadence ({patternDesc}).",
                nowUtc,
                TimeSpan.FromMinutes(BotAlertDebounceMinutes)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Computes mean and population standard deviation of a sequence of millisecond intervals.
    /// </summary>
    /// <param name="values">The values.</param>
    /// <returns>The mean and standard deviation.</returns>
    public static (double Mean, double StdDev) ComputeMeanAndStdDev(IEnumerable<double> values)
    {
        var list = values as IReadOnlyCollection<double> ?? values.ToList();
        if (list.Count == 0)
        {
            return (0, 0);
        }

        double sum = 0;
        foreach (var v in list)
        {
            sum += v;
        }

        double mean = sum / list.Count;
        double sq = 0;
        foreach (var v in list)
        {
            var d = v - mean;
            sq += d * d;
        }

        return (mean, Math.Sqrt(sq / list.Count));
    }

    /// <summary>
    /// Detects uniform (period 1) or short repeating (period 2–4) robotic action cadence.
    /// </summary>
    /// <param name="intervalsMs">Recent inter-action intervals in milliseconds.</param>
    /// <param name="maxStdDevMs">Maximum allowed standard deviation in milliseconds.</param>
    /// <param name="maxMeanMs">Maximum allowed mean interval in milliseconds.</param>
    /// <param name="description">Summary description if detected.</param>
    /// <returns><c>true</c> if a robotic repeating cadence is detected.</returns>
    public static bool TryDetectRepeatingCadence(IReadOnlyList<double> intervalsMs, double maxStdDevMs, double maxMeanMs, out string description)
    {
        description = string.Empty;
        if (intervalsMs.Count < 16)
        {
            return false;
        }

        var (overallMean, overallStdDev) = ComputeMeanAndStdDev(intervalsMs);
        if (overallMean > 0 && overallMean < maxMeanMs && overallStdDev <= maxStdDevMs)
        {
            description = $"period=1, mean={overallMean:F1}ms, stddev={overallStdDev:F1}ms";
            return true;
        }

        for (int period = 2; period <= 4; period++)
        {
            if (intervalsMs.Count < period * 8)
            {
                continue;
            }

            bool allSlotsTight = true;
            double maxSlotStdDev = 0;
            for (int offset = 0; offset < period; offset++)
            {
                var bucket = new List<double>();
                for (int i = offset; i < intervalsMs.Count; i += period)
                {
                    bucket.Add(intervalsMs[i]);
                }

                var (slotMean, slotStdDev) = ComputeMeanAndStdDev(bucket);
                if (slotMean <= 0 || slotMean >= maxMeanMs || slotStdDev > maxStdDevMs)
                {
                    allSlotsTight = false;
                    break;
                }

                if (slotStdDev > maxSlotStdDev)
                {
                    maxSlotStdDev = slotStdDev;
                }
            }

            if (allSlotsTight)
            {
                description = $"period={period}, maxSlotStdDev={maxSlotStdDev:F1}ms, mean={overallMean:F1}ms";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether observed zen growth over an elapsed interval exceeds the hourly anomaly threshold.
    /// </summary>
    /// <param name="previousZen">Previous zen balance.</param>
    /// <param name="currentZen">Current zen balance.</param>
    /// <param name="elapsed">Time elapsed since previous sample.</param>
    /// <param name="maxZenPerHour">Configured maximum normal zen growth per hour.</param>
    /// <param name="growthPerHour">Calculated hourly growth rate.</param>
    /// <returns><c>true</c> if the growth rate is anomalous.</returns>
    public static bool IsZenGrowthAnomalous(long previousZen, long currentZen, TimeSpan elapsed, long maxZenPerHour, out double growthPerHour)
    {
        growthPerHour = 0;
        var delta = currentZen - previousZen;
        if (delta <= 0 || elapsed < TimeSpan.FromMinutes(5) || maxZenPerHour <= 0)
        {
            return false;
        }

        growthPerHour = delta / elapsed.TotalHours;
        return growthPerHour > maxZenPerHour;
    }

    /// <summary>
    /// Validates server authority for an NPC interaction: NPC exists, same map, within interaction distance,
    /// and optionally merchant store or dialog window requirements.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="npc">The NPC being interacted with.</param>
    /// <param name="requiredWindow">Optional required NPC window type.</param>
    /// <param name="requireMerchant">If <c>true</c>, requires a non-empty merchant store.</param>
    /// <param name="context">Short context label for logging.</param>
    /// <returns><c>true</c> if the interaction is allowed; otherwise, <c>false</c>.</returns>
    public static async ValueTask<bool> CheckNpcInteractionAsync(
        Player player,
        NonPlayerCharacter? npc,
        NpcWindow? requiredWindow,
        bool requireMerchant,
        string context)
    {
        if (player is Offline.OfflinePlayer)
        {
            return true;
        }

        if (npc is null)
        {
            await ReportDebouncedAsync(player, "NPC_EXPLOIT", $"npc_null_{context}", $"NPC interaction ({context}) without an open NPC dialog.", DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        if (player.CurrentMap is null || !ReferenceEquals(player.CurrentMap, npc.CurrentMap))
        {
            await ReportDebouncedAsync(player, "NPC_EXPLOIT", $"npc_map_{context}", $"NPC interaction ({context}) across maps (playerMap={player.CurrentMap?.MapId}, npcMap={npc.CurrentMap?.MapId}).", DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        var maxDistance = VeyloraValidationSettings.MaxNpcInteractionDistance;
        var distance = player.Position.EuclideanDistanceTo(npc.Position);
        if (distance > maxDistance)
        {
            await ReportDebouncedAsync(
                player,
                "NPC_EXPLOIT",
                $"npc_dist_{context}",
                $"Remote NPC interaction ({context}) rejected: npc={npc.Definition?.Number} distance={distance:F1} > {maxDistance:F1}.",
                DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        if (requireMerchant && npc.Definition?.MerchantStore is not { Items.Count: > 0 })
        {
            await ReportDebouncedAsync(player, "NPC_EXPLOIT", $"npc_merchant_{context}", $"NPC interaction ({context}) with non-merchant NPC {npc.Definition?.Number}.", DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        if (requiredWindow is { } win && npc.Definition?.NpcWindow != win)
        {
            await ReportDebouncedAsync(player, "NPC_EXPLOIT", $"npc_win_{context}", $"NPC interaction ({context}) window mismatch (got={npc.Definition?.NpcWindow}, expected={win}).", DateTime.UtcNow).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks global alert debouncing (used by economy auditor to avoid repeated GM alerts for the same finding).
    /// </summary>
    /// <param name="key">Unique finding key.</param>
    /// <param name="nowUtc">Current UTC time.</param>
    /// <returns><c>true</c> if the alert should be emitted.</returns>
    public static bool ShouldEmitGlobalAlert(string key, DateTime nowUtc)
    {
        var cooldown = TimeSpan.FromMinutes(EconomyAlertDebounceMinutes);
        if (GlobalAlertDebounce.TryGetValue(key, out var last) && (nowUtc - last) < cooldown)
        {
            return false;
        }

        GlobalAlertDebounce[key] = nowUtc;
        return true;
    }

    private static bool IsIncapacitatedOrDead(Player player, out string reason)
    {
        if (!player.IsAlive)
        {
            reason = "dead";
            return true;
        }

        if (player.Attributes is { } attributes)
        {
            if (attributes[Stats.IsFrozen] > 0)
            {
                reason = "frozen";
                return true;
            }

            if (attributes[Stats.IsStunned] > 0)
            {
                reason = "stunned";
                return true;
            }

            if (attributes[Stats.IsAsleep] > 0)
            {
                reason = "asleep";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    private static bool HasBlockedPathViolation(GameMapTerrain terrain, ReadOnlySpan<WalkingStep> steps, out Point blockedTile, out byte attr)
    {
        // First step entering any non-walkable tile is already handled above.
        // Here we flag attempts where an intermediate or repeated step traverses a solid Blocked wall tile.
        int blockedCount = 0;
        blockedTile = default;
        attr = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            var to = steps[i].To;
            var tileAttr = terrain.AttributeMap[to.X, to.Y];
            if ((tileAttr & (byte)TerrainAttributeType.Blocked) != 0)
            {
                blockedCount++;
                blockedTile = to;
                attr = tileAttr;
                if (i == 0 || blockedCount >= 2)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async ValueTask ReportDebouncedAsync(
        Player player,
        string category,
        string subKey,
        string details,
        DateTime nowUtc,
        TimeSpan? customWindow = null)
    {
        var window = customWindow ?? TimeSpan.FromSeconds(DebounceDefaultSeconds);
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            if (state.ValidationDebounceUtc.TryGetValue(subKey, out var last) && (nowUtc - last) < window)
            {
                return;
            }

            state.ValidationDebounceUtc[subKey] = nowUtc;
        }

        await VeyloraPunishmentService.ReportAsync(player, category, details).ConfigureAwait(false);
    }
}
