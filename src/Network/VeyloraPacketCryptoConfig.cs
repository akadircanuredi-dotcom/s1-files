// <copyright file="VeyloraPacketCryptoConfig.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Mode controlling Veylora X25519 + AES-256-GCM packet encryption (<c>VEYLORA_PACKET_CRYPTO</c>).
/// </summary>
public enum VeyloraPacketCryptoMode
{
    /// <summary>Disabled: behave identically to legacy OpenMU.</summary>
    Off = 0,

    /// <summary>Default: advertise capability, encrypt upgraded clients, accept and log legacy clients.</summary>
    Optional = 1,

    /// <summary>Strict: reject unencrypted game sessions.</summary>
    Required = 2,
}

/// <summary>
/// Configuration and key lookup for Veylora transport-layer packet encryption.
/// </summary>
public static class VeyloraPacketCryptoConfig
{
    private static volatile VeyloraPacketCryptoMode _mode = ParseMode(Environment.GetEnvironmentVariable("VEYLORA_PACKET_CRYPTO"));
    private static Func<IReadOnlyList<byte[]>>? _keyProvider;
    private static IReadOnlyList<byte[]> _envKeys = LoadKeysFromEnvironment();

    /// <summary>
    /// Gets or sets the configured packet crypto mode.
    /// </summary>
    public static VeyloraPacketCryptoMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    /// <summary>
    /// Gets a value indicating whether at least one authentication key is available.
    /// </summary>
    public static bool HasKeys => GetKeys().Count > 0;

    /// <summary>
    /// Overrides the key provider (used by server wiring and tests).
    /// </summary>
    /// <param name="provider">The key provider delegate, or <c>null</c> to revert to environment variables.</param>
    public static void SetKeyProvider(Func<IReadOnlyList<byte[]>>? provider)
    {
        _keyProvider = provider;
    }

    /// <summary>
    /// Gets the currently configured authentication keys.
    /// </summary>
    /// <returns>The list of key byte arrays.</returns>
    public static IReadOnlyList<byte[]> GetKeys()
    {
        if (_keyProvider is { } provider)
        {
            return provider();
        }

        return _envKeys;
    }

    /// <summary>
    /// Reloads mode and keys from environment variables.
    /// </summary>
    public static void Reload()
    {
        _mode = ParseMode(Environment.GetEnvironmentVariable("VEYLORA_PACKET_CRYPTO"));
        _envKeys = LoadKeysFromEnvironment();
    }

    /// <summary>
    /// Parses a <c>VEYLORA_PACKET_CRYPTO</c> setting string.
    /// </summary>
    /// <param name="raw">The raw env value.</param>
    /// <returns>The parsed mode (defaults to <see cref="VeyloraPacketCryptoMode.Optional"/>).</returns>
    public static VeyloraPacketCryptoMode ParseMode(string? raw)
    {
        return raw?.Trim().ToLowerInvariant() switch
        {
            "off" or "0" or "false" or "disabled" => VeyloraPacketCryptoMode.Off,
            "required" or "strict" or "enforce" => VeyloraPacketCryptoMode.Required,
            _ => VeyloraPacketCryptoMode.Optional,
        };
    }

    private static IReadOnlyList<byte[]> LoadKeysFromEnvironment()
    {
        var entries = new List<string>();
        if (Environment.GetEnvironmentVariable("VEYLORA_GUARD_KEY") is { Length: > 0 } env)
        {
            entries.AddRange(env.Split(',', ';'));
        }

        if (Environment.GetEnvironmentVariable("VEYLORA_GUARD_KEY_FILE") is { Length: > 0 } file && File.Exists(file))
        {
            entries.AddRange(File.ReadAllLines(file));
        }

        var keys = new List<byte[]>();
        foreach (var entry in entries)
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            try
            {
                byte[] bytes = (trimmed.Length % 2 == 0 && trimmed.All(Uri.IsHexDigit))
                    ? Convert.FromHexString(trimmed)
                    : Convert.FromBase64String(trimmed);
                if (bytes.Length >= 16)
                {
                    keys.Add(bytes);
                }
            }
            catch (FormatException)
            {
                // Ignore malformed key entries.
            }
        }

        return keys;
    }
}
