// <copyright file="Player.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic;

using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic.MiniGames;

/// <summary>
/// Veylora custom player cleanup helpers for <see cref="Player"/>.
/// </summary>
public partial class Player
{
    /// <summary>
    /// Removes any leftover Blood Castle Archangel quest items from the character's inventory
    /// when entering the world outside of a running Blood Castle event.
    /// </summary>
    /// <param name="character">The character.</param>
    private async ValueTask RemoveLeftoverBloodCastleQuestItemsAsync(Character character)
    {
        if (character.Inventory is null)
        {
            return;
        }

        var leftoverItems = character.Inventory.Items
            .Where(item => item.IsArchangelQuestItem())
            .ToList();

        foreach (var item in leftoverItems)
        {
            character.Inventory.Items.Remove(item);
            await this.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
            this.Logger.LogInformation("Removed leftover Blood Castle quest item {item} from character {character} on enter world.", item, character);
        }
    }
}
