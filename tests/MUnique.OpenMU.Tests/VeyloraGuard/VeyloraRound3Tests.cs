// <copyright file="VeyloraRound3Tests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using System.Security.Cryptography;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.NPC;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Pathfinding;

/// <summary>
/// Unit tests for Round 3 defensive hardening: X25519 + HKDF-SHA256 + AES-256-GCM packet encryption,
/// replay/tamper detection, NPC proximity authority, fuzzy HWID matching, session signals, heartbeat drift,
/// launch token reuse rejection, and delayed ban waves.
/// </summary>
[TestFixture]
public class VeyloraRound3Tests
{
    private static readonly byte[] TestKey1 = Convert.FromHexString("00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF");
    private static readonly byte[] TestKey2 = Convert.FromHexString("FFEEDDCCBBAA99887766554433221100FFEEDDCCBBAA99887766554433221100");
    private static readonly byte[] TestHwid = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC];
    private static readonly byte[] TestDigest = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();

    /// <summary>
    /// Cleans static guard configuration after each test.
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        VeyloraGuardCrypto.Configure([], null);
        VeyloraGuardCrypto.ConfigureLaunchTicketKeys([]);
        VeyloraGuardService.RequireLaunchToken = false;
        VeyloraGuardService.FuzzyHwidBanChecker = null;
        VeyloraGuardService.HwidSignalsRecorder = null;
        VeyloraGuardService.LaunchTokenConsumer = null;
        VeyloraGuardService.LaunchTicketHwidConsumer = null;
        VeyloraGuardService.NewDeviceChecker = null;
        VeyloraPunishmentService.EnforceBans = false;
        VeyloraPunishmentService.BanWaveEnabled = true;
        VeyloraPunishmentService.ClearInMemoryBanQueue();
    }

    /// <summary>
    /// Verifies <see cref="VeyloraX25519"/> against RFC 7748 Section 6.1 test vectors and rejects all-zero point.
    /// </summary>
    [Test]
    public void X25519MatchesRfc7748TestVectors()
    {
        var alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var expectedAlicePub = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
        var bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        var expectedBobPub = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        var expectedShared = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

        Assert.That(VeyloraX25519.GetPublicKey(alicePriv), Is.EqualTo(expectedAlicePub));
        Assert.That(VeyloraX25519.GetPublicKey(bobPriv), Is.EqualTo(expectedBobPub));

        Span<byte> sharedA = stackalloc byte[32];
        Span<byte> sharedB = stackalloc byte[32];
        Assert.That(VeyloraX25519.TryComputeSharedSecret(alicePriv, expectedBobPub, sharedA), Is.True);
        Assert.That(VeyloraX25519.TryComputeSharedSecret(bobPriv, expectedAlicePub, sharedB), Is.True);
        Assert.That(sharedA.ToArray(), Is.EqualTo(expectedShared));
        Assert.That(sharedB.ToArray(), Is.EqualTo(expectedShared));

        var zeroPub = new byte[32];
        Assert.That(VeyloraX25519.TryComputeSharedSecret(alicePriv, zeroPub, sharedA), Is.False);
    }

    /// <summary>
    /// Verifies VLP1 handshake (including key rotation), AEAD round-trip, replay rejection, out-of-order rejection, and tamper rejection.
    /// </summary>
    [Test]
    public void PacketCryptoSessionHandshakeReplayAndTamperProtection()
    {
        using var server = new VeyloraPacketCryptoSession(isServer: true, VeyloraPacketCryptoMode.Required, [TestKey1, TestKey2]);
        using var client = new VeyloraPacketCryptoSession(isServer: false, VeyloraPacketCryptoMode.Optional, [TestKey2]);

        var clientHello = client.CreateClientHello(TestKey2);
        Assert.That(server.TryProcessClientHello(clientHello, out var serverHello, out var srvErr), Is.True, srvErr);
        Assert.That(client.TryProcessServerHello(serverHello, out var cliErr), Is.True, cliErr);
        Assert.That(server.IsEncrypted && client.IsEncrypted, Is.True);

        // Bidirectional round-trip.
        byte[] c2sPlain = [0xC1, 0x06, 0x0E, 0x01, 0x02, 0x03];
        var frame0 = client.EncryptFrame(c2sPlain);
        Assert.That(server.TryDecryptFrame(frame0, out var dec0, out var decErr), Is.True, decErr);
        Assert.That(dec0, Is.EqualTo(c2sPlain));

        // Replay of frame 0 must fail.
        Assert.That(server.TryDecryptFrame(frame0, out _, out var replayErr), Is.False);
        Assert.That(replayErr, Does.Contain("Replay"));

        // Out-of-order frame (seq=2 before seq=1) must fail.
        var frame1 = client.EncryptFrame(c2sPlain);
        var frame2 = client.EncryptFrame(c2sPlain);
        Assert.That(server.TryDecryptFrame(frame2, out _, out var oooErr), Is.False);
        Assert.That(oooErr, Does.Contain("Out-of-order"));

        // Tampered ciphertext must fail even on valid seq=1.
        var tampered = (byte[])frame1.Clone();
        tampered[VeyloraPacketCryptoSession.DataHeaderLength] ^= 0x01;
        Assert.That(server.TryDecryptFrame(tampered, out _, out var tamperErr), Is.False);
        Assert.That(tamperErr, Does.Contain("AEAD"));

        // Tampered ServerHello HMAC must fail on a fresh client.
        using var server2 = new VeyloraPacketCryptoSession(isServer: true, VeyloraPacketCryptoMode.Optional, [TestKey1]);
        using var client2 = new VeyloraPacketCryptoSession(isServer: false, VeyloraPacketCryptoMode.Optional, [TestKey1]);
        var hello2 = client2.CreateClientHello(TestKey1);
        Assert.That(server2.TryProcessClientHello(hello2, out var badServerHello, out _), Is.True);
        badServerHello[^1] ^= 0xFF;
        Assert.That(client2.TryProcessServerHello(badServerHello, out var hmacErr), Is.False);
        Assert.That(hmacErr, Does.Contain("HMAC"));
    }

    /// <summary>
    /// Verifies end-to-end pipelined encryptor/decryptor handshake triggered by C1 05 FA 03 capability packet
    /// and buffered outbound packets sent before ServerHello arrives.
    /// </summary>
    [Test]
    public async Task PacketCryptoPipesCompleteHandshakeAndEncryptTrafficAsync()
    {
        var c2sWire = new Pipe();
        var s2cWire = new Pipe();

        using var serverSession = new VeyloraPacketCryptoSession(isServer: true, VeyloraPacketCryptoMode.Optional, [TestKey1]);
        using var clientSession = new VeyloraPacketCryptoSession(isServer: false, VeyloraPacketCryptoMode.Optional, [TestKey1]);

        var serverEnc = new VeyloraPacketEncryptor(s2cWire.Writer, serverSession);
        var serverDec = new VeyloraPacketDecryptor(c2sWire.Reader, serverSession, serverEnc);
        var clientEnc = new VeyloraPacketEncryptor(c2sWire.Writer, clientSession);
        var clientDec = new VeyloraPacketDecryptor(s2cWire.Reader, clientSession, clientEnc, TestKey1);

        // Server sends welcome + capability packet in plaintext.
        byte[] welcome = [0xC1, 0x05, 0xF1, 0x00, 0x01];
        byte[] cap = VeyloraPacketCryptoSession.BuildCapabilityPacket(VeyloraPacketCryptoMode.Optional);
        await serverEnc.WriteRawIfPlaintextAsync(welcome).ConfigureAwait(false);
        await serverEnc.WriteRawIfPlaintextAsync(cap).ConfigureAwait(false);

        // Client reader consumes welcome and auto-completes handshake using cap packet.
        var welcomeRead = await ReadExactAsync(clientDec.Reader, welcome.Length).ConfigureAwait(false);
        Assert.That(welcomeRead, Is.EqualTo(welcome));

        // Wait briefly for encrypted state on both sides.
        for (int i = 0; i < 100 && (!clientSession.IsEncrypted || !serverSession.IsEncrypted); i++)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        Assert.That(clientSession.IsEncrypted, Is.True);
        Assert.That(serverSession.IsEncrypted, Is.True);

        // Now send a large payload (>16KB) client -> server to exercise chunking + AEAD.
        byte[] large = new byte[20000];
        RandomNumberGenerator.Fill(large);
        large.CopyTo(clientEnc.Writer.GetMemory(large.Length));
        clientEnc.Writer.Advance(large.Length);
        await clientEnc.Writer.FlushAsync().ConfigureAwait(false);

        var received = await ReadExactAsync(serverDec.Reader, large.Length).ConfigureAwait(false);
        Assert.That(received, Is.EqualTo(large));

        await clientEnc.Writer.CompleteAsync().ConfigureAwait(false);
        await serverEnc.Writer.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Verifies server-authoritative NPC proximity and dialog validation.
    /// </summary>
    [Test]
    public async Task CheckNpcInteractionEnforcesDistanceMapAndWindowAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        player.Position = new Point(100, 100);
        var map = player.CurrentMap!;

        var npcDef = new MonsterDefinition
        {
            Number = 250,
            Designation = "Test Merchant",
            NpcWindow = NpcWindow.VaultStorage,
        };
        var npc = new NonPlayerCharacter(new MonsterSpawnArea { X1 = 102, Y1 = 102, X2 = 102, Y2 = 102, MonsterDefinition = npcDef }, npcDef, map)
        {
            Position = new Point(102, 102),
        };

        Assert.That(await VeyloraValidationService.CheckNpcInteractionAsync(player, null, null, false, "test").ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckNpcInteractionAsync(player, npc, NpcWindow.VaultStorage, false, "test").ConfigureAwait(false), Is.True);
        Assert.That(await VeyloraValidationService.CheckNpcInteractionAsync(player, npc, NpcWindow.ChaosMachine, false, "test").ConfigureAwait(false), Is.False);
        Assert.That(await VeyloraValidationService.CheckNpcInteractionAsync(player, npc, null, true, "test").ConfigureAwait(false), Is.False);

        npc.Position = new Point(120, 120);
        Assert.That(await VeyloraValidationService.CheckNpcInteractionAsync(player, npc, NpcWindow.VaultStorage, false, "test").ConfigureAwait(false), Is.False);
    }

    /// <summary>
    /// Verifies fuzzy HWID matching (&gt;=3/5) and IP prefix computation.
    /// </summary>
    [Test]
    public void FuzzyHwidAndIpPrefixWorkAsExpected()
    {
        string?[] a = ["1111111111111111", "2222222222222222", "3333333333333333", "4444444444444444", "5555555555555555"];
        string?[] same3 = ["1111111111111111", "2222222222222222", "3333333333333333", "AAAAAAAAAAAAAAAA", "BBBBBBBBBBBBBBBB"];
        string?[] diff = ["1111111111111111", "2222222222222222", null, "AAAAAAAAAAAAAAAA", "BBBBBBBBBBBBBBBB"];

        Assert.That(VeyloraGuardService.CountMatchingSignals(a, same3), Is.EqualTo(3));
        Assert.That(VeyloraGuardService.IsFuzzyHwidMatch(a, same3), Is.True);
        Assert.That(VeyloraGuardService.IsFuzzyHwidMatch(a, diff), Is.False);

        Assert.That(VeyloraGuardService.ComputeIpPrefix("198.51.100.42"), Is.EqualTo("198.51.0.0/16"));
        Assert.That(VeyloraGuardService.ComputeIpPrefix("::ffff:203.0.113.9"), Is.EqualTo("203.0.0.0/16"));
        Assert.That(VeyloraGuardService.ComputeIpPrefix("2001:0db8:85a3:0000:0000:8a2e:0370:7334"), Is.EqualTo("2001:0db8:85a3::/48"));
    }

    /// <summary>
    /// Verifies session signals (0xFA 0x04) HMAC verification, launch token reuse rejection, and heartbeat v2 drift check.
    /// </summary>
    [Test]
    public async Task SessionSignalsAndHeartbeatV2WorkCorrectlyAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        VeyloraGuardCrypto.Configure([TestKey1], [Convert.ToHexString(TestDigest)]);
        var state = VeyloraGuardService.GetState(player);
        lock (state.SyncLock)
        {
            state.RawHwidBytes = TestHwid;
            state.Hwid = Convert.ToHexString(TestHwid);
            state.HasValidClientSerial = true;
        }

        var nonce = VeyloraGuardService.BeginSecureSession(player);
        var tokenHash = SHA256.HashData("v2:test-nonce-1"u8);
        var tokenHashHex = Convert.ToHexString(tokenHash);
        VeyloraGuardService.ClearUsedLaunchToken(tokenHashHex);

        byte[] body = new byte[76];
        body[0] = 1; // version
        body[1] = 0x1F; // all 5 present
        body[2] = 0x00; // none spoofed
        body[3] = 0x01; // VM flag
        for (int i = 0; i < 5; i++)
        {
            body[4 + (i * 8)] = (byte)(i + 1);
        }

        tokenHash.CopyTo(body, 44);
        var mac = VeyloraGuardCrypto.ComputeSessionSignalsMac(TestKey1, nonce, TestHwid, body);
        byte[] payload = [.. body, .. mac];

        var first = await VeyloraGuardService.ProcessSessionSignalsAsync(player, payload, DateTime.UtcNow).ConfigureAwait(false);
        Assert.That(first.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.Ok));
        Assert.That(first.IsVm, Is.True);

        // Reuse of the exact same launch token hash must be rejected.
        var second = await VeyloraGuardService.ProcessSessionSignalsAsync(player, payload, DateTime.UtcNow).ConfigureAwait(false);
        Assert.That(second.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.LaunchTokenReused));
        VeyloraGuardService.ClearUsedLaunchToken(tokenHashHex);

        // Heartbeat V2: clock drift >3% over 40s triggers ClockDrift after 2 strikes.
        byte[] BuildV2(uint counter, byte flags, ulong tickMs)
        {
            var p = new byte[VeyloraGuardCrypto.HeartbeatV2PacketLength - 4];
            BinaryPrimitives.WriteUInt32LittleEndian(p, counter);
            p[4] = flags;
            BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(5), tickMs);
            TestDigest.CopyTo(p, 13);
            var m = VeyloraGuardCrypto.ComputeMacV2(TestKey1, nonce, TestHwid, counter, flags, tickMs, TestDigest);
            m.CopyTo(p, 13 + VeyloraGuardCrypto.DigestLength);
            return p;
        }

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.That(VeyloraGuardService.VerifySecureHeartbeatV2(player, BuildV2(1, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, 100_000), t0), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.Ok));
        Assert.That(VeyloraGuardService.VerifySecureHeartbeatV2(player, BuildV2(2, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, 145_000), t0.AddSeconds(40)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.Ok)); // strike 1 (12.5% drift)
        Assert.That(VeyloraGuardService.VerifySecureHeartbeatV2(player, BuildV2(3, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, 175_000), t0.AddSeconds(60)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.ClockDrift)); // strike 2
    }

    /// <summary>
    /// Verifies Launch Ticket v3 HMAC verification, same-HWID relog/account-switch acceptance after 10 minutes,
    /// cross-HWID reuse rejection, forged signature rejection, initial-window expiry, and missing-ticket handling.
    /// </summary>
    [Test]
    public async Task LaunchTicketV3VerificationAndZeroFalsePositiveRelogAsync()
    {
        var ticketKey = Convert.FromHexString("A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90");
        VeyloraGuardCrypto.Configure([TestKey1], [Convert.ToHexString(TestDigest)]);
        VeyloraGuardCrypto.ConfigureLaunchTicketKeys([ticketKey]);

        var hwidA = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0 };
        var hwidB = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };

        async Task<(Player Player, byte[] Nonce)> CreateSessionAsync(byte[] hwid)
        {
            var p = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
            var st = VeyloraGuardService.GetState(p);
            lock (st.SyncLock)
            {
                st.RawHwidBytes = hwid;
                st.Hwid = Convert.ToHexString(hwid);
                st.HasValidClientSerial = true;
            }

            var n = VeyloraGuardService.BeginSecureSession(p);
            return (p, n);
        }

        byte[] BuildSignalsV2(byte[] nonce, byte[] hwid, byte[] ticket32)
        {
            byte[] body = new byte[76];
            body[0] = 2; // v2 carrying raw 32-byte Launch Ticket v3
            body[1] = 0x1F;
            body[2] = 0x00;
            body[3] = 0x00;
            for (int i = 0; i < 5; i++)
            {
                body[4 + (i * 8)] = (byte)(0x20 + i);
            }

            ticket32.CopyTo(body, 44);
            var mac = VeyloraGuardCrypto.ComputeSessionSignalsMac(TestKey1, nonce, hwid, body);
            return [.. body, .. mac];
        }

        var now = new DateTime(2026, 12, 28, 3, 0, 0, DateTimeKind.Utc);
        var nonce11 = Convert.FromHexString("0102030405060708090A0B");
        var validTicket = VeyloraGuardCrypto.CreateLaunchTicket(ticketKey, now, nonce11);
        var validTicketHex = Convert.ToHexString(validTicket);
        VeyloraGuardService.ClearUsedLaunchToken(validTicketHex);

        // 1. First activation within 10-minute window succeeds.
        var (pA1, nA1) = await CreateSessionAsync(hwidA).ConfigureAwait(false);
        var r1 = await VeyloraGuardService.ProcessSessionSignalsAsync(pA1, BuildSignalsV2(nA1, hwidA, validTicket), now.AddMinutes(3)).ConfigureAwait(false);
        Assert.That(r1.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.Ok));

        // 2. Same HWID reconnecting / switching accounts 2 hours later MUST succeed (zero false positive).
        var (pA2, nA2) = await CreateSessionAsync(hwidA).ConfigureAwait(false);
        var r2 = await VeyloraGuardService.ProcessSessionSignalsAsync(pA2, BuildSignalsV2(nA2, hwidA, validTicket), now.AddHours(2)).ConfigureAwait(false);
        Assert.That(r2.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.Ok));

        // 3. Different HWID reusing the same ticket MUST be rejected.
        var (pB, nB) = await CreateSessionAsync(hwidB).ConfigureAwait(false);
        var r3 = await VeyloraGuardService.ProcessSessionSignalsAsync(pB, BuildSignalsV2(nB, hwidB, validTicket), now.AddMinutes(4)).ConfigureAwait(false);
        Assert.That(r3.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.LaunchTokenReused));
        VeyloraGuardService.ClearUsedLaunchToken(validTicketHex);

        // 4. Forged HMAC signature MUST be rejected.
        var forgedTicket = (byte[])validTicket.Clone();
        forgedTicket[20] ^= 0xFF;
        var (pForged, nForged) = await CreateSessionAsync(hwidA).ConfigureAwait(false);
        var r4 = await VeyloraGuardService.ProcessSessionSignalsAsync(pForged, BuildSignalsV2(nForged, hwidA, forgedTicket), now.AddMinutes(1)).ConfigureAwait(false);
        Assert.That(r4.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.LaunchTokenInvalid));

        // 5. Expired unactivated ticket (>10 minutes old) MUST be rejected without cross-HWID error.
        var expiredTicket = VeyloraGuardCrypto.CreateLaunchTicket(ticketKey, now.AddMinutes(-15), Convert.FromHexString("112233445566778899AABB"));
        var (pExp, nExp) = await CreateSessionAsync(hwidA).ConfigureAwait(false);
        var r5 = await VeyloraGuardService.ProcessSessionSignalsAsync(pExp, BuildSignalsV2(nExp, hwidA, expiredTicket), now).ConfigureAwait(false);
        Assert.That(r5.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.LaunchTokenExpired));

        // 6. Missing ticket allowed when RequireLaunchToken=false, rejected when true.
        var zeroTicket = new byte[32];
        var (pMiss, nMiss) = await CreateSessionAsync(hwidA).ConfigureAwait(false);
        VeyloraGuardService.RequireLaunchToken = false;
        var r6a = await VeyloraGuardService.ProcessSessionSignalsAsync(pMiss, BuildSignalsV2(nMiss, hwidA, zeroTicket), now).ConfigureAwait(false);
        Assert.That(r6a.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.Ok));

        VeyloraGuardService.RequireLaunchToken = true;
        var r6b = await VeyloraGuardService.ProcessSessionSignalsAsync(pMiss, BuildSignalsV2(nMiss, hwidA, zeroTicket), now).ConfigureAwait(false);
        Assert.That(r6b.Result, Is.EqualTo(VeyloraGuardService.SessionSignalsResult.LaunchTokenMissing));
    }

    /// <summary>
    /// Verifies delayed ban wave routing (critical immediate vs non-critical queued) and randomized scheduling bounds.
    /// </summary>
    [Test]
    public async Task BanWaveQueuesNonCriticalAndFlushesCorrectlyAsync()
    {
        VeyloraPunishmentService.BanWaveEnabled = true;
        VeyloraPunishmentService.BanWaveMinHours = 6;
        VeyloraPunishmentService.BanWaveMaxHours = 24;

        Assert.That(VeyloraPunishmentService.ShouldQueueForWave("FORGED_CRYPTO"), Is.False);
        Assert.That(VeyloraPunishmentService.ShouldQueueForWave("FORGED_HMAC"), Is.False);
        Assert.That(VeyloraPunishmentService.ShouldQueueForWave("ITEM_DUPE"), Is.False);
        Assert.That(VeyloraPunishmentService.ShouldQueueForWave("SPEEDHACK"), Is.True);

        var delay = VeyloraPunishmentService.PickRandomizedWaveDelay();
        Assert.That(delay.TotalHours, Is.InRange(6.0, 24.0));

        var now = DateTime.UtcNow;
        var entry = await VeyloraPunishmentService.EnqueueBanAsync("acc1", "HWID1", null, isPermanent: false, 24, "Auto SPEEDHACK", "SPEEDHACK", now).ConfigureAwait(false);
        Assert.That(entry.ExecuteAfterUtc, Is.GreaterThan(now.AddHours(5.9)));
        Assert.That(await VeyloraPunishmentService.GetPendingBanWaveCountAsync().ConfigureAwait(false), Is.EqualTo(1));
        Assert.That(await VeyloraPunishmentService.ExecutePendingBanWaveAsync(now.AddMinutes(1), ignoreSchedule: false).ConfigureAwait(false), Is.EqualTo(0));
        Assert.That(await VeyloraPunishmentService.ExecutePendingBanWaveAsync(now, ignoreSchedule: true).ConfigureAwait(false), Is.EqualTo(1));
        Assert.That(await VeyloraPunishmentService.GetPendingBanWaveCountAsync().ConfigureAwait(false), Is.EqualTo(0));
    }

    /// <summary>
    /// Verifies signature JSON parsing, LZ77 round-trip, HMAC signing, tamper rejection, and match MAC verification.
    /// </summary>
    [Test]
    public void SignatureDatabaseCompressionAndSigningWorkCorrectly()
    {
        VeyloraGuardCrypto.Configure([TestKey1], null);
        const string json = """
        {
          "version": 7,
          "processes": [{ "id": "p1", "severity": "ban", "value": "CheatEngine", "desc": "CE" }],
          "windows": [{ "id": "w1", "severity": "log", "value": "x64dbg", "desc": "dbg" }],
          "modules": [{ "id": "m1", "severity": "kick", "value": "speedhack.dll", "desc": "sh" }],
          "drivers": [{ "id": "d1", "severity": "ban", "value": "dbk64.sys", "desc": "dbk" }],
          "sha256": [{ "id": "h1", "severity": "ban", "value": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "desc": "hash" }],
          "patterns": [{ "id": "b1", "severity": "ban", "value": "48 8B ?? ?? 89", "desc": "pat" }]
        }
        """;

        var db = VeyloraSignatureService.LoadFromJson(json);
        Assert.That(db.Version, Is.EqualTo(7));
        Assert.That(db.Processes.Count, Is.EqualTo(1));
        Assert.That(db.Windows.Count, Is.EqualTo(1));
        Assert.That(db.Modules.Count, Is.EqualTo(1));
        Assert.That(db.Drivers.Count, Is.EqualTo(1));
        Assert.That(db.Sha256Hashes.Count, Is.EqualTo(1));
        Assert.That(db.Patterns.Count, Is.EqualTo(1));

        var canonical = VeyloraSignatureService.SerializeCanonical(db.Version, db.Processes, db.Windows, db.Modules, db.Drivers, db.Sha256Hashes, db.Patterns);
        var compressed = VeyloraSignatureService.CompressLz(canonical);
        Assert.That(VeyloraSignatureService.TryDecompressLz(compressed, canonical.Length, out var roundTrip), Is.True);
        Assert.That(roundTrip, Is.EqualTo(canonical));

        var nonce = VeyloraGuardCrypto.CreateNonce();
        var mac = VeyloraSignatureService.ComputeDbMac(TestKey1, nonce, compressed, canonical.Length);
        var mac2 = VeyloraSignatureService.ComputeDbMac(TestKey2, nonce, compressed, canonical.Length);
        Assert.That(mac, Is.Not.EqualTo(mac2));

        // Tampered compressed data must fail decompression if truncated or change MAC.
        Assert.That(VeyloraSignatureService.TryDecompressLz(compressed.AsSpan(0, Math.Max(0, compressed.Length - 1)), canonical.Length, out _), Is.False);
        Assert.That(VeyloraSignatureService.ComputeDbMac(TestKey1, nonce, compressed, canonical.Length + 1), Is.Not.EqualTo(mac));

        // Match MAC verification
        var idBytes = "p1"u8.ToArray();
        Span<byte> msg = stackalloc byte[VeyloraGuardCrypto.NonceLength + 12 + 2 + idBytes.Length];
        nonce.CopyTo(msg);
        TestHwid.CopyTo(msg[VeyloraGuardCrypto.NonceLength..]);
        msg[VeyloraGuardCrypto.NonceLength + 12] = (byte)'P';
        msg[VeyloraGuardCrypto.NonceLength + 13] = (byte)idBytes.Length;
        idBytes.CopyTo(msg[(VeyloraGuardCrypto.NonceLength + 14)..]);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(TestKey1, msg, full);
        Assert.That(VeyloraSignatureService.TryVerifyMatchMac(nonce, TestHwid, (byte)'P', idBytes, full[..VeyloraGuardCrypto.MacLength]), Is.True);
        full[0] ^= 0xFF;
        Assert.That(VeyloraSignatureService.TryVerifyMatchMac(nonce, TestHwid, (byte)'P', idBytes, full[..VeyloraGuardCrypto.MacLength]), Is.False);
    }

    /// <summary>
    /// Verifies wildcard byte pattern parser accepts valid patterns and rejects malformed inputs.
    /// </summary>
    [Test]
    public void SignaturePatternParserValidatesWildcards()
    {
        Assert.That(VeyloraSignatureService.TryParseBytePattern("48 8B ?? ?? 89", out var p), Is.True);
        Assert.That(p.Bytes, Is.EqualTo(new byte[] { 0x48, 0x8B, 0x00, 0x00, 0x89 }));
        Assert.That(p.Mask, Is.EqualTo(new byte[] { 0xFF, 0xFF, 0x00, 0x00, 0xFF }));

        Assert.That(VeyloraSignatureService.TryParseBytePattern(string.Empty, out _), Is.False);
        Assert.That(VeyloraSignatureService.TryParseBytePattern("48 ZZ 89", out _), Is.False);
        Assert.That(VeyloraSignatureService.TryParseBytePattern("48 8B99", out _), Is.False);
    }

    /// <summary>
    /// Verifies CRC32, Named File Mapping, and Registry signature categories parse, validate, and round-trip cleanly.
    /// </summary>
    [Test]
    public void SignatureDatabaseSupportsCrc32FileMappingsAndRegistry()
    {
        const string json = """
        {
          "version": 5,
          "crc32": [
            { "id": "c_ok", "severity": "ban", "value": "DEADBEEF", "desc": "valid crc" },
            { "id": "c_short", "severity": "ban", "value": "1234", "desc": "invalid length" },
            { "id": "c_hex", "severity": "ban", "value": "ZZZZZZZZ", "desc": "invalid hex" }
          ],
          "file_mappings": [
            { "id": "fm_ok", "severity": "ban", "value": "CEDRIVER73", "desc": "valid mapping" }
          ],
          "registry": [
            { "id": "r_hklm", "severity": "ban", "value": "HKLM\\SYSTEM\\CurrentControlSet\\Services\\dbk64", "desc": "valid hklm" },
            { "id": "r_hkcu", "severity": "log", "value": "HKCU\\Software\\Cheat Engine", "desc": "valid hkcu" },
            { "id": "r_bad", "severity": "ban", "value": "HKCR\\Something", "desc": "unsupported root" }
          ]
        }
        """;

        var db = VeyloraSignatureService.LoadFromJson(json);
        Assert.That(db.Version, Is.EqualTo(5));
        Assert.That(db.Crc32Hashes.Count, Is.EqualTo(1));
        Assert.That(db.Crc32Hashes[0].Value, Is.EqualTo("deadbeef"));
        Assert.That(db.FileMappings.Count, Is.EqualTo(1));
        Assert.That(db.FileMappings[0].Value, Is.EqualTo("cedriver73"));
        Assert.That(db.RegistryKeys.Count, Is.EqualTo(2));
        Assert.That(db.RegistryKeys[0].Value, Is.EqualTo(@"hklm\system\currentcontrolset\services\dbk64"));
        Assert.That(db.RegistryKeys[1].Value, Is.EqualTo(@"hkcu\software\cheat engine"));

        var canonical = VeyloraSignatureService.SerializeCanonical(
            db.Version, db.Processes, db.Windows, db.Modules, db.Drivers, db.Sha256Hashes, db.Patterns,
            db.Crc32Hashes, db.FileMappings, db.RegistryKeys);
        var text = System.Text.Encoding.UTF8.GetString(canonical);
        Assert.That(text, Does.Contain("C:c_ok|2|deadbeef\n"));
        Assert.That(text, Does.Contain("F:fm_ok|2|cedriver73\n"));
        Assert.That(text, Does.Contain("R:r_hklm|2|hklm\\system\\currentcontrolset\\services\\dbk64\n"));
        Assert.That(text, Does.Contain("R:r_hkcu|0|hkcu\\software\\cheat engine\n"));

        var compressed = VeyloraSignatureService.CompressLz(canonical);
        Assert.That(VeyloraSignatureService.TryDecompressLz(compressed, canonical.Length, out var roundTrip), Is.True);
        Assert.That(roundTrip, Is.EqualTo(canonical));
    }

    /// <summary>
    /// Verifies the live server signature database file loads cleanly with all categories.
    /// </summary>
    [Test]
    public void LiveSignaturesFileLoadsCleanly()
    {
        const string path = "/opt/games/veylora-signatures.json";
        if (!System.IO.File.Exists(path))
        {
            Assert.Ignore("Live signatures file not present.");
        }

        var json = System.IO.File.ReadAllText(path);
        var db = VeyloraSignatureService.LoadFromJson(json);
        Assert.That(db.Version, Is.GreaterThanOrEqualTo(5));
        Assert.That(db.FileMappings.Count, Is.GreaterThan(0));
        Assert.That(db.RegistryKeys.Count, Is.GreaterThan(0));
        Assert.That(db.CanonicalCompressed.Length, Is.GreaterThan(0));
    }

    private static async Task<byte[]> ReadExactAsync(PipeReader reader, int expectedLength)
    {
        var collected = new List<byte>(expectedLength);
        while (collected.Count < expectedLength)
        {
            var result = await reader.ReadAsync().ConfigureAwait(false);
            var take = (int)Math.Min(expectedLength - collected.Count, result.Buffer.Length);
            var slice = result.Buffer.Slice(0, take);
            foreach (var segment in slice)
            {
                collected.AddRange(segment.Span);
            }

            reader.AdvanceTo(slice.End);
            if (result.IsCompleted && collected.Count < expectedLength)
            {
                throw new EndOfStreamException($"Expected {expectedLength} bytes, got {collected.Count}.");
            }
        }

        return collected.ToArray();
    }
}
