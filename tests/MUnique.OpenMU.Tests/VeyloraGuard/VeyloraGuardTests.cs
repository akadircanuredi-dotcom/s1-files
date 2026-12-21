// <copyright file="VeyloraGuardTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Tests;

using System.Buffers.Binary;
using System.Net;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameLogic.PlugIns;
using MUnique.OpenMU.Network;

/// <summary>
/// Unit tests for VeyloraGuard cryptography, rate limiting, secure heartbeats, punishment escalation, and connection limits.
/// </summary>
[TestFixture]
public class VeyloraGuardTests
{
    private static readonly byte[] TestKey1 = Convert.FromHexString("00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF");
    private static readonly byte[] TestKey2 = Convert.FromHexString("FFEEDDCCBBAA99887766554433221100FFEEDDCCBBAA99887766554433221100");
    private static readonly byte[] TestDigest = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] TestHwid = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0];

    /// <summary>
    /// Cleans up static guard state after each test.
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        VeyloraGuardCrypto.Configure([], null);
        VeyloraGuardService.EnforceClientGuard = false;
        VeyloraPunishmentService.EnforceBans = false;
        VeyloraConnectionGuard.ResetIp("198.51.100.10");
        VeyloraConnectionGuard.ResetIp("198.51.100.11");
        VeyloraConnectionGuard.ResetIp("198.51.100.12");
    }

    /// <summary>
    /// Tests HMAC-SHA256 verification, key rotation, and tamper detection.
    /// </summary>
    [Test]
    public void CryptoVerifySupportsRotationAndRejectsTampering()
    {
        var nonce = VeyloraGuardCrypto.CreateNonce();
        VeyloraGuardCrypto.Configure([TestKey1, TestKey2], [Convert.ToHexString(TestDigest).ToLowerInvariant()]);

        var mac1 = VeyloraGuardCrypto.ComputeMac(TestKey1, nonce, TestHwid, 1, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest);
        var mac2 = VeyloraGuardCrypto.ComputeMac(TestKey2, nonce, TestHwid, 2, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest);

        Assert.That(VeyloraGuardCrypto.TryVerify(nonce, TestHwid, 1, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest, mac1, out var idx1), Is.True);
        Assert.That(idx1, Is.EqualTo(0));
        Assert.That(VeyloraGuardCrypto.TryVerify(nonce, TestHwid, 2, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest, mac2, out var idx2), Is.True);
        Assert.That(idx2, Is.EqualTo(1));

        // Tamper counter
        Assert.That(VeyloraGuardCrypto.TryVerify(nonce, TestHwid, 99, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest, mac1, out _), Is.False);

        // Tamper digest
        var badDigest = (byte[])TestDigest.Clone();
        badDigest[0] ^= 0xFF;
        Assert.That(VeyloraGuardCrypto.TryVerify(nonce, TestHwid, 1, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, badDigest, mac1, out _), Is.False);
        Assert.That(VeyloraGuardCrypto.IsDigestAccepted(TestDigest), Is.True);
        Assert.That(VeyloraGuardCrypto.IsDigestAccepted(badDigest), Is.False);

        // ParseKey hex and base64
        Assert.That(VeyloraGuardCrypto.ParseKey(Convert.ToHexString(TestKey1)), Is.EqualTo(TestKey1));
        Assert.That(VeyloraGuardCrypto.ParseKey(Convert.ToBase64String(TestKey2)), Is.EqualTo(TestKey2));
        Assert.That(VeyloraGuardCrypto.ParseKey("# comment"), Is.Null);
    }

    /// <summary>
    /// Tests client serial parsing rules.
    /// </summary>
    [Test]
    public void TryParseClientSerialValidatesMagicAndNonZeroPayload()
    {
        Span<byte> valid = stackalloc byte[16];
        valid[0] = 0xF3;
        valid[1] = 0xE2;
        valid[2] = 0x97;
        valid[3] = 0x93;
        TestHwid.CopyTo(valid[4..]);

        Assert.That(VeyloraGuardService.TryParseClientSerial(valid, out var hwidHex, out var raw), Is.True);
        Assert.That(hwidHex, Is.EqualTo(Convert.ToHexString(TestHwid)));
        Assert.That(raw, Is.EqualTo(TestHwid));

        valid[0] = 0x00;
        Assert.That(VeyloraGuardService.TryParseClientSerial(valid, out _, out _), Is.False);

        Span<byte> allZero = [0xF3, 0xE2, 0x97, 0x93, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.That(VeyloraGuardService.TryParseClientSerial(allZero, out _, out _), Is.False);
    }

    /// <summary>
    /// Tests packet rate limiting and critical economy rate limiting.
    /// </summary>
    [Test]
    public async Task CheckPacketRateLimitDropsBurstAndDisconnectsFloodAsync()
    {
        var player = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        byte[] normalPacket = [0xC1, 0x04, 0x0E, 0x00];

        VeyloraGuardService.PacketRateVerdict lastVerdict = VeyloraGuardService.PacketRateVerdict.Allow;
        for (int i = 0; i < 145; i++)
        {
            lastVerdict = VeyloraGuardService.CheckPacketRateLimit(player, normalPacket);
        }

        Assert.That(lastVerdict, Is.EqualTo(VeyloraGuardService.PacketRateVerdict.Disconnect));

        var econPlayer = await PlayerTestHelper.CreatePlayerAsync().ConfigureAwait(false);
        byte[] tradeAccept = [0xC1, 0x04, 0x37, 0x01];
        Assert.That(VeyloraGuardService.CheckPacketRateLimit(econPlayer, tradeAccept), Is.EqualTo(VeyloraGuardService.PacketRateVerdict.Allow));
        Assert.That(VeyloraGuardService.CheckPacketRateLimit(econPlayer, tradeAccept), Is.EqualTo(VeyloraGuardService.PacketRateVerdict.Drop));
    }

    /// <summary>
    /// Tests secure heartbeat validation: valid, replay, forged MAC, file mismatch, and client detection flag.
    /// </summary>
    [Test]
    public async Task VerifySecureHeartbeatChecksMacReplayAndFlagsAsync()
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
        var now = DateTime.UtcNow;

        byte[] BuildPayload(uint counter, byte flags, byte[] digest, byte[] key)
        {
            var payload = new byte[VeyloraGuardCrypto.HeartbeatPacketLength - 4];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, counter);
            payload[4] = flags;
            digest.CopyTo(payload, 5);
            var mac = VeyloraGuardCrypto.ComputeMac(key, nonce, TestHwid, counter, flags, digest);
            mac.CopyTo(payload, 5 + VeyloraGuardCrypto.DigestLength);
            return payload;
        }

        var okPayload = BuildPayload(1, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest, TestKey1);
        Assert.That(VeyloraGuardService.VerifySecureHeartbeat(player, okPayload, now), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.Ok));

        // Replay same counter
        Assert.That(VeyloraGuardService.VerifySecureHeartbeat(player, okPayload, now.AddSeconds(20)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.Replay));

        // Forged MAC
        var forged = BuildPayload(2, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, TestDigest, TestKey2);
        Assert.That(VeyloraGuardService.VerifySecureHeartbeat(player, forged, now.AddSeconds(20)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.ForgedMac));

        // File mismatch
        var badDigest = (byte[])TestDigest.Clone();
        badDigest[0] ^= 0x01;
        var mismatch = BuildPayload(2, (byte)VeyloraGuardCrypto.ClientFlags.FilesOk, badDigest, TestKey1);
        Assert.That(VeyloraGuardService.VerifySecureHeartbeat(player, mismatch, now.AddSeconds(20)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.FileMismatch));

        // Client detection flag
        var detected = BuildPayload(3, (byte)(VeyloraGuardCrypto.ClientFlags.FilesOk | VeyloraGuardCrypto.ClientFlags.Debugger), TestDigest, TestKey1);
        Assert.That(VeyloraGuardService.VerifySecureHeartbeat(player, detected, now.AddSeconds(40)), Is.EqualTo(VeyloraGuardService.SecureHeartbeatResult.ClientDetection));
    }

    /// <summary>
    /// Tests punishment escalation, decay, instant-ban categories, and GM-review categories.
    /// </summary>
    [Test]
    public void PunishmentEscalationAndDecayWorkCorrectly()
    {
        var key = $"test-acc-{Guid.NewGuid():N}";
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        try
        {
            var r1 = VeyloraPunishmentService.Evaluate(key, "MALFORMED_PACKET", t0); // 15
            Assert.That(r1.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.None));

            var r2 = VeyloraPunishmentService.Evaluate(key, "SAFEZONE_ATTACK", t0); // 20 -> Warn
            Assert.That(r2.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.Warn));

            var r3 = VeyloraPunishmentService.Evaluate(key, "CLIENT_DETECTION", t0); // 55 -> Kick
            Assert.That(r3.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.Kick));

            // Decay 2 hours -> 55 - 20 = 35
            Assert.That(VeyloraPunishmentService.GetPoints(key, t0.AddHours(2)), Is.EqualTo(35).Within(0.01));

            var r4 = VeyloraPunishmentService.Evaluate(key, "FILE_INTEGRITY", t0.AddHours(2)); // 75 -> Kick
            Assert.That(r4.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.Kick));

            var r5 = VeyloraPunishmentService.Evaluate(key, "FILE_INTEGRITY", t0.AddHours(2)); // 115 -> TempBan
            Assert.That(r5.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.TempBan));

            var r6 = VeyloraPunishmentService.Evaluate(key, "ZEN_OVERFLOW", t0.AddHours(2));
            Assert.That(r6.Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.GmReview));

            var instantKey = $"instant-{Guid.NewGuid():N}";
            Assert.That(VeyloraPunishmentService.Evaluate(instantKey, "FORGED_HMAC", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.PermanentBan));
            Assert.That(VeyloraPunishmentService.Evaluate($"dupe-{Guid.NewGuid():N}", "ITEM_DUPE", t0).Action, Is.EqualTo(VeyloraPunishmentService.PunishmentAction.PermanentBan));
            VeyloraPunishmentService.Reset(instantKey);
        }
        finally
        {
            VeyloraPunishmentService.Reset(key);
        }
    }

    /// <summary>
    /// Tests per-IP connection limits, release, connect-rate flood blocking, and explicit block expiry.
    /// </summary>
    [Test]
    public void ConnectionGuardEnforcesLimitsAndTemporaryBlocks()
    {
        var origMax = VeyloraConnectionGuard.MaxConnectionsPerIp;
        var origRate = VeyloraConnectionGuard.MaxConnectRatePer10Seconds;
        try
        {
            VeyloraConnectionGuard.MaxConnectionsPerIp = 2;
            VeyloraConnectionGuard.MaxConnectRatePer10Seconds = 3;
            var ep1 = new IPEndPoint(IPAddress.Parse("198.51.100.10"), 12345);
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            Assert.That(VeyloraConnectionGuard.TryAcquire(ep1, now, out var ip1, out _), Is.True);
            Assert.That(VeyloraConnectionGuard.TryAcquire(ep1, now, out _, out _), Is.True);
            Assert.That(VeyloraConnectionGuard.TryAcquire(ep1, now, out _, out _), Is.False); // active limit

            VeyloraConnectionGuard.Release(ip1);
            Assert.That(VeyloraConnectionGuard.TryAcquire(ep1, now, out _, out _), Is.True); // 3rd connect allowed
            Assert.That(VeyloraConnectionGuard.TryAcquire(ep1, now, out _, out _), Is.False); // rate limit -> blocked
            Assert.That(VeyloraConnectionGuard.IsBlocked("198.51.100.10", now.AddSeconds(10)), Is.True);
            Assert.That(VeyloraConnectionGuard.IsBlocked("198.51.100.10", now.AddMinutes(10)), Is.False);
        }
        finally
        {
            VeyloraConnectionGuard.MaxConnectionsPerIp = origMax;
            VeyloraConnectionGuard.MaxConnectRatePer10Seconds = origRate;
        }
    }
}
