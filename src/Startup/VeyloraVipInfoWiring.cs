// <copyright file="VeyloraVipInfoWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameServer.VeyloraVip;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraVipInfoService"/> to PostgreSQL <c>data."AccountVip"</c>.
/// </summary>
internal static class VeyloraVipInfoWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Configures the VIP info database delegate using the connection string from <c>ConnectionSettings.xml</c>.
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
        VeyloraVipInfoService.LoadAccountVipAsync = LoadAccountVipAsync;
        VeyloraVipInfoService.IsEnabled = true;
    }

    private static async Task<(byte Tier, uint RemainingSeconds)> LoadAccountVipAsync(Guid accountId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return (0, 0);
        }

        const string sql = """
            SELECT av."VipType",
                   GREATEST(0, FLOOR(EXTRACT(EPOCH FROM (av."ExpireDate" - CURRENT_TIMESTAMP))))::bigint AS remaining_seconds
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

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (0, 0);
        }

        var vipType = await reader.IsDBNullAsync(0, ct).ConfigureAwait(false)
            ? string.Empty
            : reader.GetString(0).Trim().ToLowerInvariant();
        byte tier = vipType switch
        {
            "gold" => 2,
            "silver" or "vip" => 1,
            _ => 0,
        };

        if (tier == 0 || await reader.IsDBNullAsync(1, ct).ConfigureAwait(false))
        {
            return (0, 0);
        }

        var remaining = (uint)Math.Clamp(reader.GetInt64(1), 0L, uint.MaxValue);
        return (tier, remaining);
    }
}
