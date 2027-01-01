// <copyright file="VeyloraBodyguardConfiguration.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using System.ComponentModel.DataAnnotations;

/// <summary>
/// Centralized configuration for the Veylora Rented Bodyguard (<c>/rent</c>) system.
/// </summary>
public sealed class VeyloraBodyguardConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the bodyguard rental system is enabled.
    /// </summary>
    [Display(Name = "Enabled", Description = "Enables or disables the /rent bodyguard system.")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the WCoin (C) price per hour of rental.
    /// </summary>
    [Display(Name = "WCoin Per Hour", Description = "Cost in WCoin (C) for 1 hour of bodyguard rental.")]
    public int WCoinPerHour { get; set; } = 50;

    /// <summary>
    /// Gets or sets the Goblin Points price per hour of rental.
    /// </summary>
    [Display(Name = "Goblin Points Per Hour", Description = "Cost in Goblin Points for 1 hour of bodyguard rental.")]
    public int GoblinPointsPerHour { get; set; } = 250;

    /// <summary>
    /// Gets or sets the maximum hours allowed in a single rental command.
    /// </summary>
    [Display(Name = "Max Hours Per Rental", Description = "Maximum rental duration in hours.")]
    public int MaxHoursPerRental { get; set; } = 3;

    /// <summary>
    /// Gets or sets the maximum Goblin Points rental hours allowed per account per UTC+3 day (<c>0</c> disables cap).
    /// </summary>
    [Display(Name = "Max Daily GP Hours", Description = "Maximum hours per day an account can rent with Goblin Points (0 = unlimited).")]
    public int MaxDailyGpHours { get; set; } = 2;

    /// <summary>
    /// Gets or sets the daily free rental allowance in minutes for non-VIP (Free) accounts (default 60 = 1h/day).
    /// </summary>
    [Display(Name = "Free Daily Minutes", Description = "Daily free bodyguard minutes granted to Free (non-VIP) accounts (unused minutes do not roll over).")]
    public int FreeDailyFreeMinutes { get; set; } = 60;

    /// <summary>
    /// Gets or sets the daily free rental allowance in minutes for Silver VIP accounts (default 180 = 3h/day).
    /// </summary>
    [Display(Name = "Silver VIP Daily Free Minutes", Description = "Daily free bodyguard minutes granted to active Silver VIP accounts.")]
    public int SilverVipDailyFreeMinutes { get; set; } = 180;

    /// <summary>
    /// Gets or sets the daily free rental allowance in minutes for Gold VIP accounts (default 360 = 6h/day).
    /// </summary>
    [Display(Name = "Gold VIP Daily Free Minutes", Description = "Daily free bodyguard minutes granted to active Gold VIP accounts.")]
    public int GoldVipDailyFreeMinutes { get; set; } = 360;

    /// <summary>
    /// Gets or sets the legacy daily free VIP rental allowance in minutes (kept for config compatibility).
    /// </summary>
    [Display(Name = "VIP Daily Free Minutes", Description = "Legacy fallback daily free bodyguard minutes (unused minutes do not roll over).")]
    public int VipDailyFreeMinutes { get; set; } = 180;

    /// <summary>
    /// Returns the daily free rental allowance in minutes for the given VIP tier (<c>gold</c>, <c>silver</c>, or <c>null</c> for Free).
    /// </summary>
    public int GetDailyFreeMinutes(string? vipTier) => vipTier?.Trim().ToLowerInvariant() switch
    {
        "gold" => Math.Max(0, this.GoldVipDailyFreeMinutes),
        "silver" => Math.Max(0, this.SilverVipDailyFreeMinutes),
        _ => Math.Max(0, this.FreeDailyFreeMinutes),
    };

    /// <summary>
    /// Gets or sets the minimum VIP minutes deducted per session start to prevent micro-spam toggling.
    /// </summary>
    [Display(Name = "VIP Min Session Minutes", Description = "Minimum VIP quota consumed when starting a VIP bodyguard session.")]
    public int VipMinSessionMinutes { get; set; } = 5;

    /// <summary>
    /// Gets or sets the total disconnect grace tolerance per rental in seconds (default 600s = 10 minutes).
    /// </summary>
    [Display(Name = "DC Grace Seconds", Description = "Total disconnect tolerance in seconds per rental before rental time ticks down offline.")]
    public int DcGraceSeconds { get; set; } = 600;

    /// <summary>
    /// Gets or sets the cooldown in seconds between Elf bodyguard Heal casts.
    /// </summary>
    [Display(Name = "Elf Heal Cooldown (s)", Description = "Minimum seconds between Elf bodyguard Heal casts.")]
    public int ElfHealCooldownSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets the HP threshold percent below which the Elf bodyguard casts Heal.
    /// </summary>
    [Display(Name = "Elf Heal Threshold %", Description = "Target HP percentage below which Elf bodyguard heals.")]
    public int ElfHealThresholdPercent { get; set; } = 65;

    /// <summary>
    /// Gets or sets the comma-separated list of map numbers where bodyguards are disabled (events, bosses, mini-games).
    /// </summary>
    [Display(Name = "Forbidden Map Numbers", Description = "Comma-separated map numbers where bodyguards cannot be summoned or follow (Blood Castle, Devil Square, Chaos Castle, Boss/Siege maps).")]
    public string ForbiddenMapNumbers { get; set; } = "9,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,34,36,39,45,46,47,48,49,50,52,53,58,65,66,67,68,69,70,71,72";

    /// <summary>
    /// Parses <see cref="ForbiddenMapNumbers"/> into a set of map numbers.
    /// </summary>
    public HashSet<short> GetForbiddenMapSet()
    {
        var result = new HashSet<short>();
        if (string.IsNullOrWhiteSpace(this.ForbiddenMapNumbers))
        {
            return result;
        }

        foreach (var token in this.ForbiddenMapNumbers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (short.TryParse(token, out var mapNum))
            {
                result.Add(mapNum);
            }
        }

        return result;
    }
}
