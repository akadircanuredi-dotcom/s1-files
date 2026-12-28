# Veylora Season 1 — OpenMU Custom Changes Inventory

Branch: `veylora-modularize` (forked from `clean-main` `a262562`, OpenMU upstream base `45f0e43`).  
Purpose: Every custom change made to stock OpenMU `src/` files is either extracted into a `*.Veylora.cs` partial file or tagged inline with `// [VEYLORA-CUSTOM START: ...]` / `// [VEYLORA-CUSTOM END]` (or `// [VEYLORA-CUSTOM: ...]`) so future upstream merges can be audited line-by-line with zero lost behavior.

Files marked with **`[CONFLICT]`** are also modified by `origin/master` (24 `src/` files + 2 test files) and will be merged carefully one-by-one in Stage 2.

---

## 1. Extracted `*.Veylora.cs` Partial Modules (13)

| Partial Module | Host Stock File | Extracted Contents |
|---|---|---|
| `src/GameLogic/Offline/OfflinePlayerManager.Veylora.cs` | `OfflinePlayerManager.cs` | VIP daily `/offlevel` limits (6/12/24h), `_dailyUsage`, `_sessionTimers`, VIP/GrandReset/Quest static DB callbacks, `GetDailyLimitInfoAsync`, `GetRemainingDailyTimeAsync`, `StartOffTradeAsync`, `StartVeyloraSessionExpiryTimer`, `StopVeyloraSessionTimerAsync` |
| `src/GameServer/RemoteView/RemotePlayer.Veylora.cs` | `RemotePlayer.cs` | `SendVeyloraGuardNonceAsync`, `Attach/DetachVeyloraCryptoHandler`, `TryHandleVeyloraIncomingPacketAsync` (short packet, crypto mode, rate limit, economy lock), `OnPacketCryptoViolation` |
| `src/GameLogic/Offline/CombatHandler.Veylora.cs` | `CombatHandler.cs` | `SkillCooldownMilliseconds`, `_skillNextCastUtc`, `IsSkillOnCooldown`, `RecordSkillCast`, `IsBodyguardOrOwnerInSafezone`, `TrySelectBodyguardTarget` |
| `src/GameLogic/PlayerActions/WizardTeleportAction.Veylora.cs` | `WizardTeleportAction.cs` `[CONFLICT]` | `TryTeleportTargetWithSkillVeyloraAsync` (diagnostic logging, endianness fallback, `maxRange = Math.Max(skill.Range + 1, 15)`) |
| `src/GameLogic/DefaultDropGenerator.Veylora.cs` | `DefaultDropGenerator.cs` `[CONFLICT]` | `IsArenaBlockedDrop` (no jewels/feather on Arena), `CalculateMoneyDrop` (level-scaled zen drop) |
| `src/GameServer/MessageHandler/Login/LogInHandlerPlugIn.Veylora.cs` | `LogInHandlerPlugIn.cs` `[CONFLICT]` | `ValidateVeyloraClientSerialAsync` (HWID parse/ban/limit), `IsVeyloraAccountBannedAsync`, `OnVeyloraLoginCompletedAsync` (track, new-device alert, nonce) |
| `src/Network/Listener.Veylora.cs` | `Listener.cs` | `EnableVeyloraPacketCrypto`, `CreateVeyloraConnection` (X25519 + AES-256-GCM transport wrapper) |
| `src/GameLogic/Offline/HealingHandler.Veylora.cs` | `HealingHandler.cs` | `PerformVeyloraSelfHealingAsync`, `PerformVeyloraPartyHealingAsync`, `FindHealthRegenerationSkill`, `HasHealInBuffSlots` |
| `src/GameLogic/Offline/OfflinePlayer.Veylora.cs` | `OfflinePlayer.cs` | `InitializeInMemoryAsync` (pure in-memory bodyguard initialization) |
| `src/GameLogic/PlayerActions/Items/MoveItemAction.Veylora.cs` | `MoveItemAction.cs` | `RequiresNpcProximity`, `IsDuplicateTransformationRing` |
| `src/GameLogic/Player.Veylora.cs` | `Player.cs` `[CONFLICT]` | `RemoveLeftoverBloodCastleQuestItemsAsync` |
| `src/GameLogic/SkillList.Veylora.cs` | `SkillList.cs` | `AddInMemorySkillAsync`, `GrantsItemSkill` (always grant PetSlot mount skills) |
| `src/GameLogic/Bots/BotChatPlugIn.Veylora.cs` | `BotChatPlugIn.cs` | `TryScheduleAiWhisperReply`, `TryScheduleAiSayReply`, `ScheduleAiPostRepliesAsync` |

---

## 2. All 83 Modified Stock `src/` Files (Categorized)

### Anti-Cheat, Security & Transport
- `src/GameServer/RemoteView/RemotePlayer.cs` — Guard untrack, crypto violation handler, incoming packet guard/crypto/rate/economy lock (`RemotePlayer.Veylora.cs`).
- `src/GameServer/MessageHandler/Login/LogInHandlerPlugIn.cs` `[CONFLICT]` — Client serial/HWID ban/limit, account ban check, HWID tracking & nonce (`LogInHandlerPlugIn.Veylora.cs`).
- `src/GameServer/MessageHandler/PacketHandlerPlugInContainer.cs` — Reject & track truncated/unknown/unencrypted packets.
- `src/GameServer/MessageHandler/AreaSkillAttackHandlerPlugIn.cs` — Log unlearned area skill attacks.
- `src/GameServer/MessageHandler/AreaSkillHitHandlerPlugIn.cs` — Log unlearned area skill hits, replayed hit counters, invalid hit sequences.
- `src/GameServer/MessageHandler/TargetedSkillHandlerPlugIn.cs` — Reject & log unlearned targeted skill attempts.
- `src/GameServer/MessageHandler/Vault/VaultMoneyHandlerPlugIn.cs` — Validate Vault NPC proximity on money move.
- `src/GameServer/DefaultTcpGameServerListener.cs` — Enable packet crypto on listener and send crypto capability packet.
- `src/Network/Listener.cs` — Packet crypto connection wrapper (`Listener.Veylora.cs`) + per-IP connection guard & guaranteed slot release.
- `src/Network/Connection.cs` — `PacketCryptoSession` and `FallbackOutputWriter` properties.
- `src/GameLogic/PlayerMovement.cs` — Dead/CC'd walk resync & logging, blocked step logging, safezone entry abuse check, last valid position snap-back.
- `src/GameLogic/PlayerMapTransitions.cs` `[CONFLICT]` — Authorize teleports for VeyloraGuard, reset position tracking & resend buff icons after map change.
- `src/GameLogic/PlayerActions/HitAction.cs` — Melee range & line-of-sight checks.
- `src/GameLogic/PlayerActions/Skills/AttackActionValidator.cs` — Required weapon/class check and skill cooldown check.
- `src/GameLogic/PlayerActions/Skills/TargetedSkillDefaultPlugin.cs` `[CONFLICT]` — Configurable skill range tolerance, out-of-range logging, LoS check, dash teleport auth.
- `src/GameLogic/PlayerActions/ItemConsumeActions/ItemConsumeAction.cs` — Anti-cheat item consume request check.
- `src/GameLogic/PlugIns/AttackSpeedCheck.cs` — Configurable attack speed tolerance % & bot heuristic recording.
- `src/GameLogic/PlugIns/SpeedHackDetectPlugIn.cs` — Combine `VeyloraValidationService.ValidateWalkRequestAsync` with stock speed-hack check.
- `src/GameLogic/Administration/GameMasterActions.cs` `[CONFLICT]` — GM audit logs (`GM_SET_LEVEL`, `GM_TELEPORT`, `GM_GIVE_ITEM`) & GM teleport auth.
- `src/GameLogic/PlayerActions/Chat/ChatMessageCommandProcessor.cs` — Audit log all GM chat commands.
- `src/GameLogic/PlugIns/ChatCommands/ItemChatCommandPlugIn.cs` — Audit log GM `/item` creation.
- `src/GameLogic/PlugIns/ChatCommands/SetMoneyChatCommandPlugIn.cs` — Audit log GM `/setmoney` changes.
- `src/GameLogic/PlugIns/ChatCommands/MoveChatCommandPlugIn.cs` — GM-only `/move`.
- `src/GameLogic/Resets/ResetStatsChatCommandPlugIn.cs` — GM-only `/resetstats`.

### Combat, Skills, Buffs & Balance
- `src/GameLogic/AttackableExtensions.cs` `[CONFLICT]` — Apply `VeyloraBalanceConfig.ApplyDamageMultiplier`.
- `src/GameLogic/PlayerActions/Skills/AreaSkillAttackAction.cs` `[CONFLICT]` — Area skill range check + multi-projectile piercing when `MaximumNumberOfHitsPerAttack == 0`.
- `src/GameLogic/PlayerActions/Skills/AreaSkillHitAction.cs` — Out-of-area hit logging & LoS check.
- `src/GameLogic/PlayerActions/WizardTeleportAction.cs` `[CONFLICT]` — Delegates `TryTeleportTargetWithSkillAsync` to `WizardTeleportAction.Veylora.cs`.
- `src/GameLogic/PoisonMagicEffect.cs` — Halve poison duration on bosses & golden monsters.
- `src/GameLogic/MagicEffectsList.cs` `[CONFLICT]` — Clear Elf/NPC/skill buffs (`1,2,3,4,5,8,82,135,148`) on death.
- `src/GameServer/RemoteView/World/DeActivateMagicEffectPlugIn.cs` — Send `0x2D` `EffectAction.Remove` on buff removal (Bug #42).
- `src/GameServer/RemoteView/World/DeActivateMagicEffectExtendedPlugIn.cs` — Send `0x2D` `EffectAction.Remove` on extended buff removal (Bug #42).
- `src/GameLogic/PlayerActions/Quests/NpcBuffRequestAction.cs` — Persist NPC Elf Helper buff via `VeyloraReconnectStatePlugIn`.
- `src/GameLogic/PlayerActions/TalkNpcAction.cs` `[CONFLICT]` — NPC proximity check + direct dialog buff activation.
- `src/GameLogic/PlayerActions/ItemConsumeActions/ApplyMagicEffectConsumeHandlerPlugIn.cs` — Timed inventory seals (#89), duration from `ExpiresAt`, buff persistence.
- `src/GameLogic/PlayerActions/ItemConsumeActions/ResetFruitConsumeHandlerConfiguration.cs` — `DefaultPointsPerDurability = 100` (stock `10`).
- `src/GameLogic/SkillList.cs` — Built-in PetSlot mount skills & `AddInMemorySkillAsync` (`SkillList.Veylora.cs`).
- `src/GameLogic/Attributes/MonsterAttributeHolder.cs` — Thread-safety lock fixes across attribute dictionary reads/writes.

### Items, Economy, Drops, Crafting & NPCs
- `src/GameLogic/DefaultDropGenerator.cs` `[CONFLICT]` — Boss drop override, BC/DS +25% drop boost, Arena 1.8x / others 3.2x zen multipliers, Arena jewel filter, level-scaled zen drop (`DefaultDropGenerator.Veylora.cs`).
- `src/GameLogic/PlayerActions/Items/BaseItemCraftingHandler.cs` `[CONFLICT]` — Require 4x4 free inventory space before Chaos Machine crafting.
- `src/GameLogic/PlayerActions/Items/BuyNpcItemAction.cs` `[CONFLICT]` — Validate NPC proximity on buy.
- `src/GameLogic/PlayerActions/Items/ItemCraftAction.cs` `[CONFLICT]` — Validate NPC proximity on mix.
- `src/GameLogic/PlayerActions/Items/ItemRepairAction.cs` `[CONFLICT]` — Validate NPC proximity on pet/all repair.
- `src/GameLogic/PlayerActions/Items/SellItemToNpcAction.cs` `[CONFLICT]` — Validate NPC proximity on sell; allow selling bound/timed items (0 zen for timed).
- `src/GameLogic/PlayerActions/Items/MoveItemAction.cs` — NPC storage proximity check & single transformation ring limit (`MoveItemAction.Veylora.cs`).
- `src/GameLogic/PlayerActions/Items/PickupItemAction.cs` — Auto-deposit picked/stacked jewels into Jewel Bank.
- `src/GameLogic/PlayerActions/Items/LuckyCoinActions.cs` — Apply optional `DurationHours` expiration.
- `src/GameLogic/LuckyCoins/LuckyCoinReward.cs` — `DurationHours` property.
- `src/GameLogic/CashShop/CashShopProductExtensions.cs` — Allow timed seals with `ConsumeEffect`.
- `src/GameLogic/CashShop/InventoryProductDelivery.cs` — Automatic Luck on Cash Shop wings/capes.
- `src/GameLogic/PlayerItemDurability.cs` — Dark Raven durability loss ×0.1; exempt timed/CashShop pets from durability decay.
- `src/GameLogic/PlugIns/PeriodicTasks/DurabilityDecayPlugIn.cs` — 5× transformation ring decay, 3× Wizard's Ring decay.
- `src/GameLogic/Storage.cs` — `long` overflow guard in `TryAddMoney` / `TryRemoveMoney`.
- `src/GameLogic/PlugIns/ChatCommands/AddStatChatCommandPlugIn.cs` — Reject `Amount < 1`.

### Offline, Bodyguard, Bots & Party
- `src/GameLogic/Offline/OfflinePlayerManager.cs` — VIP limits, bodyguard pause, expiry timer, `/offtrade` (`OfflinePlayerManager.Veylora.cs`).
- `src/GameLogic/Offline/OfflinePlayer.cs` — `startIntelligence` parameter & `InitializeInMemoryAsync` (`OfflinePlayer.Veylora.cs`).
- `src/GameLogic/Offline/CombatHandler.cs` — Skill cooldowns & bodyguard target priority (`CombatHandler.Veylora.cs`).
- `src/GameLogic/Offline/HealingHandler.cs` — Buff-slot heal detection, bodyguard cooldown & owner/party heal (`HealingHandler.Veylora.cs`).
- `src/GameLogic/Offline/BuffHandler.cs` — Bodyguard owner/party buffing & skill-range reachability.
- `src/GameLogic/Offline/ZenConsumptionHandler.cs` — Exempt bodyguards from PC-Cafe zen fee.
- `src/GameLogic/NPC/AttackableNpcBase.cs` — Forward bodyguard hit notifications to owner.
- `src/GameLogic/Bots/BotChatPlugIn.cs` — AI whisper/say/post replies (`BotChatPlugIn.Veylora.cs`).
- `src/GameLogic/Bots/BotPvpRules.cs` `[CONFLICT]` — Removed stock rule letting bots freely attack PK/outlaw players.
- `src/GameLogic/Party.cs` — Party Zen drop multiplier; exclude bodyguard from EXP share and nearby party count.
- `src/GameLogic/PartyExperienceBonus.cs` `[CONFLICT]` — Fixed party EXP curve + added `GetZenMultiplier`.
- `src/GameLogic/PlayerActions/Party/PartyRequestAction.cs` — Support `/re off` and `/re auto`.
- `src/GameLogic/MuHelper/MuHelper.cs` — Persist MU Helper active/stop state.

### Events, Maps, Resets, Discord & Startup
- `src/GameLogic/Player.cs` `[CONFLICT]` — Persist reconnect state & clean leftover BC quest items (`Player.Veylora.cs`).
- `src/GameLogic/PlayerActions/WarpAction.cs` `[CONFLICT]` — Block warp while Trade/Vault/NPC window is open.
- `src/GameLogic/MiniGames/BloodCastleContext.cs` — Remove BC quest items from finishers; safe score lookup.
- `src/GameLogic/MiniGames/ChaosCastleContext.cs` `[CONFLICT]` — Safe score lookup.
- `src/GameLogic/MiniGames/MiniGameContext.cs` `[CONFLICT]` — Wait for disconnected characters before ending event.
- `src/GameLogic/MiniGames/MiniGameRewardService.cs` — Return early on failed zen award; `continue` on skipped item rewards.
- `src/GameLogic/PlayerActions/MiniGames/EnterMiniGameAction.cs` — Allow PK players into mini-games.
- `src/GameLogic/PlugIns/InvasionEvents/InvasionConfigurationDefaults.cs` — Reduced White Wizard escort counts (5/5).
- `src/GameLogic/PlugIns/PlayerKillerStatePlugIn.cs` `[CONFLICT]` — PK-free Lorencia central PvP Ring (139..142, 126..129).
- `src/GameLogic/Resets/ResetCharacterNpcPlugin.cs` — Auto-trigger `/grandreset` at 70 resets.
- `src/GameLogic/PlugIns/GameEvents/GameEventPublisherPlugIn.cs` — Publish `PlayerKilledEvent` for PvP Discord news.
- `src/GameLogic/PlugIns/GameEvents/GameEventWebhookPlugIn.cs` — Forward `PlayerKilledEvent` to webhook.
- `src/Discord/DiscordMessageFormatter.cs` — Format `PlayerKilledEvent` embed.
- `src/Interfaces/GameEvent.cs` — Register `PlayerKilledEvent` JSON derived type.
- `src/Persistence/Initialization/VersionSeasonSix/Gates.cs` `[CONFLICT]` — Arena spawn gates updated to `(62..65, 114..116)`.
- `src/Startup/Program.cs` `[CONFLICT]` — Wire all 6 Veylora runtime wiring modules on startup.
