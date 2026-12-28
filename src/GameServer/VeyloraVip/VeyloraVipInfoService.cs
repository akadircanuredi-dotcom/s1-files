// <copyright file="VeyloraVipInfoService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraVip;

using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Builds and serves in-game VIP status &amp; remaining time packets (<c>0xFA 0x12</c> / <c>0xFA 0x13</c>).
/// </summary>
public static class VeyloraVipInfoService
{
    /// <summary>
    /// Packet header code shared with VeyloraGuard and VeyloraRanking.
    /// </summary>
    public const byte PacketCode = 0xFA;

    /// <summary>
    /// Client-to-server VIP info request subcode.
    /// </summary>
    public const byte RequestSubCode = 0x12;

    /// <summary>
    /// Server-to-client VIP info response subcode.
    /// </summary>
    public const byte ResponseSubCode = 0x13;

    /// <summary>
    /// Fixed byte length of the <c>0xC1 0x10 0xFA 0x13</c> response packet.
    /// </summary>
    public const int ResponsePacketLength = 16;

    /// <summary>
    /// Gets or sets the database callback returning <c>(tier, remainingSeconds)</c> for an account ID.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<(byte Tier, uint RemainingSeconds)>>? LoadAccountVipAsync { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether live VIP info queries are enabled.
    /// </summary>
    public static bool IsEnabled { get; set; }

    /// <summary>
    /// Queries the configured database callback (when enabled) and builds the 16-byte response packet.
    /// </summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The serialized 16-byte <c>0xC1 0x10 0xFA 0x13</c> packet.</returns>
    public static async Task<byte[]> GetVipInfoPacketAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (IsEnabled && LoadAccountVipAsync is { } loader && accountId != Guid.Empty)
        {
            var (tier, remainingSeconds) = await loader(accountId, cancellationToken).ConfigureAwait(false);
            return BuildVipInfoPacket(tier, remainingSeconds);
        }

        return BuildVipInfoPacket(0, 0);
    }

    /// <summary>
    /// Serializes a VIP status snapshot into the fixed 16-byte <c>0xC1 0x10 0xFA 0x13</c> packet.
    /// </summary>
    /// <param name="tier">VIP tier (<c>0</c>=Free, <c>1</c>=Silver, <c>2</c>=Gold; invalid values clamp to <c>0</c>).</param>
    /// <param name="remainingSeconds">Remaining VIP duration in seconds.</param>
    /// <returns>The serialized 16-byte packet.</returns>
    public static byte[] BuildVipInfoPacket(byte tier, uint remainingSeconds)
    {
        var normalizedTier = tier is 1 or 2 ? tier : (byte)0;
        var (expPct, chaosPct, warePages, bankPages) = normalizedTier switch
        {
            2 => ((byte)20, (byte)10, (byte)6, (byte)3),
            1 => ((byte)10, (byte)5, (byte)4, (byte)2),
            _ => ((byte)0, (byte)0, (byte)2, (byte)1),
        };

        var packet = new byte[ResponsePacketLength];
        packet[0] = 0xC1;
        packet[1] = ResponsePacketLength;
        packet[2] = PacketCode;
        packet[3] = ResponseSubCode;
        packet[4] = normalizedTier;
        packet[5] = expPct;
        packet[6] = chaosPct;
        packet[7] = warePages;
        packet[8] = bankPages;
        packet[9] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(10, 4), normalizedTier == 0 ? 0u : remainingSeconds);
        packet[14] = 0;
        packet[15] = 0;
        return packet;
    }
}
