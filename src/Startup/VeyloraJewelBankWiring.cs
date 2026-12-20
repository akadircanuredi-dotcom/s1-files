// <copyright file="VeyloraJewelBankWiring.cs" company="MUnique">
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
/// Connects <see cref="VeyloraJewelBankService"/> delegates to the PostgreSQL <c>data."VeyloraJewelBank"</c> table.
/// </summary>
internal static class VeyloraJewelBankWiring
{
    private static string? _connectionString;

    /// <summary>
    /// Configures the Jewel Bank database delegates using the connection string from <c>ConnectionSettings.xml</c>.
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

        VeyloraJewelBankService.GetBalancesAsync = GetBalancesAsync;
        VeyloraJewelBankService.DepositAsync = DepositAsync;
        VeyloraJewelBankService.TryWithdrawAsync = TryWithdrawAsync;
        VeyloraJewelBankService.SetAutoDepositAsync = SetAutoDepositAsync;
        VeyloraJewelBankService.IsEnabled = true;
    }

    private static async Task<Dictionary<string, int>> GetBalancesAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """SELECT "JewelKey", "Amount" FROM data."VeyloraJewelBank" WHERE "AccountId" = @aid;""",
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetInt32(1);
        }

        return result;
    }

    private static async Task<int> DepositAsync(Guid accountId, string charName, string jewelKey, int amount, CancellationToken cancellationToken)
    {
        _ = charName;
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO data."VeyloraJewelBank" ("AccountId", "JewelKey", "Amount", "UpdatedAt")
            VALUES (@aid, @key, @amt, now())
            ON CONFLICT ("AccountId", "JewelKey")
            DO UPDATE SET "Amount" = data."VeyloraJewelBank"."Amount" + EXCLUDED."Amount", "UpdatedAt" = now()
            RETURNING "Amount";
            """,
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        cmd.Parameters.AddWithValue("key", jewelKey);
        cmd.Parameters.AddWithValue("amt", amount);
        var updated = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(updated);
    }

    private static async Task<(bool Success, int BalanceAfter)> TryWithdrawAsync(Guid accountId, string charName, string jewelKey, int amount, CancellationToken cancellationToken)
    {
        _ = charName;
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE data."VeyloraJewelBank"
            SET "Amount" = "Amount" - @amt, "UpdatedAt" = now()
            WHERE "AccountId" = @aid AND "JewelKey" = @key AND "Amount" >= @amt
            RETURNING "Amount";
            """,
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        cmd.Parameters.AddWithValue("key", jewelKey);
        cmd.Parameters.AddWithValue("amt", amount);
        var updated = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (updated is null || updated is DBNull)
        {
            return (false, 0);
        }

        return (true, Convert.ToInt32(updated));
    }

    private static async Task SetAutoDepositAsync(Guid accountId, bool enabled, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO data."VeyloraJewelBank" ("AccountId", "JewelKey", "Amount", "UpdatedAt")
            VALUES (@aid, @key, @amt, now())
            ON CONFLICT ("AccountId", "JewelKey")
            DO UPDATE SET "Amount" = EXCLUDED."Amount", "UpdatedAt" = now();
            """,
            conn);
        cmd.Parameters.AddWithValue("aid", accountId);
        cmd.Parameters.AddWithValue("key", VeyloraJewelBankService.AutoDepositSettingKey);
        cmd.Parameters.AddWithValue("amt", enabled ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
