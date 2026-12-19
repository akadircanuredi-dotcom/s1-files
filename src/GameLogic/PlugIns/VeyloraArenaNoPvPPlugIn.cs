// <copyright file="VeyloraArenaNoPvPPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System.ComponentModel;
using System.Runtime.InteropServices;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Prevents players from attacking other players in Arena (Map 6).
/// </summary>
[PlugIn]
[Display(Name = "Veylora Arena No-PvP", Description = "Prevents players from attacking other players in Arena (Map 6).")]
[Guid("D1A8E3B5-9C42-4F67-B812-4A7C9E2D6011")]
public class VeyloraArenaNoPvPPlugIn : IPlayerAttackRestrictionPlugIn
{
    private const byte ArenaMapNumber = 6;

    /// <inheritdoc />
    public void CheckAttack(Player attacker, Player defender, CancelEventArgs eventArgs)
    {
        if (attacker.CurrentMap?.Definition.Number == ArenaMapNumber
            || defender.CurrentMap?.Definition.Number == ArenaMapNumber)
        {
            eventArgs.Cancel = true;
        }
    }
}
