// <copyright file="ResetCharacterAction.Veylora.cs" company="Veylora MU">
// Veylora MU custom reset rewards and fruit preservation hook.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Resets;

/// <summary>
/// Veylora MU extensions for <see cref="ResetCharacterAction"/>.
/// </summary>
public partial class ResetCharacterAction
{
    private const int VeyloraResetRewardWCoinC = 2000;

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
