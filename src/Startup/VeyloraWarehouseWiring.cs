// <copyright file="VeyloraWarehouseWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Wires PostgreSQL persistence for the 6-page Lorencia Bank (<c>/ware 1..6</c>).
/// </summary>
internal static class VeyloraWarehouseWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Initializes schema and attaches the <see cref="VeyloraWarehouseChatCommandPlugIn.SwitchVaultStorageAsync"/> delegate.
    /// </summary>
    public static void Configure()
    {
        var provider = new ConfigFileDatabaseConnectionStringProvider();
        var connStr = provider.GetConnectionSetting<EntityDataContext>().ConnectionString;
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return;
        }

        _connectionString = connStr;
        VeyloraWarehouseChatCommandPlugIn.SwitchVaultStorageAsync = SwitchVaultStorageAsync;
        VeyloraQuestNpcPlugIn.GrantVipDaysAsync = GrantVipDaysAsync;
        VeyloraVipBonusPlugIn.VipTierProvider = GetActiveVipTierAsync;
        OfflinePlayerManager.VipTierProvider = GetActiveVipTierAsync;
        VeyloraBodyguardManager.VipTierProvider = GetActiveVipTierAsync;

        try
        {
            using var conn = new NpgsqlConnection(connStr);
            conn.Open();
            using var cmd = new NpgsqlCommand(
                """
                CREATE TABLE IF NOT EXISTS data."VeyloraMultiVault" (
                    "AccountId" uuid NOT NULL,
                    "Page" integer NOT NULL,
                    "ItemStorageId" uuid NOT NULL,
                    PRIMARY KEY ("AccountId", "Page")
                );
                """,
                conn);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Table will be ensured again on first /ware call.
        }
    }

    private static async Task<Guid?> SwitchVaultStorageAsync(
        Guid accountId,
        Guid currentVaultId,
        int targetPage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return null;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var ensure = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS data."VeyloraMultiVault" (
                "AccountId" uuid NOT NULL,
                "Page" integer NOT NULL,
                "ItemStorageId" uuid NOT NULL,
                PRIMARY KEY ("AccountId", "Page")
            );
            """,
            conn,
            tx))
        {
            await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Always anchor Page 1 to the account's original vault storage if not yet recorded.
        await using (var anchor = new NpgsqlCommand(
            """
            INSERT INTO data."VeyloraMultiVault" ("AccountId", "Page", "ItemStorageId")
            SELECT @accountId, 1, @currentVaultId
            WHERE NOT EXISTS (
                SELECT 1 FROM data."VeyloraMultiVault"
                WHERE "AccountId" = @accountId AND "Page" = 1
            )
              AND NOT EXISTS (
                SELECT 1 FROM data."VeyloraMultiVault"
                WHERE "AccountId" = @accountId AND "ItemStorageId" = @currentVaultId
            );
            """,
            conn,
            tx))
        {
            anchor.Parameters.AddWithValue("accountId", accountId);
            anchor.Parameters.AddWithValue("currentVaultId", currentVaultId);
            await anchor.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        Guid? targetStorageId;
        await using (var sel = new NpgsqlCommand(
            """
            SELECT "ItemStorageId"
            FROM data."VeyloraMultiVault"
            WHERE "AccountId" = @accountId AND "Page" = @page
            LIMIT 1;
            """,
            conn,
            tx))
        {
            sel.Parameters.AddWithValue("accountId", accountId);
            sel.Parameters.AddWithValue("page", targetPage);
            var obj = await sel.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            targetStorageId = obj is Guid g ? g : null;
        }

        if (targetStorageId is null)
        {
            var newId = Guid.NewGuid();
            await using (var insStorage = new NpgsqlCommand(
                """
                INSERT INTO data."ItemStorage" ("Id", "Money")
                VALUES (@id, 0);
                """,
                conn,
                tx))
            {
                insStorage.Parameters.AddWithValue("id", newId);
                await insStorage.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var insMap = new NpgsqlCommand(
                """
                INSERT INTO data."VeyloraMultiVault" ("AccountId", "Page", "ItemStorageId")
                VALUES (@accountId, @page, @id);
                """,
                conn,
                tx))
            {
                insMap.Parameters.AddWithValue("accountId", accountId);
                insMap.Parameters.AddWithValue("page", targetPage);
                insMap.Parameters.AddWithValue("id", newId);
                await insMap.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            targetStorageId = newId;
        }

        await using (var upd = new NpgsqlCommand(
            """
            UPDATE data."Account"
            SET "VaultId" = @vaultId
            WHERE "Id" = @accountId;
            """,
            conn,
            tx))
        {
            upd.Parameters.AddWithValue("vaultId", targetStorageId.Value);
            upd.Parameters.AddWithValue("accountId", accountId);
            await upd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return targetStorageId;
    }

    private static async Task GrantVipDaysAsync(
        Guid accountId,
        string vipTier,
        int days,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString) || days <= 0 || string.IsNullOrWhiteSpace(vipTier))
        {
            return;
        }

        var normalizedTier = vipTier.Trim().ToUpperInvariant();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO data."AccountVip" ("AccountId", "VipType", "StartDate", "ExpireDate")
            VALUES (@aid, @tier, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP + make_interval(days => @days))
            ON CONFLICT ("AccountId") DO UPDATE
            SET "VipType" = CASE
                    WHEN UPPER(TRIM(data."AccountVip"."VipType")) = 'GOLD' AND data."AccountVip"."ExpireDate" > CURRENT_TIMESTAMP
                        THEN data."AccountVip"."VipType"
                    ELSE EXCLUDED."VipType"
                END,
                "ExpireDate" = CASE
                    WHEN data."AccountVip"."ExpireDate" > CURRENT_TIMESTAMP
                        THEN data."AccountVip"."ExpireDate" + make_interval(days => @days)
                    ELSE CURRENT_TIMESTAMP + make_interval(days => @days)
                END;
            """,
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        cmd.Parameters.AddWithValue("tier", normalizedTier);
        cmd.Parameters.AddWithValue("days", days);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> GetActiveVipTierAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return null;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT "VipType"
            FROM data."AccountVip"
            WHERE "AccountId" = @aid AND "ExpireDate" > CURRENT_TIMESTAMP
            LIMIT 1;
            """,
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var tier = result as string;
        return string.IsNullOrWhiteSpace(tier) ? null : tier.Trim();
    }
}
