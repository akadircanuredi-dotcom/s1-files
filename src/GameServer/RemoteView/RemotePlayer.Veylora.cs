// <copyright file="RemotePlayer.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.RemoteView;

using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Network;

/// <summary>
/// VeyloraGuard security, packet crypto, rate-limiting, and economy locking hooks for <see cref="RemotePlayer"/>.
/// </summary>
public partial class RemotePlayer
{
    /// <summary>
    /// Begins a new VeyloraGuard cryptographic session and transmits the nonce packet (<c>C1 15 FA 01</c>).
    /// </summary>
    /// <returns>The task.</returns>
    internal async ValueTask SendVeyloraGuardNonceAsync()
    {
        if (this.Connection is not { Connected: true } connection)
        {
            return;
        }

        var nonce = VeyloraGuardService.BeginSecureSession(this);
        byte flags = VeyloraGuardCrypto.IsKeyConfigured ? (byte)0x01 : (byte)0x00;
        await connection.SendAsync(() =>
        {
            var span = connection.Output.GetSpan(VeyloraGuardCrypto.NoncePacketLength);
            span[0] = 0xC1;
            span[1] = VeyloraGuardCrypto.NoncePacketLength;
            span[2] = VeyloraGuardCrypto.PacketCode;
            span[3] = VeyloraGuardCrypto.NonceSubCode;
            nonce.CopyTo(span.Slice(4, VeyloraGuardCrypto.NonceLength));
            span[4 + VeyloraGuardCrypto.NonceLength] = flags;
            return VeyloraGuardCrypto.NoncePacketLength;
        }).ConfigureAwait(false);
    }

    private void AttachVeyloraCryptoHandler(IConnection? connection)
    {
        if (connection is Connection concrete && concrete.PacketCryptoSession is { } crypto)
        {
            crypto.SecurityViolation += this.OnPacketCryptoViolation;
        }
    }

    private void DetachVeyloraCryptoHandler(IConnection connection)
    {
        if (connection is Connection concrete && concrete.PacketCryptoSession is { } crypto)
        {
            crypto.SecurityViolation -= this.OnPacketCryptoViolation;
        }
    }

    private async ValueTask<bool> TryHandleVeyloraIncomingPacketAsync(Memory<byte> buffer)
    {
        if (buffer.Length < 3)
        {
            if (VeyloraGuardService.RecordMalformedPacket(this, $"Packet too short (len={buffer.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(this, "MALFORMED_PACKET", "Repeated short packets.").ConfigureAwait(false);
                await this.DisconnectAsync().ConfigureAwait(false);
            }

            return true;
        }

        if (this.Connection is Connection concreteConn && concreteConn.PacketCryptoSession is { IsEncrypted: false } cryptoSession)
        {
            var packetHeader = buffer.Span[0];
            var packetCode = (packetHeader is 0xC1 or 0xC3) ? buffer.Span[2] : (buffer.Length >= 4 ? buffer.Span[3] : (byte)0);
            var inHandshakeGrace = (DateTime.UtcNow - VeyloraGuardService.GetState(this).ConnectedAtUtc).TotalSeconds < 3.0;
            if (cryptoSession.Mode == VeyloraPacketCryptoMode.Required)
            {
                // Allow pre-handshake ClientLive ping (0x0E) and initial Checksum (0x03) during the 3s grace window while X25519 finishes.
                if (!(inHandshakeGrace && packetCode is 0x0E or 0x03))
                {
                    await VeyloraPunishmentService.ReportAsync(this, "FORGED_CRYPTO", $"Unencrypted packet 0x{packetCode:X2} rejected while VEYLORA_PACKET_CRYPTO=required.").ConfigureAwait(false);
                    await this.DisconnectAsync().ConfigureAwait(false);
                    return true;
                }
            }
            else if (!(inHandshakeGrace && packetCode is 0x0E or 0x03) && cryptoSession.MarkLegacyLoggedOnce())
            {
                VeyloraGuardService.LogSecurityEvent(this, "PACKET_CRYPTO_LEGACY", "INFO", $"Client connected without VLP1 packet encryption (optional mode, firstCode=0x{packetCode:X2}).");
            }
        }

        var rateVerdict = VeyloraGuardService.CheckPacketRateLimit(this, buffer.Span);
        if (rateVerdict == VeyloraGuardService.PacketRateVerdict.Drop)
        {
            return true;
        }

        if (rateVerdict == VeyloraGuardService.PacketRateVerdict.Disconnect)
        {
            VeyloraGuardService.NotifyIpAbuse(this, TimeSpan.FromMinutes(5), "packet flood");
            await VeyloraPunishmentService.ReportAsync(this, "PACKET_FLOOD", "Exceeded packet rate limit; disconnecting.").ConfigureAwait(false);
            await this.DisconnectAsync().ConfigureAwait(false);
            return true;
        }

        if (VeyloraGuardService.IsEconomyPacket(buffer.Span))
        {
            if (VeyloraGuardService.IsLeaving(this) || !this.IsConnected)
            {
                VeyloraGuardService.LogSecurityEvent(this, "ECONOMY_STATE", "WARN", "Economy packet blocked during logout/disconnect window.");
                return true;
            }

            var guardState = VeyloraGuardService.GetState(this);
            await guardState.EconomyLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (VeyloraGuardService.IsLeaving(this) || !this.IsConnected)
                {
                    VeyloraGuardService.LogSecurityEvent(this, "ECONOMY_STATE", "WARN", "Economy packet blocked after acquiring lock while leaving.");
                    return true;
                }

                await this.RunPersistenceExclusiveAsync(() => this.MainPacketHandler.HandlePacketAsync(this, buffer)).ConfigureAwait(false);
            }
            finally
            {
                guardState.EconomyLock.Release();
            }

            return true;
        }

        return false;
    }

    private void OnPacketCryptoViolation(string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await VeyloraPunishmentService.ReportAsync(this, "FORGED_CRYPTO", reason).ConfigureAwait(false);
                await this.DisconnectAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnect errors during violation teardown.
            }
        });
    }
}
