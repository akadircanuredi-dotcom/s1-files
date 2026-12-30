// <copyright file="VeyloraQuestWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="OfflinePlayerManager.QuestProgressLoader"/> and <see cref="OfflinePlayerManager.QuestProgressSaver"/>
/// to PostgreSQL <c>data."CharacterQuestProgress"</c> so 64-stage quest progress persists across server restarts.
/// </summary>
internal static class VeyloraQuestWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Configures the quest progress database delegates using the connection string from <c>ConnectionSettings.xml</c>.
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

        OfflinePlayerManager.QuestProgressLoader = LoadQuestProgressAsync;
        OfflinePlayerManager.QuestProgressSaver = SaveQuestProgressAsync;
    }

    private static async ValueTask<(int QuestIndex, int CurrentKills, bool IsActive)> LoadQuestProgressAsync(
        Guid characterId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return (1, 0, false);
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT "QuestIndex", "CurrentKills", "IsActive"
            FROM data."CharacterQuestProgress"
            WHERE "CharacterId" = @cid;
            """,
            conn);
        cmd.Parameters.AddWithValue("cid", characterId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (reader.GetInt32(0), reader.GetInt32(1), reader.GetBoolean(2));
        }

        return (1, 0, false);
    }

    private static async ValueTask SaveQuestProgressAsync(
        Guid characterId,
        int questIndex,
        int currentKills,
        bool isActive,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO data."CharacterQuestProgress" ("CharacterId", "QuestIndex", "CurrentKills", "IsActive", "UpdatedAt")
            VALUES (@cid, @qidx, @kills, @active, NOW())
            ON CONFLICT ("CharacterId")
            DO UPDATE SET
                "QuestIndex" = EXCLUDED."QuestIndex",
                "CurrentKills" = EXCLUDED."CurrentKills",
                "IsActive" = EXCLUDED."IsActive",
                "UpdatedAt" = NOW();
            """,
            conn);
        cmd.Parameters.AddWithValue("cid", characterId);
        cmd.Parameters.AddWithValue("qidx", questIndex);
        cmd.Parameters.AddWithValue("kills", currentKills);
        cmd.Parameters.AddWithValue("active", isActive);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
