// <copyright file="VeyloraWarehouseChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using System.Threading;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.PlugIns.ChatCommands.Arguments;
using MUnique.OpenMU.GameLogic.Views.Vault;
using MUnique.OpenMU.GameLogic.WaitingItems;
using MUnique.OpenMU.Persistence;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A chat command (<c>/ware &lt;1..6&gt;</c>) providing 6 account warehouse pages:
/// Pages 1-2 (Free), Pages 3-4 (Silver VIP+), Pages 5-6 (Gold VIP).
/// </summary>
[Guid("E4B9C120-7D3A-4F6E-9B12-8A4C5D6E7F10")]
[PlugIn]
[Display(Name = "Veylora Multi-Warehouse Command", Description = "Switches active Vault page (/ware 1..6: 1-2 Free, 3-4 Silver VIP, 5-6 Gold VIP).")]
[ChatCommandHelp(Command, typeof(WarehouseChatCommandArgs), CharacterStatus.Normal)]
public sealed class VeyloraWarehouseChatCommandPlugIn : ChatCommandPlugInBase<WarehouseChatCommandArgs>
{
    private const string Command = "/ware";

    /// <summary>
    /// Gets or sets the database callback that resolves or creates the target vault <see cref="ItemStorage"/> ID and switches <c>Account.VaultId</c>.
    /// </summary>
    public static Func<Guid, Guid, int, CancellationToken, Task<Guid?>>? SwitchVaultStorageAsync { get; set; }

    /// <inheritdoc />
    public override string Key => Command;

    /// <inheritdoc />
    public override CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    protected override async ValueTask DoHandleCommandAsync(Player player, WarehouseChatCommandArgs arguments)
    {
        if (player.Account is not { } account)
        {
            return;
        }

        // [VEYLORA-CUSTOM START: Allow live /ware 1..6 switching while Vault is open (#77)]
        var isVaultOpen = player.Vault is not null;
        if ((!isVaultOpen && player.PlayerState.CurrentState != PlayerState.EnteredWorld)
            || (isVaultOpen && player.PlayerState.CurrentState != PlayerState.NpcDialogOpened && player.PlayerState.CurrentState != PlayerState.EnteredWorld))
        {
            await player.ShowBlueMessageAsync("[Bank] Close your Trade/NPC window first before switching bank page.").ConfigureAwait(false);
            return;
        }
        // [VEYLORA-CUSTOM END]

        var page = arguments.Page;
        if (page < 1 || page > 6)
        {
            await player.ShowBlueMessageAsync("[Bank] Usage: /ware 1..6 (1-2 Free | 3-4 Silver VIP | 5-6 Gold VIP).").ConfigureAwait(false);
            return;
        }

        var requiredTier = page <= 2 ? 0 : (page <= 4 ? 1 : 2);
        var actualTier = await GetVipTierAsync(player).ConfigureAwait(false);
        if (actualTier < requiredTier)
        {
            var reqName = requiredTier == 1 ? "Silver VIP" : "Gold VIP";
            await player.ShowBlueMessageAsync($"[Bank] Bank page {page} requires {reqName}.").ConfigureAwait(false);
            return;
        }

        if (SwitchVaultStorageAsync is not { } switcher)
        {
            await player.ShowBlueMessageAsync("[Bank] Multi-warehouse service is not configured.").ConfigureAwait(false);
            return;
        }

        var accountId = account.GetId();
        var currentVaultId = account.Vault?.GetId() ?? Guid.Empty;
        if (currentVaultId == Guid.Empty)
        {
            await player.ShowBlueMessageAsync("[Bank] Active vault storage not found.").ConfigureAwait(false);
            return;
        }

        await player.SaveProgressAsync().ConfigureAwait(false);

        Guid? targetVaultId;
        try
        {
            targetVaultId = await switcher(accountId, currentVaultId, page, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogError(ex, "Failed to switch vault page to {Page} for account {AccountId}.", page, accountId);
            await player.ShowBlueMessageAsync("[Bank] Database error while switching bank page.").ConfigureAwait(false);
            return;
        }

        if (targetVaultId is not { } newId || newId == Guid.Empty)
        {
            await player.ShowBlueMessageAsync("[Bank] Failed to resolve target bank page.").ConfigureAwait(false);
            return;
        }

        var newStorage = await player.PersistenceContext.GetByIdAsync<ItemStorage>(newId).ConfigureAwait(false);
        if (newStorage is null)
        {
            await player.ShowBlueMessageAsync("[Bank] Target bank page storage could not be loaded.").ConfigureAwait(false);
            return;
        }

        account.Vault = newStorage;
        // [VEYLORA-CUSTOM START: Refresh open Vault window immediately when switching pages (#77)]
        if (isVaultOpen && player.SelectedCharacter is { } character)
        {
            var warehouseSize = account.IsVaultExtended ? InventoryConstants.WarehouseSize * 2 : InventoryConstants.WarehouseSize;
            player.Vault = new Storage(warehouseSize, 0, 0, newStorage, player.PutAsideWhenLoaded(character));
            await player.InvokeViewPlugInAsync<IShowVaultPlugIn>(p => p.ShowVaultAsync()).ConfigureAwait(false);
            await player.ShowBlueMessageAsync($"[Bank] Bank Page {page}/6 opened.").ConfigureAwait(false);
            return;
        }
        // [VEYLORA-CUSTOM END]
        await player.ShowBlueMessageAsync($"[Bank] Switched to Bank Page {page}/6. Open the Vault NPC to use it.").ConfigureAwait(false);
    }

    private static async ValueTask<int> GetVipTierAsync(Player player)
    {
        if (player.Account is { } acc && VeyloraVipBonusPlugIn.VipTierProvider is { } provider)
        {
            try
            {
                var tierName = await provider(acc.GetId(), CancellationToken.None).ConfigureAwait(false);
                if (string.Equals(tierName, "gold", StringComparison.OrdinalIgnoreCase))
                {
                    return 2;
                }

                if (string.Equals(tierName, "silver", StringComparison.OrdinalIgnoreCase))
                {
                    return 1;
                }

                return 0;
            }
            catch
            {
                // Fall back to attribute value below.
            }
        }

        return Math.Max(0, (int)(player.Attributes?[Stats.IsVip] ?? 0));
    }
}

/// <summary>
/// Arguments for <see cref="VeyloraWarehouseChatCommandPlugIn"/>.
/// </summary>
public sealed class WarehouseChatCommandArgs : ArgumentsBase
{
    /// <summary>
    /// Gets or sets the target bank page (1..6).
    /// </summary>
    public int Page { get; set; } = 1;
}
