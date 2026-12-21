// <copyright file="VeyloraGuardChecksumHandlerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.MessageHandler;

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Network.Packets.ClientToServer;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles client heartbeat and integrity verification packets (0x03 ChecksumResponse).
/// </summary>
[PlugIn]
[Display(Name = "VeyloraGuard Heartbeat Handler", Description = "Validates periodic VeyloraGuard heartbeat and integrity tokens sent via ChecksumResponse (0x03).")]
[Guid("6C9D8B2A-1F47-4B8A-9C31-0E2D4F6A8B12")]
internal class VeyloraGuardChecksumHandlerPlugIn : IPacketHandlerPlugIn
{
    /// <inheritdoc/>
    public bool IsEncryptionExpected => true;

    /// <inheritdoc/>
    public byte Key => (byte)PacketType.Checksum;

    /// <inheritdoc/>
    public async ValueTask HandlePacketAsync(Player player, Memory<byte> packet)
    {
        if (packet.Length < ChecksumResponseRef.Length)
        {
            return;
        }

        ChecksumResponseRef message = packet.Span;
        if (!VeyloraGuardService.ValidateAndRecordHeartbeat(player, message.Checksum))
        {
            await VeyloraPunishmentService.ReportAsync(player, "HEARTBEAT_FAIL", $"Legacy heartbeat rejected (0x{message.Checksum:X8}).").ConfigureAwait(false);
            await player.DisconnectAsync().ConfigureAwait(false);
        }
    }
}
