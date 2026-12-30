// <copyright file="ResetCharacterAction.Veylora.cs" company="Veylora MU">
// Veylora MU custom reset rewards, Jewel Bank Zen cost, and fruit preservation hook.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Resets;

using System.Linq;
using System.Threading;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Veylora MU extensions for <see cref="ResetCharacterAction"/>.
/// </summary>
public partial class ResetCharacterAction
{
    private const int VeyloraResetRewardWCoinC = 2000;
    private const int VeyloraResetZenMillionsPerReset = 500;

    /// <summary>
    /// Ensures the player has unequipped all items before resetting.
    /// </summary>
    /// <returns><c>true</c> if no items are equipped; otherwise <c>false</c>.</returns>
    private async ValueTask<bool> TryValidateVeyloraResetPreconditionsAsync()
    {
        if (this._player.Inventory?.EquippedItems.Any() == true)
        {
            await this._player.ShowBlueMessageAsync("Please unequip all items before resetting.").ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Withdraws <c>500kk * nextResetCount</c> Zen from the account's Jewel Bank for a reset.
    /// </summary>
    /// <param name="nextResetCount">The reset number being achieved (1, 2, 3, ...).</param>
    /// <returns><c>true</c> if the required Zen was withdrawn; otherwise <c>false</c>.</returns>
    private async ValueTask<bool> TryConsumeVeyloraJewelBankResetZenAsync(int nextResetCount)
    {
        var requiredMillions = checked(nextResetCount * VeyloraResetZenMillionsPerReset);
        var account = this._player.Account;
        var character = this._player.SelectedCharacter;
        if (account is null || character is null || VeyloraJewelBankService.TryWithdrawAsync is not { } withdrawProvider)
        {
            await this._player.ShowBlueMessageAsync($"Not enough Zen in Jewel Bank for reset ({requiredMillions:N0}kk Zen required).").ConfigureAwait(false);
            return false;
        }

        var (success, _) = await withdrawProvider(
            account.GetId(),
            character.Name,
            VeyloraJewelBankService.ZenBalanceKey,
            requiredMillions,
            CancellationToken.None).ConfigureAwait(false);

        if (!success)
        {
            await this._player.ShowBlueMessageAsync($"Not enough Zen in Jewel Bank for reset ({requiredMillions:N0}kk Zen required).").ConfigureAwait(false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Preserves used fruit points as allocatable level-up points when stats are reset,
    /// and credits the configured WCoinC reward for completing a reset.
    /// </summary>
    /// <param name="configuration">The active reset configuration.</param>
    private void ApplyVeyloraResetRewardsAndFruitPreservation(ResetConfiguration configuration)
    {
        var character = this._player.SelectedCharacter;
        if (character is not null && configuration.ResetStats && character.UsedFruitPoints > 0)
        {
            character.LevelUpPoints += character.UsedFruitPoints;
        }

        if (this._player.Account is not null && VeyloraResetRewardWCoinC > 0)
        {
            this._player.Account.WCoinC = (int)Math.Min((long)this._player.Account.WCoinC + VeyloraResetRewardWCoinC, int.MaxValue);
        }
    }
}
