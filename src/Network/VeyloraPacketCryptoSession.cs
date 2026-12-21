// <copyright file="VeyloraPacketCryptoSession.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Shared session state, handshake logic, and AEAD framing (X25519 + HKDF-SHA256 + AES-256-GCM
/// with strictly increasing 64-bit sequence numbers) for one connection.
/// </summary>
public sealed class VeyloraPacketCryptoSession : IDisposable
{
    /// <summary>Wire magic byte for VLP1 handshake and encrypted frames (never a valid MU C1-C4 header).</summary>
    public const byte FrameMagic = 0xFD;

    /// <summary>Frame type: ClientHello (<c>FD 01 clientPub[32] clientNonce[16] keyHint[8]</c>).</summary>
    public const byte FrameClientHello = 0x01;

    /// <summary>Frame type: ServerHello (<c>FD 02 serverPub[32] serverNonce[16] authMac[32]</c>).</summary>
    public const byte FrameServerHello = 0x02;

    /// <summary>Frame type: AEAD encrypted payload frame.</summary>
    public const byte FrameEncryptedData = 0x03;

    /// <summary>Length of a ClientHello frame in bytes.</summary>
    public const int ClientHelloLength = 2 + VeyloraX25519.KeyLength + NoncePartLength + KeyHintLength; // 58

    /// <summary>Length of a ServerHello frame in bytes.</summary>
    public const int ServerHelloLength = 2 + VeyloraX25519.KeyLength + NoncePartLength + AuthMacLength; // 82

    /// <summary>Length of the random nonce contributed by each peer.</summary>
    public const int NoncePartLength = 16;

    /// <summary>Length of the key-rotation hint inside ClientHello.</summary>
    public const int KeyHintLength = 8;

    /// <summary>Length of the HMAC-SHA256 server-key authentication tag inside ServerHello.</summary>
    public const int AuthMacLength = 32;

    /// <summary>Length of the AEAD frame header used as AAD.</summary>
    public const int DataHeaderLength = 12; // magic(1) + type(1) + len(2) + seq(8)

    /// <summary>Length of the AES-256-GCM authentication tag.</summary>
    public const int TagLength = 16;

    /// <summary>Length of the AES-256-GCM nonce.</summary>
    public const int GcmNonceLength = 12;

    /// <summary>Maximum plaintext payload bytes per AEAD frame.</summary>
    public const int MaxPlaintextLength = 16384;

    /// <summary>Direction identifier for client-to-server traffic.</summary>
    public const byte DirectionClientToServer = 0x01;

    /// <summary>Direction identifier for server-to-client traffic.</summary>
    public const byte DirectionServerToClient = 0x02;

    /// <summary>C1 packet code used for capability advertisement (<c>C1 05 FA 03 mode</c>).</summary>
    public const byte CapabilityPacketCode = 0xFA;

    /// <summary>Sub-code used for capability advertisement.</summary>
    public const byte CapabilitySubCode = 0x03;

    private static readonly byte[] KeyHintDomain = Encoding.ASCII.GetBytes("VLP1-KEY");
    private static readonly byte[] ServerAuthDomain = Encoding.ASCII.GetBytes("VLP1-SRV");
    private static readonly byte[] InfoClientToServer = Encoding.ASCII.GetBytes("VLP1-C2S");
    private static readonly byte[] InfoServerToClient = Encoding.ASCII.GetBytes("VLP1-S2C");

    private readonly object _stateLock = new();
    private readonly bool _isServer;
    private readonly IReadOnlyList<byte[]>? _keysOverride;

    private AesGcm? _sendCipher;
    private AesGcm? _recvCipher;
    private ulong _sendSeq;
    private ulong _expectedRecvSeq;
    private bool _isEncrypted;
    private bool _handshakeStarted;
    private bool _legacyLogged;
    private bool _disposed;

    private byte[]? _clientPrivateKey;
    private byte[]? _clientPublicKey;
    private byte[]? _clientNonce;
    private byte[]? _clientKeyHint;
    private byte[]? _clientAuthKey;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraPacketCryptoSession"/> class.
    /// </summary>
    /// <param name="isServer"><c>true</c> for server side; <c>false</c> for client side.</param>
    /// <param name="mode">The configured crypto mode.</param>
    /// <param name="keysOverride">Optional explicit key list (for tests or client single-key usage).</param>
    public VeyloraPacketCryptoSession(bool isServer, VeyloraPacketCryptoMode mode, IReadOnlyList<byte[]>? keysOverride = null)
    {
        this._isServer = isServer;
        this.Mode = mode;
        this._keysOverride = keysOverride;
    }

    /// <summary>
    /// Raised on forged handshake, replay, out-of-order sequence number, or AEAD tag failure.
    /// </summary>
    public event Action<string>? SecurityViolation;

    /// <summary>Gets the configured crypto mode for this session.</summary>
    public VeyloraPacketCryptoMode Mode { get; }

    /// <summary>Gets a value indicating whether this session has switched to AEAD encryption.</summary>
    public bool IsEncrypted
    {
        get
        {
            lock (this._stateLock)
            {
                return this._isEncrypted;
            }
        }
    }

    /// <summary>Gets a value indicating whether this session is on the server side.</summary>
    public bool IsServer => this._isServer;

    /// <summary>Gets a value indicating whether a client handshake is currently awaiting ServerHello.</summary>
    public bool IsHandshakePending
    {
        get
        {
            lock (this._stateLock)
            {
                return this._handshakeStarted && !this._isEncrypted;
            }
        }
    }

    /// <summary>Gets or sets the attached encryptor pipe endpoint for atomic state transition.</summary>
    internal VeyloraPacketEncryptor? Encryptor { get; set; }

    /// <summary>
    /// Computes the 8-byte key rotation hint for a shared key.
    /// </summary>
    /// <param name="key">The shared key bytes.</param>
    /// <returns>The 8-byte hint.</returns>
    public static byte[] ComputeKeyHint(ReadOnlySpan<byte> key)
    {
        Span<byte> buf = stackalloc byte[KeyHintDomain.Length + key.Length];
        KeyHintDomain.CopyTo(buf);
        key.CopyTo(buf[KeyHintDomain.Length..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buf, hash);
        return hash[..KeyHintLength].ToArray();
    }

    /// <summary>
    /// Builds the 5-byte capability advertisement packet (<c>C1 05 FA 03 mode</c>).
    /// </summary>
    /// <param name="mode">The server mode.</param>
    /// <returns>The 5-byte C1 packet.</returns>
    public static byte[] BuildCapabilityPacket(VeyloraPacketCryptoMode mode)
    {
        return [0xC1, 0x05, CapabilityPacketCode, CapabilitySubCode, (byte)mode];
    }

    /// <summary>
    /// Returns <c>true</c> the first time a legacy unencrypted session is noted.
    /// </summary>
    /// <returns><c>true</c> if the caller should log the legacy connection.</returns>
    public bool MarkLegacyLoggedOnce()
    {
        lock (this._stateLock)
        {
            if (this._legacyLogged)
            {
                return false;
            }

            this._legacyLogged = true;
            return true;
        }
    }

    /// <summary>
    /// Creates a ClientHello frame and retains ephemeral client state to verify ServerHello.
    /// </summary>
    /// <param name="authKey">The shared authentication key.</param>
    /// <returns>The 58-byte ClientHello frame.</returns>
    public byte[] CreateClientHello(byte[] authKey)
    {
        if (this._isServer)
        {
            throw new InvalidOperationException("Only clients create ClientHello.");
        }

        var priv = VeyloraX25519.GeneratePrivateKey();
        var pub = VeyloraX25519.GetPublicKey(priv);
        var nonce = RandomNumberGenerator.GetBytes(NoncePartLength);
        var hint = ComputeKeyHint(authKey);

        lock (this._stateLock)
        {
            if (this._handshakeStarted)
            {
                throw new InvalidOperationException("Handshake already started.");
            }

            this._handshakeStarted = true;
            this._clientPrivateKey = priv;
            this._clientPublicKey = pub;
            this._clientNonce = nonce;
            this._clientKeyHint = hint;
            this._clientAuthKey = (byte[])authKey.Clone();
        }

        var frame = new byte[ClientHelloLength];
        frame[0] = FrameMagic;
        frame[1] = FrameClientHello;
        pub.CopyTo(frame, 2);
        nonce.CopyTo(frame, 2 + VeyloraX25519.KeyLength);
        hint.CopyTo(frame, 2 + VeyloraX25519.KeyLength + NoncePartLength);
        return frame;
    }

    /// <summary>
    /// Processes a received ClientHello frame on the server and derives session keys.
    /// </summary>
    /// <param name="frame">The 58-byte ClientHello frame.</param>
    /// <param name="serverHello">Outputs the 82-byte ServerHello response.</param>
    /// <param name="error">Outputs a failure reason if invalid.</param>
    /// <returns><c>true</c> if handshake succeeded and ciphers are armed; otherwise, <c>false</c>.</returns>
    public bool TryProcessClientHello(ReadOnlySpan<byte> frame, out byte[] serverHello, out string error)
    {
        serverHello = [];
        error = string.Empty;
        if (!this._isServer)
        {
            error = "Client cannot process ClientHello.";
            return false;
        }

        if (this.Mode == VeyloraPacketCryptoMode.Off)
        {
            error = "Packet crypto is disabled.";
            return false;
        }

        if (frame.Length != ClientHelloLength || frame[0] != FrameMagic || frame[1] != FrameClientHello)
        {
            error = "Malformed ClientHello frame.";
            this.RaiseViolation(error);
            return false;
        }

        lock (this._stateLock)
        {
            if (this._handshakeStarted || this._isEncrypted)
            {
                error = "Duplicate ClientHello received.";
                this.RaiseViolation(error);
                return false;
            }

            this._handshakeStarted = true;
        }

        var keys = this._keysOverride ?? VeyloraPacketCryptoConfig.GetKeys();
        if (keys.Count == 0)
        {
            error = "No server guard key configured.";
            return false;
        }

        var clientPub = frame.Slice(2, VeyloraX25519.KeyLength);
        var clientNonce = frame.Slice(2 + VeyloraX25519.KeyLength, NoncePartLength);
        var keyHint = frame.Slice(2 + VeyloraX25519.KeyLength + NoncePartLength, KeyHintLength);

        byte[]? authKey = null;
        for (int i = 0; i < keys.Count; i++)
        {
            var hint = ComputeKeyHint(keys[i]);
            if (CryptographicOperations.FixedTimeEquals(hint, keyHint))
            {
                authKey = keys[i];
                break;
            }
        }

        if (authKey is null)
        {
            error = "Unknown ClientHello key hint.";
            this.RaiseViolation(error);
            return false;
        }

        var serverPriv = VeyloraX25519.GeneratePrivateKey();
        var serverPub = VeyloraX25519.GetPublicKey(serverPriv);
        var serverNonce = RandomNumberGenerator.GetBytes(NoncePartLength);
        Span<byte> shared = stackalloc byte[VeyloraX25519.KeyLength];
        try
        {
            if (!VeyloraX25519.TryComputeSharedSecret(serverPriv, clientPub, shared))
            {
                error = "Invalid client ephemeral X25519 public key.";
                this.RaiseViolation(error);
                return false;
            }

            var authMac = ComputeServerAuthMac(authKey, clientPub, clientNonce, serverPub, serverNonce, keyHint);
            serverHello = new byte[ServerHelloLength];
            serverHello[0] = FrameMagic;
            serverHello[1] = FrameServerHello;
            serverPub.CopyTo(serverHello, 2);
            serverNonce.CopyTo(serverHello, 2 + VeyloraX25519.KeyLength);
            authMac.CopyTo(serverHello, 2 + VeyloraX25519.KeyLength + NoncePartLength);

            Span<byte> c2sKey = stackalloc byte[32];
            Span<byte> s2cKey = stackalloc byte[32];
            DeriveTrafficKeys(shared, clientNonce, serverNonce, c2sKey, s2cKey);
            this.ArmCiphers(sendKey: s2cKey, recvKey: c2sKey);
            CryptographicOperations.ZeroMemory(c2sKey);
            CryptographicOperations.ZeroMemory(s2cKey);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(serverPriv);
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    /// <summary>
    /// Processes a received ServerHello frame on the client, verifies the server HMAC, and arms ciphers.
    /// </summary>
    /// <param name="frame">The 82-byte ServerHello frame.</param>
    /// <param name="error">Outputs a failure reason if verification fails.</param>
    /// <returns><c>true</c> if valid and ciphers are armed; otherwise, <c>false</c>.</returns>
    public bool TryProcessServerHello(ReadOnlySpan<byte> frame, out string error)
    {
        error = string.Empty;
        if (this._isServer)
        {
            error = "Server cannot process ServerHello.";
            return false;
        }

        if (frame.Length != ServerHelloLength || frame[0] != FrameMagic || frame[1] != FrameServerHello)
        {
            error = "Malformed ServerHello frame.";
            this.RaiseViolation(error);
            return false;
        }

        byte[]? priv;
        byte[]? clientPub;
        byte[]? clientNonce;
        byte[]? keyHint;
        byte[]? authKey;
        lock (this._stateLock)
        {
            if (!this._handshakeStarted || this._isEncrypted)
            {
                error = "Unexpected ServerHello frame.";
                this.RaiseViolation(error);
                return false;
            }

            priv = this._clientPrivateKey;
            clientPub = this._clientPublicKey;
            clientNonce = this._clientNonce;
            keyHint = this._clientKeyHint;
            authKey = this._clientAuthKey;
        }

        if (priv is null || clientPub is null || clientNonce is null || keyHint is null || authKey is null)
        {
            error = "Missing client handshake state.";
            this.RaiseViolation(error);
            return false;
        }

        var serverPub = frame.Slice(2, VeyloraX25519.KeyLength);
        var serverNonce = frame.Slice(2 + VeyloraX25519.KeyLength, NoncePartLength);
        var receivedMac = frame.Slice(2 + VeyloraX25519.KeyLength + NoncePartLength, AuthMacLength);
        var expectedMac = ComputeServerAuthMac(authKey, clientPub, clientNonce, serverPub, serverNonce, keyHint);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, receivedMac))
        {
            error = "ServerHello HMAC verification failed.";
            this.RaiseViolation(error);
            this.ClearClientHandshakeSecrets();
            return false;
        }

        Span<byte> shared = stackalloc byte[VeyloraX25519.KeyLength];
        try
        {
            if (!VeyloraX25519.TryComputeSharedSecret(priv, serverPub, shared))
            {
                error = "Invalid server ephemeral X25519 public key.";
                this.RaiseViolation(error);
                return false;
            }

            Span<byte> c2sKey = stackalloc byte[32];
            Span<byte> s2cKey = stackalloc byte[32];
            DeriveTrafficKeys(shared, clientNonce, serverNonce, c2sKey, s2cKey);
            this.ArmCiphers(sendKey: c2sKey, recvKey: s2cKey);
            CryptographicOperations.ZeroMemory(c2sKey);
            CryptographicOperations.ZeroMemory(s2cKey);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            this.ClearClientHandshakeSecrets();
        }
    }

    /// <summary>
    /// Encrypts a plaintext payload chunk into a VLP1 AEAD frame.
    /// </summary>
    /// <param name="plaintext">The plaintext bytes (1..16384).</param>
    /// <returns>The framed ciphertext (<c>header[12] || ciphertext || tag[16]</c>).</returns>
    public byte[] EncryptFrame(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length is <= 0 or > MaxPlaintextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintext), $"Plaintext length {plaintext.Length} out of range.");
        }

        byte dir = this._isServer ? DirectionServerToClient : DirectionClientToServer;
        var frame = new byte[DataHeaderLength + plaintext.Length + TagLength];
        Span<byte> nonce = stackalloc byte[GcmNonceLength];

        lock (this._stateLock)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            if (!this._isEncrypted || this._sendCipher is null)
            {
                throw new InvalidOperationException("Session encryption is not active.");
            }

            if (this._sendSeq == ulong.MaxValue)
            {
                throw new InvalidOperationException("Sequence counter exhausted.");
            }

            ulong seq = this._sendSeq++;
            frame[0] = FrameMagic;
            frame[1] = FrameEncryptedData;
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)plaintext.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(4), seq);
            BuildNonce(nonce, dir, seq);
            this._sendCipher.Encrypt(
                nonce,
                plaintext,
                frame.AsSpan(DataHeaderLength, plaintext.Length),
                frame.AsSpan(DataHeaderLength + plaintext.Length, TagLength),
                frame.AsSpan(0, DataHeaderLength));
        }

        return frame;
    }

    /// <summary>
    /// Attempts to decrypt a complete VLP1 AEAD frame and validates its strictly increasing sequence number.
    /// </summary>
    /// <param name="frame">The full frame bytes.</param>
    /// <param name="plaintext">Outputs the decrypted bytes on success.</param>
    /// <param name="error">Outputs the rejection reason on failure.</param>
    /// <returns><c>true</c> if authenticated and in sequence; otherwise, <c>false</c>.</returns>
    public bool TryDecryptFrame(ReadOnlySpan<byte> frame, out byte[] plaintext, out string error)
    {
        plaintext = [];
        error = string.Empty;
        if (frame.Length < DataHeaderLength + TagLength + 1 || frame[0] != FrameMagic || frame[1] != FrameEncryptedData)
        {
            error = "Malformed encrypted frame header.";
            this.RaiseViolation(error);
            return false;
        }

        ushort payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]);
        if (payloadLen is 0 or > MaxPlaintextLength || frame.Length != DataHeaderLength + payloadLen + TagLength)
        {
            error = $"Invalid encrypted frame length ({payloadLen}).";
            this.RaiseViolation(error);
            return false;
        }

        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(frame[4..]);
        byte dir = this._isServer ? DirectionClientToServer : DirectionServerToClient;
        var output = new byte[payloadLen];
        Span<byte> nonce = stackalloc byte[GcmNonceLength];

        lock (this._stateLock)
        {
            if (this._disposed || !this._isEncrypted || this._recvCipher is null)
            {
                error = "Encrypted frame received when encryption is inactive.";
                this.RaiseViolation(error);
                return false;
            }

            if (seq != this._expectedRecvSeq)
            {
                error = seq < this._expectedRecvSeq
                    ? $"Replayed packet sequence number (got {seq}, expected {this._expectedRecvSeq})."
                    : $"Out-of-order packet sequence number (got {seq}, expected {this._expectedRecvSeq}).";
                this.RaiseViolation(error);
                return false;
            }

            BuildNonce(nonce, dir, seq);
            try
            {
                this._recvCipher.Decrypt(
                    nonce,
                    frame.Slice(DataHeaderLength, payloadLen),
                    frame.Slice(DataHeaderLength + payloadLen, TagLength),
                    output,
                    frame[..DataHeaderLength]);
            }
            catch (CryptographicException)
            {
                error = $"AEAD authentication failed on sequence number {seq}.";
                this.RaiseViolation(error);
                return false;
            }

            this._expectedRecvSeq++;
        }

        plaintext = output;
        return true;
    }

    /// <summary>
    /// Raises a protocol/crypto violation notification.
    /// </summary>
    /// <param name="reason">The violation reason.</param>
    internal void RaiseViolation(string reason)
    {
        this.SecurityViolation?.Invoke(reason);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (this._stateLock)
        {
            if (this._disposed)
            {
                return;
            }

            this._disposed = true;
            this._sendCipher?.Dispose();
            this._recvCipher?.Dispose();
            this._sendCipher = null;
            this._recvCipher = null;
            this.ClearClientHandshakeSecretsCore();
        }
    }

    private static void BuildNonce(Span<byte> nonce, byte direction, ulong seq)
    {
        nonce[0] = direction;
        nonce[1] = 0;
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);
    }

    private static byte[] ComputeServerAuthMac(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> clientPub,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverPub,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> keyHint)
    {
        Span<byte> transcript = stackalloc byte[ServerAuthDomain.Length + (VeyloraX25519.KeyLength * 2) + (NoncePartLength * 2) + KeyHintLength];
        int offset = 0;
        ServerAuthDomain.CopyTo(transcript[offset..]);
        offset += ServerAuthDomain.Length;
        clientPub.CopyTo(transcript[offset..]);
        offset += VeyloraX25519.KeyLength;
        clientNonce.CopyTo(transcript[offset..]);
        offset += NoncePartLength;
        serverPub.CopyTo(transcript[offset..]);
        offset += VeyloraX25519.KeyLength;
        serverNonce.CopyTo(transcript[offset..]);
        offset += NoncePartLength;
        keyHint.CopyTo(transcript[offset..]);
        return HMACSHA256.HashData(authKey, transcript);
    }

    private static void DeriveTrafficKeys(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        Span<byte> c2sKey,
        Span<byte> s2cKey)
    {
        Span<byte> salt = stackalloc byte[NoncePartLength * 2];
        clientNonce.CopyTo(salt);
        serverNonce.CopyTo(salt[NoncePartLength..]);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, c2sKey, salt, InfoClientToServer);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, s2cKey, salt, InfoServerToClient);
    }

    private void ArmCiphers(ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> recvKey)
    {
        if (!AesGcm.IsSupported)
        {
            throw new PlatformNotSupportedException("AES-256-GCM is not supported on this platform.");
        }

        lock (this._stateLock)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            this._sendCipher = new AesGcm(sendKey, TagLength);
            this._recvCipher = new AesGcm(recvKey, TagLength);
            this._sendSeq = 0;
            this._expectedRecvSeq = 0;
            this._isEncrypted = true;
        }
    }

    private void ClearClientHandshakeSecrets()
    {
        lock (this._stateLock)
        {
            this.ClearClientHandshakeSecretsCore();
        }
    }

    private void ClearClientHandshakeSecretsCore()
    {
        if (this._clientPrivateKey is not null)
        {
            CryptographicOperations.ZeroMemory(this._clientPrivateKey);
            this._clientPrivateKey = null;
        }

        if (this._clientAuthKey is not null)
        {
            CryptographicOperations.ZeroMemory(this._clientAuthKey);
            this._clientAuthKey = null;
        }

        this._clientPublicKey = null;
        this._clientNonce = null;
        this._clientKeyHint = null;
    }
}
