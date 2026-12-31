// <copyright file="VeyloraGuardSessionHandlerPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.MessageHandler;

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
// [VEYLORA-CUSTOM START: In-game Ranking 0xFA 0x10, VIP Info 0xFA 0x12, PartySearch 0xFA 0x14, Overhead 0xFA 0x16]
using MUnique.OpenMU.GameServer.VeyloraOverhead;
using MUnique.OpenMU.GameServer.VeyloraPartySearch;
using MUnique.OpenMU.GameServer.VeyloraRanking;
using MUnique.OpenMU.GameServer.VeyloraResetTree;
using MUnique.OpenMU.GameServer.VeyloraVip;
// [VEYLORA-CUSTOM END]
using MUnique.OpenMU.Network;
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
        if (packet.Length < 4)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Invalid guard packet (len={packet.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Repeated invalid guard packets.").ConfigureAwait(false);
                await player.DisconnectAsync().ConfigureAwait(false);
            }

            return;
        }

        var subCode = packet.Span[3];

        // [VEYLORA-CUSTOM START: Dispatch 0xFA 0x10 ranking and 0xFA 0x12 VIP info requests]
        if (subCode == VeyloraRankingService.RequestSubCode)
        {
            await VeyloraRankingPacketHandler.HandleRequestAsync(player, packet).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraVipInfoService.RequestSubCode)
        {
            await VeyloraVipInfoPacketHandler.HandleRequestAsync(player).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraPartySearchPacketHandler.RequestSubCode)
        {
            await VeyloraPartySearchPacketHandler.HandleRequestAsync(player).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraOverheadService.RequestSubCode)
        {
            await VeyloraOverheadService.HandleRequestAsync(player).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraResetTreeService.RequestStateSubCode)
        {
            await VeyloraResetTreeService.HandleRequestStateAsync(player).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraResetTreeService.UpgradeSkillSubCode)
        {
            await VeyloraResetTreeService.HandleUpgradeAsync(player, packet).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraResetTreeService.ResetAllSubCode)
        {
            await VeyloraResetTreeService.HandleResetAllAsync(player).ConfigureAwait(false);
            return;
        }

        // [VEYLORA-CUSTOM END]
        if (subCode == VeyloraGuardCrypto.SessionSignalsSubCode)
        {
            await this.HandleSessionSignalsAsync(player, packet).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraSignatureService.SignatureMatchSubCode)
        {
            await VeyloraSignatureService.HandleMatchReportAsync(player, packet[4..]).ConfigureAwait(false);
            return;
        }

        if (subCode == VeyloraGuardCrypto.HeartbeatV2SubCode)
        {
            await this.HandleHeartbeatV2Async(player, packet).ConfigureAwait(false);
            return;
        }

        if (subCode != VeyloraGuardCrypto.HeartbeatSubCode)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Invalid guard packet subcode 0x{subCode:X2} (len={packet.Length})."))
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
        await this.ApplyHeartbeatResultAsync(player, result, packet, isV2: false).ConfigureAwait(false);
    }

    private async ValueTask HandleSessionSignalsAsync(Player player, Memory<byte> packet)
    {
        if (packet.Length < VeyloraGuardCrypto.SessionSignalsPacketLength)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Short session signals packet (len={packet.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Repeated short session signals packets.").ConfigureAwait(false);
                await player.DisconnectAsync().ConfigureAwait(false);
            }

            return;
        }

        var (result, _, spoofMask, presentMask) = await VeyloraGuardService.ProcessSessionSignalsAsync(player, packet[4..], DateTime.UtcNow).ConfigureAwait(false);
        switch (result)
        {
            case VeyloraGuardService.SessionSignalsResult.Ok:
                await this.PushSignaturesIfReadyAsync(player).ConfigureAwait(false);
                break;
            case VeyloraGuardService.SessionSignalsResult.Ignored:
                break;

            case VeyloraGuardService.SessionSignalsResult.Malformed:
                if (VeyloraGuardService.RecordMalformedPacket(player, "Malformed session signals payload."))
                {
                    await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Malformed session signals payload.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.ForgedMac:
                await VeyloraPunishmentService.ReportAsync(player, "FORGED_HMAC", "Session signals HMAC verification failed.").ConfigureAwait(false);
                if (VeyloraGuardService.EnforceClientGuard)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.FuzzyHwidBanned:
                VeyloraGuardService.LogSecurityEvent(player, "HWID_BAN", "HIGH", "Fuzzy HWID signal match (>=3/5) hit a banned machine.");
                if (VeyloraGuardService.EnforceClientGuard || VeyloraPunishmentService.EnforceBans)
                {
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.LaunchTokenReused:
                VeyloraGuardService.LogSecurityEvent(player, "LAUNCH_TOKEN_REUSE", "HIGH", "Launcher ticket reused on a different machine/HWID.");
                if (VeyloraGuardService.RequireLaunchToken || VeyloraGuardService.EnforceClientGuard)
                {
                    await player.ShowBlueMessageAsync("Please launch the game via Veylora Launcher.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.LaunchTokenMissing:
                VeyloraGuardService.LogSecurityEvent(player, "LAUNCH_TOKEN_MISSING", "WARN", "Required launcher ticket missing or legacy client (0 penalty points).");
                if (VeyloraGuardService.RequireLaunchToken)
                {
                    await player.ShowBlueMessageAsync("Please launch the game via Veylora Launcher.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.LaunchTokenExpired:
                VeyloraGuardService.LogSecurityEvent(player, "LAUNCH_TOKEN_EXPIRED", "INFO", "Launcher ticket expired before first login (0 penalty points).");
                if (VeyloraGuardService.RequireLaunchToken)
                {
                    await player.ShowBlueMessageAsync("Launch ticket expired. Please reopen via Veylora Launcher.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.LaunchTokenInvalid:
                VeyloraGuardService.LogSecurityEvent(player, "LAUNCH_TOKEN_INVALID", "HIGH", "Launch ticket HMAC signature verification failed.");
                if (VeyloraGuardService.RequireLaunchToken)
                {
                    await player.ShowBlueMessageAsync("Please launch the game via Veylora Launcher.").ConfigureAwait(false);
                    await player.DisconnectAsync().ConfigureAwait(false);
                }

                break;

            case VeyloraGuardService.SessionSignalsResult.SpoofDetected:
                await VeyloraPunishmentService.ReportAsync(player, "HWID_SPOOF", $"Suspicious HWID signals (present=0x{presentMask:X2}, spoof=0x{spoofMask:X2}).").ConfigureAwait(false);
                await this.PushSignaturesIfReadyAsync(player).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask PushSignaturesIfReadyAsync(Player player)
    {
        if (player is not MUnique.OpenMU.GameServer.RemoteView.RemotePlayer remote
            || remote.Connection is not { Connected: true } connection
            || !VeyloraGuardCrypto.IsKeyConfigured)
        {
            return;
        }

        var st = VeyloraGuardService.GetState(player);
        byte[]? nonce;
        lock (st.SyncLock)
        {
            nonce = st.SessionNonce;
        }

        if (nonce is null || VeyloraGuardCrypto.Keys.Count == 0)
        {
            return;
        }

        var packets = VeyloraSignatureService.BuildSignedPackets(nonce, VeyloraGuardCrypto.Keys[0], out _);
        foreach (var pkt in packets)
        {
            await connection.SendAsync(() =>
            {
                pkt.CopyTo(connection.Output.GetSpan(pkt.Length));
                return pkt.Length;
            }).ConfigureAwait(false);
        }
    }

    private async ValueTask HandleHeartbeatV2Async(Player player, Memory<byte> packet)
    {
        if (packet.Length < VeyloraGuardCrypto.HeartbeatV2PacketLength)
        {
            if (VeyloraGuardService.RecordMalformedPacket(player, $"Short v2 guard heartbeat packet (len={packet.Length})."))
            {
                await VeyloraPunishmentService.ReportAsync(player, "MALFORMED_PACKET", "Repeated short v2 guard heartbeat packets.").ConfigureAwait(false);
                await player.DisconnectAsync().ConfigureAwait(false);
            }

            return;
        }

        var result = VeyloraGuardService.VerifySecureHeartbeatV2(player, packet.Span[4..], DateTime.UtcNow);
        await this.ApplyHeartbeatResultAsync(player, result, packet, isV2: true).ConfigureAwait(false);
    }

    private async ValueTask ApplyHeartbeatResultAsync(Player player, VeyloraGuardService.SecureHeartbeatResult result, Memory<byte> packet, bool isV2)
    {
        int digestOffset = isV2 ? 17 : 9;
        switch (result)
        {
            case VeyloraGuardService.SecureHeartbeatResult.Ok:
            case VeyloraGuardService.SecureHeartbeatResult.Ignored:
                break;

            case VeyloraGuardService.SecureHeartbeatResult.VmOnly:
                // Score-only signal: never kick/disconnect solely for VM/hypervisor presence.
                await VeyloraPunishmentService.ReportAsync(player, "VM_DETECTED", "Virtual machine/hypervisor reported in heartbeat (score-only).").ConfigureAwait(false);
                break;

            case VeyloraGuardService.SecureHeartbeatResult.ClockDrift:
                await VeyloraPunishmentService.ReportAsync(player, "SPEEDHACK", $"Heartbeat client clock drift exceeded {VeyloraValidationSettings.MaxClockDriftPercent:0.#}% vs server wall clock.").ConfigureAwait(false);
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
                    var digestHex = Convert.ToHexString(packet.Span.Slice(digestOffset, VeyloraGuardCrypto.DigestLength));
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
