// <copyright file="VeyloraJewelBankService.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.DataModel;
using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.GameLogic.Views.Inventory;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.Persistence;

/// <summary>
/// Thread-safe, anti-dupe Jewel Bank service storing single (Level 0) jewels per account in PostgreSQL.
/// </summary>
public static class VeyloraJewelBankService
{
    /// <summary>
    /// Maximum number of jewels deposited in a single command invocation.
    /// </summary>
    public const int MaxDepositPerCommand = 64;

    /// <summary>
    /// Maximum number of single-slot items withdrawn in a single command invocation.
    /// </summary>
    public const int MaxWithdrawPerCommand = 32;

    /// <summary>
    /// Maximum number of stackable Lucky Coins handled in a single command invocation.
    /// </summary>
    public const int MaxStackWithdrawPerCommand = 255;

    /// <summary>
    /// Maximum number of Zen millions (kk) moved in a single command invocation.
    /// </summary>
    public const int MaxZenMillionsPerCommand = 2000;

    /// <summary>
    /// Canonical storage key for banked Zen (in millions / kk).
    /// </summary>
    public const string ZenBalanceKey = "zen_m";

    /// <summary>
    /// Value of one banked Zen unit (1,000,000 Zen = 1kk).
    /// </summary>
    public const int ZenUnit = 1_000_000;

    /// <summary>
    /// Sync notice prefix recognized by the game client.
    /// </summary>
    public const string SyncNoticePrefix = "[JBANK_SYNC]";

    /// <summary>
    /// Continuation sync notice prefix when a balance update spans multiple notices.
    /// </summary>
    public const string SyncNoticeAppendPrefix = "[JBANK_SYNCP]";

    /// <summary>
    /// Persistent account setting key storing whether auto-deposit on item pickup is enabled (<c>1</c>) or disabled (<c>0</c>).
    /// </summary>
    public const string AutoDepositSettingKey = "_auto_deposit";

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> AccountLocks = new();
    private static readonly ConcurrentDictionary<Guid, bool> AutoDepositCache = new();

    /// <summary>
    /// Whitelisted items supported by the Jewel Bank:
    /// Page 1 (Free): jewels, Page 2 (Silver VIP): pets/event boxes/medals/coin, Page 3 (Gold VIP): BC/DS fragments.
    /// </summary>
    public static readonly IReadOnlyList<JewelDef> SupportedJewels =
    [
        new("chaos", "Chaos", 12, 15, ["c", "chaos", "jchaos"], "c", Page: 1),
        new("bless", "Bless", 14, 13, ["b", "bless", "jbless"], "b", Page: 1),
        new("soul", "Soul", 14, 14, ["s", "soul", "jsoul"], "s", Page: 1),
        new("life", "Life", 14, 16, ["l", "life", "jlife"], "l", Page: 1),
        new("creation", "Creation", 14, 22, ["cr", "cre", "creation", "jcreation"], "cr", Page: 1),
        new("harmony", "Harmony", 14, 42, ["h", "joh", "harmony", "jharmony"], "h", Page: 1),
        new("lowstone", "Low Refine Stone", 14, 43, ["ls", "lowstone", "low", "lrs"], "ls", Page: 1),
        new("highstone", "High Refine Stone", 14, 44, ["hs", "highstone", "high", "hrs"], "hs", Page: 1),
        new("gemstone", "Gemstone", 14, 41, ["gem", "gemstone", "gm"], "gm", Page: 1),
        new("imp", "Imp", 13, 1, ["imp", "im", "satan"], "im", ItemLevel: 0, RequireFullDurability: true, IsStackable: false, Page: 2),
        new("angel", "Guardian Angel", 13, 0, ["angel", "ga", "an", "guardianangel"], "an", ItemLevel: 0, RequireFullDurability: true, IsStackable: false, Page: 2),
        new("uniria", "Horn of Uniria", 13, 2, ["uniria", "uni", "horn", "hornofuniria"], "un", ItemLevel: 0, RequireFullDurability: true, IsStackable: false, Page: 2),
        new("boxluck", "Box of Luck", 14, 11, ["box", "boxluck", "bol", "bl"], "bl", ItemLevel: 0, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("firecracker", "Firecracker", 14, 11, ["fc", "fire", "firecracker"], "fc", ItemLevel: 2, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("heartlove", "Heart of Love", 14, 11, ["hl", "heart", "heartlove", "heartoflove"], "hl", ItemLevel: 3, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("silvermedal", "Silver Medal", 14, 11, ["sm", "silver", "silvermedal"], "sm", ItemLevel: 5, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("goldmedal", "Gold Medal", 14, 11, ["gd", "gold", "goldmedal"], "gd", ItemLevel: 6, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("rena", "Rena", 14, 21, ["rena", "rn"], "rn", ItemLevel: 0, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("signoflord", "Sign of Lord", 14, 21, ["sol", "sign", "signoflord"], "sl", ItemLevel: 3, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("lochfeather", "Loch's Feather", 13, 14, ["lf", "feather", "loch", "lochfeather"], "lf", ItemLevel: 0, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("crestmonarch", "Crest of Monarch", 13, 14, ["cm", "crest", "monarch", "crestmonarch"], "cm", ItemLevel: 1, RequireFullDurability: false, IsStackable: false, Page: 2),
        new("bcscroll4", "Scroll Arch. +4", 13, 16, ["bcscroll4", "soa4", "s4"], "s4", ItemLevel: 4, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcscroll5", "Scroll Arch. +5", 13, 16, ["bcscroll5", "soa5", "s5"], "s5", ItemLevel: 5, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcscroll6", "Scroll Arch. +6", 13, 16, ["bcscroll6", "soa6", "s6"], "s6", ItemLevel: 6, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcscroll7", "Scroll Arch. +7", 13, 16, ["bcscroll7", "soa7", "s7"], "s7", ItemLevel: 7, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcbone4", "Blood Bone +4", 13, 17, ["bcbone4", "bb4", "b4"], "b4", ItemLevel: 4, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcbone5", "Blood Bone +5", 13, 17, ["bcbone5", "bb5", "b5"], "b5", ItemLevel: 5, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcbone6", "Blood Bone +6", 13, 17, ["bcbone6", "bb6", "b6"], "b6", ItemLevel: 6, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("bcbone7", "Blood Bone +7", 13, 17, ["bcbone7", "bb7", "b7"], "b7", ItemLevel: 7, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dseye3", "Devil's Eye +3", 14, 17, ["dseye3", "de3", "e3"], "e3", ItemLevel: 3, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dseye4", "Devil's Eye +4", 14, 17, ["dseye4", "de4", "e4"], "e4", ItemLevel: 4, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dseye5", "Devil's Eye +5", 14, 17, ["dseye5", "de5", "e5"], "e5", ItemLevel: 5, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dseye6", "Devil's Eye +6", 14, 17, ["dseye6", "de6", "e6"], "e6", ItemLevel: 6, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dskey3", "Devil's Key +3", 14, 18, ["dskey3", "dk3", "k3"], "k3", ItemLevel: 3, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dskey4", "Devil's Key +4", 14, 18, ["dskey4", "dk4", "k4"], "k4", ItemLevel: 4, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dskey5", "Devil's Key +5", 14, 18, ["dskey5", "dk5", "k5"], "k5", ItemLevel: 5, RequireFullDurability: false, IsStackable: false, Page: 3),
        new("dskey6", "Devil's Key +6", 14, 18, ["dskey6", "dk6", "k6"], "k6", ItemLevel: 6, RequireFullDurability: false, IsStackable: false, Page: 3),
    ];

    /// <summary>
    /// Gets or sets a value indicating whether the Jewel Bank commands are enabled.
    /// </summary>
    public static bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the DB delegate returning all jewel balances for an account.
    /// </summary>
    public static Func<Guid, CancellationToken, Task<Dictionary<string, int>>>? GetBalancesAsync { get; set; }

    /// <summary>
    /// Gets or sets the DB delegate atomically adding <c>amount</c> to an account's jewel balance and logging the change.
    /// Returns the new balance.
    /// </summary>
    public static Func<Guid, string, string, int, CancellationToken, Task<int>>? DepositAsync { get; set; }

    /// <summary>
    /// Gets or sets the DB delegate atomically deducting <c>amount</c> from an account's jewel balance if sufficient and logging the change.
    /// </summary>
    public static Func<Guid, string, string, int, CancellationToken, Task<(bool Success, int BalanceAfter)>>? TryWithdrawAsync { get; set; }

    /// <summary>
    /// Gets or sets the DB delegate persisting the per-account auto-deposit preference.
    /// </summary>
    public static Func<Guid, bool, CancellationToken, Task>? SetAutoDepositAsync { get; set; }

    /// <summary>
    /// Clears the in-memory auto-deposit preference cache (primarily for tests).
    /// </summary>
    internal static void ClearAutoDepositCache() => AutoDepositCache.Clear();

    /// <summary>
    /// Resolves a user-supplied jewel name or alias to its canonical <see cref="JewelDef"/>.
    /// </summary>
    /// <param name="input">The raw token (e.g. <c>b</c>, <c>bless</c>, <c>joh</c>).</param>
    /// <returns>The matching <see cref="JewelDef"/>, or <c>null</c> if unrecognized.</returns>
    public static JewelDef? ResolveJewel(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var normalized = input.Trim().ToLowerInvariant();
        foreach (var jewel in SupportedJewels)
        {
            if (string.Equals(jewel.Key, normalized, StringComparison.Ordinal))
            {
                return jewel;
            }

            foreach (var alias in jewel.Aliases)
            {
                if (string.Equals(alias, normalized, StringComparison.Ordinal))
                {
                    return jewel;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Returns whether automatic Jewel Bank deposit on floor pickup is enabled for the player's account.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <returns><c>true</c> if auto-deposit is enabled; otherwise <c>false</c>.</returns>
    public static async ValueTask<bool> IsAutoDepositEnabledAsync(Player player)
    {
        if (!IsEnabled || player.Account is null || player.Account.IsBot)
        {
            return false;
        }

        var accountId = player.Account.GetId();
        if (AutoDepositCache.TryGetValue(accountId, out var cached))
        {
            return cached;
        }

        if (GetBalancesAsync is not { } getBalances)
        {
            return false;
        }

        try
        {
            var balances = await getBalances(accountId, CancellationToken.None).ConfigureAwait(false);
            var enabled = balances.TryGetValue(AutoDepositSettingKey, out var val) && val > 0;
            AutoDepositCache[accountId] = enabled;
            return enabled;
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Failed to query auto-deposit preference for account {AccountId}.", accountId);
            return false;
        }
    }

    /// <summary>
    /// Toggles or explicitly sets the per-account auto-deposit preference for picked items.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="enabled">Explicit target value, or <c>null</c> to toggle the current setting.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async ValueTask SetAutoDepositPreferenceAsync(Player player, bool? enabled)
    {
        if (!IsEnabled)
        {
            await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            return;
        }

        if (player.Account is null || player.Account.IsBot)
        {
            return;
        }

        var targetState = enabled ?? !await IsAutoDepositEnabledAsync(player).ConfigureAwait(false);
        var accountId = player.Account.GetId();

        if (SetAutoDepositAsync is { } setter)
        {
            try
            {
                await setter(accountId, targetState, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogWarning(ex, "Failed to persist auto-deposit preference for account {AccountId}.", accountId);
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
                return;
            }
        }

        AutoDepositCache[accountId] = targetState;
        await SendMsgAsync(player, GetAutoDepositStatusText(player, targetState)).ConfigureAwait(false);
    }

    /// <summary>
    /// Automatically deposits a supported item picked up from the floor into the account's Jewel Bank when enabled.
    /// </summary>
    /// <param name="player">The player picking up the item.</param>
    /// <param name="pickedItem">The newly picked item or stack target in inventory.</param>
    /// <param name="stackedAmount">Positive delta quantity when stacked onto an existing inventory item; <c>null</c> for newly added slots.</param>
    /// <returns><c>true</c> if the item was deposited into the Jewel Bank.</returns>
    public static async ValueTask<bool> TryAutoDepositPickedItemAsync(Player player, Item pickedItem, int? stackedAmount = null)
    {
        if (!IsEnabled || DepositAsync is not { } depositProvider)
        {
            return false;
        }

        if (!ValidateAutoDepositState(player) || pickedItem.Definition is null || pickedItem.IsTimeLimited() || pickedItem.ItemOptions?.Count > 0)
        {
            return false;
        }

        var def = MatchDefinition(pickedItem.Definition.Group, pickedItem.Definition.Number, pickedItem.Level);
        if (def is null || !await HasAccessToPageAsync(player, def.Page).ConfigureAwait(false))
        {
            return false;
        }

        if (def.RequireFullDurability)
        {
            var requiredDur = pickedItem.Definition.Durability > 0 ? pickedItem.Definition.Durability : (byte)255;
            if (pickedItem.Durability < requiredDur)
            {
                return false;
            }
        }

        if (!await IsAutoDepositEnabledAsync(player).ConfigureAwait(false))
        {
            return false;
        }

        var accountId = player.Account!.GetId();
        var accountLock = AccountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ValidateAutoDepositState(player))
            {
                return false;
            }

            var inventoryItem = player.Inventory?.Items.Contains(pickedItem) == true
                ? pickedItem
                : player.Inventory?.GetItem(pickedItem.ItemSlot);
            if (player.Inventory is null
                || inventoryItem is null
                || inventoryItem.ItemSlot < InventoryConstants.EquippableSlotsCount
                || inventoryItem.Definition != pickedItem.Definition
                || inventoryItem.Level != pickedItem.Level)
            {
                return false;
            }

            int depositQty;
            bool removeWhole;
            if (stackedAmount.HasValue && def.IsStackable)
            {
                depositQty = Math.Min(Math.Max(1, stackedAmount.Value), Math.Max(1, (int)inventoryItem.Durability));
                removeWhole = inventoryItem.Durability <= depositQty;
            }
            else
            {
                depositQty = def.IsStackable ? Math.Max(1, (int)inventoryItem.Durability) : 1;
                removeWhole = true;
            }

            var slot = inventoryItem.ItemSlot;
            if (removeWhole)
            {
                await player.Inventory.RemoveItemAsync(inventoryItem).ConfigureAwait(false);
                await player.PersistenceContext.DeleteAsync(inventoryItem).ConfigureAwait(false);
                await player.InvokeViewPlugInAsync<IItemRemovedPlugIn>(p => p.RemoveItemAsync(slot)).ConfigureAwait(false);
            }
            else
            {
                inventoryItem.Durability = (byte)Math.Max(1, inventoryItem.Durability - depositQty);
                await player.InvokeViewPlugInAsync<IItemDurabilityChangedPlugIn>(p => p.ItemDurabilityChangedAsync(inventoryItem, false)).ConfigureAwait(false);
            }

            await player.SaveProgressAsync().ConfigureAwait(false);

            var charName = player.SelectedCharacter!.Name;
            try
            {
                var balanceAfter = await depositProvider(accountId, charName, def.Key, depositQty, CancellationToken.None).ConfigureAwait(false);
                await RefreshClientSyncAsync(player, accountId).ConfigureAwait(false);
                await SendMsgAsync(player, GetAutoDepositItemText(player, def.DisplayName, depositQty, balanceAfter)).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                player.Logger.LogError(ex, "Jewel Bank auto-deposit failed for {Char} ({Key} x{Count}). Attempting rollback.", charName, def.Key, depositQty);
                VeyloraGuardService.LogSecurityEvent(player, "JEWEL_BANK_ERROR", "CRITICAL", $"Auto-deposit DB failed for {def.Key} x{depositQty}; attempting rollback.");
                await TryReturnJewelsToInventoryAsync(player, def, depositQty).ConfigureAwait(false);
                await player.SaveProgressAsync().ConfigureAwait(false);
                return false;
            }
        }
        finally
        {
            accountLock.Release();
        }
    }

    private static string GetAutoDepositStatusText(Player player, bool enabled)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        return (lang, enabled) switch
        {
            ("tr", true) => "[Jewel Bank] Otomatik toplama (Auto-Deposit): ACIK",
            ("tr", false) => "[Jewel Bank] Otomatik toplama (Auto-Deposit): KAPALI",
            ("ru", true) => "[Jewel Bank] Авто-сбор в банк (Auto-Deposit): ВКЛ",
            ("ru", false) => "[Jewel Bank] Авто-сбор в банк (Auto-Deposit): ВЫКЛ",
            ("es", true) => "[Jewel Bank] Auto-Deposito al recoger: ON",
            ("es", false) => "[Jewel Bank] Auto-Deposito al recoger: OFF",
            ("pt", true) => "[Jewel Bank] Auto-Deposito ao pegar: ON",
            ("pt", false) => "[Jewel Bank] Auto-Deposito ao pegar: OFF",
            (_, true) => "[Jewel Bank] Auto-Deposit on pickup: ON",
            (_, false) => "[Jewel Bank] Auto-Deposit on pickup: OFF",
        };
    }

    private static string GetAutoDepositItemText(Player player, string displayName, int qty, int balanceAfter)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        return lang switch
        {
            "tr" => $"[Jewel Bank] +{qty} {displayName} (Toplam: {balanceAfter})",
            "ru" => $"[Jewel Bank] +{qty} {displayName} (Всего: {balanceAfter})",
            _ => $"[Jewel Bank] +{qty} {displayName} (Total: {balanceAfter})",
        };
    }

    /// <summary>
    /// Validates that the player is in a safe world state (no trade, NPC/vault/chaos box, or open personal shop).
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="errorReason">Outputs a localized-ready reason code if unsafe.</param>
    /// <returns><c>true</c> if safe for inventory/bank mutations.</returns>
    public static bool ValidateSafeState(Player player, out string? errorReason)
    {
        if (player.Account is null || player.Account.IsBot || player.SelectedCharacter is null || player.Inventory is null)
        {
            errorReason = "not_ready";
            return false;
        }

        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld
            || player.OpenedNpc is not null
            || player.ShopStorage?.StoreOpen == true
            || player.SelectedCharacter.IsStoreOpened
            || player.CurrentMiniGame is not null)
        {
            errorReason = "unsafe_state";
            return false;
        }

        errorReason = null;
        return true;
    }

    private static bool ValidateAutoDepositState(Player player)
    {
        if (player.Account is null || player.Account.IsBot || player.SelectedCharacter is null || player.Inventory is null)
        {
            return false;
        }

        return player.PlayerState.CurrentState == PlayerState.EnteredWorld
            && player.OpenedNpc is null
            && player.ShopStorage?.StoreOpen != true
            && !player.SelectedCharacter.IsStoreOpened;
    }

    /// <summary>
    /// Returns whether the user-supplied key refers to banked Zen (in millions / kk).
    /// </summary>
    /// <param name="input">Raw key or alias.</param>
    /// <returns><c>true</c> if the token targets Zen.</returns>
    public static bool IsZenAlias(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        return input.Trim().ToLowerInvariant() is "zen" or "zen_m" or "money" or "kk" or "z";
    }

    /// <summary>
    /// Builds compact client sync notice payloads (<c>[JBANK_SYNC]...</c>) safely within the 241-byte OpenMU notice cap.
    /// </summary>
    /// <param name="balances">Current account balances keyed by canonical storage key.</param>
    /// <returns>One or more sync notice strings.</returns>
    public static IReadOnlyList<string> BuildSyncPayloads(IReadOnlyDictionary<string, int> balances)
    {
        const int maxPayloadBytes = 232;
        var tokens = new List<string>(SupportedJewels.Count + 1);
        if (balances.TryGetValue(ZenBalanceKey, out var zenVal) && zenVal > 0)
        {
            tokens.Add($"z={zenVal}");
        }

        if (balances.TryGetValue(AutoDepositSettingKey, out var autoVal) && autoVal > 0)
        {
            tokens.Add("auto=1");
        }

        foreach (var jewel in SupportedJewels)
        {
            if (balances.TryGetValue(jewel.Key, out var amount) && amount > 0 && !string.IsNullOrEmpty(jewel.SyncCode))
            {
                tokens.Add($"{jewel.SyncCode}={amount}");
            }
        }

        if (tokens.Count == 0)
        {
            return [SyncNoticePrefix];
        }

        var result = new List<string>();
        var currentPrefix = SyncNoticePrefix;
        var currentTokens = new List<string>();
        foreach (var token in tokens)
        {
            var candidate = currentPrefix + string.Join(';', currentTokens.Append(token));
            if (System.Text.Encoding.UTF8.GetByteCount(candidate) > maxPayloadBytes && currentTokens.Count > 0)
            {
                result.Add(currentPrefix + string.Join(';', currentTokens));
                currentPrefix = SyncNoticeAppendPrefix;
                currentTokens.Clear();
            }

            currentTokens.Add(token);
        }

        if (currentTokens.Count > 0)
        {
            result.Add(currentPrefix + string.Join(';', currentTokens));
        }

        return result;
    }

    /// <summary>
    /// Displays Jewel Bank balances in chat (unless <paramref name="silentChat"/> is <c>true</c>) and sends client UI sync notices.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="silentChat">When <c>true</c>, only sends client sync packets without printing chat lines.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async ValueTask ShowBalancesAsync(Player player, bool silentChat = false)
    {
        if (!IsEnabled)
        {
            if (!silentChat)
            {
                await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            }

            return;
        }

        if (player.Account is null || player.Account.IsBot || GetBalancesAsync is not { } getBalances)
        {
            return;
        }

        var accountId = player.Account.GetId();
        Dictionary<string, int> balances;
        try
        {
            balances = await getBalances(accountId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogWarning(ex, "Failed to query Jewel Bank for account {AccountId}.", accountId);
            if (!silentChat)
            {
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
            }

            return;
        }

        AutoDepositCache[accountId] = balances.TryGetValue(AutoDepositSettingKey, out var autoVal) && autoVal > 0;
        await SendSyncPacketsAsync(player, balances).ConfigureAwait(false);
        if (silentChat)
        {
            return;
        }

        var zenM = balances.TryGetValue(ZenBalanceKey, out var zv) ? zv : 0;
        var p1A = SupportedJewels.Where(j => j.Page == 1).Take(5)
            .Select(j => $"{j.DisplayName}: {(balances.TryGetValue(j.Key, out var v) ? v : 0)}");
        var p1B = SupportedJewels.Where(j => j.Page == 1).Skip(5)
            .Select(j => $"{j.DisplayName}: {(balances.TryGetValue(j.Key, out var v) ? v : 0)}");
        var p2 = SupportedJewels.Where(j => j.Page == 2)
            .Select(j => $"{j.DisplayName}: {(balances.TryGetValue(j.Key, out var v) ? v : 0)}");
        var p3 = SupportedJewels.Where(j => j.Page == 3)
            .Select(j => $"{j.DisplayName}: {(balances.TryGetValue(j.Key, out var v) ? v : 0)}");

        await SendMsgAsync(player, $"[Jewel Bank] Zen: {zenM}kk | {string.Join(" | ", p1A)}").ConfigureAwait(false);
        await SendMsgAsync(player, $"[Jewel Bank] {string.Join(" | ", p1B)}").ConfigureAwait(false);
        await SendMsgAsync(player, $"[Jewel Bank P2 - Silver] {string.Join(" | ", p2)}").ConfigureAwait(false);
        await SendMsgAsync(player, $"[Jewel Bank P3 - Gold] {string.Join(" | ", p3)}").ConfigureAwait(false);
        await SendMsgAsync(player, GetText(player, "usage")).ConfigureAwait(false);
    }

    /// <summary>
    /// Deposits matching Level-0 single jewels from inventory into the account's Jewel Bank.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="jewelKeyOrAll">A jewel alias or <c>all</c>.</param>
    /// <param name="maxCount">Optional limit when depositing a single jewel type.</param>
    /// <returns>A result describing deposited counts.</returns>
    public static async ValueTask<JewelBankResult> DepositFromInventoryAsync(Player player, string jewelKeyOrAll, int? maxCount = null)
    {
        if (!IsEnabled)
        {
            await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "disabled");
        }

        if (DepositAsync is not { } depositProvider)
        {
            return new JewelBankResult(false, 0, "no_provider");
        }

        if (!ValidateSafeState(player, out var reason))
        {
            if (reason == "unsafe_state")
            {
                await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
            }

            return new JewelBankResult(false, 0, reason ?? "invalid");
        }

        if (IsZenAlias(jewelKeyOrAll))
        {
            return await DepositZenAsync(player, maxCount ?? 1).ConfigureAwait(false);
        }

        var depositAll = string.Equals(jewelKeyOrAll?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
        JewelDef? targetJewel = null;
        if (!depositAll)
        {
            targetJewel = ResolveJewel(jewelKeyOrAll);
            if (targetJewel is null)
            {
                await SendMsgAsync(player, GetText(player, "unknown_jewel")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "unknown_jewel");
            }

            if (!await HasAccessToPageAsync(player, targetJewel.Page).ConfigureAwait(false))
            {
                await SendMsgAsync(player, GetVipRequiredMessage(targetJewel.Page)).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "vip_required");
            }
        }

        var maxAllowed = targetJewel?.IsStackable == true ? MaxStackWithdrawPerCommand : MaxDepositPerCommand;
        if (maxCount.HasValue && (maxCount.Value <= 0 || maxCount.Value > maxAllowed))
        {
            await SendMsgAsync(player, GetText(player, "bad_count_deposit")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var accountId = player.Account!.GetId();
        var accountLock = AccountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Re-validate after acquiring lock in case trade/NPC/disconnect occurred concurrently.
            if (!ValidateSafeState(player, out var recheckReason))
            {
                if (recheckReason == "unsafe_state")
                {
                    await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
                }

                return new JewelBankResult(false, 0, recheckReason ?? "invalid");
            }

            var remainingLimit = maxCount ?? (depositAll ? int.MaxValue : MaxDepositPerCommand);
            var matched = new List<(Item Item, JewelDef Def, byte Slot, int TakeCount, bool RemoveWhole)>();
            var matchedItems = new HashSet<Item>();

            // If an exact bundle count (10, 20, or 30) was requested for a specific jewel (e.g. Ctrl+RightClick on a bundle),
            // prioritize matching a packed jewel bundle of that size before consuming singles.
            if (targetJewel is not null && maxCount is 10 or 20 or 30)
            {
                foreach (var item in player.Inventory!.Items.ToList())
                {
                    if (item.ItemSlot < InventoryConstants.EquippableSlotsCount || item.Definition is null || item.IsTimeLimited())
                    {
                        continue;
                    }

                    if (TryMatchPackedJewel(item.Definition.Group, item.Definition.Number, item.Level, out var packedDef, out var bundleQty)
                        && string.Equals(packedDef.Key, targetJewel.Key, StringComparison.Ordinal)
                        && bundleQty == maxCount.Value)
                    {
                        matched.Add((item, packedDef, item.ItemSlot, bundleQty, true));
                        matchedItems.Add(item);
                        remainingLimit -= bundleQty;
                        break;
                    }
                }
            }

            if (remainingLimit > 0)
            {
                foreach (var item in player.Inventory!.Items.ToList())
                {
                    if (matchedItems.Contains(item) || item.ItemSlot < InventoryConstants.EquippableSlotsCount || item.Definition is null || item.IsTimeLimited())
                    {
                        continue;
                    }

                    var def = MatchDefinition(item.Definition.Group, item.Definition.Number, item.Level);
                    if (def is not null)
                    {
                        if (targetJewel is not null && !string.Equals(def.Key, targetJewel.Key, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (targetJewel is null && !await HasAccessToPageAsync(player, def.Page).ConfigureAwait(false))
                        {
                            continue;
                        }

                        if (def.RequireFullDurability)
                        {
                            var requiredDur = item.Definition.Durability > 0 ? item.Definition.Durability : (byte)255;
                            if (item.Durability < requiredDur)
                            {
                                continue;
                            }
                        }

                        var stackQty = def.IsStackable ? Math.Max(1, (int)item.Durability) : 1;
                        var take = Math.Min(stackQty, remainingLimit);
                        if (take <= 0)
                        {
                            continue;
                        }

                        matched.Add((item, def, item.ItemSlot, take, take >= stackQty));
                        remainingLimit -= take;
                    }
                    else if (TryMatchPackedJewel(item.Definition.Group, item.Definition.Number, item.Level, out var packedDef, out var bundleQty))
                    {
                        if (targetJewel is not null && !string.Equals(packedDef.Key, targetJewel.Key, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (bundleQty > remainingLimit)
                        {
                            continue;
                        }

                        matched.Add((item, packedDef, item.ItemSlot, bundleQty, true));
                        remainingLimit -= bundleQty;
                    }

                    if (remainingLimit <= 0)
                    {
                        break;
                    }
                }
            }

            if (matched.Count == 0)
            {
                await SendMsgAsync(player, GetText(player, "none_found")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "none_found");
            }

            var removedCounts = new Dictionary<JewelDef, int>();
            foreach (var (item, def, slot, takeCount, removeWhole) in matched)
            {
                if (removeWhole)
                {
                    await player.Inventory!.RemoveItemAsync(item).ConfigureAwait(false);
                    await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
                    await player.InvokeViewPlugInAsync<IItemRemovedPlugIn>(p => p.RemoveItemAsync(slot)).ConfigureAwait(false);
                }
                else
                {
                    item.Durability = (byte)Math.Max(1, item.Durability - takeCount);
                    await player.InvokeViewPlugInAsync<IItemDurabilityChangedPlugIn>(p => p.ItemDurabilityChangedAsync(item, false)).ConfigureAwait(false);
                }

                removedCounts[def] = removedCounts.TryGetValue(def, out var c) ? c + takeCount : takeCount;
            }

            if (removedCounts.Count == 0)
            {
                return new JewelBankResult(false, 0, "remove_failed");
            }

            await player.SaveProgressAsync().ConfigureAwait(false);

            var charName = player.SelectedCharacter!.Name;
            var totalDeposited = 0;
            var summaryParts = new List<string>();
            var rollbackItems = new List<(JewelDef Def, int Count)>();

            foreach (var (def, count) in removedCounts)
            {
                try
                {
                    var balanceAfter = await depositProvider(accountId, charName, def.Key, count, CancellationToken.None).ConfigureAwait(false);
                    totalDeposited += count;
                    summaryParts.Add($"{def.DisplayName} +{count} (={balanceAfter})");
                }
                catch (Exception ex)
                {
                    player.Logger.LogError(ex, "Jewel Bank DB deposit failed for {Char} ({Key} x{Count}). Attempting inventory rollback.", charName, def.Key, count);
                    VeyloraGuardService.LogSecurityEvent(player, "JEWEL_BANK_ERROR", "CRITICAL", $"DB deposit failed for {def.Key} x{count}; attempting rollback.");
                    rollbackItems.Add((def, count));
                }
            }

            if (rollbackItems.Count > 0)
            {
                foreach (var (def, count) in rollbackItems)
                {
                    await TryReturnJewelsToInventoryAsync(player, def, count).ConfigureAwait(false);
                }

                await player.SaveProgressAsync().ConfigureAwait(false);
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
            }

            await RefreshClientSyncAsync(player, accountId).ConfigureAwait(false);

            if (totalDeposited > 0)
            {
                await SendMsgAsync(player, $"[Jewel Bank] + {string.Join(", ", summaryParts)}").ConfigureAwait(false);
                return new JewelBankResult(true, totalDeposited, "ok");
            }

            return new JewelBankResult(false, 0, "db_error");
        }
        finally
        {
            accountLock.Release();
        }
    }

    /// <summary>
    /// Atomically withdraws supported items from the account's Jewel Bank into the character's inventory.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="jewelKeyOrAlias">The item key, alias, or <c>zen</c>.</param>
    /// <param name="count">Number of items (or millions of Zen for <c>zen</c>) to withdraw.</param>
    /// <returns>A result describing withdrawn count.</returns>
    public static async ValueTask<JewelBankResult> WithdrawToInventoryAsync(Player player, string jewelKeyOrAlias, int count)
    {
        if (!IsEnabled)
        {
            await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "disabled");
        }

        if (TryWithdrawAsync is not { } withdrawProvider)
        {
            return new JewelBankResult(false, 0, "no_provider");
        }

        if (!ValidateSafeState(player, out var reason))
        {
            if (reason == "unsafe_state")
            {
                await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
            }

            return new JewelBankResult(false, 0, reason ?? "invalid");
        }

        if (IsZenAlias(jewelKeyOrAlias))
        {
            return await WithdrawZenAsync(player, count).ConfigureAwait(false);
        }

        var jewel = ResolveJewel(jewelKeyOrAlias);
        if (jewel is null)
        {
            await SendMsgAsync(player, GetText(player, "unknown_jewel")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "unknown_jewel");
        }

        // Withdrawing already-stored items is always allowed even if VIP expired;
        // depositing and auto-depositing Page 2/3 items still require VIP.

        var maxWithdraw = jewel.IsStackable ? MaxStackWithdrawPerCommand : MaxWithdrawPerCommand;
        if (count <= 0 || count > maxWithdraw)
        {
            await SendMsgAsync(player, GetText(player, "bad_count_withdraw")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var itemDef = player.GameContext.Configuration.Items.FirstOrDefault(i => i.Group == jewel.Group && i.Number == jewel.Number);
        if (itemDef is null)
        {
            player.Logger.LogWarning("Jewel Bank could not find ItemDefinition ({Group}, {Number}) in GameContext.", jewel.Group, jewel.Number);
            return new JewelBankResult(false, 0, "missing_def");
        }

        var accountId = player.Account!.GetId();
        var accountLock = AccountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ValidateSafeState(player, out var recheckReason))
            {
                if (recheckReason == "unsafe_state")
                {
                    await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
                }

                return new JewelBankResult(false, 0, recheckReason ?? "invalid");
            }

            var slotsNeeded = jewel.IsStackable ? (count + 254) / 255 : count;
            var freeSlotCount = player.Inventory!.FreeSlots.Take(slotsNeeded).Count();
            if (freeSlotCount < slotsNeeded)
            {
                await SendMsgAsync(player, GetText(player, "no_space")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "no_space");
            }

            var charName = player.SelectedCharacter!.Name;
            bool dbSuccess;
            int balanceAfter;
            try
            {
                (dbSuccess, balanceAfter) = await withdrawProvider(accountId, charName, jewel.Key, count, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogError(ex, "Jewel Bank DB withdraw failed for {Char} ({Key} x{Count}).", charName, jewel.Key, count);
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "db_error");
            }

            if (!dbSuccess)
            {
                await SendMsgAsync(player, GetText(player, "insufficient")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "insufficient");
            }

            var delivered = 0;
            if (jewel.IsStackable)
            {
                var remaining = count;
                while (remaining > 0)
                {
                    var chunk = Math.Min(remaining, 255);
                    var item = player.PersistenceContext.CreateNew<Item>();
                    item.Definition = itemDef;
                    item.Level = jewel.ItemLevel;
                    item.Durability = (byte)chunk;

                    if (await player.Inventory.AddItemAsync(item).ConfigureAwait(false))
                    {
                        await player.InvokeViewPlugInAsync<IItemAppearPlugIn>(p => p.ItemAppearAsync(item)).ConfigureAwait(false);
                        delivered += chunk;
                        remaining -= chunk;
                    }
                    else
                    {
                        await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
                        break;
                    }
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    var item = player.PersistenceContext.CreateNew<Item>();
                    item.Definition = itemDef;
                    item.Level = jewel.ItemLevel;
                    item.Durability = itemDef.Durability > 0 ? itemDef.Durability : (byte)1;

                    if (await player.Inventory.AddItemAsync(item).ConfigureAwait(false))
                    {
                        await player.InvokeViewPlugInAsync<IItemAppearPlugIn>(p => p.ItemAppearAsync(item)).ConfigureAwait(false);
                        delivered++;
                    }
                    else
                    {
                        await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
                        break;
                    }
                }
            }

            var undelivered = count - delivered;
            if (undelivered > 0 && DepositAsync is { } refundProvider)
            {
                try
                {
                    balanceAfter = await refundProvider(accountId, charName, jewel.Key, undelivered, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    player.Logger.LogError(ex, "Jewel Bank refund failed for {Char} ({Key} x{Count}).", charName, jewel.Key, undelivered);
                    VeyloraGuardService.LogSecurityEvent(player, "JEWEL_BANK_ERROR", "CRITICAL", $"Withdraw refund failed for {jewel.Key} x{undelivered}.");
                }
            }

            await RefreshClientSyncAsync(player, accountId).ConfigureAwait(false);

            if (delivered > 0)
            {
                await player.SaveProgressAsync().ConfigureAwait(false);
                var balLabel = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant() switch
                {
                    "tr" => "Kalan",
                    "ru" => "Ост.",
                    "es" or "pt" => "Saldo",
                    _ => "Bal",
                };
                await SendMsgAsync(player, $"[Jewel Bank] - {jewel.DisplayName} x{delivered} ({balLabel}: {balanceAfter})").ConfigureAwait(false);
                return new JewelBankResult(true, delivered, "ok");
            }

            await SendMsgAsync(player, GetText(player, "no_space")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "no_space");
        }
        finally
        {
            accountLock.Release();
        }
    }

    /// <summary>
    /// Deposits Zen (in units of 1,000,000 / 1kk) from inventory into the account's Jewel Bank.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="millions">Number of millions (1..2000) to deposit.</param>
    /// <returns>A result describing deposited millions.</returns>
    public static async ValueTask<JewelBankResult> DepositZenAsync(Player player, int millions)
    {
        if (!IsEnabled)
        {
            await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "disabled");
        }

        if (DepositAsync is not { } depositProvider)
        {
            return new JewelBankResult(false, 0, "no_provider");
        }

        if (!ValidateSafeState(player, out var reason))
        {
            if (reason == "unsafe_state")
            {
                await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
            }

            return new JewelBankResult(false, 0, reason ?? "invalid");
        }

        if (millions <= 0 || millions > MaxZenMillionsPerCommand)
        {
            await SendMsgAsync(player, GetText(player, "bad_count_zen")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var zenLong = (long)millions * ZenUnit;
        if (zenLong > int.MaxValue)
        {
            await SendMsgAsync(player, GetText(player, "bad_count_zen")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var zenAmount = (int)zenLong;
        var accountId = player.Account!.GetId();
        var accountLock = AccountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ValidateSafeState(player, out var recheckReason))
            {
                if (recheckReason == "unsafe_state")
                {
                    await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
                }

                return new JewelBankResult(false, 0, recheckReason ?? "invalid");
            }

            if (!player.TryRemoveMoney(zenAmount))
            {
                await SendMsgAsync(player, GetText(player, "insufficient_zen")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "insufficient_zen");
            }

            await player.InvokeViewPlugInAsync<IUpdateMoneyPlugIn>(p => p.UpdateMoneyAsync()).ConfigureAwait(false);
            await player.SaveProgressAsync().ConfigureAwait(false);

            var charName = player.SelectedCharacter!.Name;
            try
            {
                var balanceAfter = await depositProvider(accountId, charName, ZenBalanceKey, millions, CancellationToken.None).ConfigureAwait(false);
                await RefreshClientSyncAsync(player, accountId).ConfigureAwait(false);
                await SendMsgAsync(player, $"[Jewel Bank] + Zen {millions}kk (={balanceAfter}kk)").ConfigureAwait(false);
                return new JewelBankResult(true, millions, "ok");
            }
            catch (Exception ex)
            {
                player.Logger.LogError(ex, "Jewel Bank DB Zen deposit failed for {Char} ({Millions}kk). Rolling back inventory Zen.", charName, millions);
                VeyloraGuardService.LogSecurityEvent(player, "JEWEL_BANK_ERROR", "CRITICAL", $"DB Zen deposit failed ({millions}kk); rolling back.");
                player.TryAddMoney(zenAmount);
                await player.InvokeViewPlugInAsync<IUpdateMoneyPlugIn>(p => p.UpdateMoneyAsync()).ConfigureAwait(false);
                await player.SaveProgressAsync().ConfigureAwait(false);
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "db_error");
            }
        }
        finally
        {
            accountLock.Release();
        }
    }

    /// <summary>
    /// Atomically withdraws Zen (in units of 1,000,000 / 1kk) from the account's Jewel Bank into inventory.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="millions">Number of millions (1..2000) to withdraw.</param>
    /// <returns>A result describing withdrawn millions.</returns>
    public static async ValueTask<JewelBankResult> WithdrawZenAsync(Player player, int millions)
    {
        if (!IsEnabled)
        {
            await SendMsgAsync(player, GetText(player, "disabled")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "disabled");
        }

        if (TryWithdrawAsync is not { } withdrawProvider)
        {
            return new JewelBankResult(false, 0, "no_provider");
        }

        if (!ValidateSafeState(player, out var reason))
        {
            if (reason == "unsafe_state")
            {
                await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
            }

            return new JewelBankResult(false, 0, reason ?? "invalid");
        }

        if (millions <= 0 || millions > MaxZenMillionsPerCommand)
        {
            await SendMsgAsync(player, GetText(player, "bad_count_zen")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var zenLong = (long)millions * ZenUnit;
        if (zenLong > int.MaxValue)
        {
            await SendMsgAsync(player, GetText(player, "bad_count_zen")).ConfigureAwait(false);
            return new JewelBankResult(false, 0, "bad_count");
        }

        var zenAmount = (int)zenLong;
        var accountId = player.Account!.GetId();
        var accountLock = AccountLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ValidateSafeState(player, out var recheckReason))
            {
                if (recheckReason == "unsafe_state")
                {
                    await SendMsgAsync(player, GetText(player, "unsafe_state")).ConfigureAwait(false);
                }

                return new JewelBankResult(false, 0, recheckReason ?? "invalid");
            }

            var maxInventoryZen = player.GameContext?.Configuration?.MaximumInventoryMoney ?? 2_000_000_000;
            if ((long)player.Money + zenAmount > maxInventoryZen || !player.CanAddMoney(zenAmount))
            {
                await SendMsgAsync(player, GetText(player, "zen_full")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "zen_full");
            }

            var charName = player.SelectedCharacter!.Name;
            bool dbSuccess;
            int balanceAfter;
            try
            {
                (dbSuccess, balanceAfter) = await withdrawProvider(accountId, charName, ZenBalanceKey, millions, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                player.Logger.LogError(ex, "Jewel Bank DB Zen withdraw failed for {Char} ({Millions}kk).", charName, millions);
                await SendMsgAsync(player, GetText(player, "db_error")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "db_error");
            }

            if (!dbSuccess)
            {
                await SendMsgAsync(player, GetText(player, "insufficient")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "insufficient");
            }

            if (!player.TryAddMoney(zenAmount))
            {
                if (DepositAsync is { } refundProvider)
                {
                    try
                    {
                        await refundProvider(accountId, charName, ZenBalanceKey, millions, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        player.Logger.LogError(ex, "Jewel Bank Zen refund failed for {Char} ({Millions}kk).", charName, millions);
                        VeyloraGuardService.LogSecurityEvent(player, "JEWEL_BANK_ERROR", "CRITICAL", $"Zen refund failed ({millions}kk).");
                    }
                }

                await SendMsgAsync(player, GetText(player, "zen_full")).ConfigureAwait(false);
                return new JewelBankResult(false, 0, "zen_full");
            }

            await player.InvokeViewPlugInAsync<IUpdateMoneyPlugIn>(p => p.UpdateMoneyAsync()).ConfigureAwait(false);
            await player.SaveProgressAsync().ConfigureAwait(false);
            await RefreshClientSyncAsync(player, accountId).ConfigureAwait(false);
            await SendMsgAsync(player, $"[Jewel Bank] - Zen {millions}kk (={balanceAfter}kk)").ConfigureAwait(false);
            return new JewelBankResult(true, millions, "ok");
        }
        finally
        {
            accountLock.Release();
        }
    }

    private static async ValueTask TryReturnJewelsToInventoryAsync(Player player, JewelDef def, int count)
    {
        var itemDef = player.GameContext.Configuration.Items.FirstOrDefault(i => i.Group == def.Group && i.Number == def.Number);
        if (itemDef is null || player.Inventory is null)
        {
            return;
        }

        if (def.IsStackable)
        {
            var remaining = count;
            while (remaining > 0)
            {
                var chunk = Math.Min(remaining, 255);
                var item = player.PersistenceContext.CreateNew<Item>();
                item.Definition = itemDef;
                item.Level = def.ItemLevel;
                item.Durability = (byte)chunk;
                if (await player.Inventory.AddItemAsync(item).ConfigureAwait(false))
                {
                    await player.InvokeViewPlugInAsync<IItemAppearPlugIn>(p => p.ItemAppearAsync(item)).ConfigureAwait(false);
                }
                else
                {
                    await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
                }

                remaining -= chunk;
            }

            return;
        }

        for (var i = 0; i < count; i++)
        {
            var item = player.PersistenceContext.CreateNew<Item>();
            item.Definition = itemDef;
            item.Level = def.ItemLevel;
            item.Durability = itemDef.Durability > 0 ? itemDef.Durability : (byte)1;
            if (await player.Inventory.AddItemAsync(item).ConfigureAwait(false))
            {
                await player.InvokeViewPlugInAsync<IItemAppearPlugIn>(p => p.ItemAppearAsync(item)).ConfigureAwait(false);
            }
            else
            {
                await player.PersistenceContext.DeleteAsync(item).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask RefreshClientSyncAsync(Player player, Guid accountId)
    {
        if (GetBalancesAsync is not { } getBalances)
        {
            return;
        }

        try
        {
            var latest = await getBalances(accountId, CancellationToken.None).ConfigureAwait(false);
            await SendSyncPacketsAsync(player, latest).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            player.Logger.LogDebug(ex, "Jewel Bank post-op sync refresh failed for {AccountId}.", accountId);
        }
    }

    private static async ValueTask SendSyncPacketsAsync(Player player, IReadOnlyDictionary<string, int> balances)
    {
        foreach (var payload in BuildSyncPayloads(balances))
        {
            await SendMsgAsync(player, payload).ConfigureAwait(false);
        }
    }

    private static JewelDef? MatchDefinition(byte group, short number, byte itemLevel)
    {
        foreach (var j in SupportedJewels)
        {
            if (j.Group == group && j.Number == number && j.ItemLevel == itemLevel)
            {
                return j;
            }
        }

        return null;
    }

    private static bool TryMatchPackedJewel(byte group, short number, byte itemLevel, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JewelDef? jewelDef, out int bundleQty)
    {
        jewelDef = null;
        bundleQty = 0;

        if (group != 12 || itemLevel > 2)
        {
            return false;
        }

        var key = number switch
        {
            30 => "bless",
            31 => "soul",
            136 => "life",
            137 => "creation",
            139 => "gemstone",
            140 => "harmony",
            141 => "chaos",
            142 => "lowstone",
            143 => "highstone",
            _ => null,
        };

        if (key is null)
        {
            return false;
        }

        foreach (var j in SupportedJewels)
        {
            if (string.Equals(j.Key, key, StringComparison.Ordinal))
            {
                jewelDef = j;
                bundleQty = (itemLevel + 1) * 10;
                return true;
            }
        }

        return false;
    }

    private static ValueTask SendMsgAsync(Player player, string text)
    {
        return player.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(text, MessageType.BlueNormal));
    }

    private static string GetText(Player player, string key)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        return (lang, key) switch
        {
            ("tr", "disabled") => "[Jewel Bank] Su anda devre disi.",
            ("ru", "disabled") => "[Jewel Bank] Сейчас отключен.",
            ("es", "disabled") => "[Jewel Bank] Desactivado temporalmente.",
            ("pt", "disabled") => "[Jewel Bank] Desativado no momento.",
            (_, "disabled") => "[Jewel Bank] Currently disabled.",

            ("tr", "unsafe_state") => "[Jewel Bank] Trade, NPC, Depo veya Pazar acikken kullanilamaz.",
            ("ru", "unsafe_state") => "[Jewel Bank] Нельзя использовать при открытой торговле, NPC или магазине.",
            ("es", "unsafe_state") => "[Jewel Bank] No se puede usar con Trade, NPC, Baul o Tienda abiertos.",
            ("pt", "unsafe_state") => "[Jewel Bank] Nao pode ser usado com Trade, NPC, Bau ou Loja abertos.",
            (_, "unsafe_state") => "[Jewel Bank] Cannot be used while Trade, NPC, Vault, or Shop is open.",

            ("tr", "unknown_jewel") => "[Jewel Bank] Gecersiz esya! Ornek: zen, bless, soul, chaos, life, imp, angel, boxluck",
            ("ru", "unknown_jewel") => "[Jewel Bank] Неверный предмет! Пример: zen, bless, soul, chaos, life, imp, angel, boxluck",
            ("es", "unknown_jewel") => "[Jewel Bank] Objeto invalido! Ej: zen, bless, soul, chaos, life, imp, angel, boxluck",
            ("pt", "unknown_jewel") => "[Jewel Bank] Item invalido! Ex: zen, bless, soul, chaos, life, imp, angel, boxluck",
            (_, "unknown_jewel") => "[Jewel Bank] Invalid item! Example: zen, bless, soul, chaos, life, imp, angel, boxluck",

            ("tr", "bad_count_deposit") => $"[Jewel Bank] Adet 1 ile {MaxDepositPerCommand} (coin 255) arasinda olmalidir.",
            ("ru", "bad_count_deposit") => $"[Jewel Bank] Количество должно быть от 1 до {MaxDepositPerCommand} (монет до 255).",
            ("es", "bad_count_deposit") => $"[Jewel Bank] La cantidad debe ser entre 1 y {MaxDepositPerCommand} (monedas 255).",
            ("pt", "bad_count_deposit") => $"[Jewel Bank] A quantidade deve ser entre 1 e {MaxDepositPerCommand} (moedas 255).",
            (_, "bad_count_deposit") => $"[Jewel Bank] Amount must be between 1 and {MaxDepositPerCommand} (coins 255).",

            ("tr", "bad_count_withdraw") => $"[Jewel Bank] Cekim adedi 1 ile {MaxWithdrawPerCommand} arasinda olmalidir.",
            ("ru", "bad_count_withdraw") => $"[Jewel Bank] Количество вывода должно быть от 1 до {MaxWithdrawPerCommand}.",
            ("es", "bad_count_withdraw") => $"[Jewel Bank] La cantidad de retiro debe ser entre 1 y {MaxWithdrawPerCommand}.",
            ("pt", "bad_count_withdraw") => $"[Jewel Bank] A quantidade de saque deve ser entre 1 e {MaxWithdrawPerCommand}.",
            (_, "bad_count_withdraw") => $"[Jewel Bank] Withdraw amount must be between 1 and {MaxWithdrawPerCommand}.",

            ("tr", "bad_count_zen") => $"[Jewel Bank] Zen miktari 1 ile {MaxZenMillionsPerCommand} kk arasinda olmalidir.",
            ("ru", "bad_count_zen") => $"[Jewel Bank] Сумма Zen должна быть от 1 до {MaxZenMillionsPerCommand} kk.",
            ("es", "bad_count_zen") => $"[Jewel Bank] La cantidad de Zen debe ser entre 1 y {MaxZenMillionsPerCommand} kk.",
            ("pt", "bad_count_zen") => $"[Jewel Bank] A quantidade de Zen deve ser entre 1 e {MaxZenMillionsPerCommand} kk.",
            (_, "bad_count_zen") => $"[Jewel Bank] Zen amount must be between 1 and {MaxZenMillionsPerCommand} kk.",

            ("tr", "insufficient_zen") => "[Jewel Bank] Envanterde yeterli Zen yok.",
            ("ru", "insufficient_zen") => "[Jewel Bank] Недостаточно Zen в инвентаре.",
            ("es", "insufficient_zen") => "[Jewel Bank] No hay suficiente Zen en el inventario.",
            ("pt", "insufficient_zen") => "[Jewel Bank] Zen insuficiente no inventario.",
            (_, "insufficient_zen") => "[Jewel Bank] Not enough Zen in inventory.",

            ("tr", "zen_full") => "[Jewel Bank] Envanter Zen limiti (2kkk) asilamaz!",
            ("ru", "zen_full") => "[Jewel Bank] Превышен лимит Zen в инвентаре (2kkk)!",
            ("es", "zen_full") => "[Jewel Bank] No puedes superar el limite de Zen (2kkk) en inventario!",
            ("pt", "zen_full") => "[Jewel Bank] Nao e possivel exceder o limite de Zen (2kkk) no inventario!",
            (_, "zen_full") => "[Jewel Bank] Inventory Zen limit (2kkk) would be exceeded!",

            ("tr", "none_found") => "[Jewel Bank] Envanterde uygun esya (tam dayanim/+0) bulunamadi.",
            ("ru", "none_found") => "[Jewel Bank] В инвентаре нет подходящих предметов.",
            ("es", "none_found") => "[Jewel Bank] No se encontraron objetos validos en el inventario.",
            ("pt", "none_found") => "[Jewel Bank] Nenhum item valido encontrado no inventario.",
            (_, "none_found") => "[Jewel Bank] No matching valid items found in inventory.",

            ("tr", "no_space") => "[Jewel Bank] Envanterde yeterli bos alan yok!",
            ("ru", "no_space") => "[Jewel Bank] Недостаточно свободного места в инвентаре!",
            ("es", "no_space") => "[Jewel Bank] No hay suficiente espacio libre en el inventario!",
            ("pt", "no_space") => "[Jewel Bank] Sem espaco livre suficiente no inventario!",
            (_, "no_space") => "[Jewel Bank] Not enough free space in inventory!",

            ("tr", "insufficient") => "[Jewel Bank] Bankada yeterli tas bakiyeniz yok.",
            ("ru", "insufficient") => "[Jewel Bank] Недостаточно камней в банке.",
            ("es", "insufficient") => "[Jewel Bank] Saldo insuficiente en el Jewel Bank.",
            ("pt", "insufficient") => "[Jewel Bank] Saldo insuficiente no Jewel Bank.",
            (_, "insufficient") => "[Jewel Bank] Insufficient jewel balance in bank.",

            ("tr", "db_error") => "[Jewel Bank] Veritabani hatasi, lutfen tekrar deneyin.",
            ("ru", "db_error") => "[Jewel Bank] Ошибка базы данных, попробуйте снова.",
            ("es", "db_error") => "[Jewel Bank] Error de base de datos, intentalo de nuevo.",
            ("pt", "db_error") => "[Jewel Bank] Erro de banco de dados, tente novamente.",
            (_, "db_error") => "[Jewel Bank] Database error, please try again.",

            ("tr", "usage") => "[Jewel Bank] Yatir: /jdeposit <all|tas> [adet] | Cek: /jwithdraw <tas> <adet>",
            ("ru", "usage") => "[Jewel Bank] Внести: /jdeposit <all|камень> [кол-во] | Снять: /jwithdraw <камень> <кол-во>",
            ("es", "usage") => "[Jewel Bank] Depositar: /jdeposit <all|joya> [cant] | Retirar: /jwithdraw <joya> <cant>",
            ("pt", "usage") => "[Jewel Bank] Depositar: /jdeposit <all|joia> [qtd] | Sacar: /jwithdraw <joia> <qtd>",
            _ => "[Jewel Bank] Deposit: /jdeposit <all|jewel> [count] | Withdraw: /jwithdraw <jewel> <count>",
        };
    }

    /// <summary>
    /// Determines whether the player meets the VIP tier required for the given Jewel Bank page
    /// (Page 1: Free, Page 2: Silver VIP+, Page 3: Gold VIP).
    /// </summary>
    private static async ValueTask<bool> HasAccessToPageAsync(Player player, byte page)
    {
        if (page <= 1)
        {
            return true;
        }

        var requiredTier = page == 2 ? 1 : 2;
        var tier = await GetVipTierAsync(player).ConfigureAwait(false);
        return tier >= requiredTier;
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
                // Fall back to attribute check below.
            }
        }

        var attrVal = (int)(player.Attributes?[Attributes.Stats.IsVip] ?? 0);
        return Math.Max(0, attrVal);
    }

    private static string GetVipRequiredMessage(byte page) => page == 2
        ? "[Jewel Bank] Page 2 requires Silver VIP or Gold VIP."
        : "[Jewel Bank] Page 3 (BC/DS fragments) requires Gold VIP.";

    /// <summary>
    /// Describes a supported item definition for the Jewel Bank.
    /// </summary>
    public sealed record JewelDef(
        string Key,
        string DisplayName,
        byte Group,
        short Number,
        string[] Aliases,
        string SyncCode = "",
        byte ItemLevel = 0,
        bool RequireFullDurability = false,
        bool IsStackable = false,
        byte Page = 1)
    {
        /// <summary>
        /// Gets a value indicating whether this item belongs to Page 2.
        /// </summary>
        public bool IsPageTwo => this.Page == 2;
    }

    /// <summary>
    /// Represents the outcome of a Jewel Bank operation.
    /// </summary>
    public readonly record struct JewelBankResult(bool Success, int ProcessedCount, string Code);
}
