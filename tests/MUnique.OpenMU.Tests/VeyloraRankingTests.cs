// <copyright file="VeyloraRankingTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using System.Buffers.Binary;
using System.Text;
using MUnique.OpenMU.DataModel;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.GameServer.VeyloraRanking;

/// <summary>
/// Tests for <see cref="VeyloraRankingService"/> packet serialization and bounds safety.
/// </summary>
[TestFixture]
public class VeyloraRankingTests
{
    /// <summary>
    /// Verifies header and 44-byte record layout including 25-byte extended equipment preview.
    /// </summary>
    [Test]
    public void BuildRankingPacketSerializesHeaderAndAppearance25()
    {
        var ext = new AppearanceSerializerExtended();
        var fullAppearance = new byte[ext.NeededSpace];
        var mockAppearance = new Moq.Mock<IAppearanceData>();
        mockAppearance.Setup(a => a.CharacterClass).Returns(new CharacterClass { Number = 7 }); // Blade Master
        var wing = new Moq.Mock<ItemAppearance> { CallBase = true };
        wing.Setup(w => w.VisibleOptions).Returns(new List<ItemOptionType>());
        wing.Object.ItemSlot = InventoryConstants.WingsSlot;
        wing.Object.Definition = new ItemDefinition { Group = 12, Number = 415 };
        mockAppearance.Setup(a => a.EquippedItems).Returns([wing.Object]);
        ext.WriteAppearanceData(fullAppearance, mockAppearance.Object, false);

        var equip25 = fullAppearance[2..];
        var packet = VeyloraRankingService.BuildRankingPacket(
            0,
            [new VeyloraRankingEntry("KadirDK", 7, 2, 15, 400, equip25)]);

        Assert.That(packet[0], Is.EqualTo(0xC2));
        Assert.That(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(1, 2)), Is.EqualTo(packet.Length));
        Assert.That(packet[3], Is.EqualTo(VeyloraRankingService.PacketCode));
        Assert.That(packet[4], Is.EqualTo(VeyloraRankingService.ResponseSubCode));
        Assert.That(packet[5], Is.EqualTo(0));
        Assert.That(packet[6], Is.EqualTo(VeyloraRankingService.TotalCategories));
        Assert.That(packet[7], Is.EqualTo(1));
        Assert.That(packet.Length, Is.EqualTo(VeyloraRankingService.HeaderByteSize + VeyloraRankingService.EntryByteSize));

        var rec = packet.AsSpan(VeyloraRankingService.HeaderByteSize, VeyloraRankingService.EntryByteSize);
        Assert.That(Encoding.UTF8.GetString(rec[..7]), Is.EqualTo("KadirDK"));
        Assert.That(rec[7], Is.EqualTo(0));
        Assert.That(rec[11], Is.EqualTo(7));
        Assert.That(rec[12], Is.EqualTo(2));
        Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(13, 4)), Is.EqualTo(15u));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(17, 2)), Is.EqualTo((ushort)400));

        // Wings at offset 21..22 inside Appearance25 => group 12, number 415.
        var wingBytes = rec.Slice(19 + 21, 2);
        Assert.That((wingBytes[0] >> 4) & 0x0F, Is.EqualTo(12));
        Assert.That(((wingBytes[0] & 0x0F) << 8) | wingBytes[1], Is.EqualTo(415));
    }

    /// <summary>
    /// Verifies that entry count is capped at 20 and long names truncate safely with null termination.
    /// </summary>
    [Test]
    public void BuildRankingPacketCapsEntriesAndTruncatesLongNames()
    {
        var entries = Enumerable.Range(1, 30)
            .Select(i => new VeyloraRankingEntry($"VeryLongName{i}", 0, 1, (uint)(100 - i), 400, []))
            .ToList();

        var packet = VeyloraRankingService.BuildRankingPacket(2, entries);

        Assert.That(packet[5], Is.EqualTo(2));
        Assert.That(packet[7], Is.EqualTo(VeyloraRankingService.MaxEntries));
        Assert.That(packet.Length, Is.EqualTo(VeyloraRankingService.HeaderByteSize + (VeyloraRankingService.MaxEntries * VeyloraRankingService.EntryByteSize)));

        var firstName = packet.AsSpan(VeyloraRankingService.HeaderByteSize, 11);
        Assert.That(firstName[10], Is.EqualTo(0));
        Assert.That(Encoding.UTF8.GetString(firstName[..10]), Is.EqualTo("VeryLongNa"));
    }
}
