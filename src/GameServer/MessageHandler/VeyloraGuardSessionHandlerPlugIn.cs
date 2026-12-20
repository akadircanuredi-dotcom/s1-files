// <copyright file="VeyloraGuardSessionHandlerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.MessageHandler;

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles authenticated VeyloraGuard HMAC-SHA256 heartbeat packets (<c>0xFA 0x02</c>).
/// </summary>
[PlugIn]
[Display(Name = "VeyloraGuard Session Handler", Description = "Validates HMAC-SHA256 session heartbeats and client integrity digests (0xFA 0x02).")]
[Guid("6C9D8B2A-1F47-4B8A-9C31-0E2D4F6A8B13")]
internal sealed class VeyloraGuardSessionHandlerPlugIn : IPacketHandlerPlugIn
{
    /// <inheritdoc/>
    /// <remarks>
    /// Uses C1 framing on the wire; authenticity and replay protection come from HMAC-SHA256 over the per-session nonce.
    /// </remarks>
    public bool IsEncryptionExpected => false;

    /// <inheritdoc/>
    public byte Key => VeyloraGuardCrypto.PacketCode;

    /// <inheritdoc/>
    public async ValueTask HandlePacketAsync(Player player, Memory<byte> packet)
    {
        if (packet.Length < 4 || packet.Span[3] != VeyloraGuardCrypto.HeartbeatSubCode)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Invalid guard packet (len={packet.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Repeated invalid guard packets.").ConfigureAwait(false);
                await player.DisconnectAsync().ConfigureAwait(false);
            }

            return;
        }

        if (packet.Length < VeyloraGuardCrypto.HeartbeatPacketLength)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Short guard heartbeat packet (len={packet.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Repeated short guard heartbeat packets.").ConfigureAwait(false);
                await player.DisconnectAsync().ConfigureAwait(false);
            }

            return;
        }

        var result = VeyloraGuardService.VerifySecureHeartbeat(player, packet.Span[4..], DateTime.UtcNow);
        switch (result)
        {
            case VeyloraGuardService.SecureHeartbeatResult.Ok:
            case VeyloraGuardService.SecureHeartbeatResult.Ignored:
                break;

            case VeyloraGuardService.SecureHeartbeatResult.Malformed:
                if (VeyloraGuardService.RecordMalformedPacket(player, "Malformed secure heartbeat payload."))
                {
                    await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Malformed secure heartbeat payload.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SecureHeartbeatResult.ForgedMac:
                await VeyloraPunishmentService.ReportAsync(player, "FORGED_HMAC", "Secure heartbeat HMAC verification failed.").ConfigureAwait(false);
                if (VeyloraGuardService.EnforceClientGuard)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SecureHeartbeatResult.Replay:
                await VeyloraPunishmentService.ReportAsync(player, "HEARTBEAT_FAIL", "Replayed or non-increasing secure heartbeat counter.").ConfigureAwait(false);
                if (VeyloraGuardService.EnforceClientGuard)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SecureHeartbeatResult.TooFast:
                await VeyloraPunishmentService.ReportAsync(player, "HEARTBEAT_FAIL", "Secure heartbeats arrived faster than allowed window.").ConfigureAwait(false);
                if (VeyloraGuardService.EnforceClientGuard)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SecureHeartbeatResult.FileMismatch:
                {
                    var digestHex = Convert.ToHexString(packet.Span.Slice(9, VeyloraGuardCrypto.DigestLength));
                    await VeyloraPunishmentService.ReportAsync(player, "FILE_INTEGRITY", $"Client digest mismatch or FilesOk=false (digest={digestHex}).").ConfigureAwait(false);
                    if (VeyloraGuardService.EnforceClientGuard)
                    {
                        await player.DisconnectAsync().ConfigureAwait(false);
                    }

                    break;
                }

            case VeyloraGuardService.SecureHeartbeatResult.ClientDetection:
                {
                    var flags = packet.Span[8];
                    await VeyloraPunishmentService.ReportAsync(player, "CLIENT_DETECTION", $"Client integrity flags reported (flags=0x{flags:X2}).").ConfigureAwait(false);
                    if (VeyloraGuardService.EnforceClientGuard)
                    {
                        await player.DisconnectAsync().ConfigureAwait(false);
                    }

                    break;
                }
        }
    }
}
