// <copyright file="VeyloraPacketDecryptor.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Threading.Tasks;

/// <summary>
/// Pipelined transport decryptor wrapping the raw socket <see cref="PipeReader"/>.
/// Handles VLP1 X25519 handshake frames and decrypts subsequent AES-256-GCM frames with strict replay checks.
/// </summary>
public sealed class VeyloraPacketDecryptor : IPipelinedDecryptor
{
    private readonly Pipe _pipe = new();
    private readonly PipeReader _source;
    private readonly VeyloraPacketCryptoSession _session;
    private readonly VeyloraPacketEncryptor _encryptor;
    private readonly byte[]? _clientAuthKey;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraPacketDecryptor"/> class.
    /// </summary>
    /// <param name="source">The raw socket pipe reader.</param>
    /// <param name="session">The shared crypto session.</param>
    /// <param name="encryptor">The paired encryptor for atomic handshake transitions.</param>
    /// <param name="clientAuthKey">On the client side, the shared guard key used to authenticate ServerHello.</param>
    public VeyloraPacketDecryptor(
        PipeReader source,
        VeyloraPacketCryptoSession session,
        VeyloraPacketEncryptor encryptor,
        byte[]? clientAuthKey = null)
    {
        this._source = source;
        this._session = session;
        this._encryptor = encryptor;
        this._clientAuthKey = clientAuthKey;
        _ = this.PumpAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public PipeReader Reader => this._pipe.Reader;

    private async Task PumpAsync()
    {
        Exception? completionError = null;
        try
        {
            while (true)
            {
                var result = await this._source.ReadAsync().ConfigureAwait(false);
                var buffer = result.Buffer;
                bool fatal = false;

                while (buffer.Length > 0)
                {
                    if (this._session.IsEncrypted)
                    {
                        var outcome = await this.TryConsumeEncryptedFrameAsync(buffer).ConfigureAwait(false);
                        if (outcome.NeedMore)
                        {
                            break;
                        }

                        if (!outcome.Ok)
                        {
                            completionError = new InvalidOperationException(outcome.Error);
                            fatal = true;
                            break;
                        }

                        buffer = buffer.Slice(buffer.GetPosition(outcome.Consumed));
                    }
                    else
                    {
                        var outcome = await this.TryConsumePlaintextOrHandshakeAsync(buffer).ConfigureAwait(false);
                        if (outcome.NeedMore)
                        {
                            break;
                        }

                        if (!outcome.Ok)
                        {
                            completionError = new InvalidOperationException(outcome.Error);
                            fatal = true;
                            break;
                        }

                        buffer = buffer.Slice(buffer.GetPosition(outcome.Consumed));
                    }
                }

                this._source.AdvanceTo(buffer.Start, buffer.End);
                if (fatal || result.IsCanceled || result.IsCompleted)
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
            await this._source.CompleteAsync(completionError).ConfigureAwait(false);
            await this._pipe.Writer.CompleteAsync(completionError).ConfigureAwait(false);
            this._session.Dispose();
        }
    }

    private async ValueTask<ConsumeResult> TryConsumeEncryptedFrameAsync(ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length < VeyloraPacketCryptoSession.DataHeaderLength)
        {
            return ConsumeResult.More();
        }

        Span<byte> hdr = stackalloc byte[VeyloraPacketCryptoSession.DataHeaderLength];
        buffer.Slice(0, VeyloraPacketCryptoSession.DataHeaderLength).CopyTo(hdr);
        if (hdr[0] != VeyloraPacketCryptoSession.FrameMagic || hdr[1] != VeyloraPacketCryptoSession.FrameEncryptedData)
        {
            const string err = "Unexpected non-AEAD frame after encryption activation.";
            this._session.RaiseViolation(err);
            return ConsumeResult.Fail(err);
        }

        ushort payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr[2..]);
        if (payloadLen is 0 or > VeyloraPacketCryptoSession.MaxPlaintextLength)
        {
            var err = $"Invalid AEAD frame payload length ({payloadLen}).";
            this._session.RaiseViolation(err);
            return ConsumeResult.Fail(err);
        }

        int totalLen = VeyloraPacketCryptoSession.DataHeaderLength + payloadLen + VeyloraPacketCryptoSession.TagLength;
        if (buffer.Length < totalLen)
        {
            return ConsumeResult.More();
        }

        byte[] frame = buffer.Slice(0, totalLen).ToArray();
        if (!this._session.TryDecryptFrame(frame, out var plaintext, out var decryptError))
        {
            return ConsumeResult.Fail(decryptError);
        }

        plaintext.CopyTo(this._pipe.Writer.GetSpan(plaintext.Length));
        this._pipe.Writer.Advance(plaintext.Length);
        await this._pipe.Writer.FlushAsync().ConfigureAwait(false);
        return ConsumeResult.Done(totalLen);
    }

    private async ValueTask<ConsumeResult> TryConsumePlaintextOrHandshakeAsync(ReadOnlySequence<byte> buffer)
    {
        Span<byte> firstBuf = stackalloc byte[1];
        buffer.Slice(0, 1).CopyTo(firstBuf);
        byte first = firstBuf[0];
        if (first == VeyloraPacketCryptoSession.FrameMagic)
        {
            if (this._session.IsServer)
            {
                if (buffer.Length < VeyloraPacketCryptoSession.ClientHelloLength)
                {
                    return ConsumeResult.More();
                }

                byte[] frame = buffer.Slice(0, VeyloraPacketCryptoSession.ClientHelloLength).ToArray();
                string error = string.Empty;
                var ok = await this._encryptor.WriteServerHelloAndArmAsync(() =>
                {
                    var success = this._session.TryProcessClientHello(frame, out var serverHello, out var err);
                    error = err;
                    return (success, serverHello);
                }).ConfigureAwait(false);

                return ok ? ConsumeResult.Done(VeyloraPacketCryptoSession.ClientHelloLength) : ConsumeResult.Fail(error);
            }
            else
            {
                if (buffer.Length < VeyloraPacketCryptoSession.ServerHelloLength)
                {
                    return ConsumeResult.More();
                }

                byte[] frame = buffer.Slice(0, VeyloraPacketCryptoSession.ServerHelloLength).ToArray();
                if (!this._session.TryProcessServerHello(frame, out var error))
                {
                    return ConsumeResult.Fail(error);
                }

                await this._encryptor.FlushBufferedAfterHandshakeAsync().ConfigureAwait(false);
                return ConsumeResult.Done(VeyloraPacketCryptoSession.ServerHelloLength);
            }
        }

        if (first is 0xC1 or 0xC3)
        {
            if (buffer.Length < 2)
            {
                return ConsumeResult.More();
            }

            Span<byte> hdr = stackalloc byte[2];
            buffer.Slice(0, 2).CopyTo(hdr);
            int len = hdr[1];
            if (len < 3)
            {
                return ConsumeResult.Fail($"Invalid plaintext packet length {len} for header 0x{first:X2}.");
            }

            if (buffer.Length < len)
            {
                return ConsumeResult.More();
            }

            if (!this._session.IsServer && first == 0xC1 && len == 5 && this._clientAuthKey is { Length: >= 16 } authKey)
            {
                Span<byte> cap = stackalloc byte[5];
                buffer.Slice(0, 5).CopyTo(cap);
                if (cap[2] == VeyloraPacketCryptoSession.CapabilityPacketCode
                    && cap[3] == VeyloraPacketCryptoSession.CapabilitySubCode
                    && cap[4] >= 1)
                {
                    if (!this._session.IsHandshakePending)
                    {
                        var hello = this._session.CreateClientHello(authKey);
                        await this._encryptor.SendClientHelloAndBufferAsync(hello).ConfigureAwait(false);
                    }

                    return ConsumeResult.Done(5);
                }
            }

            await this.ForwardPlaintextAsync(buffer.Slice(0, len)).ConfigureAwait(false);
            return ConsumeResult.Done(len);
        }

        if (first is 0xC2 or 0xC4)
        {
            if (buffer.Length < 3)
            {
                return ConsumeResult.More();
            }

            Span<byte> hdr = stackalloc byte[3];
            buffer.Slice(0, 3).CopyTo(hdr);
            int len = (hdr[1] << 8) | hdr[2];
            if (len < 4)
            {
                return ConsumeResult.Fail($"Invalid plaintext packet length {len} for header 0x{first:X2}.");
            }

            if (buffer.Length < len)
            {
                return ConsumeResult.More();
            }

            await this.ForwardPlaintextAsync(buffer.Slice(0, len)).ConfigureAwait(false);
            return ConsumeResult.Done(len);
        }

        if (this._session.IsServer && this._session.Mode == VeyloraPacketCryptoMode.Required)
        {
            var err = $"Unexpected unencrypted header 0x{first:X2} while packet crypto is required.";
            this._session.RaiseViolation(err);
            return ConsumeResult.Fail(err);
        }

        // Legacy/unknown byte: pass through so PacketPipeReaderBase handles or rejects it normally.
        await this.ForwardPlaintextAsync(buffer.Slice(0, 1)).ConfigureAwait(false);
        return ConsumeResult.Done(1);
    }

    private async ValueTask ForwardPlaintextAsync(ReadOnlySequence<byte> packet)
    {
        int len = (int)packet.Length;
        var span = this._pipe.Writer.GetSpan(len);
        packet.CopyTo(span);
        this._pipe.Writer.Advance(len);
        await this._pipe.Writer.FlushAsync().ConfigureAwait(false);
    }

    private readonly struct ConsumeResult
    {
        public bool Ok { get; init; }

        public bool NeedMore { get; init; }

        public int Consumed { get; init; }

        public string Error { get; init; }

        public static ConsumeResult More() => new() { NeedMore = true, Error = string.Empty };

        public static ConsumeResult Done(int consumed) => new() { Ok = true, Consumed = consumed, Error = string.Empty };

        public static ConsumeResult Fail(string error) => new() { Ok = false, Error = error };
    }
}
