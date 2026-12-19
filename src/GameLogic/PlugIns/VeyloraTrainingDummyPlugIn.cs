// <copyright file="VeyloraTrainingDummyPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Keeps the Training Dummy immortal and reports hit damage to the attacking player.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Training Dummy", Description = "Keeps the Lorencia Training Dummy immortal and prints hit damage to the player.")]
[Guid("F2C6E8B3-4D85-4A29-8B32-7F9C5D3E8002")]
public class VeyloraTrainingDummyPlugIn : IAttackableGotHitPlugIn
{
    private const string DummyDesignation = "Training Dummy";
    private readonly ConcurrentDictionary<ushort, long> _lastNoticeMs = new();

    /// <inheritdoc />
    public ValueTask AttackableGotHitAsync(IAttackable attackable, IAttacker attacker, HitInfo hitInfo)
    {
        if (attackable is not Monster monster || monster.Definition.Designation != DummyDesignation)
        {
            return ValueTask.CompletedTask;
        }

        // Keep dummy immortal
        monster.Attributes[Stats.CurrentHealth] = monster.Attributes[Stats.MaximumHealth];

        if (attacker is not Player player || hitInfo.TotalDamage == 0)
        {
            return ValueTask.CompletedTask;
        }

        var now = Environment.TickCount64;
        var prev = this._lastNoticeMs.GetOrAdd(player.Id, 0);
        if (now - prev < 500)
        {
            return ValueTask.CompletedTask;
        }

        this._lastNoticeMs[player.Id] = now;

        var tags = new List<string>(3);
        if (hitInfo.Attributes.HasFlag(DamageAttributes.Excellent))
        {
            tags.Add("EXCELLENT");
        }

        if (hitInfo.Attributes.HasFlag(DamageAttributes.Critical))
        {
            tags.Add("CRIT");
        }

        if (hitInfo.Attributes.HasFlag(DamageAttributes.Double))
        {
            tags.Add("DOUBLE");
        }

        var suffix = tags.Count > 0 ? $" ({string.Join("+", tags)})" : string.Empty;
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var msg = lang switch
        {
            "tr" => $"[Training Dummy] Hasar: {hitInfo.TotalDamage:N0}{suffix}",
            "ru" => $"[Training Dummy] Урон: {hitInfo.TotalDamage:N0}{suffix}",
            "es" => $"[Training Dummy] Dano: {hitInfo.TotalDamage:N0}{suffix}",
            "pt" => $"[Training Dummy] Dano: {hitInfo.TotalDamage:N0}{suffix}",
            _ => $"[Training Dummy] Damage: {hitInfo.TotalDamage:N0}{suffix}",
        };
        return player.ShowBlueMessageAsync(msg);
    }
}