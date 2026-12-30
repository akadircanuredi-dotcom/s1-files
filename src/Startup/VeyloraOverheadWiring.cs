// <copyright file="VeyloraOverheadWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameServer.VeyloraOverhead;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraOverheadService"/> to PostgreSQL for VIP tier and persistent character online time.
/// </summary>
internal static class VeyloraOverheadWiring
{
    private static string? _connectionString;

    public static void Configure()
    {
        var provider = new ConfigFileDatabaseConnectionStringProvider();
        var connStr = provider.GetConnectionSetting<EntityDataContext>().ConnectionString;
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return;
        }

        _connectionString = connStr;
        EnsureTable();

        VeyloraOverheadService.LoadVipTierAsync = LoadVipTierAsync;
        VeyloraOverheadService.LoadOnlineMinutesAsync = LoadOnlineMinutesAsync;
        VeyloraOverheadService.FlushOnlineMinuteDeltasAsync = FlushOnlineMinuteDeltasAsync;
        VeyloraOverheadService.IsEnabled = true;
    }

    private static void EnsureTable()
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        try
        {
            using var conn = new NpgsqlConnection(_connectionString);
            conn.Open();
            using var cmd = new NpgsqlCommand(
                """
                CREATE TABLE IF NOT EXISTS data."VeyloraCharacterOnlineTime" (
                    "CharacterId" uuid PRIMARY KEY,
                    "OnlineMinutes" integer NOT NULL DEFAULT 0,
                    "UpdatedAt" timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                """,
                conn);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Startup will retry on next restart if DB wasn't ready
        }
    }

    private static async Task<byte> LoadVipTierAsync(Guid accountId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return 0;
        }

        const string sql = """
            SELECT av."VipType"
            FROM data."AccountVip" av
            WHERE av."AccountId" = @accountId
              AND av."ExpireDate" > CURRENT_TIMESTAMP
            ORDER BY av."ExpireDate" DESC
            LIMIT 1;
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("accountId", accountId);
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return (val?.Trim().ToLowerInvariant()) switch
        {
            "gold" => 2,
            "silver" or "vip" => 1,
            _ => 0,
        };
    }

    private static async Task<int> LoadOnlineMinutesAsync(Guid charId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return 0;
        }

        const string sql = """
            SELECT "OnlineMinutes"
            FROM data."VeyloraCharacterOnlineTime"
            WHERE "CharacterId" = @charId
            LIMIT 1;
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("charId", charId);
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is int i ? i : 0;
    }

    private static async Task FlushOnlineMinuteDeltasAsync(IReadOnlyDictionary<Guid, int> batch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString) || batch.Count == 0)
        {
            return;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        const string sql = """
            INSERT INTO data."VeyloraCharacterOnlineTime" ("CharacterId", "OnlineMinutes", "UpdatedAt")
            VALUES (@charId, @delta, CURRENT_TIMESTAMP)
            ON CONFLICT ("CharacterId") DO UPDATE SET
                "OnlineMinutes" = data."VeyloraCharacterOnlineTime"."OnlineMinutes" + EXCLUDED."OnlineMinutes",
                "UpdatedAt" = CURRENT_TIMESTAMP;
            """;

        foreach (var (charId, delta) in batch)
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("charId", charId);
            cmd.Parameters.AddWithValue("delta", delta);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
