// <copyright file="OfflinePlayer.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Offline;

using Microsoft.Extensions.Logging;
using MUnique.OpenMU.DataModel.Entities;

/// <summary>
/// Veylora pure in-memory initialization support for template-backed <see cref="OfflinePlayer"/> instances (bodyguards).
/// </summary>
public partial class OfflinePlayer
{
    /// <summary>
    /// Initializes an offline player using pure in-memory template entities without DB queries.
    /// </summary>
    /// <param name="account">The template account.</param>
    /// <param name="character">The in-memory character.</param>
    /// <param name="startIntelligence">Whether to start MU Helper AI immediately.</param>
    protected async ValueTask<bool> InitializeInMemoryAsync(Account account, Character character, bool startIntelligence = true)
    {
        try
        {
            this.StartTimestamp = DateTime.UtcNow;
            this.Account = account;

            await this.AdvanceToCharacterSelectionStateAsync().ConfigureAwait(false);
            await this.SetupCharacterAsync(character).ConfigureAwait(false);
            await this.ClientReadyAfterMapChangeAsync().ConfigureAwait(false);

            this.HuntingOrigin = this.Position;

            if (startIntelligence)
            {
                this.StartIntelligence();
            }

            return true;
        }
        catch (Exception ex)
        {
            this.Logger.LogError(ex, "Failed to initialize in-memory offline player {CharacterName}.", character.Name);
            return false;
        }
    }
}
