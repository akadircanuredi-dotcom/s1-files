// <copyright file="VeyloraWeeklyGoldenBossPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns;

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.PlugIns.PeriodicTasks;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// Spawns the weekly raid bosses:
/// - Saturday 10:00 (server time): Golden Lizard King (80, Box +4) in Atlans (Map 7) for up to 6 hours.
/// - Sunday 22:00 (server time): Golden Tantallos (82, Box +5) in Tarkan (Map 8) for up to 6 hours.
/// </summary>
[PlugIn]
[Display(Name = "Veylora Weekly Golden +4/+5 Bosses", Description = "Spawns Golden Lizard King (+4) Saturdays 10:00 in Atlans and Golden Tantallos (+5) Sundays 22:00 in Tarkan for 6 hours.")]
[Guid("C4E7A912-3B58-4D61-9A23-8F1C5E7B9045")]
public sealed class VeyloraWeeklyGoldenBossPlugIn : IPeriodicTaskPlugIn
{
    private const ushort AtlansMapNumber = 7;
    private const ushort TarkanMapNumber = 8;
    private const short GoldenLizardKingNumber = 80;
    private const short GoldenTantallosNumber = 82;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BossLifetime = TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5);

    private readonly PerServerSchedule _schedule = new();
    private readonly ConcurrentDictionary<string, DateOnly> _lastSpawnDate = new();
    private readonly ConcurrentDictionary<string, (Monster Boss, GameMap Map, DateTime DespawnAtUtc, string Label)> _activeBosses = new();

    /// <inheritdoc />
    public async ValueTask ExecuteTaskAsync(GameContext gameContext)
    {
        if (!this._schedule.TryStartRun(gameContext, CheckInterval))
        {
            return;
        }

        await this.CleanupExpiredBossesAsync(gameContext).ConfigureAwait(false);

        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);

        if (now.DayOfWeek == DayOfWeek.Saturday && now.Hour == 10 && now.Minute == 0)
        {
            await this.TrySpawnWeeklyBossAsync(
                gameContext,
                "sat_lizard",
                today,
                AtlansMapNumber,
                GoldenLizardKingNumber,
                "Golden Lizard King (+4)",
                "Atlans").ConfigureAwait(false);
        }
        else if (now.DayOfWeek == DayOfWeek.Sunday && now.Hour == 22 && now.Minute == 0)
        {
            await this.TrySpawnWeeklyBossAsync(
                gameContext,
                "sun_tantallos",
                today,
                TarkanMapNumber,
                GoldenTantallosNumber,
                "Golden Tantallos (+5)",
                "Tarkan").ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void ForceStart()
    {
        this._schedule.ForceStart();
    }

    private async Task TrySpawnWeeklyBossAsync(
        GameContext gameContext,
        string slotKey,
        DateOnly today,
        ushort mapNumber,
        short monsterNumber,
        string bossLabel,
        string mapLabel)
    {
        if (this._lastSpawnDate.TryGetValue(slotKey, out var last) && last == today)
        {
            return;
        }

        var map = await gameContext.GetMapAsync(mapNumber).ConfigureAwait(false);
        var monsterDef = gameContext.Configuration.Monsters.FirstOrDefault(m => m.Number == monsterNumber);
        if (map is null || monsterDef is null)
        {
            return;
        }

        var spawnPoint = map.Terrain.RandomWalkableCoordinate;
        if (spawnPoint is null)
        {
            return;
        }

        this._lastSpawnDate[slotKey] = today;

        var area = new MonsterSpawnArea
        {
            GameMap = map.Definition,
            MonsterDefinition = monsterDef,
            SpawnTrigger = SpawnTrigger.OnceAtEventStart,
            Quantity = 1,
            X1 = spawnPoint.Value.X,
            X2 = spawnPoint.Value.X,
            Y1 = spawnPoint.Value.Y,
            Y2 = spawnPoint.Value.Y,
        };

        var boss = new Monster(
            area,
            monsterDef,
            map,
            gameContext.DropGenerator,
            new BasicMonsterIntelligence(),
            gameContext.PlugInManager,
            gameContext.PathFinderPool)
        {
            LimitRandomMovesToSpawnArea = gameContext.Configuration.LimitMonsterRandomMovesToSpawnArea,
        };

        boss.Initialize();
        await map.AddAsync(boss).ConfigureAwait(false);
        boss.OnSpawn();

        this._activeBosses[slotKey] = (boss, map, DateTime.UtcNow + BossLifetime, bossLabel);

        await BroadcastLocalizedAsync(
            gameContext,
            lang => lang switch
            {
                "tr" => $"[HAFTALIK BOSS] {bossLabel}, {mapLabel} haritasinda ortaya cikti! (kesilene kadar)",
                "ru" => $"[ЕЖЕНЕДЕЛЬНЫЙ БОСС] {bossLabel} появился в {mapLabel}! (пока не будет убит)",
                "pl" => $"[TYGODNIOWY BOSS] {bossLabel} pojawił się w {mapLabel}! (do zabicia)",
                "es" => $"[JEFE SEMANAL] {bossLabel} ha aparecido en {mapLabel}! (hasta ser derrotado)",
                "pt" => $"[CHEFE SEMANAL] {bossLabel} apareceu em {mapLabel}! (até ser derrotado)",
                _ => $"[WEEKLY BOSS] {bossLabel} has spawned in {mapLabel}! (until slain)",
            }).ConfigureAwait(false);
    }

    private async Task CleanupExpiredBossesAsync(GameContext gameContext)
    {
        var nowUtc = DateTime.UtcNow;
        foreach (var kv in this._activeBosses.ToArray())
        {
            var (boss, map, despawnAt, label) = kv.Value;
            if (!boss.IsAlive)
            {
                this._activeBosses.TryRemove(kv.Key, out _);
                continue;
            }

            if (nowUtc >= despawnAt)
            {
                this._activeBosses.TryRemove(kv.Key, out _);
                await map.RemoveAsync(boss).ConfigureAwait(false);
                await BroadcastLocalizedAsync(
                    gameContext,
                    lang => lang switch
                    {
                        "tr" => $"[HAFTALIK BOSS] {label} suresi doldugu icin kayboldu.",
                        "ru" => $"[ЕЖЕНЕДЕЛЬНЫЙ БОСС] {label} исчез (время вышло).",
                        "pl" => $"[TYGODNIOWY BOSS] {label} zniknął (czas minął).",
                        "es" => $"[JEFE SEMANAL] {label} ha desaparecido.",
                        "pt" => $"[CHEFE SEMANAL] {label} desapareceu.",
                        _ => $"[WEEKLY BOSS] {label} has vanished.",
                    }).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask BroadcastLocalizedAsync(IGameContext gameContext, Func<string, string> formatter)
    {
        await gameContext.ForEachPlayerAsync(async p =>
        {
            var lang = p.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
            var message = formatter(lang);
            await p.InvokeViewPlugInAsync<IShowMessagePlugIn>(v => v.ShowMessageAsync(message, MessageType.GoldenCenter)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
