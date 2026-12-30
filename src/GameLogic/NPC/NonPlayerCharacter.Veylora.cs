// <copyright file="NonPlayerCharacter.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.NPC;

using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Veylora custom extensions for <see cref="NonPlayerCharacter"/>.
/// </summary>
public partial class NonPlayerCharacter
{
    /// <summary>
    /// Attempts to choose a Devil Square spawn coordinate near a randomly selected alive player (75% chance).
    /// </summary>
    /// <param name="minX">Minimum X coordinate of the spawn area.</param>
    /// <param name="maxX">Maximum X coordinate of the spawn area.</param>
    /// <param name="minY">Minimum Y coordinate of the spawn area.</param>
    /// <param name="maxY">Maximum Y coordinate of the spawn area.</param>
    /// <returns>A valid spawn point near a player, or <c>null</c> to fall back to uniform random spawning.</returns>
    private Point? TryGetVeyloraDevilSquareSpawnPoint(int minX, int maxX, int minY, int maxY)
    {
        if (this.CurrentMap.Definition.Number is not (9 or 32) || !Rand.NextRandomBool(75))
        {
            return null;
        }

        var candidates = this.CurrentMap.GetPlayers()
            .Where(p => p.IsAlive && !p.IsTemplatePlayer)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        var target = candidates[Rand.NextInt(0, candidates.Count)].Position;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var dx = Rand.NextInt(-9, 10);
            var dy = Rand.NextInt(-9, 10);
            if (Math.Abs(dx) < 3 && Math.Abs(dy) < 3)
            {
                continue;
            }

            var bx = Math.Clamp(target.X + dx, minX, maxX);
            var by = Math.Clamp(target.Y + dy, minY, maxY);
            var nearPoint = new Point((byte)bx, (byte)by);
            if (this.IsValidSpawnPoint(nearPoint))
            {
                return nearPoint;
            }
        }

        return null;
    }
}
