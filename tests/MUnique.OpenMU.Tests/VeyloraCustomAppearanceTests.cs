// <copyright file="VeyloraCustomAppearanceTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using Moq;
using MUnique.OpenMU.DataModel;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.DataModel.Configuration.Items;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameServer.RemoteView;

/// <summary>
/// Tests Veylora custom wing and mount viewport encoding in <see cref="AppearanceSerializer"/>.
/// </summary>
[TestFixture]
public class VeyloraCustomAppearanceTests
{
    /// <summary>
    /// Verifies that all 15 custom wings encode into preview[17] bits 1..4 without touching stock wing bits.
    /// </summary>
    /// <param name="wingNumber">The wing item number in group 12.</param>
    /// <param name="expectedCode">The expected 4-bit viewport code.</param>
    [TestCase(262, 1)]
    [TestCase(263, 2)]
    [TestCase(264, 3)]
    [TestCase(265, 4)]
    [TestCase(266, 5)]
    [TestCase(267, 6)]
    [TestCase(414, 7)]
    [TestCase(415, 8)]
    [TestCase(416, 9)]
    [TestCase(417, 10)]
    [TestCase(418, 11)]
    [TestCase(419, 12)]
    [TestCase(420, 13)]
    [TestCase(421, 14)]
    [TestCase(422, 15)]
    public void CustomWingsEncodeIntoPreview17Bits1To4(short wingNumber, int expectedCode)
    {
        var data = Serialize(CreateItemAppearance(InventoryConstants.WingsSlot, 12, wingNumber));

        Assert.That((data[17] >> 1) & 0x0F, Is.EqualTo(expectedCode));
        Assert.That(data[5] & 0x0C, Is.EqualTo(0));
        Assert.That(data[9] & 0x07, Is.EqualTo(0));
    }

    /// <summary>
    /// Verifies that combining Gold Fenrir with a custom wing preserves both bits without collision.
    /// </summary>
    [Test]
    public void GoldFenrirAndCustomWingDoNotCollide()
    {
        var wing = CreateItemAppearance(InventoryConstants.WingsSlot, 12, 422);
        var fenrir = CreateItemAppearance(InventoryConstants.PetSlot, 13, 37, ItemOptionTypes.GoldFenrir);

        var data = Serialize(wing, fenrir);

        Assert.That(data[17] & 0x01, Is.EqualTo(1), "Gold Fenrir bit 0");
        Assert.That((data[17] >> 1) & 0x0F, Is.EqualTo(15), "Wings of Power code 15");
        Assert.That(data[12] & 0x04, Is.EqualTo(0x04), "Fenrir flag");
    }

    /// <summary>
    /// Verifies that custom mounts encode into preview[16] bits 2..4 and coexist with custom wings.
    /// </summary>
    /// <param name="mountNumber">The mount item number in group 13.</param>
    /// <param name="expectedMountCode">The expected 3-bit mount code.</param>
    [TestCase(200, 1)]
    [TestCase(201, 2)]
    public void CustomMountsEncodeAndCoexistWithCustomWings(short mountNumber, int expectedMountCode)
    {
        var wing = CreateItemAppearance(InventoryConstants.WingsSlot, 12, 414);
        var mount = CreateItemAppearance(InventoryConstants.PetSlot, 13, mountNumber);

        var data = Serialize(wing, mount);

        Assert.That(data[5] & 0x03, Is.EqualTo(0x03));
        Assert.That((data[16] >> 2) & 0x07, Is.EqualTo(expectedMountCode));
        Assert.That(data[12] & 0x05, Is.EqualTo(0));
        Assert.That((data[17] >> 1) & 0x0F, Is.EqualTo(7), "Wings of Elysium code 7");
    }

    /// <summary>
    /// Verifies that stock wings and pets keep custom viewport bitfields clear.
    /// </summary>
    /// <param name="wingNumber">A stock wing number.</param>
    /// <param name="petNumber">A stock pet number.</param>
    [TestCase(0, 4)]
    [TestCase(36, 37)]
    [TestCase(130, 80)]
    public void StockWingsAndPetsLeaveCustomBitsClear(short wingNumber, short petNumber)
    {
        var data = Serialize(
            CreateItemAppearance(InventoryConstants.WingsSlot, 12, wingNumber),
            CreateItemAppearance(InventoryConstants.PetSlot, 13, petNumber));

        Assert.That((data[17] >> 1) & 0x0F, Is.EqualTo(0));
        Assert.That((data[16] >> 2) & 0x07, Is.EqualTo(0));
    }

    /// <summary>
    /// Verifies that the extended 27-byte serializer encodes custom wings and mounts natively by group and number.
    /// </summary>
    /// <param name="wingNumber">The wing number in group 12.</param>
    /// <param name="mountNumber">The mount number in group 13.</param>
    [TestCase(266, 200)]
    [TestCase(414, 200)]
    [TestCase(422, 201)]
    public void ExtendedSerializerEncodesCustomWingsAndMountsNatively(short wingNumber, short mountNumber)
    {
        var serializer = new AppearanceSerializerExtended();
        var appearanceData = new Mock<IAppearanceData>();
        appearanceData.Setup(a => a.CharacterClass).Returns(new CharacterClass { Number = 0x20 >> 3 });
        appearanceData.Setup(a => a.EquippedItems).Returns(
        [
            CreateItemAppearance(InventoryConstants.WingsSlot, 12, wingNumber),
            CreateItemAppearance(InventoryConstants.PetSlot, 13, mountNumber),
        ]);
        var data = new byte[serializer.NeededSpace];
        serializer.WriteAppearanceData(data, appearanceData.Object, false);

        // UnshinyItem layout at items[21..23] (bytes 23..24) and items[23..25] (bytes 25..26).
        var wingGroup = (data[23] >> 4) & 0x0F;
        var wingNum = ((data[23] & 0x0F) << 8) | data[24];
        var petGroup = (data[25] >> 4) & 0x0F;
        var petNum = ((data[25] & 0x0F) << 8) | data[26];

        Assert.That(wingGroup, Is.EqualTo(12));
        Assert.That(wingNum, Is.EqualTo(wingNumber));
        Assert.That(petGroup, Is.EqualTo(13));
        Assert.That(petNum, Is.EqualTo(mountNumber));
    }

    private static byte[] Serialize(params ItemAppearance[] items)
    {
        var serializer = new AppearanceSerializer();
        var appearanceData = new Mock<IAppearanceData>();
        appearanceData.Setup(a => a.CharacterClass).Returns(new CharacterClass { Number = 0x20 >> 3 });
        appearanceData.Setup(a => a.EquippedItems).Returns(items);
        var data = new byte[serializer.NeededSpace];
        serializer.WriteAppearanceData(data, appearanceData.Object, false);
        return data;
    }

    private static ItemAppearance CreateItemAppearance(byte itemSlot, byte group, short number, params ItemOptionType[] options)
    {
        var appearance = new Mock<ItemAppearance> { CallBase = true };
        appearance.Setup(a => a.VisibleOptions).Returns(new List<ItemOptionType>(options));
        appearance.Object.ItemSlot = itemSlot;
        appearance.Object.Definition = new ItemDefinition { Group = group, Number = number };
        return appearance.Object;
    }
}
