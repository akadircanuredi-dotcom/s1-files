// <copyright file="VeyloraGrandResetChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MUnique.OpenMU.GameLogic.Attributes;
using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.PlayerActions;
using MUnique.OpenMU.GameLogic.Resets;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.GameLogic.Views.Login;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Handles the <c>/grandreset</c> chat command after reaching the 70-reset cap.
/// </summary>
[Guid("E8B2F5C3-4D74-4A29-9C6F-1A2B3C4D5E02")]
[PlugIn]
[Display(Name = "Veylora Grand Reset Command", Description = "Allows 70-reset characters at level 400 to perform a Grand Reset for WCoin, Goblin Points, and bonus stats.")]
[ChatCommandHelp(Command, CharacterStatus.Normal)]
public sealed class VeyloraGrandResetChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/grandreset";
    private const int RequiredResets = 70;
    private const int RequiredLevel = 400;
    private const int RequiredZen = 100_000_000;
    private const int MaxGrandResets = 10;
    private const int RewardGoblinPoints = 1500;
    private const int RewardWCoin = 1000;
    private const int BonusPointsPerGrandReset = 10_000;

    private static readonly ConcurrentDictionary<Guid, byte> InProgress = new();
    private readonly LogoutAction _logoutAction = new();

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.Normal;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        if (player.SelectedCharacter is not { } character || player.Attributes is null || player.Account is null)
        {
            return;
        }

        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (player.PlayerState.CurrentState != PlayerState.EnteredWorld || player.CurrentMiniGame is not null)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => "[Veylora MU] Ticaret, NPC veya etkinlik sirasinda Grand Reset atilamaz.",
                "ru" => "[Veylora MU] Нельзя сделать Grand Reset во время торговли, диалога с NPC или ивента.",
                "es" => "[Veylora MU] No se puede hacer Grand Reset durante comercio, NPC o evento.",
                "pt" => "[Veylora MU] Nao e possivel fazer Grand Reset durante troca, NPC ou evento.",
                _ => "[Veylora MU] Cannot perform Grand Reset while trading, in an NPC dialog, or in an event.",
            }).ConfigureAwait(false);
            return;
        }

        var currentResets = (int)player.Attributes[Stats.Resets];
        if (currentResets < RequiredResets)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => $"[Veylora MU] Grand Reset icin en az {RequiredResets} Reset gereklidir (Mevcut: {currentResets}).",
                "ru" => $"[Veylora MU] Для Grand Reset требуется минимум {RequiredResets} ресетов (сейчас: {currentResets}).",
                "es" => $"[Veylora MU] Se requieren al menos {RequiredResets} Resets para Grand Reset (Actual: {currentResets}).",
                "pt" => $"[Veylora MU] Sao necessarios pelo menos {RequiredResets} Resets para Grand Reset (Atual: {currentResets}).",
                _ => $"[Veylora MU] Grand Reset requires at least {RequiredResets} Resets (Current: {currentResets}).",
            }).ConfigureAwait(false);
            return;
        }

        var currentLevel = (int)player.Attributes[Stats.Level];
        if (currentLevel < RequiredLevel)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => $"[Veylora MU] Grand Reset icin Level {RequiredLevel} olmalisiniz (Mevcut: {currentLevel}).",
                "ru" => $"[Veylora MU] Для Grand Reset нужен {RequiredLevel} уровень (сейчас: {currentLevel}).",
                "es" => $"[Veylora MU] Debes ser Nivel {RequiredLevel} para Grand Reset (Actual: {currentLevel}).",
                "pt" => $"[Veylora MU] Voce precisa estar no Nivel {RequiredLevel} para Grand Reset (Atual: {currentLevel}).",
                _ => $"[Veylora MU] You must be Level {RequiredLevel} for Grand Reset (Current: {currentLevel}).",
            }).ConfigureAwait(false);
            return;
        }

        if (!InProgress.TryAdd(character.Id, 0))
        {
            return;
        }

        try
        {
            var currentGrandResets = 0;
            if (OfflinePlayerManager.GrandResetCountProvider is { } countProvider)
            {
                try
                {
                    currentGrandResets = await countProvider(character.Id, default).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    player.Logger.LogWarning(ex, "Failed to read Grand Reset count for {Character}.", character.Name);
                    await player.ShowBlueMessageAsync(lang switch
                    {
                        "tr" => "[Veylora MU] Grand Reset verisi okunamadi, lutfen tekrar deneyin.",
                        "ru" => "[Veylora MU] Не удалось прочитать данные Grand Reset, попробуйте ещё раз.",
                        "es" => "[Veylora MU] No se pudo leer el estado de Grand Reset, intenta de nuevo.",
                        "pt" => "[Veylora MU] Nao foi possivel ler os dados do Grand Reset, tente novamente.",
                        _ => "[Veylora MU] Failed to read Grand Reset data, please try again.",
                    }).ConfigureAwait(false);
                    return;
                }

                if (currentGrandResets >= MaxGrandResets)
                {
                    await player.ShowBlueMessageAsync(lang switch
                    {
                        "tr" => $"[Veylora MU] Maksimum Grand Reset sinirina ({MaxGrandResets} GR) ulastiniz.",
                        "ru" => $"[Veylora MU] Вы достигли максимума Grand Reset ({MaxGrandResets} GR).",
                        "es" => $"[Veylora MU] Has alcanzado el limite maximo de Grand Reset ({MaxGrandResets} GR).",
                        "pt" => $"[Veylora MU] Voce atingiu o limite maximo de Grand Reset ({MaxGrandResets} GR).",
                        _ => $"[Veylora MU] You have reached the maximum Grand Reset limit ({MaxGrandResets} GR).",
                    }).ConfigureAwait(false);
                    return;
                }
            }

            if (!player.TryRemoveMoney(RequiredZen))
            {
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => $"[Veylora MU] Grand Reset icin {RequiredZen:N0} Zen gereklidir.",
                    "ru" => $"[Veylora MU] Для Grand Reset требуется {RequiredZen:N0} Zen.",
                    "es" => $"[Veylora MU] Se requieren {RequiredZen:N0} Zen para Grand Reset.",
                    "pt" => $"[Veylora MU] Sao necessarios {RequiredZen:N0} Zen para Grand Reset.",
                    _ => $"[Veylora MU] Grand Reset requires {RequiredZen:N0} Zen.",
                }).ConfigureAwait(false);
                return;
            }

            var grandResets = currentGrandResets + 1;

            player.Attributes[Stats.Resets] = 0;
            player.Attributes[Stats.Level] = 1;
            character.Experience = ResetCharacterAction.GetExperienceForLevel(player.GameContext, 1);

            character.CharacterClass?.StatAttributes
                .Where(s => s.IncreasableByPlayer)
                .ForEach(s => player.Attributes[s.Attribute] = s.BaseValue);

            var questBonusStats = await VeyloraQuestNpcPlugIn.GetQuestBonusStatsAsync(character.Id).ConfigureAwait(false);
            character.LevelUpPoints = (grandResets * BonusPointsPerGrandReset) + questBonusStats;
            await player.RunPersistenceExclusiveAsync(() =>
            {
                player.Account.GoblinPoints = (int)Math.Min((long)player.Account.GoblinPoints + RewardGoblinPoints, int.MaxValue);
                player.Account.WCoinC = (int)Math.Min((long)player.Account.WCoinC + RewardWCoin, int.MaxValue);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

            if (character.CharacterClass?.HomeMap is { } homeMapDef
                && await player.GameContext.GetMapAsync((ushort)homeMapDef.Number).ConfigureAwait(false) is { } homeMap
                && (homeMap.SafeZoneSpawnGate ?? homeMap.Definition.ExitGates.FirstOrDefault()) is { } homeGate)
            {
                var pt = homeGate.GetRandomPoint();
                character.PositionX = pt.X;
                character.PositionY = pt.Y;
                character.CurrentMap = homeGate.Map;
            }

            // Save character state first; if GrandResetRecorder fails, restore resets and re-save to prevent split state.
            await player.SaveProgressAsync().ConfigureAwait(false);

            if (OfflinePlayerManager.GrandResetRecorder is { } recorder)
            {
                try
                {
                    grandResets = await recorder(character.Id, default).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    player.Attributes[Stats.Resets] = currentResets;
                    player.Attributes[Stats.Level] = currentLevel;
                    player.TryAddMoney(RequiredZen);
                    await player.RunPersistenceExclusiveAsync(() =>
                    {
                        player.Account.GoblinPoints = Math.Max(0, player.Account.GoblinPoints - RewardGoblinPoints);
                        player.Account.WCoinC = Math.Max(0, player.Account.WCoinC - RewardWCoin);
                        return ValueTask.CompletedTask;
                    }).ConfigureAwait(false);
                    await player.SaveProgressAsync().ConfigureAwait(false);
                    player.Logger.LogWarning(ex, "Failed to record Grand Reset count in DB for {Character}.", character.Name);
                    await player.ShowBlueMessageAsync(lang switch
                    {
                        "tr" => "[Veylora MU] Grand Reset kaydi sirasinda hata olustu, lutfen tekrar deneyin.",
                        "ru" => "[Veylora MU] Ошибка при сохранении Grand Reset, попробуйте ещё раз.",
                        "es" => "[Veylora MU] Error al guardar el Grand Reset, intenta de nuevo.",
                        "pt" => "[Veylora MU] Erro ao registrar o Grand Reset, tente novamente.",
                        _ => "[Veylora MU] Error saving Grand Reset, please try again.",
                    }).ConfigureAwait(false);
                    return;
                }
            }

            await VeyloraDynamicExpPlugIn.RefreshPlayerBonusAsync(player, notify: false).ConfigureAwait(false);

            await player.GameContext.ForEachPlayerAsync(async target =>
            {
                var targetLang = target.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
                var announcement = targetLang switch
                {
                    "tr" => $"[GRAND RESET] '{character.Name}', {grandResets}. Grand Reset'ini tamamladi! (+{RewardWCoin} WC, +{RewardGoblinPoints} GP)",
                    "ru" => $"[GRAND RESET] '{character.Name}' завершил(а) {grandResets}-й Grand Reset! (+{RewardWCoin} WC, +{RewardGoblinPoints} GP)",
                    "es" => $"[GRAND RESET] '{character.Name}' completo su Grand Reset #{grandResets}! (+{RewardWCoin} WC, +{RewardGoblinPoints} GP)",
                    "pt" => $"[GRAND RESET] '{character.Name}' concluiu seu Grand Reset #{grandResets}! (+{RewardWCoin} WC, +{RewardGoblinPoints} GP)",
                    _ => $"[GRAND RESET] '{character.Name}' completed Grand Reset #{grandResets}! (+{RewardWCoin} WC, +{RewardGoblinPoints} GP)",
                };
                var sender = targetLang switch
                {
                    "tr" => "[SISTEM]",
                    "ru" => "[СИСТЕМА]",
                    "es" => "[SISTEMA]",
                    "pt" => "[SISTEMA]",
                    _ => "[SYSTEM]",
                };
                await target.InvokeViewPlugInAsync<IShowMessagePlugIn>(p => p.ShowMessageAsync(announcement, MessageType.GoldenCenter)).ConfigureAwait(false);
                await target.InvokeViewPlugInAsync<Views.IChatViewPlugIn>(p => p.ChatMessageAsync(announcement, sender, ChatMessageType.GlobalNotification)).ConfigureAwait(false);
            }).ConfigureAwait(false);

            await this._logoutAction.LogoutAsync(player, LogoutType.BackToCharacterSelection).ConfigureAwait(false);
        }
        finally
        {
            InProgress.TryRemove(character.Id, out _);
        }
    }
}
