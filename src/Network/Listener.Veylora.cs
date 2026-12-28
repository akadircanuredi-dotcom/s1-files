// <copyright file="Listener.Veylora.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System.IO.Pipelines;
using Microsoft.Extensions.Logging;
using Pipelines.Sockets.Unofficial;

/// <summary>
/// Veylora X25519 + AES-256-GCM transport encryption options and socket wrapping for <see cref="Listener"/>.
/// </summary>
public partial class Listener
{
    /// <summary>
    /// Gets or sets a value indicating whether Veylora X25519 + AES-256-GCM transport encryption is enabled on accepted sockets.
    /// </summary>
    public bool EnableVeyloraPacketCrypto { get; set; }

    private Connection CreateVeyloraConnection(SocketConnection socketConnection)
    {
        PipeReader input = socketConnection.Input;
        PipeWriter output = socketConnection.Output;
        VeyloraPacketCryptoSession? cryptoSession = null;
        if (this.EnableVeyloraPacketCrypto
            && VeyloraPacketCryptoConfig.Mode != VeyloraPacketCryptoMode.Off
            && VeyloraPacketCryptoConfig.HasKeys)
        {
            cryptoSession = new VeyloraPacketCryptoSession(isServer: true, VeyloraPacketCryptoConfig.Mode);
            var transportEncryptor = new VeyloraPacketEncryptor(output, cryptoSession);
            var transportDecryptor = new VeyloraPacketDecryptor(input, cryptoSession, transportEncryptor);
            input = transportDecryptor.Reader;
            output = transportEncryptor.Writer;
        }

        return new Connection(socketConnection, this.CreateDecryptor(input), this.CreateEncryptor(output), this._loggerFactory.CreateLogger<Connection>())
        {
            PacketCryptoSession = cryptoSession,
            FallbackOutputWriter = output,
        };
    }
}
