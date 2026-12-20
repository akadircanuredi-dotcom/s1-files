// <copyright file="VeyloraBuffWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraReconnectStatePlugIn"/> persistent buff delegates to PostgreSQL <c>data."VeyloraPersistentBuff"</c>.
/// </summary>
internal static class VeyloraBuffWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Configures the persistent buff database delegates using the connection string from <c>ConnectionSettings.xml</c>.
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

        VeyloraReconnectStatePlugIn.PersistentBuffSaver = SaveBuffsAsync;
        VeyloraReconnectStatePlugIn.PersistentBuffLoader = LoadBuffsAsync;
    }

    private static async Task SaveBuffsAsync(
        Guid characterId,
        IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)> buffs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var del = new NpgsqlCommand(
            """DELETE FROM data."VeyloraPersistentBuff" WHERE "CharacterId" = @cid;""",
            conn,
            tx))
        {
            del.Parameters.AddWithValue("cid", characterId);
            await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var nowUtc = DateTime.UtcNow;
        foreach (var (effectNumber, expiresAt) in buffs)
        {
            var expiresUtc = expiresAt.Kind == DateTimeKind.Utc ? expiresAt : expiresAt.ToUniversalTime();
            if (expiresUtc <= nowUtc)
            {
                continue;
            }

            await using var ins = new NpgsqlCommand(
                """
                INSERT INTO data."VeyloraPersistentBuff" ("CharacterId", "EffectNumber", "ExpiresAt")
                VALUES (@cid, @num, @exp)
                ON CONFLICT ("CharacterId", "EffectNumber")
                DO UPDATE SET "ExpiresAt" = EXCLUDED."ExpiresAt";
                """,
                conn,
                tx);
            ins.Parameters.AddWithValue("cid", characterId);
            ins.Parameters.AddWithValue("num", effectNumber);
            ins.Parameters.AddWithValue("exp", expiresUtc);
            await ins.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<(short EffectNumber, DateTime ExpiresAt)>> LoadBuffsAsync(
        Guid characterId,
        CancellationToken cancellationToken)
    {
        var result = new List<(short EffectNumber, DateTime ExpiresAt)>();
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return result;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT "EffectNumber", "ExpiresAt"
            FROM data."VeyloraPersistentBuff"
            WHERE "CharacterId" = @cid
              AND "ExpiresAt" > NOW();
            """,
            conn);
        cmd.Parameters.AddWithValue("cid", characterId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var effectNumber = reader.GetInt16(0);
            var expiresAt = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
            result.Add((effectNumber, expiresAt));
        }

        return result;
    }
}
