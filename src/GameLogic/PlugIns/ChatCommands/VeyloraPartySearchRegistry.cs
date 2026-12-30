// <copyright file="VeyloraPartySearchRegistry.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Collections.Concurrent;

/// <summary>
/// Thread-safe in-memory registry for parties advertised via <c>/setparty</c>.
/// </summary>
public static class VeyloraPartySearchRegistry
{
    private static readonly ConcurrentDictionary<string, PartyListing> Listings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Snapshot of an active party listing suitable for network serialization.
    /// </summary>
    public sealed record PartyListingSnapshot(
        string MasterName,
        byte MemberCount,
        byte MaxMembers,
        ushort MasterLevel,
        byte MapNumber,
        bool HasPassword,
        bool IsOfflevel);

    /// <summary>
    /// Returns snapshots of all currently valid party listings.
    /// </summary>
    public static List<PartyListingSnapshot> GetActiveSnapshots()
    {
        var active = GetActiveListings();
        var result = new List<PartyListingSnapshot>(active.Count);
        foreach (var listing in active)
        {
            var master = (listing.Party.PartyMaster as Player) ?? listing.Master;
            var level = (ushort)Math.Clamp((int)(master.Attributes?[Attributes.Stats.Level] ?? 1), 1, 65535);
            var mapNumber = (byte)Math.Clamp((int)(master.CurrentMap?.Definition.Number ?? 0), 0, 255);
            result.Add(new PartyListingSnapshot(
                master.Name,
                (byte)Math.Clamp(listing.Party.PartyList.Count, 0, 255),
                (byte)Math.Clamp((int)listing.Party.MaxPartySize, 1, 255),
                level,
                mapNumber,
                listing.Password is not null,
                master is Offline.OfflinePlayer));
        }

        return result;
    }

    internal static void Register(Party party, Player master, string? password)
    {
        Listings[master.Name] = new PartyListing(party, master, string.IsNullOrWhiteSpace(password) ? null : password.Trim(), DateTime.UtcNow);
    }

    internal static bool Remove(string masterName) => Listings.TryRemove(masterName, out _);

    internal static bool TryGet(string masterName, out PartyListing? listing)
    {
        if (Listings.TryGetValue(masterName, out var found) && IsValid(found))
        {
            listing = found;
            return true;
        }

        if (found is not null)
        {
            Listings.TryRemove(masterName, out _);
        }

        listing = null;
        return false;
    }

    internal static List<PartyListing> GetActiveListings()
    {
        var result = new List<PartyListing>();
        foreach (var kvp in Listings)
        {
            if (IsValid(kvp.Value))
            {
                result.Add(kvp.Value);
            }
            else
            {
                Listings.TryRemove(kvp.Key, out _);
            }
        }

        return result;
    }

    // [VEYLORA-CUSTOM START: Keep /setparty listing alive when master switches to /offlevel (#68)]
    private static bool IsValid(PartyListing listing)
    {
        return listing.Party.PartyList.Count > 0
            && listing.Party.PartyList.Count < listing.Party.MaxPartySize
            && listing.Party.PartyMaster is Player currentMaster
            && string.Equals(currentMaster.Name, listing.Master.Name, StringComparison.OrdinalIgnoreCase)
            && (currentMaster.IsConnected || currentMaster is Offline.OfflinePlayer);
    }
    // [VEYLORA-CUSTOM END]

    internal sealed record PartyListing(Party Party, Player Master, string? Password, DateTime CreatedUtc);
}
