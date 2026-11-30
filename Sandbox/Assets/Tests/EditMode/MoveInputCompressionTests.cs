using System;
using System.Collections.Generic;
using System.Reflection;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;

namespace UniNet.Tests
{
    /// <summary>
    /// F10 — stationary-input compression. The owner-side gate suppresses identical inputs up to the hold boundary,
    /// and the server reconstructs the skipped sequence numbers so the compressed and uncompressed streams simulate
    /// the same steps. The determinism test pins that contract: same input sequence → same state bytes and position.
    /// </summary>
    public sealed class MoveInputCompressionTests
    {
        private struct CIn
        {
            public sbyte Dx;
        }

        private struct CSt
        {
            public int Acc;
        }

        private const float Dt = 1f / 60f;
        private const float Speed = 5f;

        private bool _prevEnabled;
        private int _prevMaxHold;

        [SetUp]
        public void CaptureOptions()
        {
            _prevEnabled = UniNetMoveInputCompression.Options.Enabled;
            _prevMaxHold = UniNetMoveInputCompression.Options.MaxHoldTicks;
        }

        [TearDown]
        public void RestoreOptions()
        {
            UniNetMoveInputCompression.Options.Enabled = _prevEnabled;
            UniNetMoveInputCompression.Options.MaxHoldTicks = _prevMaxHold;
            // The malformed-input fault log is process-global and throttled to one per 5 s. A test that provokes it must
            // leave the window open for the legacy malformed test (fixture order is not guaranteed).
            typeof(UniNetEnvironment).GetField("_lastMalformedMoveInputLogTicks", BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, 0L);
        }

        private static void Step(ref CSt st, ref float x, ref float y, ref float z, in CIn i, float dt)
        {
            st.Acc += i.Dx;
            x += i.Dx * Speed * dt;
        }

        private static void WriteInput(ref MessageBufferWriter w, in CIn i) => w.WriteSByte(i.Dx);
        private static CIn ReadInput(ref MessageBufferReader r) => new CIn { Dx = r.ReadSByte() };
        private static void WriteState(ref MessageBufferWriter w, in CSt s) => w.WriteInt32(s.Acc);
        private static CSt ReadState(ref MessageBufferReader r) => new CSt { Acc = r.ReadInt32() };

        private static MoveSimulation<CIn, CSt> NewSim()
            => new(Step, WriteInput, ReadInput, WriteState, ReadState, 60f);

        private static byte[] Serialize(in CIn i)
        {
            var w = MessageBufferWriter.Create();
            WriteInput(ref w, in i);
            return w.ToArray();
        }

        private static CIn InputAt(uint seq) => new CIn { Dx = (sbyte)((seq / 10) % 2 == 0 ? 1 : -1) };

        private static int QueueCount(MoveSimulation<CIn, CSt> sim)
            => (int)typeof(MoveSimulation<CIn, CSt>).GetField("_qCount", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(sim);

        [Test]
        public void 게이트는_동일_입력을_경계까지_억제하고_변경_즉시_전송한다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var gate = new MoveInputSendGate();
            byte[] a = { 1, 2, 3 };
            byte[] b = { 1, 2, 4 };

            Assert.IsTrue(gate.ShouldSend(a, 8, out int count), "첫 입력은 전송");
            Assert.AreEqual(1, count, "첫 전송은 1스텝");
            for (int i = 0; i < 7; i++)
                Assert.IsFalse(gate.ShouldSend(a, 8, out count), $"동일 입력 {i + 2}스텝 — 억제");
            Assert.IsTrue(gate.ShouldSend(a, 8, out count), "8스텝 경계 — 하트비트");
            Assert.AreEqual(8, count, "하트비트는 8스텝을 대표");
            Assert.IsTrue(gate.ShouldSend(b, 8, out count), "변경된 입력은 즉시 전송");
            Assert.AreEqual(1, count, "변경 입력은 1스텝");
        }

        [Test]
        public void 게이트_리셋은_다음_입력을_즉시_전송한다()
        {
            var gate = new MoveInputSendGate();
            byte[] a = { 7 };
            Assert.IsTrue(gate.ShouldSend(a, 8, out _));
            Assert.IsFalse(gate.ShouldSend(a, 8, out _));
            gate.Reset();
            Assert.IsTrue(gate.ShouldSend(a, 8, out int count), "리셋 후 첫 입력은 전송");
            Assert.AreEqual(1, count, "리셋 후 카운트는 1");
        }

        [Test]
        public void 최대_유지_틱은_서버_큐_용량_8로_제한된다()
        {
            var options = new MoveInputCompressionOptions { MaxHoldTicks = 0 };
            Assert.AreEqual(1, options.MaxHoldTicks, "0은 1로 클램프");
            options.MaxHoldTicks = 99;
            Assert.AreEqual(UniNetMoveInputCompression.MaxSupportedHoldTicks, options.MaxHoldTicks, "상한은 서버 큐 용량");
            Assert.AreEqual(8, UniNetMoveInputCompression.MaxSupportedHoldTicks);
        }

        [Test]
        public void 압축과_비압축은_같은_입력_시퀀스에서_같은_상태를_만든다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            const int steps = 40;

            var compressedClient = NewSim();
            var compressedServer = NewSim();
            var csim = (INetworkMoveSimulation)compressedClient;
            var ssim = (INetworkMoveSimulation)compressedServer;
            var gate = new MoveInputSendGate();
            float cx = 0f, cy = 0f, cz = 0f, sx = 0f, sy = 0f, sz = 0f;

            for (uint seq = 1; seq <= steps; seq++)
            {
                CIn input = InputAt(seq);
                compressedClient.SetInput(input);
                byte[] payload = csim.PredictStep(seq, ref cx, ref cy, ref cz);
                if (gate.ShouldSend(payload, UniNetMoveInputCompression.Options.MaxHoldTicks, out int holdCount))
                    ssim.AdoptInput(seq, payload, holdCount);
                ssim.TickServer(ref sx, ref sy, ref sz);

                Assert.AreEqual(cx, sx, 1e-4f, $"seq {seq} — 압축 스트림 서버 x");
                Assert.AreEqual(cy, sy, 1e-4f, $"seq {seq} — 압축 스트림 서버 y");
                Assert.AreEqual(cz, sz, 1e-4f, $"seq {seq} — 압축 스트림 서버 z");
            }

            var plainClient = NewSim();
            var plainServer = NewSim();
            var pcsim = (INetworkMoveSimulation)plainClient;
            var pssim = (INetworkMoveSimulation)plainServer;
            float px = 0f, py = 0f, pz = 0f, qx = 0f, qy = 0f, qz = 0f;
            for (uint seq = 1; seq <= steps; seq++)
            {
                plainClient.SetInput(InputAt(seq));
                byte[] payload = pcsim.PredictStep(seq, ref px, ref py, ref pz);
                pssim.AdoptInput(seq, payload);
                pssim.TickServer(ref qx, ref qy, ref qz);
            }

            Assert.AreEqual(px, cx, 1e-4f, "최종 x 동일");
            Assert.AreEqual(py, cy, 1e-4f, "최종 y 동일");
            Assert.AreEqual(pz, cz, 1e-4f, "최종 z 동일");
            Assert.AreEqual(BitConverter.ToString(pcsim.WriteState()), BitConverter.ToString(csim.WriteState()), "최종 상태 해시 동일");
            Assert.AreEqual(BitConverter.ToString(pssim.WriteState()), BitConverter.ToString(ssim.WriteState()), "서버 상태 해시 동일");
        }

        [Test]
        public void 빠른_도착은_건너뛴_시퀀스를_재구성해_순서대로_채택한다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var client = NewSim();
            var server = NewSim();
            var csim = (INetworkMoveSimulation)client;
            var ssim = (INetworkMoveSimulation)server;
            float cx = 0f, cy = 0f, cz = 0f, sx = 0f, sy = 0f, sz = 0f;

            client.SetInput(new CIn { Dx = 1 });
            byte[] first = csim.PredictStep(1, ref cx, ref cy, ref cz);
            ssim.AdoptInput(1, first);
            ssim.TickServer(ref sx, ref sy, ref sz);   // ack 1, server is ready to hold

            byte[] last = first;
            for (uint seq = 2; seq <= 9; seq++)
                last = csim.PredictStep(seq, ref cx, ref cy, ref cz);   // identical input, predicted but not sent

            ssim.AdoptInput(9, last, 8);   // boundary heartbeat arrives before any hold tick
            Assert.AreEqual(8, QueueCount(server), "seq 2..9 재구성");
            for (int i = 0; i < 8; i++)
                ssim.TickServer(ref sx, ref sy, ref sz);

            Assert.AreEqual(9u, ssim.LastAdoptedSeq, "마지막 시퀀스까지 채택");
            Assert.AreEqual(cx, sx, 1e-4f, "재구성 후 클라이언트 x와 동일");
            Assert.AreEqual(cy, sy, 1e-4f, "재구성 후 클라이언트 y와 동일");
            Assert.AreEqual(cz, sz, 1e-4f, "재구성 후 클라이언트 z와 동일");
        }

        [Test]
        public void 서버가_이미_더_시뮬레이션했으면_카운트는_즉시_채택되고_큐는_비어_있다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var client = NewSim();
            var server = NewSim();
            var csim = (INetworkMoveSimulation)client;
            var ssim = (INetworkMoveSimulation)server;
            float cx = 0f, cy = 0f, cz = 0f, sx = 0f, sy = 0f, sz = 0f;

            client.SetInput(new CIn { Dx = 1 });
            byte[] first = csim.PredictStep(1, ref cx, ref cy, ref cz);
            ssim.AdoptInput(1, first);
            ssim.TickServer(ref sx, ref sy, ref sz);
            for (int i = 0; i < 10; i++)
                ssim.TickServer(ref sx, ref sy, ref sz);   // hold-last already simulated 10 steps

            byte[] last = first;
            for (uint seq = 2; seq <= 9; seq++)
                last = csim.PredictStep(seq, ref cx, ref cy, ref cz);

            ssim.AdoptInput(9, last, 8);   // owed = 8 - 10 < 0 — nothing to reconstruct
            Assert.AreEqual(9u, ssim.LastAdoptedSeq, "이미 지난 스텝 — 즉시 ack");
            Assert.AreEqual(0, QueueCount(server), "재구성할 스텝 없음");
            ssim.TickServer(ref sx, ref sy, ref sz);
            Assert.AreEqual(9u, ssim.LastAdoptedSeq, "ack 단조 유지");
        }

        [Test]
        public void 옵션이_꺼져_있으면_유지_카운트를_무시하고_한_번만_채택한다()
        {
            UniNetMoveInputCompression.Options.Enabled = false;
            var server = NewSim();
            var ssim = (INetworkMoveSimulation)server;
            float x = 0f, y = 0f, z = 0f;

            ssim.AdoptInput(5, Serialize(new CIn { Dx = 1 }), 8);
            Assert.AreEqual(1, QueueCount(server), "off — 레거시 1회 채택");
            ssim.TickServer(ref x, ref y, ref z);
            Assert.AreEqual(5u, ssim.LastAdoptedSeq, "off — 시퀀스 그대로");
        }

        [Test]
        public void 압축_경로의_잘못된_페이로드는_예외_없이_버려진다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var server = NewSim();
            var ssim = (INetworkMoveSimulation)server;
            float x = 0f, y = 0f, z = 0f;

            Assert.DoesNotThrow(() => ssim.AdoptInput(3, Array.Empty<byte>(), 8), "잘린 압축 페이로드");
            Assert.AreEqual(0, QueueCount(server), "파싱 실패 — 큐 불변");
            Assert.AreEqual(0u, ssim.LastAdoptedSeq, "파싱 실패 — ack 불변");
            ssim.AdoptInput(3, Serialize(new CIn { Dx = 1 }));
            ssim.TickServer(ref x, ref y, ref z);
            Assert.AreEqual(3u, ssim.LastAdoptedSeq, "다음 정상 입력은 계속된다");
        }

        // ── F10 N-1 — 입력 도착 패턴: count-1 두 개가 한 틱에 ───────────────────────

        [Test]
        public void 한_틱에_바뀐_입력_두_개가_도착해도_둘_다_시뮬레이션된다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var client = NewSim();
            var fast = NewSim();
            var slow = NewSim();
            var csim = (INetworkMoveSimulation)client;
            var fs = (INetworkMoveSimulation)fast;
            var ss = (INetworkMoveSimulation)slow;
            float cx = 0f, cy = 0f, cz = 0f, fx = 0f, fy = 0f, fz = 0f, sx = 0f, sy = 0f, sz = 0f;

            client.SetInput(new CIn { Dx = 1 });
            byte[] p1 = csim.PredictStep(1, ref cx, ref cy, ref cz);
            fs.AdoptInput(1, p1, 1);
            ss.AdoptInput(1, p1);
            fs.TickServer(ref fx, ref fy, ref fz);
            ss.TickServer(ref sx, ref sy, ref sz);
            fs.TickServer(ref fx, ref fy, ref fz);   // 빈 큐 — 서버가 hold-last 로 1스텝 먼저 시뮬레이션(_holdSteps=1)
            ss.TickServer(ref sx, ref sy, ref sz);

            client.SetInput(new CIn { Dx = -1 });
            byte[] p2 = csim.PredictStep(2, ref cx, ref cy, ref cz);
            byte[] p3 = csim.PredictStep(3, ref cx, ref cy, ref cz);
            fs.AdoptInput(2, p2, 1);
            fs.AdoptInput(3, p3, 1);
            ss.AdoptInput(2, p2);
            ss.AdoptInput(3, p3);

            Assert.AreEqual(2, QueueCount(fast), "count-1 두 개 모두 적재 — 첫 입력이 삼켜지지 않는다");
            for (int i = 1; i <= 2; i++)
            {
                fs.TickServer(ref fx, ref fy, ref fz);
                ss.TickServer(ref sx, ref sy, ref sz);
                Assert.AreEqual(ss.LastAdoptedSeq, fs.LastAdoptedSeq, $"틱 {i} — ack 동일");
                Assert.AreEqual(BitConverter.ToString(ss.WriteState()), BitConverter.ToString(fs.WriteState()), $"틱 {i} — 상태 동일");
                Assert.AreEqual(sx, fx, 1e-5f, $"틱 {i} — 위치 동일");
            }
            Assert.AreEqual(3u, fs.LastAdoptedSeq, "마지막 스텝까지 ack");
        }

        // ── F10 N-3 — 결정성: 버스트 하트비트도 모든 스텝을 재구성한다 ──────────────

        [Test]
        public void 한_틱_버스트_하트비트는_모든_스텝을_재구성해_같은_상태를_만든다()
        {
            UniNetMoveInputCompression.Options.Enabled = true;
            var client = NewSim();
            var fast = NewSim();
            var slow = NewSim();
            var csim = (INetworkMoveSimulation)client;
            var fs = (INetworkMoveSimulation)fast;
            var ss = (INetworkMoveSimulation)slow;
            float cx = 0f, cy = 0f, cz = 0f, fx = 0f, fy = 0f, fz = 0f, sx = 0f, sy = 0f, sz = 0f;

            // 서버가 한 틱도 못 돈 사이(프레임 히치) 클라가 4스텝을 예측하고 count=4 하트비트 하나로 보냈다
            client.SetInput(new CIn { Dx = 1 });
            byte[] p1 = csim.PredictStep(1, ref cx, ref cy, ref cz);
            byte[] p2 = csim.PredictStep(2, ref cx, ref cy, ref cz);
            byte[] p3 = csim.PredictStep(3, ref cx, ref cy, ref cz);
            byte[] p4 = csim.PredictStep(4, ref cx, ref cy, ref cz);
            fs.AdoptInput(1, p1, 1);
            fs.AdoptInput(4, p4, 4);
            ss.AdoptInput(1, p1);
            ss.AdoptInput(2, p2);
            ss.AdoptInput(3, p3);
            ss.AdoptInput(4, p4);

            Assert.AreEqual(4, QueueCount(fast), "1 + 재구성된 2..4 — 재구성이 없으면 2(seq 1, 4)가 된다");
            for (int i = 1; i <= 4; i++)
            {
                fs.TickServer(ref fx, ref fy, ref fz);
                ss.TickServer(ref sx, ref sy, ref sz);
                Assert.AreEqual(ss.LastAdoptedSeq, fs.LastAdoptedSeq, $"틱 {i} — 같은 시퀀스를 ack");
                Assert.AreEqual(BitConverter.ToString(ss.WriteState()), BitConverter.ToString(fs.WriteState()), $"틱 {i} — 상태 동일");
                Assert.AreEqual(sx, fx, 1e-5f, $"틱 {i} — 위치 동일");
            }
            Assert.AreEqual(4u, fs.LastAdoptedSeq, "4스텝 모두 시뮬레이션");
        }
    }
}
