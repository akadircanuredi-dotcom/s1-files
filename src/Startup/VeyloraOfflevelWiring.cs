// <copyright file="VeyloraOfflevelWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Persists active <c>/offlevel</c> sessions to PostgreSQL (<c>data."VeyloraOfflevelSession"</c>)
/// so characters automatically rejoin after server restarts.
/// </summary>
internal static class VeyloraOfflevelWiring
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

        OfflinePlayerManager.OfflevelSessionSaver = SaveSessionAsync;
        OfflinePlayerManager.OfflevelSessionRemover = RemoveSessionAsync;
        OfflinePlayerManager.OfflevelSessionsLoader = LoadSessionsAsync;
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
                CREATE TABLE IF NOT EXISTS data."VeyloraOfflevelSession" (
                    "LoginName" text PRIMARY KEY,
                    "CharacterName" text NOT NULL,
                    "ServerId" integer NOT NULL,
                    "ExpiresAtUtc" timestamptz NOT NULL,
                    "PartyNote" text,
                    "PartyPassword" text,
                    "UpdatedAtUtc" timestamptz NOT NULL DEFAULT NOW()
                );
                """,
                conn);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Will retry on next restart if DB isn't ready
        }
    }

    private static async Task SaveSessionAsync(OfflinePlayerManager.PersistedOfflevelSession session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        const string sql = """
            INSERT INTO data."VeyloraOfflevelSession"
                ("LoginName", "CharacterName", "ServerId", "ExpiresAtUtc", "PartyNote", "PartyPassword", "UpdatedAtUtc")
            VALUES
                (@login, @char, @sid, @exp, @note, @pwd, NOW())
            ON CONFLICT ("LoginName")
            DO UPDATE SET
                "CharacterName" = EXCLUDED."CharacterName",
                "ServerId" = EXCLUDED."ServerId",
                "ExpiresAtUtc" = EXCLUDED."ExpiresAtUtc",
                "PartyNote" = EXCLUDED."PartyNote",
                "PartyPassword" = EXCLUDED."PartyPassword",
                "UpdatedAtUtc" = NOW();
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("login", session.LoginName);
        cmd.Parameters.AddWithValue("char", session.CharacterName);
        cmd.Parameters.AddWithValue("sid", session.ServerId);
        cmd.Parameters.AddWithValue("exp", session.ExpiresAtUtc);
        cmd.Parameters.AddWithValue("note", (object?)session.PartyNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("pwd", (object?)session.PartyPassword ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RemoveSessionAsync(string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        const string sql = """DELETE FROM data."VeyloraOfflevelSession" WHERE LOWER("LoginName") = LOWER(@login);""";

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("login", loginName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<OfflinePlayerManager.PersistedOfflevelSession>> LoadSessionsAsync(int serverId, CancellationToken ct)
    {
        var result = new List<OfflinePlayerManager.PersistedOfflevelSession>();
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return result;
        }

        const string sql = """
            SELECT "LoginName", "CharacterName", "ServerId", "ExpiresAtUtc", "PartyNote", "PartyPassword"
            FROM data."VeyloraOfflevelSession"
            WHERE "ServerId" = @sid AND "ExpiresAtUtc" > NOW()
            ORDER BY "UpdatedAtUtc" ASC;
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("sid", serverId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new OfflinePlayerManager.PersistedOfflevelSession(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetDateTime(3).ToUniversalTime(),
                await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetString(4),
                await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : reader.GetString(5)));
        }

        return result;
    }
}
