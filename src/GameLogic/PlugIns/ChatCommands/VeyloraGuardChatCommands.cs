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
