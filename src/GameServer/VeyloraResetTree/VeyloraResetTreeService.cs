// <copyright file="VeyloraResetTreeService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.VeyloraResetTree;

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.AttributeSystem;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Manages the 8-skill Reset Point passive tree (<c>0xFA 0x18</c>/<c>0x19</c>/<c>0x1A</c>),
/// applying attribute bonuses and computing Wing/Dark Horse aura tiers for Bug #81.
/// </summary>
public static class VeyloraResetTreeService
{
    public const byte PacketCode = 0xFA;
    public const byte RequestStateSubCode = 0x18;
    public const byte ResponseStateSubCode = 0x19;
    public const byte UpgradeSkillSubCode = 0x1A;
    public const byte ResetAllSubCode = 0x1B;

    public const int SkillCount = 8;
    public const int MaxSkillLevel = 12;
    public const int MaxLevelSpread = 3;

    private static readonly ConcurrentDictionary<Guid, byte[]> LevelsCache = new();
    private static readonly ConcurrentDictionary<Guid, IElement[]> AppliedElements = new();

    /// <summary>
    /// Gets or sets the database callback loading the 8 skill levels for a character.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<byte[]>>? LoadLevelsAsync { get; set; }

    /// <summary>
    /// Gets or sets the database callback saving the 8 skill levels for a character.
    /// </summary>
    public static Func<Guid, byte[], CancellationToken, Task>? SaveLevelsAsync { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether DB persistence is configured.
    /// </summary>
    public static bool IsEnabled { get; set; }

    /// <summary>
    /// Computes the Wing / Dark Horse aura tier from total spent Reset Points.
    /// <c>0</c>=none (0-7), <c>1</c>=Gold (8-23), <c>2</c>=Gold-Violet (24-47), <c>3</c>=Gold-Violet-Crimson (48+).
    /// </summary>
    public static byte GetAuraTier(Guid characterId)
    {
        if (!LevelsCache.TryGetValue(characterId, out var lvls))
        {
            return 0;
        }

        var spent = 0;
        for (var i = 0; i < lvls.Length; i++)
        {
            spent += lvls[i];
        }

        if (spent >= 48) return 3;
        if (spent >= 24) return 2;
        if (spent >= 8) return 1;
        return 0;
    }

    public static async Task EnsureLoadedAndAppliedAsync(Player player)
    {
        if (player.SelectedCharacter is not { } ch || player.Attributes is null)
        {
            return;
        }

        var charId = ch.GetId();
        if (charId == Guid.Empty)
        {
            return;
        }

        var lvls = await GetOrLoadLevelsAsync(charId).ConfigureAwait(false);
        ApplyAttributes(player, charId, lvls);
    }

    public static async ValueTask HandleRequestStateAsync(Player player)
    {
        if (player.SelectedCharacter is not { } ch)
        {
            return;
        }

        var charId = ch.GetId();
        var lvls = await GetOrLoadLevelsAsync(charId).ConfigureAwait(false);
        ApplyAttributes(player, charId, lvls);
        await SendStateAsync(player, lvls, statusCode: 0).ConfigureAwait(false);
    }

    public static async ValueTask HandleUpgradeAsync(Player player, Memory<byte> packet)
    {
        if (packet.Length < 5 || player.SelectedCharacter is not { } ch)
        {
            return;
        }

        var skillIndex = packet.Span[4];
        var charId = ch.GetId();
        var lvls = await GetOrLoadLevelsAsync(charId).ConfigureAwait(false);
        if (skillIndex >= SkillCount)
        {
            await SendStateAsync(player, lvls, statusCode: 1).ConfigureAwait(false);
            return;
        }

        var totalResets = (int)(player.Attributes?[Stats.Resets] ?? 0);
        var spent = lvls.Sum(x => (int)x);
        if (totalResets - spent <= 0)
        {
            await SendStateAsync(player, lvls, statusCode: 2).ConfigureAwait(false); // No points
            return;
        }

        var current = lvls[skillIndex];
        if (current >= MaxSkillLevel)
        {
            await SendStateAsync(player, lvls, statusCode: 3).ConfigureAwait(false); // Max level
            return;
        }

        var minLevel = lvls.Min(x => (int)x);
        if (current + 1 - minLevel > MaxLevelSpread)
        {
            await SendStateAsync(player, lvls, statusCode: 4).ConfigureAwait(false); // Spread > 3
            return;
        }

        var updated = (byte[])lvls.Clone();
        updated[skillIndex] = (byte)(current + 1);
        LevelsCache[charId] = updated;
        ApplyAttributes(player, charId, updated);

        if (IsEnabled && SaveLevelsAsync is { } saver)
        {
            try
            {
                await saver(charId, updated, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogWarning(ex, "Failed to persist reset skill tree for {CharId}.", charId);
            }
        }

        await SendStateAsync(player, updated, statusCode: 0).ConfigureAwait(false);
    }

    public static async ValueTask HandleResetAllAsync(Player player)
    {
        if (player.SelectedCharacter is not { } ch)
        {
            return;
        }

        var charId = ch.GetId();
        if (charId == Guid.Empty)
        {
            return;
        }

        var cleared = new byte[SkillCount];
        LevelsCache[charId] = cleared;
        ApplyAttributes(player, charId, cleared);

        if (IsEnabled && SaveLevelsAsync is { } saver)
        {
            try
            {
                await saver(charId, cleared, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogWarning(ex, "Failed to persist cleared reset skill tree for {CharId}.", charId);
            }
        }

        await SendStateAsync(player, cleared, statusCode: 5).ConfigureAwait(false);
    }

    private static async Task<byte[]> GetOrLoadLevelsAsync(Guid charId)
    {
        if (LevelsCache.TryGetValue(charId, out var existing))
        {
            return existing;
        }

        byte[] loaded = new byte[SkillCount];
        if (IsEnabled && LoadLevelsAsync is { } loader)
        {
            try
            {
                var db = await loader(charId, CancellationToken.None).ConfigureAwait(false);
                if (db.Length == SkillCount)
                {
                    loaded = db;
                }
            }
            catch
            {
                // Fallback to zeros on transient DB error
            }
        }

        return LevelsCache.GetOrAdd(charId, loaded);
    }

    private static void ApplyAttributes(Player player, Guid charId, byte[] lvls)
    {
        if (player.Attributes is not { } attrs)
        {
            return;
        }

        // Remove previous reset-tree elements cleanly before re-adding updated values
        if (AppliedElements.TryRemove(charId, out var old))
        {
            TryRemoveElement(attrs, Stats.PhysicalBaseDmgIncrease, old[0]);
            TryRemoveElement(attrs, Stats.WizardryBaseDmgIncrease, old[1]);
            TryRemoveElement(attrs, Stats.ExcellentDamageChance, old[2]);
            TryRemoveElement(attrs, Stats.DoubleDamageChance, old[3]);
            TryRemoveElement(attrs, Stats.AttackRatePvm, old[4]);
            TryRemoveElement(attrs, Stats.AttackRatePvp, old[5]);
            TryRemoveElement(attrs, Stats.DefenseIgnoreChance, old[6]);
            TryRemoveElement(attrs, Stats.MaximumHealth, old[7]);
            TryRemoveElement(attrs, Stats.DamageReflection, old[8]);
            TryRemoveElement(attrs, Stats.DefenseRatePvm, old[9]);
            TryRemoveElement(attrs, Stats.DefenseRatePvp, old[10]);
        }

        // All 8 skills: +1% per level for testing (max 12 lvl, max 3-level spread)
        var elements = new IElement[]
        {
            new SimpleElement(1f + (0.01f * lvls[0]), AggregateType.Multiplicate),
            new SimpleElement(1f + (0.01f * lvls[0]), AggregateType.Multiplicate),
            new SimpleElement(0.01f * lvls[1], AggregateType.AddRaw),
            new SimpleElement(0.01f * lvls[2], AggregateType.AddRaw),
            new SimpleElement(1f + (0.01f * lvls[3]), AggregateType.Multiplicate),
            new SimpleElement(1f + (0.01f * lvls[3]), AggregateType.Multiplicate),
            new SimpleElement(0.01f * lvls[4], AggregateType.AddRaw),
            new SimpleElement(1f + (0.01f * lvls[5]), AggregateType.Multiplicate),
            new SimpleElement(0.01f * lvls[6], AggregateType.AddRaw),
            new SimpleElement(1f + (0.01f * lvls[7]), AggregateType.Multiplicate),
            new SimpleElement(1f + (0.01f * lvls[7]), AggregateType.Multiplicate),
        };

        attrs.AddElement(elements[0], Stats.PhysicalBaseDmgIncrease);
        attrs.AddElement(elements[1], Stats.WizardryBaseDmgIncrease);
        attrs.AddElement(elements[2], Stats.ExcellentDamageChance);
        attrs.AddElement(elements[3], Stats.DoubleDamageChance);
        attrs.AddElement(elements[4], Stats.AttackRatePvm);
        attrs.AddElement(elements[5], Stats.AttackRatePvp);
        attrs.AddElement(elements[6], Stats.DefenseIgnoreChance);
        attrs.AddElement(elements[7], Stats.MaximumHealth);
        attrs.AddElement(elements[8], Stats.DamageReflection);
        attrs.AddElement(elements[9], Stats.DefenseRatePvm);
        attrs.AddElement(elements[10], Stats.DefenseRatePvp);

        AppliedElements[charId] = elements;
    }

    private static void TryRemoveElement(IAttributeSystem attrs, AttributeDefinition def, IElement element)
    {
        attrs.RemoveElement(element, def);
    }

    private static async ValueTask SendStateAsync(Player player, byte[] lvls, byte statusCode)
    {
        if (player is not RemotePlayer { Connection: { Connected: true } connection })
        {
            return;
        }

        var totalResets = (int)(player.Attributes?[Stats.Resets] ?? 0);
        var spent = lvls.Sum(x => (int)x);
        var available = (ushort)Math.Clamp(totalResets - spent, 0, 65535);
        var auraTier = GetAuraTier(player.SelectedCharacter?.GetId() ?? Guid.Empty);

        // C1 12 0xFA 0x19 <status> <availLo> <availHi> <auraTier> <s0..s7> <totalResetsLo> <totalResetsHi>
        var packet = new byte[18];
        packet[0] = 0xC1;
        packet[1] = (byte)packet.Length;
        packet[2] = PacketCode;
        packet[3] = ResponseStateSubCode;
        packet[4] = statusCode;
        packet[5] = (byte)(available & 0xFF);
        packet[6] = (byte)(available >> 8);
        packet[7] = auraTier;
        Array.Copy(lvls, 0, packet, 8, SkillCount);
        var rClamped = (ushort)Math.Clamp(totalResets, 0, 65535);
        packet[16] = (byte)(rClamped & 0xFF);
        packet[17] = (byte)(rClamped >> 8);

        await connection.SendAsync(() =>
        {
            packet.CopyTo(connection.Output.GetSpan(packet.Length));
            return packet.Length;
        }).ConfigureAwait(false);
    }
}
