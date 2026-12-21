# VeyloraGuard (OpenMU Server)

Server-side anti-cheat, server-authoritative gameplay validation, transport packet encryption (VLP1), cheat signature distribution, punishment/ban-wave engine, and economy auditing for Veylora MU Season 1.

## Folder Structure

- `src/GameLogic/VeyloraGuard/`
  - `VeyloraGuardService.cs` — Session nonce, HMAC-SHA256 heartbeat v2 (`0xFA 0x05`, clock drift), 5-signal fuzzy HWID (`0xFA 0x04`), single-use launcher token v2, client digest verification.
  - `VeyloraGuardCrypto.cs` — HMAC-SHA256, constant-time comparison, shared key loading (`VEYLORA_GUARD_KEY` / `VEYLORA_GUARD_KEY_FILE`).
  - `VeyloraValidationService.cs` / `VeyloraValidationSettings.cs` — Server-authoritative checks for movement/teleport/safezone, combat range/LOS/skill cooldowns, potion/consumable rate & auto-pot jitter, macro/bot regularity, NPC distance/map/dialog authority.
  - `VeyloraPunishmentService.cs` — Risk score tracking, decay, warn/kick/tempban/permban, and delayed randomized ban-wave queue (`/guardwave`).
  - `VeyloraSignatureService.cs` — Hot-reloading signed cheat signature DB (`veylora-signatures.json`), pushed to clients over `0xFA 0x06/0x07` (`/sigreload`, `/sigstats`).
  - `VeyloraAntiDupePlugIn.cs` — Item duplication & trade/vault/inventory integrity checks.
  - `SpeedHackViolationRecorder.cs` — Bridges `SpeedHackDetectPlugIn` violations into VeyloraGuard risk scoring.
  - `VeyloraGuardChatCommands.cs` — GM commands: `/guardstatus`, `/guardlog`, `/tempban`, `/unban`, `/guardwave`, `/sigreload`, `/sigstats`.
- `src/GameServer/VeyloraGuard/`
  - `VeyloraGuardSessionHandlerPlugIn.cs` — Handles `0xFA 0x02/0x04/0x05/0x07` guard session, HWID, heartbeat, and signature ACK packets.
  - `VeyloraGuardChecksumHandlerPlugIn.cs` — Handles client checksum/integrity packets.
  - `LogOutByCheatDetectionHandlerPlugIn.cs` — Handles client-reported cheat detection logout packets.
- `src/Network/VeyloraGuard/`
  - `VeyloraConnectionGuard.cs` — Per-IP connection count, connection rate limiting, and bad-packet IP blocking.
  - `VeyloraX25519.cs`, `VeyloraPacketCryptoConfig.cs`, `VeyloraPacketCryptoSession.cs`, `VeyloraPacketEncryptor.cs`, `VeyloraPacketDecryptor.cs` — VLP1 transport encryption (X25519 + HKDF-SHA256 + AES-256-GCM with replay/tamper protection).
- `src/Startup/VeyloraGuard/`
  - `VeyloraGuardWiring.cs` — PostgreSQL `veylora.*` schema setup (`hwid_signals`, `used_launch_tokens`, `ban_queue`, `hwid_ban`, `zen_snapshot`, audit logs) and service wiring.
  - `VeyloraEconomyAuditor.cs` — Periodic DB auditor for duplicate item IDs, slot overlaps, rare items, and abnormal Zen growth.
- `tests/MUnique.OpenMU.Tests/VeyloraGuard/`
  - `VeyloraGuardTests.cs`, `VeyloraValidationTests.cs`, `VeyloraRound3Tests.cs`.

## Core OpenMU Hook Points

- **Startup & Network:** `src/Startup/Program.cs`, `src/Network/Listener.cs`, `src/Network/Connection.cs`, `src/GameServer/DefaultTcpGameServerListener.cs`, `src/GameServer/RemoteView/RemotePlayer.cs`.
- **Login & Packet Dispatch:** `src/GameServer/MessageHandler/Login/LogInHandlerPlugIn.cs`, `src/GameServer/MessageHandler/PacketHandlerPlugInContainer.cs`.
- **Movement & Map Transitions:** `src/GameLogic/PlayerMovement.cs`, `src/GameLogic/PlayerMapTransitions.cs`.
- **Combat & Skills:** `src/GameLogic/PlayerActions/HitAction.cs`, `src/GameLogic/PlayerActions/Skills/{AttackActionValidator,TargetedSkillDefaultPlugin,AreaSkillAttackAction,AreaSkillHitAction}.cs`, `src/GameServer/MessageHandler/{TargetedSkillHandlerPlugIn,AreaSkillAttackHandlerPlugIn,AreaSkillHitHandlerPlugIn}.cs`, `src/GameLogic/PlugIns/{SpeedHackDetectPlugIn,AttackSpeedCheck}.cs`.
- **Items, Consumables & Money:** `src/GameLogic/Storage.cs`, `src/GameLogic/PlayerActions/ItemConsumeActions/ItemConsumeAction.cs`.
- **NPC Authority:** `src/GameLogic/PlayerActions/TalkNpcAction.cs`, `src/GameLogic/PlayerActions/Items/{BuyNpcItemAction,SellItemToNpcAction,ItemCraftAction,ItemRepairAction,MoveItemAction}.cs`, `src/GameServer/MessageHandler/Vault/VaultMoneyHandlerPlugIn.cs`.
- **GM Audit:** `src/GameLogic/PlayerActions/Chat/ChatMessageCommandProcessor.cs`, `src/GameLogic/PlugIns/ChatCommands/{ItemChatCommandPlugIn,SetMoneyChatCommandPlugIn}.cs`, `src/GameLogic/Administration/GameMasterActions.cs`.

## Environment Variables (`VEYLORA_*`)

| Category | Variables |
|---|---|
| **Core / Auth** | `VEYLORA_GUARD_KEY`, `VEYLORA_GUARD_KEY_FILE`, `VEYLORA_ENFORCE_CLIENT_GUARD`, `VEYLORA_REQUIRE_LAUNCH_TOKEN`, `VEYLORA_CLIENT_DIGESTS`, `VEYLORA_CLIENT_DIGESTS_FILE`, `VEYLORA_SIGNATURES_FILE`, `VEYLORA_MAX_CLOCK_DRIFT_PCT` |
| **Transport Crypto** | `VEYLORA_PACKET_CRYPTO` |
| **Network Guard** | `VEYLORA_MAX_CONN_PER_IP`, `VEYLORA_MAX_CONN_RATE_PER_10S`, `VEYLORA_IP_BAD_PACKET_THRESHOLD`, `VEYLORA_IP_BLOCK_SECONDS`, `VEYLORA_GUARD_LIMIT_LOOPBACK` |
| **Punishment & Ban Waves** | `VEYLORA_ENFORCE_PUNISHMENT`, `VEYLORA_PUNISH_WARN`, `VEYLORA_PUNISH_KICK`, `VEYLORA_PUNISH_TEMPBAN`, `VEYLORA_PUNISH_TEMPBAN_HOURS`, `VEYLORA_PUNISH_PERMBAN`, `VEYLORA_PUNISH_DECAY_PER_HOUR`, `VEYLORA_BAN_WAVE_ENABLED`, `VEYLORA_BAN_WAVE_MIN_HOURS`, `VEYLORA_BAN_WAVE_MAX_HOURS` |
| **Movement & Safezone** | `VEYLORA_MAX_STEP_DISTANCE`, `VEYLORA_MAX_WALK_STEPS_PER_PACKET`, `VEYLORA_MAX_WALK_TILES_PER_WINDOW`, `VEYLORA_WALK_WINDOW_SECONDS`, `VEYLORA_MAX_UNEXPLAINED_JUMP_TILES`, `VEYLORA_SAFEZONE_ABUSE_MAX_ENTRIES`, `VEYLORA_SAFEZONE_ABUSE_WINDOW_SECONDS` |
| **Combat & Skills** | `VEYLORA_ATTACK_SPEED_TOLERANCE_PCT`, `VEYLORA_MELEE_MAX_RANGE`, `VEYLORA_RANGED_MELEE_MAX_RANGE`, `VEYLORA_SKILL_RANGE_TOLERANCE`, `VEYLORA_CHECK_LINE_OF_SIGHT`, `VEYLORA_SKILL_COOLDOWNS`, `VEYLORA_SKILL_COOLDOWN_DEFAULT_MS` |
| **Potions, Bots & NPC** | `VEYLORA_POTION_MAX_PER_SEC`, `VEYLORA_CONSUMABLE_MAX_PER_SEC`, `VEYLORA_AUTOPOT_MIN_SAMPLES`, `VEYLORA_AUTOPOT_MAX_STDDEV_MS`, `VEYLORA_BOT_MIN_SAMPLES`, `VEYLORA_BOT_MAX_STDDEV_MS`, `VEYLORA_BOT_MIN_SESSION_MINUTES`, `VEYLORA_BOT_IDLE_RESET_SECONDS`, `VEYLORA_MAX_NPC_DISTANCE` |
| **Economy Auditor** | `VEYLORA_ECONOMY_AUDIT_INTERVAL_MINUTES`, `VEYLORA_AUDIT_MIN_ITEM_LEVEL`, `VEYLORA_AUDIT_MIN_ITEM_OPTIONS`, `VEYLORA_MAX_ZEN_PER_HOUR` |
