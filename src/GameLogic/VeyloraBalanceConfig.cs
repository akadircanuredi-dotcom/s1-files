// <copyright file="VeyloraBalanceConfig.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic;

using System.IO;
using System.Text.Json;
using System.Threading;
using MUnique.OpenMU.DataModel.Entities;

/// <summary>
/// Hot-reloadable PvE and PvP damage multiplier configuration loaded from <c>VEYLORA_BALANCE_FILE</c>
/// (default <c>/opt/games/veylora-balance.json</c>). All multipliers default to <c>1.0</c>.
/// </summary>
public static class VeyloraBalanceConfig
{
    private const string DefaultPath = "/opt/games/veylora-balance.json";

    private static readonly object WatchLock = new();
    private static readonly string ConfigPath = ResolveConfigPath();
    private static BalanceSnapshot _snapshot = LoadSnapshot(ConfigPath);
    private static FileSystemWatcher? _watcher;
    private static Timer? _debounceTimer;

    static VeyloraBalanceConfig()
    {
        StartWatcher();
    }

    /// <summary>
    /// Reloads the balance JSON file immediately.
    /// </summary>
    /// <returns><c>true</c> if the file was found and loaded cleanly; otherwise, <c>false</c>.</returns>
    public static bool Reload()
    {
        var loaded = LoadSnapshot(ConfigPath);
        Volatile.Write(ref _snapshot, loaded);
        return loaded.LoadedFromFile;
    }

    /// <summary>
    /// Applies the configured PvE, PvP, or monster-vs-player damage multiplier without modifying base formulas.
    /// </summary>
    /// <param name="attacker">The attacking entity.</param>
    /// <param name="defender">The defending entity.</param>
    /// <param name="skill">The optional skill used.</param>
    /// <param name="damage">The calculated hit damage before balance multiplier.</param>
    /// <returns>The adjusted damage (clamped to at least 1 when input damage is positive).</returns>
    public static int ApplyDamageMultiplier(IAttacker attacker, IAttackable defender, SkillEntry? skill, int damage)
    {
        if (damage <= 0)
        {
            return damage;
        }

        var snap = Volatile.Read(ref _snapshot);
        if (snap.IsNeutral)
        {
            return damage;
        }

        double multiplier = 1.0;
        var attackerPlayer = attacker as Player;
        var defenderPlayer = defender as Player;

        if (attackerPlayer is not null && defenderPlayer is not null)
        {
            var atkKey = GetClassKey(attackerPlayer.SelectedCharacter?.CharacterClass?.Number);
            var defKey = GetClassKey(defenderPlayer.SelectedCharacter?.CharacterClass?.Number);
            if (atkKey is not null && defKey is not null
                && snap.PvpDamage.TryGetValue($"{atkKey}_vs_{defKey}", out var pvpMult))
            {
                multiplier = pvpMult;
            }
        }
        else if (attackerPlayer is not null)
        {
            var atkKey = GetClassKey(attackerPlayer.SelectedCharacter?.CharacterClass?.Number);
            if (atkKey is not null && snap.PveDamage.TryGetValue(atkKey, out var pveMult))
            {
                multiplier = pveMult;
            }

            if (skill?.Skill is { Number: var skillNumber }
                && snap.PveSkillDamage.TryGetValue(skillNumber, out var skillMult))
            {
                multiplier *= skillMult;
            }
        }
        else if (defenderPlayer is not null)
        {
            var defKey = GetClassKey(defenderPlayer.SelectedCharacter?.CharacterClass?.Number);
            if (defKey is not null && snap.MonsterDamage.TryGetValue(defKey, out var monMult))
            {
                multiplier = monMult;
            }
        }

        if (multiplier == 1.0 || double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0.0)
        {
            return damage;
        }

        return Math.Max(1, (int)Math.Round(damage * multiplier));
    }

    private static string? GetClassKey(byte? classNumber) => classNumber switch
    {
        0 or 2 or 3 => "DW",
        4 or 6 or 7 => "DK",
        8 or 10 or 11 => "ELF",
        12 or 13 => "MG",
        16 or 17 => "DL",
        _ => null,
    };

    private static string ResolveConfigPath()
    {
        var env = Environment.GetEnvironmentVariable("VEYLORA_BALANCE_FILE");
        return string.IsNullOrWhiteSpace(env) ? DefaultPath : env.Trim();
    }

    private static BalanceSnapshot LoadSnapshot(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return BalanceSnapshot.Neutral;
            }

            var json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<BalanceDto>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (dto is null)
            {
                return BalanceSnapshot.Neutral;
            }

            var pve = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (dto.PveDamage is not null)
            {
                foreach (var kv in dto.PveDamage)
                {
                    if (kv.Value > 0.0 && Math.Abs(kv.Value - 1.0) > 1e-6)
                    {
                        pve[kv.Key] = kv.Value;
                    }
                }
            }

            var pvp = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (dto.PvpDamage is not null)
            {
                foreach (var kv in dto.PvpDamage)
                {
                    if (kv.Value > 0.0 && Math.Abs(kv.Value - 1.0) > 1e-6)
                    {
                        pvp[kv.Key] = kv.Value;
                    }
                }
            }

            var mon = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (dto.MonsterDamage is not null)
            {
                foreach (var kv in dto.MonsterDamage)
                {
                    if (kv.Value > 0.0 && Math.Abs(kv.Value - 1.0) > 1e-6)
                    {
                        mon[kv.Key] = kv.Value;
                    }
                }
            }

            var pveSkills = new Dictionary<short, double>();
            if (dto.PveSkillDamage is not null)
            {
                foreach (var kv in dto.PveSkillDamage)
                {
                    if (short.TryParse(kv.Key, out var skillId) && kv.Value > 0.0 && Math.Abs(kv.Value - 1.0) > 1e-6)
                    {
                        pveSkills[skillId] = kv.Value;
                    }
                }
            }

            var isNeutral = pve.Count == 0 && pvp.Count == 0 && mon.Count == 0 && pveSkills.Count == 0;
            return new BalanceSnapshot(pve, pvp, mon, pveSkills, isNeutral, true);
        }
        catch
        {
            return BalanceSnapshot.Neutral;
        }
    }

    private static void StartWatcher()
    {
        lock (WatchLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(ConfigPath);
                var file = Path.GetFileName(ConfigPath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir))
                {
                    return;
                }

                _watcher?.Dispose();
                var watcher = new FileSystemWatcher(dir, file)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                    EnableRaisingEvents = true,
                };
                FileSystemEventHandler handler = (_, _) => ScheduleReload();
                watcher.Changed += handler;
                watcher.Created += handler;
                watcher.Renamed += (_, _) => ScheduleReload();
                _watcher = watcher;
            }
            catch
            {
                // Ignore watcher setup issues; file was still loaded once at startup.
            }
        }
    }

    private static void ScheduleReload()
    {
        lock (WatchLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => Reload(), null, 500, Timeout.Infinite);
        }
    }

    private sealed record BalanceSnapshot(
        Dictionary<string, double> PveDamage,
        Dictionary<string, double> PvpDamage,
        Dictionary<string, double> MonsterDamage,
        Dictionary<short, double> PveSkillDamage,
        bool IsNeutral,
        bool LoadedFromFile)
    {
        public static readonly BalanceSnapshot Neutral = new([], [], [], [], true, false);
    }

    private sealed class BalanceDto
    {
        public Dictionary<string, double>? PveDamage { get; set; }

        public Dictionary<string, double>? PvpDamage { get; set; }

        public Dictionary<string, double>? MonsterDamage { get; set; }

        public Dictionary<string, double>? PveSkillDamage { get; set; }
    }
}
