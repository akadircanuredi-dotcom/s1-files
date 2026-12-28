// <copyright file="VeyloraRankingWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameServer.VeyloraRanking;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraRankingService"/> to PostgreSQL for Top 20 in-game leaderboards
/// with 25-byte extended 3D character previews.
/// </summary>
internal static class VeyloraRankingWiring
{
    private static readonly Guid LevelAttrId = Stats.Level.Id;
    private static readonly Guid ResetsAttrId = Stats.Resets.Id;
    private static string? _connectionString;

    /// <summary>
    /// Configures the ranking database delegate using the connection string from <c>ConnectionSettings.xml</c>.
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
        VeyloraRankingService.LoadCategoryEntriesAsync = LoadCategoryEntriesAsync;
        VeyloraRankingService.IsEnabled = true;
    }

    private static async Task<IReadOnlyList<VeyloraRankingEntry>> LoadCategoryEntriesAsync(byte category, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return Array.Empty<VeyloraRankingEntry>();
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        if (category == 1)
        {
            return await LoadGuildRankingsAsync(conn, ct).ConfigureAwait(false);
        }

        var rows = await LoadCharacterRowsAsync(conn, category, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return Array.Empty<VeyloraRankingEntry>();
        }

        var appearances = await LoadAppearancesAsync(conn, rows.Select(r => r.CharacterId).ToList(), ct).ConfigureAwait(false);
        var entries = new List<VeyloraRankingEntry>(rows.Count);
        foreach (var row in rows)
        {
            var equip = appearances.TryGetValue(row.CharacterId, out var bytes) ? bytes : CreateEmptyAppearance();
            entries.Add(new VeyloraRankingEntry(row.Name, row.ClassNumber, row.VipTier, row.Score, row.SubValue, equip));
        }

        return entries;
    }

    private static async Task<List<(Guid CharacterId, string Name, byte ClassNumber, byte VipTier, uint Score, ushort SubValue)>> LoadCharacterRowsAsync(
        NpgsqlConnection conn,
        byte category,
        CancellationToken ct)
    {
        var sql = category switch
        {
            // 2 = Blood Castle, 3 = Devil Square, 4 = Chaos Castle
            2 or 3 or 4 => """
                SELECT c."Id", c."Name", cc."Number",
                       CASE
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'GOLD' THEN 2
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'SILVER' THEN 1
                           ELSE 0
                       END AS vip_tier,
                       COALESCE(SUM(mr."Score"), 0)::bigint AS score,
                       0 AS sub_val
                FROM data."MiniGameRankingEntry" mr
                JOIN config."MiniGameDefinition" mg ON mg."Id" = mr."MiniGameId"
                JOIN data."Character" c ON c."Id" = mr."CharacterId"
                JOIN data."Account" a ON a."Id" = c."AccountId"
                JOIN config."CharacterClass" cc ON cc."Id" = c."CharacterClassId"
                LEFT JOIN LATERAL (
                    SELECT av0."ExpireDate", av0."VipType"
                    FROM data."AccountVip" av0
                    WHERE av0."AccountId" = c."AccountId"
                    ORDER BY av0."ExpireDate" DESC
                    LIMIT 1
                ) av ON TRUE
                WHERE mg."Type" = @mgType
                  AND a."IsTemplate" = false
                  AND a."State" = 0
                  AND c."CharacterStatus" = 0
                GROUP BY c."Id", c."Name", cc."Number", av."ExpireDate", av."VipType"
                ORDER BY score DESC, c."Name" ASC
                LIMIT 20;
                """,
            // 5 = PK Count
            5 => """
                SELECT c."Id", c."Name", cc."Number",
                       CASE
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'GOLD' THEN 2
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'SILVER' THEN 1
                           ELSE 0
                       END AS vip_tier,
                       GREATEST(c."PlayerKillCount", 0)::bigint AS score,
                       COALESCE(lvl."Value", 1)::int AS sub_val
                FROM data."Character" c
                JOIN data."Account" a ON a."Id" = c."AccountId"
                JOIN config."CharacterClass" cc ON cc."Id" = c."CharacterClassId"
                LEFT JOIN LATERAL (
                    SELECT av0."ExpireDate", av0."VipType"
                    FROM data."AccountVip" av0
                    WHERE av0."AccountId" = c."AccountId"
                    ORDER BY av0."ExpireDate" DESC
                    LIMIT 1
                ) av ON TRUE
                LEFT JOIN data."StatAttribute" lvl ON lvl."CharacterId" = c."Id" AND lvl."DefinitionId" = @levelAttr
                WHERE c."PlayerKillCount" > 0
                  AND a."IsTemplate" = false
                  AND a."State" = 0
                  AND c."CharacterStatus" = 0
                ORDER BY score DESC, sub_val DESC, c."Name" ASC
                LIMIT 20;
                """,
            // 0 = Level / Reset (default)
            _ => """
                SELECT c."Id", c."Name", cc."Number",
                       CASE
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'GOLD' THEN 2
                           WHEN av."ExpireDate" > CURRENT_TIMESTAMP AND UPPER(TRIM(av."VipType")) = 'SILVER' THEN 1
                           ELSE 0
                       END AS vip_tier,
                       COALESCE(rst."Value", 0)::bigint AS score,
                       GREATEST(COALESCE(lvl."Value", 1), 1)::int AS sub_val
                FROM data."Character" c
                JOIN data."Account" a ON a."Id" = c."AccountId"
                JOIN config."CharacterClass" cc ON cc."Id" = c."CharacterClassId"
                LEFT JOIN LATERAL (
                    SELECT av0."ExpireDate", av0."VipType"
                    FROM data."AccountVip" av0
                    WHERE av0."AccountId" = c."AccountId"
                    ORDER BY av0."ExpireDate" DESC
                    LIMIT 1
                ) av ON TRUE
                LEFT JOIN data."StatAttribute" rst ON rst."CharacterId" = c."Id" AND rst."DefinitionId" = @resetsAttr
                LEFT JOIN data."StatAttribute" lvl ON lvl."CharacterId" = c."Id" AND lvl."DefinitionId" = @levelAttr
                WHERE a."IsTemplate" = false
                  AND a."State" = 0
                  AND c."CharacterStatus" = 0
                ORDER BY score DESC, sub_val DESC, c."Experience" DESC, c."Name" ASC
                LIMIT 20;
                """,
        };

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("levelAttr", LevelAttrId);
        cmd.Parameters.AddWithValue("resetsAttr", ResetsAttrId);
        if (category is 2 or 3 or 4)
        {
            // MiniGameType: DevilSquare=1, BloodCastle=2, ChaosCastle=3
            var mgType = category switch
            {
                2 => 2,
                3 => 1,
                _ => 3,
            };
            cmd.Parameters.AddWithValue("mgType", mgType);
        }

        var list = new List<(Guid, string, byte, byte, uint, ushort)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var name = reader.GetString(1);
            var cls = (byte)Math.Clamp((int)reader.GetInt16(2), 0, 255);
            var vip = (byte)Math.Clamp(reader.GetInt32(3), 0, 2);
            var score = (uint)Math.Clamp(reader.GetInt64(4), 0, uint.MaxValue);
            var sub = (ushort)Math.Clamp(reader.GetInt32(5), 0, ushort.MaxValue);
            list.Add((id, name, cls, vip, score, sub));
        }

        return list;
    }

    private static async Task<IReadOnlyList<VeyloraRankingEntry>> LoadGuildRankingsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT g."Name",
                   GREATEST(g."Score", 0)::bigint AS score,
                   COUNT(gm."Id")::int AS members
            FROM guild."Guild" g
            LEFT JOIN guild."GuildMember" gm ON gm."GuildId" = g."Id"
            GROUP BY g."Id", g."Name", g."Score"
            ORDER BY score DESC, members DESC, g."Name" ASC
            LIMIT 20;
            """;

        var list = new List<VeyloraRankingEntry>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            var score = (uint)Math.Clamp(reader.GetInt64(1), 0, uint.MaxValue);
            var members = (ushort)Math.Clamp(reader.GetInt32(2), 0, ushort.MaxValue);
            list.Add(new VeyloraRankingEntry(name, 0xFF, 0, score, members, CreateEmptyAppearance()));
        }

        return list;
    }

    private static async Task<Dictionary<Guid, byte[]>> LoadAppearancesAsync(
        NpgsqlConnection conn,
        List<Guid> characterIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, byte[]>(characterIds.Count);
        foreach (var id in characterIds)
        {
            result[id] = CreateEmptyAppearance();
        }

        const string sql = """
            SELECT c."Id", it."ItemSlot", def."Group", def."Number", it."Level"
            FROM data."Character" c
            JOIN data."Item" it ON it."ItemStorageId" = c."InventoryId"
            JOIN config."ItemDefinition" def ON def."Id" = it."DefinitionId"
            WHERE c."Id" = ANY(@ids) AND it."ItemSlot" >= 0 AND it."ItemSlot" <= 8;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("ids", characterIds.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var charId = reader.GetGuid(0);
            var slot = reader.GetInt16(1);
            var group = (byte)reader.GetInt16(2);
            var number = (ushort)reader.GetInt16(3);
            var level = (byte)Math.Clamp((int)reader.GetInt16(4), 0, 15);
            var bytes = result[charId];

            if (slot is >= 0 and <= 6)
            {
                var off = slot * 3;
                bytes[off] = (byte)(((group & 0x0F) << 4) | ((number >> 8) & 0x0F));
                bytes[off + 1] = (byte)(number & 0xFF);
                bytes[off + 2] = (byte)((ToGlowLevel(level) & 0x0F) << 4);
            }
            else if (slot is 7 or 8)
            {
                var off = slot == 7 ? 21 : 23;
                bytes[off] = (byte)(((group & 0x0F) << 4) | ((number >> 8) & 0x0F));
                bytes[off + 1] = (byte)(number & 0xFF);
            }
        }

        return result;
    }

    private static byte[] CreateEmptyAppearance()
    {
        var bytes = new byte[VeyloraRankingService.AppearanceLength];
        bytes.AsSpan().Fill(0xFF);
        for (int slot = 0; slot <= 6; slot++)
        {
            bytes[(slot * 3) + 2] = 0x00;
        }

        return bytes;
    }

    private static byte ToGlowLevel(byte itemLevel) => itemLevel switch
    {
        >= 15 => 7,
        >= 13 => 6,
        >= 11 => 5,
        >= 9 => 4,
        >= 7 => 3,
        >= 5 => 2,
        >= 3 => 1,
        _ => 0,
    };
}
