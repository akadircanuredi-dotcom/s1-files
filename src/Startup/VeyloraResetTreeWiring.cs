// <copyright file="VeyloraResetTreeWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameServer.VeyloraResetTree;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraResetTreeService"/> to PostgreSQL (<c>data."VeyloraResetSkills"</c>).
/// </summary>
internal static class VeyloraResetTreeWiring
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

        VeyloraResetTreeService.LoadLevelsAsync = LoadLevelsAsync;
        VeyloraResetTreeService.SaveLevelsAsync = SaveLevelsAsync;
        VeyloraResetTreeService.IsEnabled = true;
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
                CREATE TABLE IF NOT EXISTS data."VeyloraResetSkills" (
                    "CharacterId" uuid PRIMARY KEY,
                    "Skill0" smallint NOT NULL DEFAULT 0,
                    "Skill1" smallint NOT NULL DEFAULT 0,
                    "Skill2" smallint NOT NULL DEFAULT 0,
                    "Skill3" smallint NOT NULL DEFAULT 0,
                    "Skill4" smallint NOT NULL DEFAULT 0,
                    "Skill5" smallint NOT NULL DEFAULT 0,
                    "Skill6" smallint NOT NULL DEFAULT 0,
                    "Skill7" smallint NOT NULL DEFAULT 0,
                    "UpdatedAt" timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP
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

    private static async Task<byte[]> LoadLevelsAsync(Guid charId, CancellationToken ct)
    {
        var result = new byte[VeyloraResetTreeService.SkillCount];
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return result;
        }

        const string sql = """
            SELECT "Skill0", "Skill1", "Skill2", "Skill3", "Skill4", "Skill5", "Skill6", "Skill7"
            FROM data."VeyloraResetSkills"
            WHERE "CharacterId" = @cid
            LIMIT 1;
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("cid", charId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            for (var i = 0; i < VeyloraResetTreeService.SkillCount; i++)
            {
                result[i] = (byte)Math.Clamp((int)reader.GetInt16(i), 0, VeyloraResetTreeService.MaxSkillLevel);
            }
        }

        return result;
    }

    private static async Task SaveLevelsAsync(Guid charId, byte[] levels, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString) || levels.Length != VeyloraResetTreeService.SkillCount)
        {
            return;
        }

        const string sql = """
            INSERT INTO data."VeyloraResetSkills"
                ("CharacterId", "Skill0", "Skill1", "Skill2", "Skill3", "Skill4", "Skill5", "Skill6", "Skill7", "UpdatedAt")
            VALUES
                (@cid, @s0, @s1, @s2, @s3, @s4, @s5, @s6, @s7, CURRENT_TIMESTAMP)
            ON CONFLICT ("CharacterId")
            DO UPDATE SET
                "Skill0" = EXCLUDED."Skill0",
                "Skill1" = EXCLUDED."Skill1",
                "Skill2" = EXCLUDED."Skill2",
                "Skill3" = EXCLUDED."Skill3",
                "Skill4" = EXCLUDED."Skill4",
                "Skill5" = EXCLUDED."Skill5",
                "Skill6" = EXCLUDED."Skill6",
                "Skill7" = EXCLUDED."Skill7",
                "UpdatedAt" = CURRENT_TIMESTAMP;
            """;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("cid", charId);
        for (var i = 0; i < VeyloraResetTreeService.SkillCount; i++)
        {
            cmd.Parameters.AddWithValue($"s{i}", (short)levels[i]);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
