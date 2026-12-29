// <copyright file="VeyloraValidationTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Pathfinding;
using NUnit.Framework;

/// <summary>
/// Unit tests for Round 2 server-authoritative validations:
/// movement, attack/skill, consumables/auto-pot, zen growth math, bot heuristics, and log-only punishment gating.
/// </summary>
[TestFixture]
public class VeyloraValidationTests
{
    /// <summary>
    /// Resets environment-backed validation settings after each test.
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        VeyloraValidationSettings.ResetFromEnvironment();
        VeyloraPunishmentService.EnforceBans = false;
    }

    /// <summary>
    /// Validates movement checks for step limits, blocked walls, incapacitated state, window distance, and teleports.
    /// </summary>
    [Test]
    public async Task MovementValidationsCatchViolationsAndRespectTeleportAuthorizationAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        player.Position = new Point(100, 100);
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        VeyloraValidationService.ResetPositionTracking(player, now);

        // Normal 1-tile step allowed
        WalkingStep[] okSteps = [new() { From = new Point(100, 100), To = new Point(101, 100), Direction = Direction.East }];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, okSteps, now).ConfigureAwait(false), Is.True);

        // Single step exceeding max step distance rejected
        WalkingStep[] longStep = [new() { From = new Point(100, 100), To = new Point(105, 100), Direction = Direction.East }];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, longStep, now).ConfigureAwait(false), Is.False);

        // Too many steps in one packet rejected
        VeyloraValidationSettings.MaxWalkStepsPerPacket = 2;
        WalkingStep[] tooManySteps =
        [
            new() { From = new Point(100, 100), To = new Point(101, 100), Direction = Direction.East },
            new() { From = new Point(101, 100), To = new Point(102, 100), Direction = Direction.East },
            new() { From = new Point(102, 100), To = new Point(103, 100), Direction = Direction.East },
        ];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, tooManySteps, now).ConfigureAwait(false), Is.False);
        VeyloraValidationSettings.MaxWalkStepsPerPacket = 16;

        // First step into blocked terrain is logged without freezing movement (avoids 1-tile desync false positives).
        player.CurrentMap!.Terrain.ApplyTerrainAttribute(101, 100, TerrainAttributeType.Blocked, true);
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, okSteps, now).ConfigureAwait(false), Is.True);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(101, 100, TerrainAttributeType.Blocked, false);

        // Intermediate blocked wall traversal is logged while allowing PlayerMovement to truncate up to the wall.
        player.CurrentMap.Terrain.ApplyTerrainAttribute(102, 100, TerrainAttributeType.Blocked, true);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(103, 100, TerrainAttributeType.Blocked, true);
        WalkingStep[] throughWall =
        [
            new() { From = new Point(100, 100), To = new Point(101, 100), Direction = Direction.East },
            new() { From = new Point(101, 100), To = new Point(102, 100), Direction = Direction.East },
            new() { From = new Point(102, 100), To = new Point(103, 100), Direction = Direction.East },
        ];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, throughWall, now).ConfigureAwait(false), Is.True);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(102, 100, TerrainAttributeType.Blocked, false);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(103, 100, TerrainAttributeType.Blocked, false);

        // Walk window distance limit
        VeyloraValidationSettings.MaxWalkTilesPerWindow = 5.0;
        VeyloraValidationSettings.WalkWindowSeconds = 5;
        WalkingStep[] burst =
        [
            new() { From = new Point(100, 100), To = new Point(101, 100), Direction = Direction.East },
            new() { From = new Point(101, 100), To = new Point(102, 100), Direction = Direction.East },
            new() { From = new Point(102, 100), To = new Point(103, 100), Direction = Direction.East },
            new() { From = new Point(103, 100), To = new Point(104, 100), Direction = Direction.East },
        ];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, burst, now.AddSeconds(10)).ConfigureAwait(false), Is.True);
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, burst, now.AddSeconds(11)).ConfigureAwait(false), Is.False);
        VeyloraValidationSettings.ResetFromEnvironment();

        // Client-claimed unexplained jump without authorization rejected
        player.Position = new Point(100, 100);
        WalkingStep[] jumpStep = [new() { From = new Point(140, 140), To = new Point(141, 140), Direction = Direction.East }];
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, jumpStep, now.AddSeconds(20)).ConfigureAwait(false), Is.False);

        // Authorized teleport allows jump
        VeyloraValidationService.AuthorizeTeleport(player, TimeSpan.FromSeconds(10));
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, jumpStep, DateTime.UtcNow).ConfigureAwait(false), Is.True);

        // Stunned player walk rejected
        player.Attributes!.AddElement(new SimpleElement(1, AggregateType.AddRaw), Stats.IsStunned);
        Assert.That(await VeyloraValidationService.ValidateWalkRequestAsync(player, jumpStep, DateTime.UtcNow).ConfigureAwait(false), Is.False);
    }

    /// <summary>
    /// Validates safezone rapid re-entry abuse detection.
    /// </summary>
    [Test]
    public async Task SafezoneEntryAbuseFlagsRepeatedReEntriesAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        player.CurrentMap!.Terrain.ApplyTerrainAttribute(101, 100, TerrainAttributeType.Safezone, true);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(100, 100, TerrainAttributeType.Safezone, false);
        VeyloraValidationSettings.SafezoneAbuseMaxEntries = 3;
        VeyloraValidationSettings.SafezoneAbuseWindowSeconds = 10;
        VeyloraPunishmentService.EnforceBans = true;
        VeyloraValidationService.ResetPositionTracking(player);

        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var outside = new Point(100, 100);
        var safe = new Point(101, 100);

        Assert.That(await VeyloraValidationService.CheckSafezoneEntryAbuseAsync(player, safe, t0).ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckSafezoneEntryAbuseAsync(player, outside, t0.AddSeconds(1)).ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckSafezoneEntryAbuseAsync(player, safe, t0.AddSeconds(2)).ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckSafezoneEntryAbuseAsync(player, outside, t0.AddSeconds(3)).ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckSafezoneEntryAbuseAsync(player, safe, t0.AddSeconds(4)).ConfigureAwait(false), Is.True);
    }

    /// <summary>
    /// Validates skill cooldown, weapon/class requirement, and wall line-of-sight checks.
    /// </summary>
    [Test]
    public async Task AttackSkillCooldownWeaponAndLosChecksWorkAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        player.Position = new Point(100, 100);
        VeyloraValidationSettings.SkillCooldownDefaultMs = 500;
        VeyloraValidationSettings.SkillCooldownOverridesMs = new Dictionary<ushort, int> { [41] = 1200 };
        var skill = new Skill { Number = 41, MovesToTarget = true };
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        // Log-only mode returns true even on cooldown violation
        Assert.That(await VeyloraValidationService.CheckSkillCooldownAsync(player, skill, now).ConfigureAwait(false), Is.True);
        Assert.That(await VeyloraValidationService.CheckSkillCooldownAsync(player, skill, now.AddMilliseconds(300)).ConfigureAwait(false), Is.True);

        // Enforced mode blocks cooldown violation
        VeyloraPunishmentService.EnforceBans = true;
        Assert.That(await VeyloraValidationService.CheckSkillCooldownAsync(player, skill, now.AddMilliseconds(400)).ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckSkillCooldownAsync(player, skill, now.AddMilliseconds(1500)).ConfigureAwait(false), Is.True);

        // Weapon required for MovesToTarget skills
        player.Attributes![Stats.EquippedWeaponCount] = 0;
        Assert.That(await VeyloraValidationService.CheckRequiredWeaponAndClassAsync(player, skill).ConfigureAwait(false), Is.False);

        // Wall blocks line of sight
        player.CurrentMap!.Terrain.ApplyTerrainAttribute(102, 100, TerrainAttributeType.Blocked, true);
        Assert.That(await VeyloraValidationService.CheckLineOfSightAsync(player, new Point(104, 100), "test").ConfigureAwait(false), Is.False);
        player.CurrentMap.Terrain.ApplyTerrainAttribute(102, 100, TerrainAttributeType.Blocked, false);
        Assert.That(await VeyloraValidationService.CheckLineOfSightAsync(player, new Point(104, 100), "test").ConfigureAwait(false), Is.True);
    }

    /// <summary>
    /// Validates consumable dead check, per-type rate limiting, and auto-pot cadence detection.
    /// </summary>
    [Test]
    public async Task ConsumableRateAndAutoPotCadenceAreDetectedAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        VeyloraValidationSettings.PotionMaxPerSecond = 2;
        VeyloraValidationSettings.AutoPotMinSamples = 20;
        VeyloraValidationSettings.AutoPotMaxStdDevMs = 10.0;
        VeyloraPunishmentService.EnforceBans = true;

        var hpPotion = new Item
        {
            Definition = new ItemDefinition { Group = 14, Number = 3, Name = "Large Healing Potion" },
            Durability = 1,
        };

        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.That(await VeyloraValidationService.CheckConsumeRequestAsync(player, hpPotion, t0).ConfigureAwait(false), Is.True);
        Assert.That(await VeyloraValidationService.CheckConsumeRequestAsync(player, hpPotion, t0.AddMilliseconds(100)).ConfigureAwait(false), Is.True);
        Assert.That(await VeyloraValidationService.CheckConsumeRequestAsync(player, hpPotion, t0.AddMilliseconds(200)).ConfigureAwait(false), Is.False);

        // Dead player cannot consume
        player.IsAlive = false;
        Assert.That(await VeyloraValidationService.CheckConsumeRequestAsync(player, hpPotion, t0.AddSeconds(5)).ConfigureAwait(false), Is.False);

        // Auto-pot robotic cadence helper
        var robotic = Enumerable.Repeat(500.0, 20).ToArray();
        var (robMean, robStd) = VeyloraValidationService.ComputeMeanAndStdDev(robotic);
        Assert.That(robMean, Is.EqualTo(500.0).Within(0.01));
        Assert.That(robStd, Is.EqualTo(0.0).Within(0.01));

        var human = new double[] { 420, 610, 530, 480, 740, 515, 690, 445, 580, 625, 495, 710, 540, 460, 630, 570, 490, 650, 520, 600 };
        var (_, humStd) = VeyloraValidationService.ComputeMeanAndStdDev(human);
        Assert.That(humStd, Is.GreaterThan(VeyloraValidationSettings.AutoPotMaxStdDevMs));
    }

    /// <summary>
    /// Validates bot cadence heuristics for period-1 and repeating multi-step cycles.
    /// </summary>
    [Test]
    public void BotCadenceDetectsUniformAndRepeatingPatternsOnly()
    {
        var uniform = Enumerable.Repeat(750.0, 40).ToArray();
        Assert.That(VeyloraValidationService.TryDetectRepeatingCadence(uniform, 25.0, 5000.0, out _), Is.True);

        var period2 = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? 500.0 : 1200.0).ToArray();
        Assert.That(VeyloraValidationService.TryDetectRepeatingCadence(period2, 25.0, 5000.0, out var desc), Is.True);
        Assert.That(desc, Does.Contain("period=2"));

        var rng = new Random(42);
        var human = Enumerable.Range(0, 40).Select(_ => 400.0 + (rng.NextDouble() * 900.0)).ToArray();
        Assert.That(VeyloraValidationService.TryDetectRepeatingCadence(human, 25.0, 5000.0, out _), Is.False);
    }

    /// <summary>
    /// Validates zen growth anomaly math and ensures Round 2 punishment categories default to log-only / GM review.
    /// </summary>
    [Test]
    public async Task ZenGrowthAndLogOnlyPunishmentWorkAsync()
    {
        Assert.That(VeyloraValidationService.IsZenGrowthAnomalous(10_000_000, 900_000_000, TimeSpan.FromMinutes(30), 500_000_000, out var rate), Is.True);
        Assert.That(rate, Is.GreaterThan(500_000_000));

        // Too short window ignored
        Assert.That(VeyloraValidationService.IsZenGrowthAnomalous(0, 900_000_000, TimeSpan.FromMinutes(2), 500_000_000, out _), Is.False);

        // Normal growth ignored
        Assert.That(VeyloraValidationService.IsZenGrowthAnomalous(10_000_000, 100_000_000, TimeSpan.FromHours(1), 500_000_000, out _), Is.False);

        // Advisory categories never auto-ban
        var key = $"bot-{Guid.NewGuid():N}";
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.That(VeyloraPunishmentService.Evaluate(key, "BOT_HEURISTIC", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));
        Assert.That(VeyloraPunishmentService.Evaluate(key, "AUTO_POT", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));
        Assert.That(VeyloraPunishmentService.Evaluate(key, "ECONOMY_DUPE_DB", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));
        Assert.That(VeyloraPunishmentService.Evaluate(key, "ZEN_ANOMALY", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));
        Assert.That(VeyloraPunishmentService.Evaluate(key, "GM_AUDIT", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));

        // Log-only enforcement gating for MOVE_HACK
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        VeyloraPunishmentService.EnforceBans = false;
        var res = await VeyloraPunishmentService.ReportAsync(player, "MOVE_HACK", "test").ConfigureAwait(false);
        Assert.That(res, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.None));
    }
}
