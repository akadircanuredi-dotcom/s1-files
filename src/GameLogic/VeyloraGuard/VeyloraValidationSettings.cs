// <copyright file="VeyloraValidationSettings.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Environment-configurable, lenient-by-default thresholds for Round 2 server-authoritative validations.
/// Actions remain log-only unless <see cref="VeyloraPunishmentService.EnforceBans"/>
/// (<c>VEYLORA_ENFORCE_PUNISHMENT=true</c>) is enabled.
/// </summary>
public static class VeyloraValidationSettings
{
    /// <summary>Gets or sets the maximum steps accepted in a single walk packet (<c>VEYLORA_MAX_WALK_STEPS_PER_PACKET</c>).</summary>
    public static int MaxWalkStepsPerPacket { get; set; } = EnvInt("VEYLORA_MAX_WALK_STEPS_PER_PACKET", 16);

    /// <summary>Gets or sets the maximum euclidean distance allowed for a single step (<c>VEYLORA_MAX_STEP_DISTANCE</c>).</summary>
    public static double MaxStepDistance { get; set; } = EnvDouble("VEYLORA_MAX_STEP_DISTANCE", 2.0);

    /// <summary>Gets or sets the maximum requested walk distance per sliding window (<c>VEYLORA_MAX_WALK_TILES_PER_WINDOW</c>).</summary>
    public static double MaxWalkTilesPerWindow { get; set; } = EnvDouble("VEYLORA_MAX_WALK_TILES_PER_WINDOW", 35.0);

    /// <summary>Gets or sets the sliding window length in seconds for walk packet distance checks (<c>VEYLORA_WALK_WINDOW_SECONDS</c>).</summary>
    public static int WalkWindowSeconds { get; set; } = EnvInt("VEYLORA_WALK_WINDOW_SECONDS", 5);

    /// <summary>Gets or sets the maximum unexplained position jump without teleport/gate/warp (<c>VEYLORA_MAX_UNEXPLAINED_JUMP_TILES</c>).</summary>
    public static double MaxUnexplainedJumpTiles { get; set; } = EnvDouble("VEYLORA_MAX_UNEXPLAINED_JUMP_TILES", 10.0);

    /// <summary>Gets or sets the max safezone entries within the window before flagging abuse (<c>VEYLORA_SAFEZONE_ABUSE_MAX_ENTRIES</c>).</summary>
    public static int SafezoneAbuseMaxEntries { get; set; } = EnvInt("VEYLORA_SAFEZONE_ABUSE_MAX_ENTRIES", 8);

    /// <summary>Gets or sets the safezone entry abuse sliding window in seconds (<c>VEYLORA_SAFEZONE_ABUSE_WINDOW_SECONDS</c>).</summary>
    public static int SafezoneAbuseWindowSeconds { get; set; } = EnvInt("VEYLORA_SAFEZONE_ABUSE_WINDOW_SECONDS", 10);

    /// <summary>Gets or sets extra attack speed tolerance percentage (<c>VEYLORA_ATTACK_SPEED_TOLERANCE_PCT</c>).</summary>
    public static double AttackSpeedTolerancePercent { get; set; } = EnvDouble("VEYLORA_ATTACK_SPEED_TOLERANCE_PCT", 25.0, allowZero: true);

    /// <summary>Gets or sets the lenient default per-skill cooldown in milliseconds (<c>VEYLORA_SKILL_COOLDOWN_DEFAULT_MS</c>).</summary>
    public static int SkillCooldownDefaultMs { get; set; } = EnvInt("VEYLORA_SKILL_COOLDOWN_DEFAULT_MS", 150, allowZero: true);

    /// <summary>Gets or sets per-skill cooldown overrides parsed from <c>VEYLORA_SKILL_COOLDOWNS</c> (<c>skillId:ms,...</c>).</summary>
    public static Dictionary<ushort, int> SkillCooldownOverridesMs { get; set; } = ParseSkillCooldowns(Environment.GetEnvironmentVariable("VEYLORA_SKILL_COOLDOWNS"));

    /// <summary>Gets or sets extra tile tolerance on skill range checks (<c>VEYLORA_SKILL_RANGE_TOLERANCE</c>).</summary>
    public static int SkillRangeToleranceTiles { get; set; } = EnvInt("VEYLORA_SKILL_RANGE_TOLERANCE", 2, allowZero: true);

    /// <summary>Gets or sets the maximum melee regular-hit range in tiles (<c>VEYLORA_MELEE_MAX_RANGE</c>).</summary>
    public static int MeleeMaxRange { get; set; } = EnvInt("VEYLORA_MELEE_MAX_RANGE", 4);

    /// <summary>Gets or sets the maximum ranged regular-hit (bow/crossbow) range in tiles (<c>VEYLORA_RANGED_MELEE_MAX_RANGE</c>).</summary>
    public static int RangedMeleeMaxRange { get; set; } = EnvInt("VEYLORA_RANGED_MELEE_MAX_RANGE", 8);

    /// <summary>Gets or sets a value indicating whether line-of-sight wall checks run (<c>VEYLORA_CHECK_LINE_OF_SIGHT</c>).</summary>
    public static bool CheckLineOfSight { get; set; } = EnvBool("VEYLORA_CHECK_LINE_OF_SIGHT", true);

    /// <summary>Gets or sets maximum potion uses per second per potion type (<c>VEYLORA_POTION_MAX_PER_SEC</c>).</summary>
    public static int PotionMaxPerSecond { get; set; } = EnvInt("VEYLORA_POTION_MAX_PER_SEC", 4);

    /// <summary>Gets or sets maximum non-potion consumable uses per second per type (<c>VEYLORA_CONSUMABLE_MAX_PER_SEC</c>).</summary>
    public static int ConsumableMaxPerSecond { get; set; } = EnvInt("VEYLORA_CONSUMABLE_MAX_PER_SEC", 6);

    /// <summary>Gets or sets minimum potion interval samples before auto-pot cadence analysis (<c>VEYLORA_AUTOPOT_MIN_SAMPLES</c>).</summary>
    public static int AutoPotMinSamples { get; set; } = EnvInt("VEYLORA_AUTOPOT_MIN_SAMPLES", 20);

    /// <summary>Gets or sets max interval standard deviation (ms) to flag auto-pot cadence (<c>VEYLORA_AUTOPOT_MAX_STDDEV_MS</c>).</summary>
    public static double AutoPotMaxStdDevMs { get; set; } = EnvDouble("VEYLORA_AUTOPOT_MAX_STDDEV_MS", 12.0);

    /// <summary>Gets or sets economy audit interval in minutes; <c>0</c> disables (<c>VEYLORA_ECONOMY_AUDIT_INTERVAL_MINUTES</c>).</summary>
    public static int EconomyAuditIntervalMinutes { get; set; } = EnvInt("VEYLORA_ECONOMY_AUDIT_INTERVAL_MINUTES", 15, allowZero: true);

    /// <summary>Gets or sets max normal zen growth per character/vault per hour (<c>VEYLORA_MAX_ZEN_PER_HOUR</c>).</summary>
    public static long MaxZenPerHour { get; set; } = EnvLong("VEYLORA_MAX_ZEN_PER_HOUR", 500_000_000L);

    /// <summary>Gets or sets minimum item level for rare-item fingerprint audit (<c>VEYLORA_AUDIT_MIN_ITEM_LEVEL</c>).</summary>
    public static int AuditMinItemLevel { get; set; } = EnvInt("VEYLORA_AUDIT_MIN_ITEM_LEVEL", 9, allowZero: true);

    /// <summary>Gets or sets minimum option count for rare-item fingerprint audit (<c>VEYLORA_AUDIT_MIN_ITEM_OPTIONS</c>).</summary>
    public static int AuditMinItemOptions { get; set; } = EnvInt("VEYLORA_AUDIT_MIN_ITEM_OPTIONS", 3);

    /// <summary>Gets or sets minimum uninterrupted session length in minutes for bot heuristic (<c>VEYLORA_BOT_MIN_SESSION_MINUTES</c>).</summary>
    public static int BotMinSessionMinutes { get; set; } = EnvInt("VEYLORA_BOT_MIN_SESSION_MINUTES", 120);

    /// <summary>Gets or sets idle gap in seconds that resets the bot session timer (<c>VEYLORA_BOT_IDLE_RESET_SECONDS</c>).</summary>
    public static int BotIdleResetSeconds { get; set; } = EnvInt("VEYLORA_BOT_IDLE_RESET_SECONDS", 300);

    /// <summary>Gets or sets minimum action interval samples before bot cadence evaluation (<c>VEYLORA_BOT_MIN_SAMPLES</c>).</summary>
    public static int BotMinSamples { get; set; } = EnvInt("VEYLORA_BOT_MIN_SAMPLES", 60);

    /// <summary>Gets or sets maximum interval standard deviation (ms) for uniform bot cadence (<c>VEYLORA_BOT_MAX_STDDEV_MS</c>).</summary>
    public static double BotMaxStdDevMs { get; set; } = EnvDouble("VEYLORA_BOT_MAX_STDDEV_MS", 25.0);

    /// <summary>Gets or sets maximum allowed distance (tiles) for NPC talk/shop/vault/craft interactions (<c>VEYLORA_MAX_NPC_DISTANCE</c>).</summary>
    public static double MaxNpcInteractionDistance { get; set; } = EnvDouble("VEYLORA_MAX_NPC_DISTANCE", 6.0);

    /// <summary>Gets or sets maximum client-vs-server heartbeat clock drift percentage before flagging speedhack (<c>VEYLORA_MAX_CLOCK_DRIFT_PCT</c>).</summary>
    public static double MaxClockDriftPercent { get; set; } = EnvDouble("VEYLORA_MAX_CLOCK_DRIFT_PCT", 3.0);

    /// <summary>
    /// Reloads all thresholds from process environment variables.
    /// </summary>
    public static void ResetFromEnvironment()
    {
        MaxWalkStepsPerPacket = EnvInt("VEYLORA_MAX_WALK_STEPS_PER_PACKET", 16);
        MaxStepDistance = EnvDouble("VEYLORA_MAX_STEP_DISTANCE", 2.0);
        MaxWalkTilesPerWindow = EnvDouble("VEYLORA_MAX_WALK_TILES_PER_WINDOW", 35.0);
        WalkWindowSeconds = EnvInt("VEYLORA_WALK_WINDOW_SECONDS", 5);
        MaxUnexplainedJumpTiles = EnvDouble("VEYLORA_MAX_UNEXPLAINED_JUMP_TILES", 10.0);
        SafezoneAbuseMaxEntries = EnvInt("VEYLORA_SAFEZONE_ABUSE_MAX_ENTRIES", 8);
        SafezoneAbuseWindowSeconds = EnvInt("VEYLORA_SAFEZONE_ABUSE_WINDOW_SECONDS", 10);
        AttackSpeedTolerancePercent = EnvDouble("VEYLORA_ATTACK_SPEED_TOLERANCE_PCT", 25.0, allowZero: true);
        SkillCooldownDefaultMs = EnvInt("VEYLORA_SKILL_COOLDOWN_DEFAULT_MS", 150, allowZero: true);
        SkillCooldownOverridesMs = ParseSkillCooldowns(Environment.GetEnvironmentVariable("VEYLORA_SKILL_COOLDOWNS"));
        SkillRangeToleranceTiles = EnvInt("VEYLORA_SKILL_RANGE_TOLERANCE", 2, allowZero: true);
        MeleeMaxRange = EnvInt("VEYLORA_MELEE_MAX_RANGE", 4);
        RangedMeleeMaxRange = EnvInt("VEYLORA_RANGED_MELEE_MAX_RANGE", 8);
        CheckLineOfSight = EnvBool("VEYLORA_CHECK_LINE_OF_SIGHT", true);
        PotionMaxPerSecond = EnvInt("VEYLORA_POTION_MAX_PER_SEC", 4);
        ConsumableMaxPerSecond = EnvInt("VEYLORA_CONSUMABLE_MAX_PER_SEC", 6);
        AutoPotMinSamples = EnvInt("VEYLORA_AUTOPOT_MIN_SAMPLES", 20);
        AutoPotMaxStdDevMs = EnvDouble("VEYLORA_AUTOPOT_MAX_STDDEV_MS", 12.0);
        EconomyAuditIntervalMinutes = EnvInt("VEYLORA_ECONOMY_AUDIT_INTERVAL_MINUTES", 15, allowZero: true);
        MaxZenPerHour = EnvLong("VEYLORA_MAX_ZEN_PER_HOUR", 500_000_000L);
        AuditMinItemLevel = EnvInt("VEYLORA_AUDIT_MIN_ITEM_LEVEL", 9, allowZero: true);
        AuditMinItemOptions = EnvInt("VEYLORA_AUDIT_MIN_ITEM_OPTIONS", 3);
        BotMinSessionMinutes = EnvInt("VEYLORA_BOT_MIN_SESSION_MINUTES", 120);
        BotIdleResetSeconds = EnvInt("VEYLORA_BOT_IDLE_RESET_SECONDS", 300);
        BotMinSamples = EnvInt("VEYLORA_BOT_MIN_SAMPLES", 60);
        BotMaxStdDevMs = EnvDouble("VEYLORA_BOT_MAX_STDDEV_MS", 25.0);
        MaxNpcInteractionDistance = EnvDouble("VEYLORA_MAX_NPC_DISTANCE", 6.0);
        MaxClockDriftPercent = EnvDouble("VEYLORA_MAX_CLOCK_DRIFT_PCT", 3.0);
    }

    /// <summary>
    /// Resolves the cooldown threshold in milliseconds for the specified skill identifier.
    /// </summary>
    /// <param name="skillId">The skill identifier.</param>
    /// <returns>The cooldown in milliseconds.</returns>
    public static int GetSkillCooldownMs(ushort skillId)
    {
        return SkillCooldownOverridesMs.TryGetValue(skillId, out var overrideMs)
            ? overrideMs
            : SkillCooldownDefaultMs;
    }

    private static Dictionary<ushort, int> ParseSkillCooldowns(string? raw)
    {
        var map = new Dictionary<ushort, int>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return map;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split(':', StringSplitOptions.TrimEntries);
            if (kv.Length == 2
                && ushort.TryParse(kv[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                && int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
                && ms >= 0)
            {
                map[id] = ms;
            }
        }

        return map;
    }

    private static int EnvInt(string name, int fallback, bool allowZero = false)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            && (allowZero ? v >= 0 : v > 0))
        {
            return v;
        }

        return fallback;
    }

    private static long EnvLong(string name, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : fallback;
    }

    private static double EnvDouble(string name, double fallback, bool allowZero = false)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && !double.IsNaN(v)
            && !double.IsInfinity(v)
            && (allowZero ? v >= 0 : v > 0))
        {
            return v;
        }

        return fallback;
    }

    private static bool EnvBool(string name, bool fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || raw == "1"
            || (!string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase) && raw != "0" && fallback);
    }
}
