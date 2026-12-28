// <copyright file="MoveItemAction.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlayerActions.Items;

using MUnique.OpenMU.DataModel;

/// <summary>
/// Veylora NPC proximity check and single transformation ring rules for <see cref="MoveItemAction"/>.
/// </summary>
public partial class MoveItemAction
{
    private static bool RequiresNpcProximity(Storages storage)
    {
        return storage is Storages.Vault
            or Storages.ChaosMachine
            or Storages.PetTrainer
            or Storages.Refinery
            or Storages.Smelting
            or Storages.ItemRestore
            or Storages.ChaosCardMaster
            or Storages.CherryBlossomSpirit
            or Storages.SeedCrafting
            or Storages.SeedSphereCrafting
            or Storages.SeedMountCrafting
            or Storages.SeedUnmountCrafting
            or Storages.LuckyItemTrade
            or Storages.LuckyItemRefinery;
    }

    private static bool IsDuplicateTransformationRing(Item item, byte toSlot, IStorage storage)
    {
        if (!item.IsTransformationRing()
            || (toSlot != InventoryConstants.Ring1Slot && toSlot != InventoryConstants.Ring2Slot))
        {
            return false;
        }

        var otherRingSlot = toSlot == InventoryConstants.Ring1Slot
            ? InventoryConstants.Ring2Slot
            : InventoryConstants.Ring1Slot;
        return storage.GetItem(otherRingSlot) is { } otherRing
               && otherRing != item
               && otherRing.IsTransformationRing();
    }
}
