// <copyright file="VeyloraEconomyAuditor.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.PlugIns;
using Npgsql;

/// <summary>
/// Periodic background database auditor checking for duplicated persistent item IDs,
/// overlapping slots, identical rare-item fingerprints across distinct storages (characters, vaults, shops),
/// and anomalous hourly zen growth per character or account vault.
/// </summary>
internal static class VeyloraEconomyAuditor
{
    private static readonly object TimerLock = new();
    private static Timer? _timer;
    private static int _running;
    private static string? _connectionString;

    /// <summary>
    /// Starts the periodic economy audit timer if enabled by <c>VEYLORA_ECONOMY_AUDIT_INTERVAL_MINUTES</c>.
    /// </summary>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    public static void Start(string connectionString)
    {
        _connectionString = connectionString;
        var intervalMinutes = VeyloraValidationSettings.EconomyAuditIntervalMinutes;
        if (intervalMinutes <= 0 || string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        lock (TimerLock)
        {
            if (_timer is not null)
            {
                return;
            }

            var interval = TimeSpan.FromMinutes(intervalMinutes);
            _timer = new Timer(_ => _ = RunAuditOnceAsync(CancellationToken.None), null, TimeSpan.FromMinutes(2), interval);
        }
    }

    /// <summary>
    /// Runs a single economy audit pass safely without overlapping previous executions.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the audit run.</returns>
    public static async Task RunAuditOnceAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            return;
        }

        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            var nowUtc = DateTime.UtcNow;

            await CheckDuplicateItemIdsAsync(conn, nowUtc, ct).ConfigureAwait(false);
            await CheckOverlappingSlotsAsync(conn, nowUtc, ct).ConfigureAwait(false);
            await CheckIdenticalRareItemsAsync(conn, nowUtc, ct).ConfigureAwait(false);
            await CheckZenGrowthAsync(conn, nowUtc, ct).ConfigureAwait(false);
        }
        catch
        {
            // Keep background audit resilient against transient DB hiccups.
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private static async Task CheckDuplicateItemIdsAsync(NpgsqlConnection conn, DateTime nowUtc, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT "Id", COUNT(*)
            FROM data."Item"
            GROUP BY "Id"
            HAVING COUNT(*) > 1
            LIMIT 50;
            """,
            conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var itemId = reader.GetGuid(0);
            var count = reader.GetInt64(1);
            await EmitAuditFindingAsync(
                "ECONOMY_DUPE_DB",
                "CRITICAL",
                $"dup_id:{itemId}",
                $"Duplicate persistent item Id={itemId} appears {count}x in data.Item.",
                nowUtc).ConfigureAwait(false);
        }
    }

    private static async Task CheckOverlappingSlotsAsync(NpgsqlConnection conn, DateTime nowUtc, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT i."ItemStorageId",
                   i."ItemSlot",
                   COUNT(*),
                   COALESCE(c."Name", a."LoginName", 'unknown') AS owner_name,
                   CASE WHEN c."Id" IS NOT NULL THEN 'CHAR/SHOP' WHEN a."Id" IS NOT NULL THEN 'VAULT' ELSE 'OTHER' END AS storage_type
            FROM data."Item" i
            LEFT JOIN data."Character" c ON c."InventoryId" = i."ItemStorageId"
            LEFT JOIN data."Account" a ON a."VaultId" = i."ItemStorageId"
            WHERE i."ItemStorageId" IS NOT NULL
            GROUP BY i."ItemStorageId", i."ItemSlot", owner_name, storage_type
            HAVING COUNT(*) > 1
            LIMIT 50;
            """,
            conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var storageId = reader.GetGuid(0);
            var slot = Convert.ToInt32(reader.GetValue(1));
            var count = Convert.ToInt64(reader.GetValue(2));
            var owner = reader.GetString(3);
            var storageType = reader.GetString(4);
            await EmitAuditFindingAsync(
                "ECONOMY_DUPE_DB",
                "CRITICAL",
                $"slot_overlap:{storageId}:{slot}",
                $"Overlapping item slot {slot} ({count}x) in {storageType} '{owner}' (storage={storageId}).",
                nowUtc).ConfigureAwait(false);
        }
    }

    private static async Task CheckIdenticalRareItemsAsync(NpgsqlConnection conn, DateTime nowUtc, CancellationToken ct)
    {
        var minLevel = VeyloraValidationSettings.AuditMinItemLevel;
        var minOptions = VeyloraValidationSettings.AuditMinItemOptions;
        await using var cmd = new NpgsqlCommand(
            """
            WITH item_fp AS (
                SELECT i."Id",
                       i."ItemStorageId",
                       d."Group",
                       d."Number",
                       i."Level",
                       i."Durability",
                       i."HasSkill",
                       i."SocketCount",
                       COUNT(ol."Id") AS opt_count,
                       COALESCE(
                           STRING_AGG(
                               COALESCE(ol."ItemOptionId"::text, '') || ':' || ol."Level"::text || ':' || ol."Index"::text,
                               ',' ORDER BY ol."Index", ol."ItemOptionId", ol."Level"
                           ),
                           ''
                       ) AS opts_sig,
                       COALESCE(c."Name", a."LoginName", i."ItemStorageId"::text) AS owner_label,
                       CASE WHEN c."Id" IS NOT NULL THEN CASE WHEN c."IsStoreOpened" AND i."ItemSlot" >= 204 THEN 'SHOP' ELSE 'INV' END
                            WHEN a."Id" IS NOT NULL THEN 'VAULT'
                            ELSE 'OTHER' END AS storage_kind
                FROM data."Item" i
                INNER JOIN config."ItemDefinition" d ON d."Id" = i."DefinitionId"
                LEFT JOIN data."ItemOptionLink" ol ON ol."ItemId" = i."Id"
                LEFT JOIN data."Character" c ON c."InventoryId" = i."ItemStorageId"
                LEFT JOIN data."Account" a ON a."VaultId" = i."ItemStorageId"
                WHERE i."ItemStorageId" IS NOT NULL
                GROUP BY i."Id", i."ItemStorageId", d."Group", d."Number", i."Level", i."Durability",
                         i."HasSkill", i."SocketCount", c."Name", a."LoginName", c."Id", a."Id", i."ItemSlot"
                HAVING i."Level" >= @minLevel OR COUNT(ol."Id") >= @minOptions
            )
            SELECT "Group",
                   "Number",
                   "Level",
                   "HasSkill",
                   "Durability",
                   opts_sig,
                   COUNT(DISTINCT "ItemStorageId") AS storage_count,
                   STRING_AGG(DISTINCT (storage_kind || ':' || owner_label), ', ') AS owners
            FROM item_fp
            WHERE opts_sig <> ''
            GROUP BY "Group", "Number", "Level", "HasSkill", "Durability", opts_sig
            HAVING COUNT(DISTINCT "ItemStorageId") >= 2
            LIMIT 30;
            """,
            conn);
        cmd.Parameters.AddWithValue("minLevel", minLevel);
        cmd.Parameters.AddWithValue("minOptions", minOptions);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var group = Convert.ToInt32(reader.GetValue(0));
            var number = Convert.ToInt32(reader.GetValue(1));
            var level = Convert.ToInt32(reader.GetValue(2));
            var hasSkill = reader.GetBoolean(3);
            var dur = Convert.ToDouble(reader.GetValue(4));
            var optsSig = reader.GetString(5);
            var storageCount = Convert.ToInt64(reader.GetValue(6));
            var rawOwners = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? "-" : reader.GetString(7);
            if (IsAllSeedTestStorages(rawOwners))
            {
                continue;
            }

            var owners = rawOwners.Length > 120 ? rawOwners[..120] : rawOwners;

            var alertKey = $"rare_fp:{group}:{number}:{level}:{hasSkill}:{optsSig.GetHashCode(StringComparison.Ordinal)}";
            await EmitAuditFindingAsync(
                "ECONOMY_DUPE_DB",
                "WARN",
                alertKey,
                $"Identical rare item signature ({group}/{number} +{level} skill={hasSkill} dur={dur:0.##}) in {storageCount} storages: {owners}",
                nowUtc).ConfigureAwait(false);
        }
    }

    private static bool IsAllSeedTestStorages(string owners)
    {
        if (string.IsNullOrWhiteSpace(owners) || owners == "-")
        {
            return false;
        }

        var parts = owners.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        foreach (var part in parts)
        {
            var colon = part.IndexOf(':');
            var name = colon >= 0 ? part[(colon + 1)..] : part;
            if (!name.StartsWith("test", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("quest", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("ancient", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task CheckZenGrowthAsync(NpgsqlConnection conn, DateTime nowUtc, CancellationToken ct)
    {
        var snapshots = new Dictionary<Guid, (long Money, DateTime SampledAt)>();
        await using (var loadCmd = new NpgsqlCommand("SELECT entity_id, money, sampled_at FROM veylora.zen_snapshot;", conn))
        await using (var reader = await loadCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                snapshots[reader.GetGuid(0)] = (reader.GetInt64(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc));
            }
        }

        var currentRows = new List<(Guid EntityId, string Kind, string Name, string? AccountName, long Money)>();
        await using (var queryCmd = new NpgsqlCommand(
            """
            SELECT c."Id", 'CHAR', c."Name", a."LoginName", s."Money"::bigint
            FROM data."Character" c
            INNER JOIN data."Account" a ON a."Id" = c."AccountId"
            INNER JOIN data."ItemStorage" s ON s."Id" = c."InventoryId"
            UNION ALL
            SELECT a."Id", 'VAULT', a."LoginName", a."LoginName", s."Money"::bigint
            FROM data."Account" a
            INNER JOIN data."ItemStorage" s ON s."Id" = a."VaultId";
            """,
            conn))
        await using (var reader = await queryCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                currentRows.Add((
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetString(3),
                    reader.GetInt64(4)));
            }
        }

        var maxPerHour = VeyloraValidationSettings.MaxZenPerHour;
        foreach (var row in currentRows)
        {
            if (row.Money > VeyloraGuardService.MaxZen)
            {
                await EmitAuditFindingAsync(
                    "ZEN_OVERFLOW",
                    "HIGH",
                    $"zen_cap:{row.EntityId}",
                    $"{row.Kind} '{row.Name}' (acc={row.AccountName ?? "-"}) holds {row.Money:N0} zen (cap {VeyloraGuardService.MaxZen:N0}).",
                    nowUtc).ConfigureAwait(false);
            }

            if (snapshots.TryGetValue(row.EntityId, out var prev)
                && VeyloraValidationService.IsZenGrowthAnomalous(prev.Money, row.Money, nowUtc - prev.SampledAt, maxPerHour, out var perHour))
            {
                await EmitAuditFindingAsync(
                    "ZEN_ANOMALY",
                    "HIGH",
                    $"zen_rate:{row.EntityId}",
                    $"{row.Kind} '{row.Name}' (acc={row.AccountName ?? "-"}) zen grew {prev.Money:N0}->{row.Money:N0} ({perHour:N0}/h, limit {maxPerHour:N0}/h).",
                    nowUtc).ConfigureAwait(false);
            }

            await using var upsert = new NpgsqlCommand(
                """
                INSERT INTO veylora.zen_snapshot (entity_id, entity_kind, entity_name, account_name, money, sampled_at)
                VALUES (@id, @kind, @name, @acc, @money, @at)
                ON CONFLICT (entity_id)
                DO UPDATE SET entity_kind = EXCLUDED.entity_kind,
                              entity_name = EXCLUDED.entity_name,
                              account_name = EXCLUDED.account_name,
                              money = EXCLUDED.money,
                              sampled_at = EXCLUDED.sampled_at;
                """,
                conn);
            upsert.Parameters.AddWithValue("id", row.EntityId);
            upsert.Parameters.AddWithValue("kind", row.Kind);
            upsert.Parameters.AddWithValue("name", row.Name);
            upsert.Parameters.AddWithValue("acc", (object?)row.AccountName ?? DBNull.Value);
            upsert.Parameters.AddWithValue("money", row.Money);
            upsert.Parameters.AddWithValue("at", nowUtc);
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task EmitAuditFindingAsync(string category, string severity, string key, string details, DateTime nowUtc)
    {
        if (!VeyloraValidationService.ShouldEmitGlobalAlert(key, nowUtc))
        {
            return;
        }

        VeyloraGuardService.LogSecurityEvent(null, category, severity, details);
        await VeyloraGuardService.AlertGameMastersAsync($"[Guard/{category}] {details}").ConfigureAwait(false);
    }
}
