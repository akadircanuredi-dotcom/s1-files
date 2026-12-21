// <copyright file="RemotePlayer.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer.RemoteView;

using System.Buffers;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.GameLogic.Views;
using MUnique.OpenMU.GameServer.MessageHandler;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Network.PlugIns;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A player that is playing through a remote connection.
/// </summary>
public class RemotePlayer : Player, IClientVersionProvider, IHasIpAddress
{
    private readonly byte[] _packetBuffer = new byte[0xFF];

    private readonly string? _ipAddress;

    private ClientVersion _clientVersion;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemotePlayer"/> class.
    /// </summary>
    /// <param name="gameContext">The game context.</param>
    /// <param name="connection">The remote connection.</param>
    /// <param name="clientVersion">The expected client version of the connected player.</param>
    public RemotePlayer(IGameServerContext gameContext, IConnection connection, ClientVersion clientVersion)
        : base(gameContext)
    {
        this.Connection = connection;
        this._clientVersion = clientVersion;
        this._ipAddress = connection.EndPoint is System.Net.IPEndPoint ipEndPoint
            ? (ipEndPoint.Address.IsIPv4MappedToIPv6 ? ipEndPoint.Address.MapToIPv4() : ipEndPoint.Address).ToString()
            : null;
        this.MainPacketHandler = new MainPacketHandlerPlugInContainer(this, gameContext.PlugInManager, gameContext.LoggerFactory);
        this.MainPacketHandler.Initialize();
        this.Connection!.PacketReceived += this.PacketReceivedAsync;
        this.Connection!.Disconnected += this.DisconnectAsync;
        if (this.Connection is Connection concrete && concrete.PacketCryptoSession is { } crypto)
        {
            crypto.SecurityViolation += this.OnPacketCryptoViolation;
        }
    }

    /// <inheritdoc />
    public event EventHandler? ClientVersionChanged;

    /// <inheritdoc />
    public string? IpAddress => this._ipAddress;

    /// <summary>
    /// Gets the game server context.
    /// </summary>
    public IGameServerContext GameServerContext => (IGameServerContext)this.GameContext;

    /// <inheritdoc />
    public ClientVersion ClientVersion
    {
        get
        {
            return this._clientVersion;
        }

        set
        {
            if (value == this.ClientVersion)
            {
                return;
            }

            this._clientVersion = value;
            this.ClientVersionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Gets the connection.
    /// </summary>
    internal IConnection? Connection { get; private set; }

    /// <summary>
    /// Gets the currently effective appearance serializer.
    /// </summary>
    internal IAppearanceSerializer AppearanceSerializer => this.ViewPlugIns.GetPlugIn<IAppearanceSerializer>() ?? throw new Exception("No appearance serializer available.");

    /// <summary>
    /// Gets the currently effective item serializer.
    /// </summary>
    internal IItemSerializer ItemSerializer => this.ViewPlugIns.GetPlugIn<IItemSerializer>() ?? throw new Exception("No item serializer available.");

    /// <summary>
    /// Gets the main packet handler.
    /// </summary>
    /// <value>
    /// The main packet handler.
    /// </value>
    internal MainPacketHandlerPlugInContainer MainPacketHandler { get; }

    /// <inheritdoc />
    protected override bool IsPlayerStoreOpeningAfterEnterSupported => this.ClientVersion.Season > 100;

    /// <inheritdoc />
    protected override ICustomPlugInContainer<IViewPlugIn> CreateViewPlugInContainer()
    {
        return new ViewPlugInContainer(this, this.ClientVersion, this.GameContext.PlugInManager);
    }

    /// <inheritdoc/>
    protected override async ValueTask InternalDisconnectAsync()
    {
        VeyloraGuardService.Untrack(this);
        await base.InternalDisconnectAsync().ConfigureAwait(false);
        if (this.Connection is { Connected: true })
        {
            await this.Connection.DisconnectAsync().ConfigureAwait(false);
            this.Connection.Dispose();
            this.Connection = null;
        }
    }

    /// <summary>
    /// Begins a new VeyloraGuard cryptographic session and transmits the nonce packet (<c>C1 15 FA 01</c>).
    /// </summary>
    /// <returns>The task.</returns>
    internal async ValueTask SendVeyloraGuardNonceAsync()
    {
        if (this.Connection is not { Connected: true } connection)
        {
            return;
        }

        var nonce = VeyloraGuardService.BeginSecureSession(this);
        byte flags = VeyloraGuardCrypto.IsKeyConfigured ? (byte)0x01 : (byte)0x00;
        await connection.SendAsync(() =>
        {
            var span = connection.Output.GetSpan(VeyloraGuardCrypto.NoncePacketLength);
            span[0] = 0xC1;
            span[1] = VeyloraGuardCrypto.NoncePacketLength;
            span[2] = VeyloraGuardCrypto.PacketCode;
            span[3] = VeyloraGuardCrypto.NonceSubCode;
            nonce.CopyTo(span.Slice(4, VeyloraGuardCrypto.NonceLength));
            span[4 + VeyloraGuardCrypto.NonceLength] = flags;
            return VeyloraGuardCrypto.NoncePacketLength;
        }).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override async ValueTask DisposeAsyncCore()
    {
        // The teardown above only reaches the connection when the base teardown succeeded - a throw
        // out of it (which DisconnectAsync catches and continues from) would otherwise leave the
        // player disposed while its socket stays open with the packet handler still subscribed,
        // feeding client packets into the disposed player until the client gives up. And once the
        // player state advanced to Finished, the connection's own Disconnected -> DisconnectAsync
        // callback can no longer run the teardown either - so the disposal is the last place which
        // can still close it.
        if (this.Connection is { } connection)
        {
            if (connection is Connection concrete && concrete.PacketCryptoSession is { } crypto)
            {
                crypto.SecurityViolation -= this.OnPacketCryptoViolation;
            }

            this.Connection = null;
            connection.PacketReceived -= this.PacketReceivedAsync;
            connection.Disconnected -= this.DisconnectAsync;
            try
            {
                if (connection.Connected)
                {
                    await connection.DisconnectAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                this.Logger.LogError(ex, "Error while disconnecting the connection of player {Player} during disposal.", this);
            }
            finally
            {
                connection.Dispose();
            }
        }

        try
        {
            await base.DisposeAsyncCore().ConfigureAwait(false);
        }
        finally
        {
            // The packet handlers are subscribed to the server-wide plugin manager; without this, every
            // connection ever accepted stays reachable from it, even one which never logged in.
            this.MainPacketHandler.Dispose();
        }
    }

    /// <summary>
    /// Is getting called when a packet got received from the connection of the player.
    /// </summary>
    /// <param name="sequence">The packet.</param>
    private async ValueTask PacketReceivedAsync(ReadOnlySequence<byte> sequence)
    {
        using var loggingScope = this.Logger.BeginScope(
            ("GameServer", this.GameServerContext.Id),
            ("Connection", this.Connection!),
            ("Account", this.GetAccountName()),
            ("Character", this.GetSelectedCharacterName()));

        Memory<byte> buffer = Memory<byte>.Empty;
        try
        {
            IMemoryOwner<byte>? owner = null;
            if (sequence.Length <= this._packetBuffer.Length)
            {
                sequence.CopyTo(this._packetBuffer);
                buffer = this._packetBuffer.AsMemory(0, this._packetBuffer.GetPacketSize());
            }
            else
            {
                owner = MemoryPool<byte>.Shared.Rent((int)sequence.Length);
                buffer = owner.Memory[..(int)sequence.Length];
                sequence.CopyTo(buffer.Span);
            }

            try
            {
                if (this.Logger.IsEnabled(LogLevel.Debug))
                {
                    this.Logger.LogDebug("[C->S] {0}", buffer.ToArray().AsString());
                }

                if (buffer.Length < 3)
                {
                    if (VeyloraGuardService.RecordMalformedPacket(this, $"Packet too short (len={buffer.Length})."))
                    {
                        await VeyloraPunishmentService.ReportAsync(this, "MALFORMED_PACKET", "Repeated short packets.").ConfigureAwait(false);
                        await this.DisconnectAsync().ConfigureAwait(false);
                    }

                    return;
                }

                if (this.Connection is Connection concreteConn && concreteConn.PacketCryptoSession is { IsEncrypted: false } cryptoSession)
                {
                    var packetHeader = buffer.Span[0];
                    var packetCode = (packetHeader is 0xC1 or 0xC3) ? buffer.Span[2] : (buffer.Length >= 4 ? buffer.Span[3] : (byte)0);
                    var inHandshakeGrace = (DateTime.UtcNow - VeyloraGuardService.GetState(this).ConnectedAtUtc).TotalSeconds < 3.0;
                    if (cryptoSession.Mode == VeyloraPacketCryptoMode.Required)
                    {
                        // Allow pre-handshake ClientLive ping (0x0E) and initial Checksum (0x03) during the 3s grace window while X25519 finishes.
                        if (!(inHandshakeGrace && packetCode is 0x0E or 0x03))
                        {
                            await VeyloraPunishmentService.ReportAsync(this, "FORGED_CRYPTO", $"Unencrypted packet 0x{packetCode:X2} rejected while VEYLORA_PACKET_CRYPTO=required.").ConfigureAwait(false);
                            await this.DisconnectAsync().ConfigureAwait(false);
                            return;
                        }
                    }
                    else if (!(inHandshakeGrace && packetCode is 0x0E or 0x03) && cryptoSession.MarkLegacyLoggedOnce())
                    {
                        VeyloraGuardService.LogSecurityEvent(this, "PACKET_CRYPTO_LEGACY", "INFO", $"Client connected without VLP1 packet encryption (optional mode, firstCode=0x{packetCode:X2}).");
                    }
                }

                var rateVerdict = VeyloraGuardService.CheckPacketRateLimit(this, buffer.Span);
                if (rateVerdict == VeyloraGuardService.PacketRateVerdict.Drop)
                {
                    return;
                }

                if (rateVerdict == VeyloraGuardService.PacketRateVerdict.Disconnect)
                {
                    VeyloraGuardService.NotifyIpAbuse(this, TimeSpan.FromMinutes(5), "packet flood");
                    await VeyloraPunishmentService.ReportAsync(this, "PACKET_FLOOD", "Exceeded packet rate limit; disconnecting.").ConfigureAwait(false);
                    await this.DisconnectAsync().ConfigureAwait(false);
                    return;
                }

                if (VeyloraGuardService.IsEconomyPacket(buffer.Span))
                {
                    if (VeyloraGuardService.IsLeaving(this) || !this.IsConnected)
                    {
                        VeyloraGuardService.LogSecurityEvent(this, "ECONOMY_STATE", "WARN", "Economy packet blocked during logout/disconnect window.");
                        return;
                    }

                    var guardState = VeyloraGuardService.GetState(this);
                    await guardState.EconomyLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (VeyloraGuardService.IsLeaving(this) || !this.IsConnected)
                        {
                            VeyloraGuardService.LogSecurityEvent(this, "ECONOMY_STATE", "WARN", "Economy packet blocked after acquiring lock while leaving.");
                            return;
                        }

                        await this.RunPersistenceExclusiveAsync(() => this.MainPacketHandler.HandlePacketAsync(this, buffer)).ConfigureAwait(false);
                    }
                    finally
                    {
                        guardState.EconomyLock.Release();
                    }

                    return;
                }

                await this.RunPersistenceExclusiveAsync(() => this.MainPacketHandler.HandlePacketAsync(this, buffer)).ConfigureAwait(false);
            }
            finally
            {
                owner?.Dispose();
            }
        }
        catch (Exception ex)
        {
            this.Logger.LogError(ex, $"Error while processing the message: {buffer.ToArray().AsString()}");
        }
    }

    private void OnPacketCryptoViolation(string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await VeyloraPunishmentService.ReportAsync(this, "FORGED_CRYPTO", reason).ConfigureAwait(false);
                await this.DisconnectAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnect errors during violation teardown.
            }
        });
    }

    private string GetAccountName()
    {
        var account = this.Account;
        if (account != null)
        {
            return account.LoginName;
        }

        return string.Empty;
    }

    private string GetSelectedCharacterName()
    {
        var character = this.SelectedCharacter;
        if (character != null)
        {
            return character.Name;
        }

        return string.Empty;
    }
}