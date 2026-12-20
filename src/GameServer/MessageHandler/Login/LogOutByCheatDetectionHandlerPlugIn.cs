// <copyright file="LogOutByCheatDetectionHandlerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.MessageHandler.Login;

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlayerActions;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.Views.Login;
using MUnique.OpenMU.Network.Packets.ClientToServer;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handler for logout by cheat packets.
/// </summary>
[PlugIn]
[Display(Name = nameof(PlugInResources.LogOutByCheatDetectionHandlerPlugIn_Name), Description = nameof(PlugInResources.LogOutByCheatDetectionHandlerPlugIn_Description), ResourceType = typeof(PlugInResources))]
[Guid("AE611B1E-3E3D-4189-B39C-79696D27BFBD")]
[BelongsToGroup(LogInOutGroup.GroupKey)]
public class LogOutByCheatDetectionHandlerPlugIn : ISubPacketHandlerPlugIn
{
    private readonly LogoutAction _logoutAction = new();

    /// <inheritdoc/>
    public bool IsEncryptionExpected => true;

    /// <inheritdoc/>
    public byte Key => LogOutByCheatDetection.SubCode;

    /// <inheritdoc/>
    public async ValueTask HandlePacketAsync(Player player, Memory<byte> packet)
    {
        byte reasonCode = 0;
        byte detectType = 0;
        if (packet.Length >= LogOutByCheatDetection.Length)
        {
            LogOutByCheatDetection msg = packet;
            detectType = msg.Type;
            reasonCode = msg.Param;
        }

        var reasonName = reasonCode switch
        {
            1 => "CheatToolDetected",
            2 => "DebuggerDetected",
            3 => "ClockSpeedHackDetected",
            4 => "FileIntegrityViolation",
            5 => "ApiHookDetected",
            6 => "InjectedModuleDetected",
            7 => "CodeTamperedDetected",
            _ => $"UnknownClientCheat({reasonCode})",
        };

        player.Logger.LogError("Logged out by detected cheat on client side. Player: {player}, Reason: {reason} (Type={type}, Param={param})", player, reasonName, detectType, reasonCode);
        await VeyloraPunishmentService.ReportAsync(player, "CLIENT_DETECTION", $"{reasonName} (type={detectType}, param={reasonCode})").ConfigureAwait(false);
        await this._logoutAction.LogoutAsync(player, LogoutType.CloseGame).ConfigureAwait(false);
    }
}