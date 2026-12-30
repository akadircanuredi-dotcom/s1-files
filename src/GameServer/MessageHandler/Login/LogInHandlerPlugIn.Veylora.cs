// <copyright file="LogInHandlerPlugIn.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.MessageHandler.Login;

using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.Views.Login;
using MUnique.OpenMU.GameServer.RemoteView;

/// <summary>
/// VeyloraGuard HWID, client serial, account ban, and nonce handshake helpers for <see cref="LogInHandlerPlugIn"/>.
/// </summary>
public partial class LogInHandlerPlugIn
{
    private static async ValueTask<(bool Allowed, string? ParsedHwid)> ValidateVeyloraClientSerialAsync(Player player, byte[] serial)
    {
        if (VeyloraGuardService.TryParseClientSerial(serial, out var hwidHex, out var rawHwidBytes))
        {
            var guardState = VeyloraGuardService.GetState(player);
            lock (guardState.SyncLock)
            {
                guardState.Hwid = hwidHex;
                guardState.RawHwidBytes = rawHwidBytes;
                guardState.HasValidClientSerial = true;
            }

            if (await VeyloraGuardService.IsHwidBannedAsync(hwidHex).ConfigureAwait(false))
            {
                VeyloraGuardService.LogSecurityEvent(player, "HWID_BAN", "HIGH", $"Banned HWID {hwidHex} attempted login.");
                await player.InvokeViewPlugInAsync<IShowLoginResultPlugIn>(p => p.ShowLoginResultAsync(LoginResult.AccountBlocked)).ConfigureAwait(false);
                return (false, hwidHex);
            }

            // [VEYLORA-CUSTOM START: Enforce strict 2-account HWID/IP limit (incl. /offlevel) with username in HandleLoginAsync (#69)]
            return (true, hwidHex);
            // [VEYLORA-CUSTOM END]
        }

        VeyloraGuardService.LogSecurityEvent(player, "CLIENT_SERIAL_MISSING", "WARN", "Login packet lacked a valid VeyloraGuard client serial.");
        if (VeyloraGuardService.EnforceClientGuard)
        {
            await player.InvokeViewPlugInAsync<IShowLoginResultPlugIn>(p => p.ShowLoginResultAsync(LoginResult.WrongVersion)).ConfigureAwait(false);
            return (false, null);
        }

        return (true, null);
    }

    // [VEYLORA-CUSTOM START: Enforce max 2 distinct accounts per HWID/IP including /offlevel (#69)]
    private static async ValueTask<bool> IsVeyloraMultiAccountLimitExceededAsync(Player player, string username, string? parsedHwid)
    {
        var ip = (player as IHasIpAddress)?.IpAddress;
        var activeCount = VeyloraGuardService.CountDistinctAccountsByHwidOrIp(player.GameContext, parsedHwid, ip, username, player);
        if (activeCount >= VeyloraGuardService.MaxClientsPerHwid)
        {
            VeyloraGuardService.LogSecurityEvent(
                player,
                "MULTI_ACC_LIMIT",
                "WARN",
                $"Account {username} blocked: {activeCount}/{VeyloraGuardService.MaxClientsPerHwid} accounts active on HWID={parsedHwid ?? "null"} IP={ip ?? "null"} (incl. /offlevel).");
            await player.InvokeViewPlugInAsync<IShowLoginResultPlugIn>(p => p.ShowLoginResultAsync(LoginResult.ServerIsFull)).ConfigureAwait(false);
            return true;
        }

        return false;
    }
    // [VEYLORA-CUSTOM END]

    private static async ValueTask<bool> IsVeyloraAccountBannedAsync(Player player, string username)
    {
        var banUntil = await VeyloraPunishmentService.GetAccountBanAsync(username).ConfigureAwait(false);
        if (banUntil is { } until)
        {
            VeyloraGuardService.LogSecurityEvent(player, "ACCOUNT_BAN", "HIGH", $"Banned account {username} attempted login (until={until:u}).");
            var result = until == DateTime.MaxValue ? LoginResult.AccountBlocked : LoginResult.TemporaryBlocked;
            await player.InvokeViewPlugInAsync<IShowLoginResultPlugIn>(p => p.ShowLoginResultAsync(result)).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static async ValueTask OnVeyloraLoginCompletedAsync(Player player, string? parsedHwid)
    {
        if (player.Account is not { } account)
        {
            return;
        }

        VeyloraGuardService.Track(player);
        var ip = (player as IHasIpAddress)?.IpAddress;
        if (!string.IsNullOrEmpty(parsedHwid))
        {
            await VeyloraGuardService.CheckNewDeviceLoginAsync(player, account.LoginName, parsedHwid, null, ip).ConfigureAwait(false);
            await VeyloraGuardService.RecordAccountHwidAsync(account.LoginName, parsedHwid, ip).ConfigureAwait(false);
        }

        if (player is RemotePlayer remote && remote.Connection is { Connected: true })
        {
            await remote.SendVeyloraGuardNonceAsync().ConfigureAwait(false);
        }
    }
}
