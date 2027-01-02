// <copyright file="AppearanceSerializer.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.RemoteView;

using MUnique.OpenMU.DataModel.Entities;

/// <content>
/// Veylora custom wing and mount viewport encoding helpers.
/// </content>
public partial class AppearanceSerializer
{
    private const byte WingGroup = 12;
    private const byte PetGroup = 13;

    private const short CustomWingLv25First = 262;
    private const short CustomWingLv25Last = 267;
    private const short CustomWingLv4First = 414;
    private const short CustomWingLv4Last = 421;
    private const short CustomWingPower = 422;

    private const short CustomMountGhostHorse = 200;
    private const short CustomMountShiningTail = 201;
    private const short CustomMountLionGold = 202;
    private const short CustomMountLionBlue = 203;
    private const short CustomMountIceDragon = 204;
    private const short CustomMountGhostHorseRed = 205;
    private const short CustomMountFenrirArmageddon = 206;

    /// <summary>
    /// Encodes custom wings (12-262..267, 12-414..422) into preview[17] bits 1..4 (values 1..15).
    /// Leaves preview[5] &amp; 0x0C and preview[9] &amp; 0x07 clear, and preserves Gold Fenrir (bit 0) and Small Wings (bits 5..7).
    /// </summary>
    private bool TryAddVeyloraCustomWing(Span<byte> preview, ItemAppearance wing)
    {
        var definition = wing.Definition;
        if (definition is null || definition.Group != WingGroup)
        {
            return false;
        }

        int code = definition.Number switch
        {
            >= CustomWingLv25First and <= CustomWingLv25Last => definition.Number - CustomWingLv25First + 1,
            >= CustomWingLv4First and <= CustomWingLv4Last => definition.Number - CustomWingLv4First + 7,
            CustomWingPower => 15,
            _ => 0,
        };

        if (code == 0)
        {
            return false;
        }

        preview[17] |= (byte)((code & 0x0F) << 1);
        return true;
    }

    /// <summary>
    /// Encodes custom mounts (13-200..206) into preview[16] bits 2..4 (values 1..7).
    /// Leaves Fenrir bits (0..1), CashShop pet bits (5..7), and preview[12] &amp; 0x05 untouched.
    /// </summary>
    private bool TryAddVeyloraCustomMount(Span<byte> preview, ItemAppearance pet)
    {
        var definition = pet.Definition;
        if (definition is null || definition.Group != PetGroup)
        {
            return false;
        }

        int code = definition.Number switch
        {
            CustomMountGhostHorse => 1,
            CustomMountShiningTail => 2,
            CustomMountLionGold => 3,
            CustomMountLionBlue => 4,
            CustomMountIceDragon => 5,
            CustomMountGhostHorseRed => 6,
            CustomMountFenrirArmageddon => 7,
            _ => 0,
        };

        if (code == 0)
        {
            return false;
        }

        preview[5] |= 0x03;
        preview[16] |= (byte)((code & 0x07) << 2);
        return true;
    }
}
