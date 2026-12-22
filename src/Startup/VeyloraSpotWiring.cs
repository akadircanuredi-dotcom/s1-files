// <copyright file="VeyloraSpotWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <c>/addspot</c>, <c>/delspot</c>, and <c>/respawn</c> delegates to PostgreSQL <c>config."MonsterSpawnArea"</c>.
/// </summary>
internal static class VeyloraSpotWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Configures the spot management database delegates using the connection string from <c>ConnectionSettings.xml</c>.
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

        VeyloraAddSpotChatCommandPlugIn.SpotInserter = InsertSpotAsync;
        VeyloraDelSpotChatCommandPlugIn.SpotDeleter = DeleteSpotsNearAsync;
        VeyloraRespawnChatCommandPlugIn.MapSpawnsLoader = LoadMapSpawnsAsync;
    }

    private static async Task<bool> InsertSpotAsync(
        short mapNumber,
        short monsterNumber,
        byte x1,
        byte y1,
        byte x2,
        byte y2,
        short quantity,
        TimeSpan? respawnDelayOverride,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return false;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO config."MonsterSpawnArea"
                ("Id", "MonsterDefinitionId", "GameMapId", "X1", "Y1", "X2", "Y2", "Direction", "Quantity", "SpawnTrigger", "WaveNumber", "RespawnDelayOverride")
            SELECT
                @id,
                md."Id",
                gm."Id",
                @x1,
                @y1,
                @x2,
                @y2,
                0,
                @quantity,
                0,
                0,
                @respawnDelayOverride
            FROM config."MonsterDefinition" md
            CROSS JOIN config."GameMapDefinition" gm
            WHERE md."Number" = @monsterNumber
              AND gm."Number" = @mapNumber
            LIMIT 1;
            """,
            conn);
        cmd.Parameters.AddWithValue("id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("monsterNumber", monsterNumber);
        cmd.Parameters.AddWithValue("mapNumber", mapNumber);
        cmd.Parameters.AddWithValue("x1", (short)x1);
        cmd.Parameters.AddWithValue("y1", (short)y1);
        cmd.Parameters.AddWithValue("x2", (short)x2);
        cmd.Parameters.AddWithValue("y2", (short)y2);
        cmd.Parameters.AddWithValue("quantity", quantity);
        cmd.Parameters.AddWithValue("respawnDelayOverride", (object?)respawnDelayOverride ?? DBNull.Value);

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0;
    }

    private static async Task<int> DeleteSpotsNearAsync(
        short mapNumber,
        byte x,
        byte y,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return 0;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            DELETE FROM config."MonsterSpawnArea" msa
            USING config."GameMapDefinition" gm, config."MonsterDefinition" md
            WHERE msa."GameMapId" = gm."Id"
              AND msa."MonsterDefinitionId" = md."Id"
              AND md."ObjectKind" = 0
              AND gm."Number" = @mapNumber
              AND msa."SpawnTrigger" = 0
              AND @x BETWEEN LEAST(msa."X1", msa."X2") - 5 AND GREATEST(msa."X1", msa."X2") + 5
              AND @y BETWEEN LEAST(msa."Y1", msa."Y2") - 5 AND GREATEST(msa."Y1", msa."Y2") + 5;
            """,
            conn);
        cmd.Parameters.AddWithValue("mapNumber", mapNumber);
        cmd.Parameters.AddWithValue("x", (short)x);
        cmd.Parameters.AddWithValue("y", (short)y);

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<VeyloraRespawnChatCommandPlugIn.RespawnEntry>> LoadMapSpawnsAsync(
        short mapNumber,
        CancellationToken cancellationToken)
    {
        var result = new List<VeyloraRespawnChatCommandPlugIn.RespawnEntry>();
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return result;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT
                md."Id",
                md."Number",
                msa."X1",
                msa."Y1",
                msa."X2",
                msa."Y2",
                msa."Direction",
                msa."Quantity",
                md."RespawnDelay",
                msa."RespawnDelayOverride"
            FROM config."MonsterSpawnArea" msa
            INNER JOIN config."GameMapDefinition" gm ON msa."GameMapId" = gm."Id"
            INNER JOIN config."MonsterDefinition" md ON msa."MonsterDefinitionId" = md."Id"
            WHERE gm."Number" = @mapNumber
              AND msa."SpawnTrigger" = 0
              AND msa."Quantity" > 0;
            """,
            conn);
        cmd.Parameters.AddWithValue("mapNumber", mapNumber);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var monsterDefId = reader.GetGuid(0);
            var monsterNumber = reader.GetInt16(1);
            var x1 = (byte)reader.GetInt16(2);
            var y1 = (byte)reader.GetInt16(3);
            var x2 = (byte)reader.GetInt16(4);
            var y2 = (byte)reader.GetInt16(5);
            var direction = (byte)reader.GetInt32(6);
            var quantity = reader.GetInt16(7);
            var respawnDelay = reader.GetTimeSpan(8);
            TimeSpan? respawnDelayOverride = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null : reader.GetTimeSpan(9);

            result.Add(new VeyloraRespawnChatCommandPlugIn.RespawnEntry(
                monsterDefId,
                monsterNumber,
                x1,
                y1,
                x2,
                y2,
                direction,
                quantity,
                respawnDelay,
                respawnDelayOverride));
        }

        return result;
    }
}
