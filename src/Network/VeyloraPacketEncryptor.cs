// <copyright file="VeyloraPacketEncryptor.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Pipelined transport encryptor wrapping the raw socket <see cref="PipeWriter"/>.
/// Passes plaintext through before handshake, buffers outbound client packets while ClientHello
/// is in flight, and frames all subsequent bytes in VLP1 AES-256-GCM frames.
/// </summary>
public sealed class VeyloraPacketEncryptor : IPipelinedEncryptor
{
    private const int MaxPendingPlaintextBytes = 256 * 1024;

    private readonly Pipe _pipe = new();
    private readonly PipeWriter _target;
    private readonly VeyloraPacketCryptoSession _session;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<byte[]> _pendingClientPlaintext = new();
    private int _pendingBytes;
    private bool _bufferingForHandshake;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraPacketEncryptor"/> class.
    /// </summary>
    /// <param name="target">The raw socket pipe writer.</param>
    /// <param name="session">The shared crypto session.</param>
    public VeyloraPacketEncryptor(PipeWriter target, VeyloraPacketCryptoSession session)
    {
        this._target = target;
        this._session = session;
        this._session.Encryptor = this;
        _ = this.PumpAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public PipeWriter Writer => this._pipe.Writer;

    /// <summary>
    /// Client-side: begins buffering outbound application packets and transmits ClientHello on the raw pipe.
    /// </summary>
    /// <param name="clientHello">The 58-byte ClientHello frame.</param>
    /// <returns>The task.</returns>
    public async ValueTask SendClientHelloAndBufferAsync(byte[] clientHello)
    {
        await this._writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            this._bufferingForHandshake = true;
            await this.WriteRawAsync(clientHello).ConfigureAwait(false);
        }
        finally
        {
            this._writeLock.Release();
        }
    }

    /// <summary>
    /// Client-side: switches to active encryption after ServerHello verification and flushes any buffered packets.
    /// </summary>
    /// <returns>The task.</returns>
    public async ValueTask FlushBufferedAfterHandshakeAsync()
    {
        await this._writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            this._bufferingForHandshake = false;
            if (this._pendingClientPlaintext.Count == 0)
            {
                return;
            }

            foreach (var chunk in this._pendingClientPlaintext)
            {
                await this.WriteEncryptedChunksAsync(chunk).ConfigureAwait(false);
            }

            this._pendingClientPlaintext.Clear();
            this._pendingBytes = 0;
        }
        finally
        {
            this._writeLock.Release();
        }
    }

    /// <summary>
    /// Server-side: atomically writes ServerHello on the raw wire while serialized against all outbound writes.
    /// </summary>
    /// <param name="armSession">Callback that arms the session ciphers under the write lock.</param>
    /// <returns><c>true</c> if handshake succeeded.</returns>
    public async ValueTask<bool> WriteServerHelloAndArmAsync(Func<(bool Ok, byte[] ServerHello)> armSession)
    {
        await this._writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var (ok, serverHello) = armSession();
            if (!ok)
            {
                return false;
            }

            await this.WriteRawAsync(serverHello).ConfigureAwait(false);
            return true;
        }
        finally
        {
            this._writeLock.Release();
        }
    }

    /// <summary>
    /// Writes a capability packet directly under the write lock only if encryption is not yet active.
    /// </summary>
    /// <param name="packet">The capability packet bytes.</param>
    /// <returns>The task.</returns>
    public async ValueTask WriteRawIfPlaintextAsync(byte[] packet)
    {
        await this._writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this._session.IsEncrypted)
            {
                await this.WriteEncryptedChunksAsync(packet).ConfigureAwait(false);
            }
            else
            {
                await this.WriteRawAsync(packet).ConfigureAwait(false);
            }
        }
        finally
        {
            this._writeLock.Release();
        }
    }

    private async Task PumpAsync()
    {
        Exception? completionError = null;
        try
        {
            while (true)
            {
                var result = await this._pipe.Reader.ReadAsync().ConfigureAwait(false);
                var buffer = result.Buffer;
                if (!buffer.IsEmpty)
                {
                    var data = buffer.IsSingleSegment ? buffer.FirstSpan.ToArray() : buffer.ToArray();
                    this._pipe.Reader.AdvanceTo(buffer.End);

                    await this._writeLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (this._session.IsEncrypted)
                        {
                            await this.WriteEncryptedChunksAsync(data).ConfigureAwait(false);
                        }
                        else if (this._bufferingForHandshake)
                        {
                            if (this._pendingBytes + data.Length > MaxPendingPlaintextBytes)
                            {
                                throw new InvalidOperationException("Handshake outbound buffer exceeded limit.");
                            }

                            this._pendingClientPlaintext.Add(data);
                            this._pendingBytes += data.Length;
                        }
                        else
                        {
                            await this.WriteRawAsync(data).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        this._writeLock.Release();
                    }
                }
                else
                {
                    this._pipe.Reader.AdvanceTo(buffer.End);
                }

                if (result.IsCanceled || result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            completionError = ex;
        }
        finally
        {
            await this._pipe.Reader.CompleteAsync(completionError).ConfigureAwait(false);
            await this._target.CompleteAsync(completionError).ConfigureAwait(false);
        }
    }

    private async ValueTask WriteEncryptedChunksAsync(byte[] plaintext)
    {
        int offset = 0;
        while (offset < plaintext.Length)
        {
            int count = Math.Min(VeyloraPacketCryptoSession.MaxPlaintextLength, plaintext.Length - offset);
            var frame = this._session.EncryptFrame(plaintext.AsSpan(offset, count));
            await this.WriteRawAsync(frame).ConfigureAwait(false);
            offset += count;
        }
    }

    private async ValueTask WriteRawAsync(ReadOnlyMemory<byte> bytes)
    {
        bytes.Span.CopyTo(this._target.GetSpan(bytes.Length));
        this._target.Advance(bytes.Length);
        await this._target.FlushAsync().ConfigureAwait(false);
    }
}
