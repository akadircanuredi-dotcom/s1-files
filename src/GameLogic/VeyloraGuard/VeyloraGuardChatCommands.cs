// <copyright file="VeyloraGuardChatCommands.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// GM chat command to ban a player's HWID and disconnect them: <c>/banhwid &lt;charName&gt; [reason]</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E10")]
[PlugIn]
[Display(Name = "Veylora HWID Ban Command", Description = "Bans the HWID of a character and disconnects them.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraBanHwidChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/banhwid";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync("Kullanim: /banhwid <karakterAdi> [sebep]").ConfigureAwait(false);
            return;
        }

        var targetName = parts[1].Trim();
        var reason = parts.Length >= 3 ? parts[2].Trim() : "GM HWID Ban";

        Player? onlineTarget = null;
        if (player.GameContext is IGameServerContext serverContext)
        {
            await serverContext.ForEachPlayerAsync(p =>
            {
                if (p.SelectedCharacter?.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase) == true)
                {
                    onlineTarget = p;
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        string? hwid = null;
        string? accountName = onlineTarget?.Account?.LoginName;
        if (onlineTarget is not null)
        {
            var st = VeyloraGuardService.GetState(onlineTarget);
            lock (st.SyncLock)
            {
                hwid = st.Hwid;
            }
        }

        if (string.IsNullOrWhiteSpace(hwid) && VeyloraGuardService.CharacterHwidLookup is { } lookup)
        {
            var res = await lookup(targetName, default).ConfigureAwait(false);
            if (res is { } found)
            {
                accountName ??= found.AccountName;
                hwid = found.Hwid;
            }
        }

        if (string.IsNullOrWhiteSpace(hwid))
        {
            await player.ShowBlueMessageAsync($"[VeyloraGuard] '{targetName}' icin HWID kaydi bulunamadi.").ConfigureAwait(false);
            return;
        }

        await VeyloraGuardService.BanHwidAsync(hwid, accountName, reason, player.SelectedCharacter?.Name ?? "GM").ConfigureAwait(false);
        VeyloraGuardService.LogSecurityEvent(onlineTarget ?? player, "HWID_BAN", "CRITICAL", $"HWID {hwid} banned by {player.Name}. Reason: {reason}");

        if (onlineTarget is not null)
        {
            if (onlineTarget.Account is { } acc)
            {
                acc.State = AccountState.Banned;
                await onlineTarget.SaveProgressAsync().ConfigureAwait(false);
            }

            await onlineTarget.DisconnectAsync().ConfigureAwait(false);
        }

        await player.ShowBlueMessageAsync($"[VeyloraGuard] {targetName} ({hwid}) HWID banlandi.").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to remove an HWID ban: <c>/unbanhwid &lt;hwid&gt;</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E11")]
[PlugIn]
[Display(Name = "Veylora HWID Unban Command", Description = "Removes an HWID ban.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraUnbanHwidChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/unbanhwid";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync("Kullanim: /unbanhwid <HWID>").ConfigureAwait(false);
            return;
        }

        var hwid = parts[1].Trim().ToUpperInvariant();
        var removed = await VeyloraGuardService.UnbanHwidAsync(hwid).ConfigureAwait(false);
        await player.ShowBlueMessageAsync(removed
            ? $"[VeyloraGuard] HWID bani kaldirildi: {hwid}"
            : $"[VeyloraGuard] HWID ban listesinde bulunamadi: {hwid}").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to inspect or toggle strict client guard enforcement: <c>/guard [status|enforce on|enforce off]</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E12")]
[PlugIn]
[Display(Name = "Veylora Guard Control Command", Description = "Shows VeyloraGuard status or toggles strict client enforcement.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraGuardControlChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/guard";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var arg = command.Length > Command.Length ? command[Command.Length..].Trim().ToLowerInvariant() : "status";
        if (arg == "enforce on")
        {
            VeyloraGuardService.EnforceClientGuard = true;
            await player.ShowBlueMessageAsync("[VeyloraGuard] Siki Client & Heartbeat koruma ACILDI (EnforceClientGuard = true).").ConfigureAwait(false);
            return;
        }

        if (arg == "enforce off")
        {
            VeyloraGuardService.EnforceClientGuard = false;
            await player.ShowBlueMessageAsync("[VeyloraGuard] Siki Client & Heartbeat koruma KAPATILDI (yalnizca log modu).").ConfigureAwait(false);
            return;
        }

        await player.ShowBlueMessageAsync($"[VeyloraGuard] EnforceClientGuard={VeyloraGuardService.EnforceClientGuard}, MaxPerHWID={VeyloraGuardService.MaxClientsPerHwid}").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to show full VeyloraGuard status: <c>/guardstatus</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E13")]
[PlugIn]
[Display(Name = "Veylora Guard Status Command", Description = "Shows VeyloraGuard runtime, crypto, punishment, and network stats.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraGuardStatusChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/guardstatus";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var connStats = VeyloraGuardService.ConnectionStatsProvider?.Invoke() ?? "n/a";
        var pendingWave = await VeyloraPunishmentService.GetPendingBanWaveCountAsync().ConfigureAwait(false);
        await player.ShowBlueMessageAsync(
            $"[VeyloraGuard] Enforce={VeyloraGuardService.EnforceClientGuard}, Bans={VeyloraPunishmentService.EnforceBans}, Crypto={MUnique.OpenMU.Network.VeyloraPacketCryptoConfig.Mode}, Keys={VeyloraGuardCrypto.Keys.Count}, ReqToken={VeyloraGuardService.RequireLaunchToken}, WaveQ={pendingWave}").ConfigureAwait(false);
        await player.ShowBlueMessageAsync($"[VeyloraGuard Net] {connStats}").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to inspect recent security logs for a character: <c>/guardlog &lt;charName&gt;</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E14")]
[PlugIn]
[Display(Name = "Veylora Guard Log Command", Description = "Shows recent VeyloraGuard security log entries for a character.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraGuardLogChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/guardlog";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync("Kullanim: /guardlog <karakterAdi>").ConfigureAwait(false);
            return;
        }

        if (VeyloraGuardService.SecurityLogReader is not { } reader)
        {
            await player.ShowBlueMessageAsync("[VeyloraGuard] SecurityLogReader yapilandirilmamis.").ConfigureAwait(false);
            return;
        }

        var charName = parts[1].Trim();
        var entries = await reader(charName, 8, default).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            await player.ShowBlueMessageAsync($"[VeyloraGuard] '{charName}' icin guvenlik kaydi yok.").ConfigureAwait(false);
            return;
        }

        foreach (var line in entries)
        {
            await player.ShowBlueMessageAsync(line).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// GM chat command to temporarily ban an account: <c>/tempban &lt;accountOrChar&gt; &lt;hours&gt; [reason]</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E15")]
[PlugIn]
[Display(Name = "Veylora Temp Ban Command", Description = "Temporarily bans an account for the specified number of hours.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraTempBanChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/tempban";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours) || hours <= 0)
        {
            await player.ShowBlueMessageAsync("Kullanim: /tempban <hesapVeyaKarakter> <saat> [sebep]").ConfigureAwait(false);
            return;
        }

        var target = parts[1].Trim();
        var reason = parts.Length >= 4 ? parts[3].Trim() : "GM Temp Ban";
        var accountName = target;
        Player? onlineTarget = null;

        if (player.GameContext is IGameServerContext serverContext)
        {
            await serverContext.ForEachPlayerAsync(p =>
            {
                if (p.SelectedCharacter?.Name.Equals(target, StringComparison.OrdinalIgnoreCase) == true
                    || p.Account?.LoginName.Equals(target, StringComparison.OrdinalIgnoreCase) == true)
                {
                    onlineTarget = p;
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        if (onlineTarget?.Account is { } acc)
        {
            accountName = acc.LoginName;
        }

        var untilUtc = DateTime.UtcNow.AddHours(hours);
        await VeyloraPunishmentService.BanAccountAsync(accountName, untilUtc, reason, player.SelectedCharacter?.Name ?? "GM").ConfigureAwait(false);
        VeyloraGuardService.LogSecurityEvent(onlineTarget ?? player, "TEMP_BAN", "HIGH", $"Account {accountName} temp-banned until {untilUtc:u} by {player.Name}. Reason: {reason}");

        if (onlineTarget is not null)
        {
            await onlineTarget.DisconnectAsync().ConfigureAwait(false);
        }

        await player.ShowBlueMessageAsync($"[VeyloraGuard] {accountName} hesabi {hours:0.##} saat banlandi (bitis: {untilUtc:u}).").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to lift an account ban: <c>/unban &lt;account&gt;</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E16")]
[PlugIn]
[Display(Name = "Veylora Unban Command", Description = "Removes a temporary or permanent account ban and resets guard score.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraUnbanChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/unban";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await player.ShowBlueMessageAsync("Kullanim: /unban <hesapAdi>").ConfigureAwait(false);
            return;
        }

        var accountName = parts[1].Trim();
        var removed = await VeyloraPunishmentService.UnbanAccountAsync(accountName).ConfigureAwait(false);
        await player.ShowBlueMessageAsync(removed
            ? $"[VeyloraGuard] Hesap bani kaldirildi: {accountName}"
            : $"[VeyloraGuard] Hesap ban listesinde bulunamadi: {accountName}").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to inspect or execute the delayed ban wave queue: <c>/guardwave [status|flush]</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E17")]
[PlugIn]
[Display(Name = "Veylora Ban Wave Command", Description = "Shows delayed ban wave status or executes pending queued bans immediately.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraGuardWaveChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/guardwave";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var arg = command.Length > Command.Length ? command[Command.Length..].Trim().ToLowerInvariant() : "status";
        if (arg == "flush")
        {
            var count = await VeyloraPunishmentService.ExecutePendingBanWaveAsync(DateTime.UtcNow, ignoreSchedule: true).ConfigureAwait(false);
            VeyloraGuardService.LogGmAuditEvent(player, "GUARD_WAVE_FLUSH", $"Flushed {count} queued bans (EnforceBans={VeyloraPunishmentService.EnforceBans}).");
            await player.ShowBlueMessageAsync($"[VeyloraWave] {count} bekleyen ban islendi (EnforceBans={VeyloraPunishmentService.EnforceBans}).").ConfigureAwait(false);
            return;
        }

        var pending = await VeyloraPunishmentService.GetPendingBanWaveCountAsync().ConfigureAwait(false);
        var next = VeyloraPunishmentService.NextWaveUtc?.ToString("u") ?? "unset";
        await player.ShowBlueMessageAsync(
            $"[VeyloraWave] Enabled={VeyloraPunishmentService.BanWaveEnabled}, Range={VeyloraPunishmentService.BanWaveMinHours}-{VeyloraPunishmentService.BanWaveMaxHours}h, Pending={pending}, Next={next}").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to hot-reload the server-updatable cheat signature database: <c>/sigreload</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E18")]
[PlugIn]
[Display(Name = "Veylora Signature Reload Command", Description = "Hot-reloads the cheat signature database from disk.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraSigReloadChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/sigreload";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var ok = VeyloraSignatureService.Reload();
        var digestCount = VeyloraGuardCrypto.ReloadDigests();
        VeyloraGuardService.LogGmAuditEvent(player, "SIG_RELOAD", $"ok={ok} digests={digestCount} {VeyloraSignatureService.GetStatsSummary()}");
        await player.ShowBlueMessageAsync(ok
            ? $"[VeyloraSig] Reloaded (digests={digestCount}): {VeyloraSignatureService.GetStatsSummary()}"
            : $"[VeyloraSig] Reload FAILED ({VeyloraSignatureService.ConfiguredPath}), digests={digestCount}.").ConfigureAwait(false);
    }
}

/// <summary>
/// GM chat command to show cheat signature database statistics: <c>/sigstats</c>.
/// </summary>
[Guid("B8E2C1A4-5F30-4E19-9D82-6A1B2C3D4E19")]
[PlugIn]
[Display(Name = "Veylora Signature Stats Command", Description = "Shows version, entry counts, and match totals for the cheat signature database.")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraSigStatsChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/sigstats";

    /// <inheritdoc/>
    public string Key => Command;

    /// <inheritdoc/>
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc/>
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        await player.ShowBlueMessageAsync($"[VeyloraSig] {VeyloraSignatureService.GetStatsSummary()}").ConfigureAwait(false);
    }
}
