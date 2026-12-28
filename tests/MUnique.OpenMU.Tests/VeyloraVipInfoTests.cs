// <copyright file="VeyloraVipInfoTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using System.Buffers.Binary;
using MUnique.OpenMU.GameServer.VeyloraVip;

/// <summary>
/// Unit tests for <see cref="VeyloraVipInfoService"/> packet serialization.
/// </summary>
[TestFixture]
public class VeyloraVipInfoTests
{
    /// <summary>
    /// Verifies the 16-byte <c>0xC1 0x10 0xFA 0x13</c> packet for Free, Silver, Gold, and invalid tiers.
    /// </summary>
    /// <param name="inputTier">Input tier value.</param>
    /// <param name="inputSeconds">Input remaining seconds.</param>
    /// <param name="expectedTier">Expected normalized tier.</param>
    /// <param name="expectedExpPct">Expected EXP bonus percentage.</param>
    /// <param name="expectedChaosPct">Expected Chaos Machine bonus percentage.</param>
    /// <param name="expectedWarePages">Expected warehouse page count.</param>
    /// <param name="expectedBankPages">Expected Jewel Bank page count.</param>
    /// <param name="expectedSeconds">Expected serialized remaining seconds.</param>
    [TestCase((byte)0, 999u, (byte)0, (byte)0, (byte)0, (byte)2, (byte)1, 0u)]
    [TestCase((byte)1, 86400u, (byte)1, (byte)20, (byte)5, (byte)4, (byte)2, 86400u)]
    [TestCase((byte)2, 172805u, (byte)2, (byte)40, (byte)10, (byte)6, (byte)3, 172805u)]
    [TestCase((byte)99, 12345u, (byte)0, (byte)0, (byte)0, (byte)2, (byte)1, 0u)]
    public void BuildVipInfoPacketSerializesExpectedBonusesAndDuration(
        byte inputTier,
        uint inputSeconds,
        byte expectedTier,
        byte expectedExpPct,
        byte expectedChaosPct,
        byte expectedWarePages,
        byte expectedBankPages,
        uint expectedSeconds)
    {
        var packet = VeyloraVipInfoService.BuildVipInfoPacket(inputTier, inputSeconds);

        Assert.That(packet.Length, Is.EqualTo(VeyloraVipInfoService.ResponsePacketLength));
        Assert.That(packet[0], Is.EqualTo(0xC1));
        Assert.That(packet[1], Is.EqualTo(VeyloraVipInfoService.ResponsePacketLength));
        Assert.That(packet[2], Is.EqualTo(VeyloraVipInfoService.PacketCode));
        Assert.That(packet[3], Is.EqualTo(VeyloraVipInfoService.ResponseSubCode));
        Assert.That(packet[4], Is.EqualTo(expectedTier));
        Assert.That(packet[5], Is.EqualTo(expectedExpPct));
        Assert.That(packet[6], Is.EqualTo(expectedChaosPct));
        Assert.That(packet[7], Is.EqualTo(expectedWarePages));
        Assert.That(packet[8], Is.EqualTo(expectedBankPages));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(10, 4)), Is.EqualTo(expectedSeconds));
    }
}
