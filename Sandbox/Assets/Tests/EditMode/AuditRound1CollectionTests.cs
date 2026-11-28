using System.IO;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// Round-1 audit regressions for the generated collection replayer (wire idx trust and the array copy path).
    /// SEC-002 — the delta index comes from the remote peer, so an out-of-range op must be rejected as malformed data
    /// instead of indexing/inserting/removing at a bogus slot. PERF-003 — a length-preserving array delta must be
    /// written into the live array (the old path rebuilt a List and copied it back for every delta).
    /// Deltas are hand-built here: [mask:u32][tag=0][ops:u16]{[op:u8][idx:u16][elem]} — a null reference element is
    /// one `true` byte, and the SEC-002 guard fires before the element is ever read.
    /// </summary>
    public sealed class AuditRound1CollectionTests
    {
        private const uint MaskScores = 1u;   // FastArrayTank field order: Scores (List<int>), Names (string[]), Flags (uint[])
        private const uint MaskNames = 2u;

        private NetworkServer _prevServer;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            _prevServer = UniNetEnvironment.Server;
            UniNetEnvironment.SetServer(null);   // IsServer == false → the client apply path runs
        }

        [TearDown]
        public void TearDown() => UniNetEnvironment.SetServer(_prevServer);

        private static FastArrayTank NewTank()
        {
            var go = new GameObject("audit-round1-coll");
            return go.AddComponent<FastArrayTank>();
        }

        private static byte[] Delta(uint mask, params byte[] opBytes)
        {
            var payload = new byte[4 + opBytes.Length];
            payload[0] = (byte)mask;
            payload[1] = (byte)(mask >> 8);
            payload[2] = (byte)(mask >> 16);
            payload[3] = (byte)(mask >> 24);
            for (int i = 0; i < opBytes.Length; i++) payload[4 + i] = opBytes[i];
            return payload;
        }

        // tag=0, ops=1, one op, one ushort idx, then the element payload
        private static byte[] OneOp(byte op, ushort idx, params byte[] element)
        {
            var bytes = new byte[1 + 2 + 1 + 2 + element.Length];
            bytes[0] = 0;   // tag 0 = delta
            bytes[1] = 1;   // ops = 1
            bytes[3] = op;
            bytes[4] = (byte)idx;
            bytes[5] = (byte)(idx >> 8);
            for (int i = 0; i < element.Length; i++) bytes[6 + i] = element[i];
            return bytes;
        }

        // ref struct readers cannot be captured by a lambda, so the assertion path is spelled out here
        private static bool ApplyDeltaThrows(UniNetReplicationHandler handler, object target, byte[] delta)
        {
            var reader = new MessageBufferReader(delta);
            try
            {
                handler.ApplyDelta(target, ref reader);
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        }

        [Test]
        public void 배열_델타의_범위밖_인덱스는_InvalidDataException으로_거부되고_컬렉션은_그대로다()
        {
            var tank = NewTank();
            try
            {
                tank.Names = new[] { "a", "b", "c" };
                var handler = UniNetTypeRegistry.Find(typeof(FastArrayTank));
                Assert.IsNotNull(handler, "픽스처 리플리케이션 핸들 등록(생성 코드)");

                // forged Set at idx 65535 against a 3-element array — the guard fires before the element is read,
                // so the trailing byte is deliberately garbage (the old code read the element first and then threw
                // an ArgumentOutOfRangeException out of List/array indexing)
                var forged = Delta(MaskNames, OneOp(0, 0xFFFF, 0xFF));
                Assert.IsTrue(ApplyDeltaThrows(handler, tank, forged), "범위밖 Set 은 InvalidDataException 으로 거부된다");

                Assert.AreEqual(3, tank.Names.Length, "거부된 델타는 배열 길이를 바꾸지 않는다");
                CollectionAssert.AreEqual(new[] { "a", "b", "c" }, tank.Names, "거부된 델타는 내용을 바꾸지 않는다");
            }
            finally
            {
                Object.DestroyImmediate(tank.gameObject);
            }
        }

        [Test]
        public void 배열_델타의_범위밖_RemoveAt과_List_Insert도_거부된다()
        {
            var tank = NewTank();
            try
            {
                tank.Names = new[] { "a" };
                tank.Scores = new System.Collections.Generic.List<int> { 5 };
                var handler = UniNetTypeRegistry.Find(typeof(FastArrayTank));

                var forgedRemove = Delta(MaskNames, OneOp(2, 7));   // RemoveAt(7) on a 1-element array
                Assert.IsTrue(ApplyDeltaThrows(handler, tank, forgedRemove), "범위밖 RemoveAt 은 거부된다");
                Assert.AreEqual(1, tank.Names.Length, "거부된 RemoveAt은 길이를 유지한다");

                // Insert may append (idx == count) but never skip a slot: idx 2 on a 1-element list is forged
                var forgedInsert = Delta(MaskScores, OneOp(1, 2, 0, 0, 0, 0));
                Assert.IsTrue(ApplyDeltaThrows(handler, tank, forgedInsert), "범위밖 Insert 는 거부된다");
                CollectionAssert.AreEqual(new[] { 5 }, tank.Scores, "거부된 Insert는 List를 바꾸지 않는다");

                // the append boundary stays legal: idx == count
                var legalAppend = Delta(MaskScores, OneOp(1, 1, 5, 0, 0, 0));
                var r3 = new MessageBufferReader(legalAppend);
                handler.ApplyDelta(tank, ref r3);
                CollectionAssert.AreEqual(new[] { 5, 5 }, tank.Scores, "idx == Count 삽입은 허용된다");
            }
            finally
            {
                Object.DestroyImmediate(tank.gameObject);
            }
        }

        [Test]
        public void 길이_불변_배열_델타는_살아있는_배열을_제자리에서_갱신한다()
        {
            var tank = NewTank();
            try
            {
                tank.Names = new[] { "a", "b", "c" };
                var live = tank.Names;
                var handler = UniNetTypeRegistry.Find(typeof(FastArrayTank));

                var setNull = Delta(MaskNames, OneOp(0, 1, 1));   // Set(1, null)
                var reader = new MessageBufferReader(setNull);
                handler.ApplyDelta(tank, ref reader);

                Assert.AreSame(live, tank.Names, "PERF-003 — 길이 불변 델타는 새 배열을 만들지 않는다");
                CollectionAssert.AreEqual(new[] { "a", null, "c" }, tank.Names, "제자리 갱신 내용");
            }
            finally
            {
                Object.DestroyImmediate(tank.gameObject);
            }
        }

        [Test]
        public void 길이를_바꾸는_배열_델타는_새_배열로_교체된다()
        {
            var tank = NewTank();
            try
            {
                tank.Names = new[] { "a", "c" };
                var live = tank.Names;
                var handler = UniNetTypeRegistry.Find(typeof(FastArrayTank));

                var insert = Delta(MaskNames, OneOp(1, 1, 1));   // Insert(1, null)
                var reader = new MessageBufferReader(insert);
                handler.ApplyDelta(tank, ref reader);

                Assert.AreNotSame(live, tank.Names, "길이가 바뀌면 새 배열로 교체된다");
                CollectionAssert.AreEqual(new[] { "a", null, "c" }, tank.Names, "삽입 결과");
                Assert.AreEqual(2, live.Length, "이전 배열은 변이되지 않는다");
            }
            finally
            {
                Object.DestroyImmediate(tank.gameObject);
            }
        }
    }
}
