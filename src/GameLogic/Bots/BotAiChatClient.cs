// <copyright file="BotAiChatClient.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.Bots;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;

/// <summary>
/// Calls the local VeyloraMU Cloudflare AI bot chat service (<c>http://127.0.0.1:18890/reply</c>)
/// to produce short, human-like replies for whisper, nearby say, and /post messages.
/// Never throws; returns <c>null</c> when skipped or unavailable.
/// </summary>
internal static class BotAiChatClient
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:18890/reply");

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private static readonly string[] Styles =
    [
        "short and chill",
        "helpful veteran player",
        "casual and slightly sarcastic",
        "friendly grinder",
        "brief and direct",
    ];

    private static long lastAiPostUtcTicks;

    /// <summary>
    /// Reserves a global cooldown window for AI /post replies so bots never spam back-to-back.
    /// </summary>
    internal static bool TryReserveAiPostWindow(TimeSpan cooldown)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var prevTicks = Volatile.Read(ref lastAiPostUtcTicks);
        if (nowTicks - prevTicks < cooldown.Ticks)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref lastAiPostUtcTicks, nowTicks, prevTicks) == prevTicks;
    }

    /// <summary>
    /// Requests a short AI reply for a bot. Returns <c>null</c> if skipped or on any error.
    /// </summary>
    internal static async ValueTask<string?> TryGetReplyAsync(
        string channel,
        string botName,
        string playerName,
        string mapName,
        string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        try
        {
            var style = Styles[Math.Abs(botName.GetHashCode(StringComparison.Ordinal)) % Styles.Length];
            var payload = JsonSerializer.Serialize(new
            {
                channel,
                bot_name = botName,
                player_name = playerName,
                map_name = mapName,
                message,
                style,
            });

            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(Endpoint, content).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("skip", out var skipProp) && skipProp.GetBoolean())
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("reply", out var replyProp))
            {
                var reply = replyProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    return reply;
                }
            }
        }
        catch
        {
            // Never let AI service errors affect the game server.
        }

        return null;
    }
}
