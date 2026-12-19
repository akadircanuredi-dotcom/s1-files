// <copyright file="VeyloraBodyguardRepository.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using System.Threading;

/// <summary>
/// Persistent rental record stored in PostgreSQL (<c>data."VeyloraBodyguardRentals"</c>).
/// </summary>
public sealed class BodyguardRentalRecord
{
    /// <summary>Gets or sets the rental ID.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the account ID.</summary>
    public Guid AccountId { get; set; }

    /// <summary>Gets or sets the owning character ID.</summary>
    public Guid CharacterId { get; set; }

    /// <summary>Gets or sets the owning character name.</summary>
    public string CharacterName { get; set; } = string.Empty;

    /// <summary>Gets or sets the normalized class code (<c>BK</c>, <c>SM</c>, <c>ELF</c>, etc.).</summary>
    public string ClassCode { get; set; } = string.Empty;

    /// <summary>Gets or sets the payment currency (<c>wc</c>, <c>gp</c>, <c>vip</c>).</summary>
    public string CurrencyType { get; set; } = string.Empty;

    /// <summary>Gets or sets the remaining active rental seconds.</summary>
    public int RemainingSeconds { get; set; }

    /// <summary>Gets or sets the remaining disconnect grace seconds for this rental.</summary>
    public int DcGraceRemainingSeconds { get; set; }

    /// <summary>Gets or sets the status (<c>active</c>, <c>paused_dc</c>, <c>ended</c>).</summary>
    public string Status { get; set; } = "active";

    /// <summary>Gets or sets the UTC timestamp when the owner disconnected or the rental was paused.</summary>
    public DateTime? DisconnectedAtUtc { get; set; }

    /// <summary>Gets or sets the UTC timestamp of the last update.</summary>
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>
/// Daily VIP &amp; GP rental usage counters stored per account per day.
/// </summary>
public readonly record struct BodyguardDailyUsage(int VipUsedSeconds, int GpUsedSeconds);

/// <summary>
/// Delegate-backed repository bridge between <c>GameLogic</c> and PostgreSQL (wired in <c>Startup/Program.cs</c>).
/// </summary>
public static class VeyloraBodyguardRepository
{
    /// <summary>Gets or sets the callback that fetches an open (<c>active</c> or <c>paused_dc</c>) rental for an account.</summary>
    public static Func<Guid, CancellationToken, Task<BodyguardRentalRecord?>>? GetOpenRentalAsync { get; set; }

    /// <summary>Gets or sets the callback that inserts a new rental record.</summary>
    public static Func<BodyguardRentalRecord, CancellationToken, Task>? InsertRentalAsync { get; set; }

    /// <summary>Gets or sets the callback that updates rental progress and state.</summary>
    public static Func<Guid, int, int, string, DateTime?, CancellationToken, Task>? UpdateRentalStateAsync { get; set; }

    /// <summary>Gets or sets the callback that marks a rental as ended.</summary>
    public static Func<Guid, CancellationToken, Task>? MarkRentalEndedAsync { get; set; }

    /// <summary>Gets or sets the callback that converts stale <c>active</c> rows from a prior server process into <c>paused_dc</c> on startup.</summary>
    public static Func<CancellationToken, Task>? PauseStaleActiveOnStartupAsync { get; set; }

    /// <summary>Gets or sets the callback that fetches daily VIP and GP rental usage for an account/day.</summary>
    public static Func<Guid, DateOnly, CancellationToken, Task<BodyguardDailyUsage>>? GetDailyUsageAsync { get; set; }

    /// <summary>Gets or sets the callback that increments daily VIP and/or GP rental usage for an account/day.</summary>
    public static Func<Guid, DateOnly, int, int, CancellationToken, Task>? AddDailyUsageAsync { get; set; }

    /// <summary>Gets or sets the callback that persists account coin balance deduction atomically in PostgreSQL if needed.</summary>
    public static Func<Guid, string, int, CancellationToken, Task<bool>>? DeductAccountCurrencyAsync { get; set; }
}
