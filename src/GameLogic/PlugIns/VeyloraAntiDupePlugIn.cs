// <copyright file="VeyloraAntiDupePlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Verifies inventory integrity after every completed or cancelled trade to catch item reference, persistent ID, or slot duplication anomalies.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Anti-Dupe Trade Auditor", Description = "Audits both participants' inventories after every trade for duplicate item instances or overlapping slots.")]
[Guid("D7E8A1B2-4F91-4C5E-8B20-91A4E5F6C001")]
public class VeyloraAntiDupePlugIn : ITradeEndedPlugIn
{
    /// <inheritdoc/>
    public async ValueTask TradeEndedAsync(TradeEndedArgs args)
    {
        var p1 = args.Requester.Trader as Player;
        var p2 = args.Responder.Trader as Player;
        if (p1?.Inventory is null || p2?.Inventory is null)
        {
            return;
        }

        var seenItems = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        var seenIds = new HashSet<Guid>();
        Item? duplicatedInstance = null;
        string? duplicateKind = null;

        if (!ScanInventory(p1.Inventory.Items, seenItems, seenIds, out var dup1, out var dupKind1, out var slotConflict1))
        {
            duplicatedInstance = dup1;
            duplicateKind = dupKind1;
            if (slotConflict1 is not null)
            {
                VeyloraGuardService.LogSecurityEvent(p1, "DUPE_GUARD", "CRITICAL", $"Slot conflict detected in {p1.Name} inventory after trade: {slotConflict1}");
            }
        }

        if (duplicatedInstance is null && !ScanInventory(p2.Inventory.Items, seenItems, seenIds, out var dup2, out var dupKind2, out var slotConflict2))
        {
            duplicatedInstance = dup2;
            duplicateKind = dupKind2;
            if (slotConflict2 is not null)
            {
                VeyloraGuardService.LogSecurityEvent(p2, "DUPE_GUARD", "CRITICAL", $"Slot conflict detected in {p2.Name} inventory after trade: {slotConflict2}");
            }
        }

        if (duplicatedInstance is not null)
        {
            var itemName = duplicatedInstance.Definition?.Name.ToString() ?? "UnknownItem";
            var details = $"{duplicateKind} ({itemName}, id={duplicatedInstance.GetId()}) detected across trade participants {p1.Name} and {p2.Name} (Result={args.Result}).";
            await VeyloraPunishmentService.ReportAsync(p1, "ITEM_DUPE", details).ConfigureAwait(false);
            await VeyloraPunishmentService.ReportAsync(p2, "ITEM_DUPE", details).ConfigureAwait(false);
            await p1.DisconnectAsync().ConfigureAwait(false);
            await p2.DisconnectAsync().ConfigureAwait(false);
        }
    }

    private static bool ScanInventory(IEnumerable<Item> items, HashSet<Item> seenItems, HashSet<Guid> seenIds, out Item? duplicateItem, out string? duplicateKind, out string? slotConflict)
    {
        duplicateItem = null;
        duplicateKind = null;
        slotConflict = null;
        var occupiedSlots = new HashSet<byte>();

        foreach (var item in items)
        {
            if (!seenItems.Add(item))
            {
                duplicateItem = item;
                duplicateKind = "Same Item reference";
                return false;
            }

            var id = item.GetId();
            if (id != Guid.Empty && !seenIds.Add(id))
            {
                duplicateItem = item;
                duplicateKind = "Duplicate persistent Item Id";
                return false;
            }

            if (!occupiedSlots.Add(item.ItemSlot))
            {
                slotConflict = $"Slot {item.ItemSlot} ({item.Definition?.Name})";
                return false;
            }
        }

        return true;
    }
}
