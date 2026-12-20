// <copyright file="VeyloraGuardWiring.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Startup;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Persistence.EntityFramework;
using Npgsql;

/// <summary>
/// Connects <see cref="VeyloraGuardService"/>, <see cref="VeyloraPunishmentService"/>, and
/// <see cref="VeyloraConnectionGuard"/> delegates to PostgreSQL schema <c>veylora</c>.
/// </summary>
internal static class VeyloraGuardWiring
{
    private static readonly SemaphoreSlim SchemaLock = new(1, 1);
    private static string? _connectionString;
    private static bool _schemaEnsured;

    /// <summary>
    /// Configures all guard delegates using the connection string from <c>ConnectionSettings.xml</c>.
    /// </summary>
    public static void Configure()
    {
        VeyloraGuardService.ConnectionStatsProvider = VeyloraConnectionGuard.GetStatsSummary;
        VeyloraGuardService.IpBadPacketRecorder = ip => VeyloraConnectionGuard.RecordBadPacket(ip);
        VeyloraGuardService.IpBlocker = (ip, duration, reason) => VeyloraConnectionGuard.BlockIp(ip, duration, reason);

        var provider = new ConfigFileDatabaseConnectionStringProvider();
        var connStr = provider.GetConnectionSetting<EntityDataContext>().ConnectionString;
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return;
        }

        _connectionString = connStr;
        _schemaEnsured = false;

        VeyloraGuardService.SecurityLogger = LogSecurityEventAsync;
        VeyloraGuardService.HwidBanChecker = IsHwidBannedAsync;
        VeyloraGuardService.AccountHwidRecorder = RecordAccountHwidAsync;
        VeyloraGuardService.HwidBanner = BanHwidAsync;
        VeyloraGuardService.HwidUnbanner = UnbanHwidAsync;
        VeyloraGuardService.CharacterHwidLookup = LookupCharacterHwidAsync;
        VeyloraGuardService.SecurityLogReader = ReadSecurityLogsAsync;

        VeyloraPunishmentService.AccountBanner = BanAccountAsync;
        VeyloraPunishmentService.AccountUnbanner = UnbanAccountAsync;
        VeyloraPunishmentService.AccountBanChecker = GetAccountBanAsync;

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureSchemaAsync(CancellationToken.None).ConfigureAwait(false);
                VeyloraEconomyAuditor.Start(connStr);
            }
            catch
            {
                // Will retry lazily on the next DB call.
            }
        });
    }

    private static async Task<NpgsqlConnection?> OpenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return null;
        }

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaEnsured || string.IsNullOrWhiteSpace(_connectionString))
        {
            return;
        }

        await SchemaLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand(
                """
                CREATE SCHEMA IF NOT EXISTS veylora;

                CREATE TABLE IF NOT EXISTS veylora.security_log (
                    id BIGSERIAL PRIMARY KEY,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    account_name TEXT,
                    character_name TEXT,
                    ip_address TEXT,
                    hwid TEXT,
                    category TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    details TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_veylora_security_log_char ON veylora.security_log (character_name, created_at DESC);
                CREATE INDEX IF NOT EXISTS ix_veylora_security_log_acc ON veylora.security_log (account_name, created_at DESC);

                CREATE TABLE IF NOT EXISTS veylora.hwid_ban (
                    hwid TEXT PRIMARY KEY,
                    account_name TEXT,
                    reason TEXT NOT NULL,
                    banned_by TEXT NOT NULL,
                    banned_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE TABLE IF NOT EXISTS veylora.account_hwid (
                    account_name TEXT NOT NULL,
                    hwid TEXT NOT NULL,
                    last_ip TEXT,
                    first_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    last_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    login_count INT NOT NULL DEFAULT 1,
                    PRIMARY KEY (account_name, hwid)
                );

                CREATE TABLE IF NOT EXISTS veylora.account_ban (
                    account_name TEXT PRIMARY KEY,
                    until_utc TIMESTAMPTZ NULL,
                    reason TEXT NOT NULL,
                    banned_by TEXT NOT NULL,
                    banned_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE TABLE IF NOT EXISTS veylora.zen_snapshot (
                    entity_id UUID PRIMARY KEY,
                    entity_kind TEXT NOT NULL,
                    entity_name TEXT NOT NULL,
                    account_name TEXT,
                    money BIGINT NOT NULL,
                    sampled_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );
                """,
                conn);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _schemaEnsured = true;
        }
        finally
        {
            SchemaLock.Release();
        }
    }

    private static async Task LogSecurityEventAsync(
        string? accountName,
        string? charName,
        string? ip,
        string? hwid,
        string category,
        string severity,
        string details)
    {
        await using var conn = await OpenAsync(CancellationToken.None).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.security_log (account_name, character_name, ip_address, hwid, category, severity, details)
            VALUES (@acc, @chr, @ip, @hwid, @cat, @sev, @det);
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", (object?)accountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("chr", (object?)charName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("hwid", (object?)hwid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("cat", category);
        cmd.Parameters.AddWithValue("sev", severity);
        cmd.Parameters.AddWithValue("det", details);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<bool> IsHwidBannedAsync(string hwid, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM veylora.hwid_ban WHERE hwid = @hwid LIMIT 1;",
            conn);
        cmd.Parameters.AddWithValue("hwid", hwid);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static async Task RecordAccountHwidAsync(string accountName, string hwid, string? ip, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.account_hwid (account_name, hwid, last_ip, first_seen, last_seen, login_count)
            VALUES (@acc, @hwid, @ip, NOW(), NOW(), 1)
            ON CONFLICT (account_name, hwid)
            DO UPDATE SET last_ip = EXCLUDED.last_ip, last_seen = NOW(), login_count = veylora.account_hwid.login_count + 1;
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", accountName);
        cmd.Parameters.AddWithValue("hwid", hwid);
        cmd.Parameters.AddWithValue("ip", (object?)ip ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task BanHwidAsync(string hwid, string? accountName, string reason, string bannedBy, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.hwid_ban (hwid, account_name, reason, banned_by, banned_at)
            VALUES (@hwid, @acc, @reason, @by, NOW())
            ON CONFLICT (hwid)
            DO UPDATE SET account_name = COALESCE(EXCLUDED.account_name, veylora.hwid_ban.account_name),
                          reason = EXCLUDED.reason,
                          banned_by = EXCLUDED.banned_by,
                          banned_at = NOW();
            """,
            conn);
        cmd.Parameters.AddWithValue("hwid", hwid);
        cmd.Parameters.AddWithValue("acc", (object?)accountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("by", bannedBy);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> UnbanHwidAsync(string hwid, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand(
            "DELETE FROM veylora.hwid_ban WHERE hwid = @hwid;",
            conn);
        cmd.Parameters.AddWithValue("hwid", hwid);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private static async Task<(string? AccountName, string? Hwid)?> LookupCharacterHwidAsync(string charName, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return null;
        }

        await using (var cmd = new NpgsqlCommand(
            """
            SELECT a."LoginName", ah.hwid
            FROM data."Character" c
            INNER JOIN data."Account" a ON c."AccountId" = a."Id"
            INNER JOIN veylora.account_hwid ah ON LOWER(ah.account_name) = LOWER(a."LoginName")
            WHERE LOWER(c."Name") = LOWER(@name)
            ORDER BY ah.last_seen DESC
            LIMIT 1;
            """,
            conn))
        {
            cmd.Parameters.AddWithValue("name", charName);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return (reader.GetString(0), reader.GetString(1));
            }
        }

        await using (var fallback = new NpgsqlCommand(
            """
            SELECT account_name, hwid
            FROM veylora.security_log
            WHERE LOWER(character_name) = LOWER(@name) AND hwid IS NOT NULL
            ORDER BY created_at DESC
            LIMIT 1;
            """,
            conn))
        {
            fallback.Parameters.AddWithValue("name", charName);
            await using var reader = await fallback.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var acc = await reader.IsDBNullAsync(0, ct).ConfigureAwait(false) ? null : reader.GetString(0);
                var hwid = reader.GetString(1);
                return (acc, hwid);
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> ReadSecurityLogsAsync(string charName, int limit, CancellationToken ct)
    {
        var result = new List<string>();
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return result;
        }

        var clamped = Math.Clamp(limit, 1, 20);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT created_at, severity, category, details
            FROM veylora.security_log
            WHERE LOWER(character_name) = LOWER(@name)
            ORDER BY created_at DESC
            LIMIT @lim;
            """,
            conn);
        cmd.Parameters.AddWithValue("name", charName);
        cmd.Parameters.AddWithValue("lim", clamped);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var ts = reader.GetDateTime(0).ToUniversalTime().ToString("MM-dd HH:mm");
            var sev = reader.GetString(1);
            var cat = reader.GetString(2);
            var det = reader.GetString(3);
            if (det.Length > 75)
            {
                det = det[..75];
            }

            result.Add($"[{ts}] {sev}/{cat}: {det}");
        }

        return result;
    }

    private static async Task BanAccountAsync(string loginName, DateTime? untilUtc, string reason, string bannedBy, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.account_ban (account_name, until_utc, reason, banned_by, banned_at)
            VALUES (@acc, @until, @reason, @by, NOW())
            ON CONFLICT (account_name)
            DO UPDATE SET until_utc = EXCLUDED.until_utc,
                          reason = EXCLUDED.reason,
                          banned_by = EXCLUDED.banned_by,
                          banned_at = NOW();
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", loginName);
        cmd.Parameters.AddWithValue("until", untilUtc is { } u ? (object)u.ToUniversalTime() : DBNull.Value);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("by", bannedBy);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> UnbanAccountAsync(string loginName, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand(
            "DELETE FROM veylora.account_ban WHERE LOWER(account_name) = LOWER(@acc);",
            conn);
        cmd.Parameters.AddWithValue("acc", loginName);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private static async Task<DateTime?> GetAccountBanAsync(string loginName, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return null;
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT until_utc
            FROM veylora.account_ban
            WHERE LOWER(account_name) = LOWER(@acc)
              AND (until_utc IS NULL OR until_utc > NOW())
            LIMIT 1;
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", loginName);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return await reader.IsDBNullAsync(0, ct).ConfigureAwait(false)
            ? DateTime.MaxValue
            : DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
    }
}
