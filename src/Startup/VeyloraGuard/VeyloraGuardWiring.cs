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
        VeyloraPacketCryptoConfig.SetKeyProvider(() => VeyloraGuardCrypto.Keys);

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
        VeyloraGuardService.FuzzyHwidBanChecker = IsFuzzyHwidBannedAsync;
        VeyloraGuardService.HwidSignalsRecorder = RecordHwidSignalsAsync;
        VeyloraGuardService.HwidBannerWithSignals = BanHwidWithSignalsAsync;
        VeyloraGuardService.LaunchTokenConsumer = ConsumeLaunchTokenAsync;
        VeyloraGuardService.LaunchTicketHwidConsumer = ConsumeLaunchTicketHwidAsync;
        VeyloraGuardService.NewDeviceChecker = CheckNewDeviceAsync;

        VeyloraPunishmentService.AccountBanner = BanAccountAsync;
        VeyloraPunishmentService.AccountUnbanner = UnbanAccountAsync;
        VeyloraPunishmentService.AccountBanChecker = GetAccountBanAsync;
        VeyloraPunishmentService.BanQueueEnqueuer = EnqueueBanAsync;
        VeyloraPunishmentService.BanQueueDueReader = ReadDueBansAsync;
        VeyloraPunishmentService.BanQueueExecutedMarker = MarkBanExecutedAsync;
        VeyloraPunishmentService.BanQueuePendingCounter = CountPendingBansAsync;
        VeyloraPunishmentService.OnlinePlayerKicker = VeyloraGuardService.DisconnectMatchingPlayersAsync;
        VeyloraPunishmentService.EnsureWaveSchedulerStarted();
        VeyloraSignatureService.Initialize();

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
                ALTER TABLE veylora.hwid_ban ADD COLUMN IF NOT EXISTS s0 TEXT;
                ALTER TABLE veylora.hwid_ban ADD COLUMN IF NOT EXISTS s1 TEXT;
                ALTER TABLE veylora.hwid_ban ADD COLUMN IF NOT EXISTS s2 TEXT;
                ALTER TABLE veylora.hwid_ban ADD COLUMN IF NOT EXISTS s3 TEXT;
                ALTER TABLE veylora.hwid_ban ADD COLUMN IF NOT EXISTS s4 TEXT;

                CREATE TABLE IF NOT EXISTS veylora.account_hwid (
                    account_name TEXT NOT NULL,
                    hwid TEXT NOT NULL,
                    last_ip TEXT,
                    first_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    last_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    login_count INT NOT NULL DEFAULT 1,
                    PRIMARY KEY (account_name, hwid)
                );

                CREATE TABLE IF NOT EXISTS veylora.hwid_signals (
                    account_name TEXT NOT NULL,
                    hwid TEXT NOT NULL,
                    s0 TEXT,
                    s1 TEXT,
                    s2 TEXT,
                    s3 TEXT,
                    s4 TEXT,
                    present_mask SMALLINT NOT NULL DEFAULT 0,
                    spoof_mask SMALLINT NOT NULL DEFAULT 0,
                    is_vm BOOLEAN NOT NULL DEFAULT FALSE,
                    ip_prefix TEXT,
                    first_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    last_seen TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    PRIMARY KEY (account_name, hwid)
                );

                CREATE TABLE IF NOT EXISTS veylora.used_launch_tokens (
                    token_hash TEXT PRIMARY KEY,
                    account_name TEXT,
                    hwid TEXT,
                    used_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    expires_at TIMESTAMPTZ NOT NULL
                );
                ALTER TABLE veylora.used_launch_tokens ADD COLUMN IF NOT EXISTS hwid TEXT;

                CREATE TABLE IF NOT EXISTS veylora.ban_queue (
                    id BIGSERIAL PRIMARY KEY,
                    account_name TEXT,
                    hwid TEXT,
                    s0 TEXT,
                    s1 TEXT,
                    s2 TEXT,
                    s3 TEXT,
                    s4 TEXT,
                    is_permanent BOOLEAN NOT NULL,
                    duration_hours DOUBLE PRECISION,
                    reason TEXT NOT NULL,
                    category TEXT NOT NULL,
                    queued_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    execute_after TIMESTAMPTZ NOT NULL,
                    executed_at TIMESTAMPTZ NULL
                );
                CREATE INDEX IF NOT EXISTS ix_veylora_ban_queue_due ON veylora.ban_queue (execute_after) WHERE executed_at IS NULL;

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

    private static async Task<bool> IsFuzzyHwidBannedAsync(string?[] signals, CancellationToken ct)
    {
        if (signals.Length == 0 || Array.TrueForAll(signals, string.IsNullOrEmpty))
        {
            return false;
        }

        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT s0, s1, s2, s3, s4
            FROM veylora.hwid_ban
            WHERE s0 IS NOT NULL OR s1 IS NOT NULL OR s2 IS NOT NULL OR s3 IS NOT NULL OR s4 IS NOT NULL;
            """,
            conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var candidate = new string?[VeyloraGuardCrypto.SignalCount];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
            {
                candidate[i] = await reader.IsDBNullAsync(i, ct).ConfigureAwait(false) ? null : reader.GetString(i);
            }

            if (VeyloraGuardService.IsFuzzyHwidMatch(signals, candidate, 3))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task RecordHwidSignalsAsync(string accountName, string hwid, VeyloraGuardService.HwidSignalSet set, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.hwid_signals (account_name, hwid, s0, s1, s2, s3, s4, present_mask, spoof_mask, is_vm, ip_prefix, first_seen, last_seen)
            VALUES (@acc, @hwid, @s0, @s1, @s2, @s3, @s4, @pm, @sm, @vm, @pfx, NOW(), NOW())
            ON CONFLICT (account_name, hwid)
            DO UPDATE SET s0 = COALESCE(EXCLUDED.s0, veylora.hwid_signals.s0),
                          s1 = COALESCE(EXCLUDED.s1, veylora.hwid_signals.s1),
                          s2 = COALESCE(EXCLUDED.s2, veylora.hwid_signals.s2),
                          s3 = COALESCE(EXCLUDED.s3, veylora.hwid_signals.s3),
                          s4 = COALESCE(EXCLUDED.s4, veylora.hwid_signals.s4),
                          present_mask = EXCLUDED.present_mask,
                          spoof_mask = EXCLUDED.spoof_mask,
                          is_vm = EXCLUDED.is_vm,
                          ip_prefix = COALESCE(EXCLUDED.ip_prefix, veylora.hwid_signals.ip_prefix),
                          last_seen = NOW();
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", accountName);
        cmd.Parameters.AddWithValue("hwid", hwid);
        for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
        {
            var val = i < set.Signals.Length ? set.Signals[i] : null;
            cmd.Parameters.AddWithValue($"s{i}", (object?)val ?? DBNull.Value);
        }

        cmd.Parameters.AddWithValue("pm", (short)set.PresentMask);
        cmd.Parameters.AddWithValue("sm", (short)set.SpoofMask);
        cmd.Parameters.AddWithValue("vm", set.IsVm);
        cmd.Parameters.AddWithValue("pfx", (object?)set.IpPrefix ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task BanHwidWithSignalsAsync(string hwid, string?[]? signals, string? accountName, string reason, string bannedBy, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.hwid_ban (hwid, account_name, reason, banned_by, banned_at, s0, s1, s2, s3, s4)
            VALUES (@hwid, @acc, @reason, @by, NOW(), @s0, @s1, @s2, @s3, @s4)
            ON CONFLICT (hwid)
            DO UPDATE SET account_name = COALESCE(EXCLUDED.account_name, veylora.hwid_ban.account_name),
                          reason = EXCLUDED.reason,
                          banned_by = EXCLUDED.banned_by,
                          banned_at = NOW(),
                          s0 = COALESCE(EXCLUDED.s0, veylora.hwid_ban.s0),
                          s1 = COALESCE(EXCLUDED.s1, veylora.hwid_ban.s1),
                          s2 = COALESCE(EXCLUDED.s2, veylora.hwid_ban.s2),
                          s3 = COALESCE(EXCLUDED.s3, veylora.hwid_ban.s3),
                          s4 = COALESCE(EXCLUDED.s4, veylora.hwid_ban.s4);
            """,
            conn);
        cmd.Parameters.AddWithValue("hwid", hwid);
        cmd.Parameters.AddWithValue("acc", (object?)accountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("by", bannedBy);
        for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
        {
            var val = signals is not null && i < signals.Length ? signals[i] : null;
            cmd.Parameters.AddWithValue($"s{i}", (object?)val ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ConsumeLaunchTokenAsync(string tokenHashHex, string? accountName, DateTime nowUtc, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return true;
        }

        await using (var cleanup = new NpgsqlCommand("DELETE FROM veylora.used_launch_tokens WHERE expires_at < NOW();", conn))
        {
            await cleanup.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.used_launch_tokens (token_hash, account_name, used_at, expires_at)
            VALUES (@hash, @acc, NOW(), @exp)
            ON CONFLICT (token_hash) DO NOTHING;
            """,
            conn);
        cmd.Parameters.AddWithValue("hash", tokenHashHex);
        cmd.Parameters.AddWithValue("acc", (object?)accountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("exp", nowUtc.AddHours(24).ToUniversalTime());
        var inserted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        if (inserted)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(accountName))
        {
            return false;
        }

        await using var checkCmd = new NpgsqlCommand(
            "SELECT account_name FROM veylora.used_launch_tokens WHERE token_hash = @hash AND expires_at >= NOW();",
            conn);
        checkCmd.Parameters.AddWithValue("hash", tokenHashHex);
        var existingAcc = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return !string.IsNullOrWhiteSpace(existingAcc)
            && string.Equals(existingAcc, accountName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> ConsumeLaunchTicketHwidAsync(string ticketIdHex, string? hwidHex, string? accountName, DateTime nowUtc, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return true;
        }

        await using (var cleanup = new NpgsqlCommand("DELETE FROM veylora.used_launch_tokens WHERE expires_at < NOW();", conn))
        {
            await cleanup.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.used_launch_tokens (token_hash, account_name, hwid, used_at, expires_at)
            VALUES (@hash, @acc, @hwid, NOW(), @exp)
            ON CONFLICT (token_hash) DO NOTHING;
            """,
            conn);
        cmd.Parameters.AddWithValue("hash", ticketIdHex);
        cmd.Parameters.AddWithValue("acc", (object?)accountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("hwid", (object?)hwidHex ?? DBNull.Value);
        cmd.Parameters.AddWithValue("exp", nowUtc.AddHours(24).ToUniversalTime());
        var inserted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        if (inserted)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(hwidHex))
        {
            return false;
        }

        await using var checkCmd = new NpgsqlCommand(
            "SELECT hwid FROM veylora.used_launch_tokens WHERE token_hash = @hash AND expires_at >= NOW();",
            conn);
        checkCmd.Parameters.AddWithValue("hash", ticketIdHex);
        var existingHwid = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return !string.IsNullOrWhiteSpace(existingHwid)
            && string.Equals(existingHwid, hwidHex, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(bool IsNewHwid, bool IsNewIpPrefix, bool HasHistory)> CheckNewDeviceAsync(string accountName, string? hwid, string?[]? signals, string? ipPrefix, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return (false, false, false);
        }

        bool hasHistory = false;
        bool matchedHwid = string.IsNullOrEmpty(hwid);
        bool matchedPrefix = string.IsNullOrEmpty(ipPrefix);

        await using (var sigCmd = new NpgsqlCommand(
            """
            SELECT hwid, s0, s1, s2, s3, s4, ip_prefix
            FROM veylora.hwid_signals
            WHERE LOWER(account_name) = LOWER(@acc);
            """,
            conn))
        {
            sigCmd.Parameters.AddWithValue("acc", accountName);
            await using var reader = await sigCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var existing = new string?[VeyloraGuardCrypto.SignalCount];
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                hasHistory = true;
                var rowHwid = reader.GetString(0);
                for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
                {
                    existing[i] = await reader.IsDBNullAsync(i + 1, ct).ConfigureAwait(false) ? null : reader.GetString(i + 1);
                }

                var rowPrefix = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetString(6);
                if (!matchedHwid)
                {
                    if ((signals is not null && VeyloraGuardService.IsFuzzyHwidMatch(signals, existing, 3))
                        || (!string.IsNullOrEmpty(hwid) && string.Equals(hwid, rowHwid, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedHwid = true;
                    }
                }

                if (!matchedPrefix && !string.IsNullOrEmpty(rowPrefix)
                    && string.Equals(ipPrefix, rowPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    matchedPrefix = true;
                }
            }
        }

        if (!hasHistory)
        {
            await using var legacyCmd = new NpgsqlCommand(
                """
                SELECT hwid, last_ip
                FROM veylora.account_hwid
                WHERE LOWER(account_name) = LOWER(@acc);
                """,
                conn);
            legacyCmd.Parameters.AddWithValue("acc", accountName);
            await using var reader = await legacyCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                hasHistory = true;
                var rowHwid = reader.GetString(0);
                var rowIp = await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? null : reader.GetString(1);
                if (!matchedHwid && string.Equals(hwid, rowHwid, StringComparison.OrdinalIgnoreCase))
                {
                    matchedHwid = true;
                }

                if (!matchedPrefix && string.Equals(ipPrefix, VeyloraGuardService.ComputeIpPrefix(rowIp), StringComparison.OrdinalIgnoreCase))
                {
                    matchedPrefix = true;
                }
            }
        }

        return (!matchedHwid, !matchedPrefix, hasHistory);
    }

    private static async Task EnqueueBanAsync(VeyloraPunishmentService.QueuedBanEntry entry, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO veylora.ban_queue (account_name, hwid, s0, s1, s2, s3, s4, is_permanent, duration_hours, reason, category, queued_at, execute_after)
            VALUES (@acc, @hwid, @s0, @s1, @s2, @s3, @s4, @perm, @dur, @reason, @cat, NOW(), @after);
            """,
            conn);
        cmd.Parameters.AddWithValue("acc", (object?)entry.AccountName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("hwid", (object?)entry.Hwid ?? DBNull.Value);
        for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
        {
            var val = entry.Signals is not null && i < entry.Signals.Length ? entry.Signals[i] : null;
            cmd.Parameters.AddWithValue($"s{i}", (object?)val ?? DBNull.Value);
        }

        cmd.Parameters.AddWithValue("perm", entry.IsPermanent);
        cmd.Parameters.AddWithValue("dur", entry.DurationHours is { } d ? (object)d : DBNull.Value);
        cmd.Parameters.AddWithValue("reason", entry.Reason);
        cmd.Parameters.AddWithValue("cat", entry.Category);
        cmd.Parameters.AddWithValue("after", entry.ExecuteAfterUtc.ToUniversalTime());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<VeyloraPunishmentService.QueuedBanEntry>> ReadDueBansAsync(DateTime cutoffUtc, CancellationToken ct)
    {
        var list = new List<VeyloraPunishmentService.QueuedBanEntry>();
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return list;
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, account_name, hwid, s0, s1, s2, s3, s4, is_permanent, duration_hours, reason, category, execute_after
            FROM veylora.ban_queue
            WHERE executed_at IS NULL AND execute_after <= @cutoff
            ORDER BY execute_after ASC;
            """,
            conn);
        cmd.Parameters.AddWithValue("cutoff", cutoffUtc == DateTime.MaxValue ? DateTime.UtcNow.AddYears(100) : cutoffUtc.ToUniversalTime());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            var acc = await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? null : reader.GetString(1);
            var hwid = await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2);
            var signals = new string?[VeyloraGuardCrypto.SignalCount];
            for (int i = 0; i < VeyloraGuardCrypto.SignalCount; i++)
            {
                signals[i] = await reader.IsDBNullAsync(3 + i, ct).ConfigureAwait(false) ? null : reader.GetString(3 + i);
            }

            var isPerm = reader.GetBoolean(8);
            var dur = await reader.IsDBNullAsync(9, ct).ConfigureAwait(false) ? (double?)null : reader.GetDouble(9);
            var reason = reader.GetString(10);
            var category = reader.GetString(11);
            var executeAfter = DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc);
            list.Add(new VeyloraPunishmentService.QueuedBanEntry(id, acc, hwid, signals, isPerm, dur, reason, category, executeAfter));
        }

        return list;
    }

    private static async Task MarkBanExecutedAsync(long id, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return;
        }

        await using var cmd = new NpgsqlCommand("UPDATE veylora.ban_queue SET executed_at = NOW() WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> CountPendingBansAsync(CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        if (conn is null)
        {
            return 0;
        }

        await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM veylora.ban_queue WHERE executed_at IS NULL;", conn);
        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar);
    }
}
