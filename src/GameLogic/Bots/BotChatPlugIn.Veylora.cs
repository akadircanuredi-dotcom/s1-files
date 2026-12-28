// <copyright file="BotChatPlugIn.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Bots;

using MUnique.OpenMU.GameLogic.Offline;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;

/// <summary>
/// Veylora AI chat reply handlers (whisper, nearby say, and global post) for <see cref="BotChatPlugIn"/>.
/// </summary>
public partial class BotChatPlugIn
{
    private bool TryScheduleAiWhisperReply(Player sender, Player receiver, string message)
    {
        if (this.Configuration is not { } aiWhisperConfig
            || !IsBot(receiver)
            || sender is OfflinePlayer
            || !this.GetThrottle(receiver.GameContext).TryReserveWhisperReply(receiver, DateTime.UtcNow, aiWhisperConfig.WhisperReplyCooldown))
        {
            return false;
        }

        var botName = receiver.SelectedCharacter?.Name ?? "Player";
        var aiSenderName = sender.SelectedCharacter?.Name ?? string.Empty;
        var mapName = receiver.CurrentMap?.Definition.Name.ValueInNeutralLanguage ?? "Lorencia";
        var delay = TimeSpan.FromMilliseconds(Rand.NextInt(2000, 5000));
        RunLater(
            receiver.GameContext,
            delay,
            async () =>
            {
                if (!IsAvailable(receiver) || sender.PlayerState.CurrentState != PlayerState.EnteredWorld)
                {
                    return;
                }

                var aiReply = await BotAiChatClient.TryGetReplyAsync("whisper", botName, aiSenderName, mapName, message).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(aiReply))
                {
                    await BotChatSpeaker.WhisperAsync(receiver, sender, new LocalizedString(aiReply), CreateBotValues(receiver)).ConfigureAwait(false);
                }
            });
        return true;
    }

    private bool TryScheduleAiSayReply(Player sender, string message, ChatMessageType messageType, BotChatConfiguration configuration)
    {
        if (messageType != ChatMessageType.Normal
            || sender is OfflinePlayer
            || sender.CurrentMap is not { } aiMap
            || sender.SelectedCharacter?.Name is not { } localSenderName)
        {
            return false;
        }

        var nearbyBot = aiMap.GetAttackablesInRange(sender.Position, 8)
            .OfType<OfflinePlayer>()
            .FirstOrDefault(b => IsBot(b) && IsAvailable(b));
        if (nearbyBot is null
            || !this.GetThrottle(nearbyBot.GameContext).TryReserveWhisperReply(nearbyBot, DateTime.UtcNow, configuration.WhisperReplyCooldown))
        {
            return false;
        }

        var botName = nearbyBot.SelectedCharacter?.Name ?? "Player";
        var mapName = aiMap.Definition.Name.ValueInNeutralLanguage ?? "Lorencia";
        var delay = TimeSpan.FromMilliseconds(Rand.NextInt(2000, 5000));
        RunLater(
            nearbyBot.GameContext,
            delay,
            async () =>
            {
                if (!IsAvailable(nearbyBot) || sender.PlayerState.CurrentState != PlayerState.EnteredWorld)
                {
                    return;
                }

                var aiReply = await BotAiChatClient.TryGetReplyAsync("say", botName, localSenderName, mapName, message).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(aiReply))
                {
                    await BotChatSpeaker.SayAsync(nearbyBot, new LocalizedString(aiReply), CreateBotValues(nearbyBot), toward: sender).ConfigureAwait(false);
                }
            });
        return true;
    }

    private async ValueTask ScheduleAiPostRepliesAsync(Player sender, string message)
    {
        if (sender is OfflinePlayer
            || sender.SelectedCharacter?.Name is not { } postSenderName
            || !IsPostCommandActive(sender.GameContext)
            || !BotAiChatClient.TryReserveAiPostWindow(TimeSpan.FromSeconds(20)))
        {
            return;
        }

        var allPlayers = await sender.GameContext.GetPlayersAsync().ConfigureAwait(false);
        var availableBots = allPlayers
            .OfType<OfflinePlayer>()
            .Where(b => IsBot(b) && IsAvailable(b))
            .ToList();
        if (availableBots.Count == 0)
        {
            return;
        }

        var replyCount = Math.Min(availableBots.Count, Rand.NextInt(1, 4)); // 1 to 3 random bots
        for (var i = 0; i < replyCount; i++)
        {
            var pickIdx = Rand.NextInt(0, availableBots.Count);
            var bot = availableBots[pickIdx];
            availableBots.RemoveAt(pickIdx);

            var botName = bot.SelectedCharacter?.Name ?? "Player";
            var mapName = bot.CurrentMap?.Definition.Name.ValueInNeutralLanguage ?? "Lorencia";
            var delayMs = i == 0 ? Rand.NextInt(3000, 6000) : i == 1 ? Rand.NextInt(7000, 12000) : Rand.NextInt(13000, 19000);
            RunLater(
                bot.GameContext,
                TimeSpan.FromMilliseconds(delayMs),
                async () =>
                {
                    if (!IsAvailable(bot))
                    {
                        return;
                    }

                    var aiReply = await BotAiChatClient.TryGetReplyAsync("post", botName, postSenderName, mapName, message).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(aiReply))
                    {
                        await BotChatSpeaker.PostAsync(bot, new LocalizedString(aiReply), CreateBotValues(bot)).ConfigureAwait(false);
                    }
                });
        }
    }
}
