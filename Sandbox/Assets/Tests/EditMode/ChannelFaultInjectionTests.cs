using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DRPC;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    /// <summary>
    /// Network-fault simulation (audit contract: 네트워크 장애 시뮬레이션) — loss / duplication / reordering / delay are
    /// injected through the seam UniNet already has (IUniNetSystemChannel) plus the client's IUniNetClientSender slot,
    /// so no shipped DLL is touched. Every policy is counter-based (never time-based), so a red run reproduces exactly.
    ///
    /// The assertions stay on properties the framework actually promises under a faulty network — never on optimistic
    /// "everything converges by itself":
    ///   · a LOST resume request must not wedge the retry path nor consume the grace session (REC-001);
    ///   · a DUPLICATED ownership/destroy notice must be inert (idempotent);
    ///   · REORDERED/DROPPED deltas leave the last-applied value (the documented last-write-wins receive contract) and
    ///     the authoritative redelivery converges — a stale copy can never corrupt the component afterwards.
    /// Deliveries are replayed through the PRODUCTION receive handlers (generated client hub wires 2/4 + the registered
    /// single-Replicate entry), not through a re-implementation of them.
    /// </summary>
    public sealed class ChannelFaultInjectionTests
    {
        private readonly List<GameObject> _created = new();
        private NetworkServer _prevServer;
        private NetworkClient _prevClient;
        private IUniNetClientSender _prevSender;
        private Action<Exception> _prevLogFault;

        [SetUp]
        public void SetUp()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            Assembly.Load("UniNet.Tests.Fixtures")
                .GetType("UniNet.Generated.__UniNetRegistration")
                ?.GetMethod("Register")?.Invoke(null, null);   // CS0436 소스 우선 바인딩 — CollectionRpcBoundaryTests 선례

            _prevServer = UniNetEnvironment.Server;
            _prevClient = UniNetEnvironment.Client;
            _prevSender = UniNetEnvironment.ClientSender;
            _prevLogFault = UniNetEnvironment.LogFault;
            UniNetEnvironment.LogFault = static _ => { };
        }

        [TearDown]
        public void TearDown()
        {
            UniNetEnvironment.PumpMain();
            UniNetEnvironment.LogFault = _prevLogFault;
            UniNetEnvironment.SetClientSender(_prevSender);
            UniNetEnvironment.SetClient(_prevClient);
            UniNetEnvironment.SetServer(_prevServer);
            foreach (var go in _created)
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            _created.Clear();
        }

        // ── fault policy (deterministic, counter based) ─────────────────────────────────────

        /// <summary>Deterministic fault knobs. No timers: a policy is a pure function of the message counter.</summary>
        internal sealed class FaultPolicy
        {
            /// <summary>n번째 메시지마다 전달하지 않는다 (0 = 손실 없음).</summary>
            internal int DropEvery;

            /// <summary>n번째 메시지마다 2회 전달한다 (0 = 중복 없음).</summary>
            internal int DuplicateEvery;

            /// <summary>연속 2건의 도착 순서를 맞바꾼다 (홀수로 남은 마지막 1건은 Flush 시점에 전달).</summary>
            internal bool ReversePair;

            /// <summary>즉시 전달하지 않고 Flush 시점에 도착 순서대로 일괄 전달한다 (지연).</summary>
            internal bool HoldThenFlush;

            private int _seq;

            internal int Next() => ++_seq;

            /// <summary>기준선 리셋 시 위상(홀/짝, n번째)을 되돌린다 — 준비 단계 송신 수가 이후 장애 위상을 바꾸지 않게.</summary>
            internal void ResetForBaseline() => _seq = 0;
        }

        internal enum FaultedWire { OwnerUpdate, Destroy, Replicate }

        internal readonly struct FaultedMessage
        {
            internal readonly FaultedWire Wire;
            internal readonly ulong NetId;
            internal readonly int MethodId;
            internal readonly byte[] Payload;   // 운영 수신 핸들러에 그대로 넣는 와이어 바이트

            internal FaultedMessage(FaultedWire wire, ulong netId, int methodId, byte[] payload)
            {
                Wire = wire;
                NetId = netId;
                MethodId = methodId;
                Payload = payload;
            }
        }

        /// <summary>
        /// Test channel that does NOT send — it captures the wire bytes and applies the fault policy to their delivery.
        /// The test then replays the delivered set through the production receive path, so the fault sits exactly at the
        /// wire boundary it would sit at in a real faulty network.
        /// </summary>
        internal sealed class FaultInjectingChannel : RecordingChannel, IUniNetSystemChannel
        {
            private readonly FaultPolicy _policy;
            internal readonly List<FaultedMessage> Delivered = new();
            internal readonly List<FaultedMessage> Backlog = new();     // HoldThenFlush 대기분
            internal readonly List<FaultedMessage> Discarded = new();   // DropEvery 로 폐기된 분
            private FaultedMessage? _pendingPair;                        // ReversePair 짝 대기

            internal FaultInjectingChannel(FaultPolicy policy) => _policy = policy;

            // RecordingChannel 의 해당 멤버들은 virtual 이 아니므로 명시적 인터페이스 재구현으로 장애를 끼워 넣는다.
            // 기본 구현은 기록만 하므로 여기서 부르지 않는다 — 기록은 "전달된 집합" 기준이어야 모호하지 않다.
            void IUniNetSystemChannel.SendOwnerUpdate(ulong netId, long ownerConnId)
            {
                var w = MessageBufferWriter.Create();
                w.WriteUInt64(netId);
                w.WriteInt64(ownerConnId);
                byte[] payload = w.ToArray();
                w.Dispose();
                Offer(new FaultedMessage(FaultedWire.OwnerUpdate, netId, UniNetWireIds.OwnerUpdate, payload));
            }

            void IUniNetSystemChannel.SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)
            {
                if (payload == null || payload.Length == 0) return;   // RecordingChannel 과 동일한 규약
                Offer(Replicate(netId, subId, methodId, payload));
            }

            void IUniNetSystemChannel.SendReplicateBatch(byte[] blob, RpcDeliveryMode mode)
            {
                var r = new MessageBufferReader(blob);
                int count = r.ReadUInt16();
                for (int i = 0; i < count; i++)
                {
                    ulong netId = r.ReadUInt64();
                    byte subId = r.ReadByte();
                    int methodId = r.ReadInt32();
                    int len = r.ReadInt32();
                    byte[] payload = len > 0 ? r.ReadBytes(len).ToArray() : Array.Empty<byte>();
                    if (payload.Length == 0) continue;
                    // 배치 엔트리를 단일 Replicate 와 동일한 봉투로 정규화 — 재생 경로가 하나로 유지된다.
                    Offer(Replicate(netId, subId, methodId, payload));
                }
            }

            public override void SendDestroy(ulong netId)
            {
                var w = MessageBufferWriter.Create();
                w.WriteUInt64(netId);
                byte[] payload = w.ToArray();
                w.Dispose();
                Offer(new FaultedMessage(FaultedWire.Destroy, netId, UniNetWireIds.Destroy, payload));
            }

            private static FaultedMessage Replicate(ulong netId, byte subId, int methodId, byte[] payload)
            {
                var w = MessageBufferWriter.Create();
                w.WriteUInt64(netId);
                w.WriteByte(subId);
                w.WriteBytes(payload);
                byte[] envelope = w.ToArray();
                w.Dispose();
                return new FaultedMessage(FaultedWire.Replicate, netId, methodId, envelope);
            }

            private void Offer(FaultedMessage m)
            {
                int seq = _policy.Next();
                if (_policy.DropEvery > 0 && seq % _policy.DropEvery == 0)
                {
                    Discarded.Add(m);
                    return;
                }
                int copies = _policy.DuplicateEvery > 0 && seq % _policy.DuplicateEvery == 0 ? 2 : 1;
                for (int c = 0; c < copies; c++) Stage(m);
            }

            private void Stage(FaultedMessage m)
            {
                if (_policy.ReversePair)
                {
                    if (_pendingPair == null) { _pendingPair = m; return; }   // 다음 1건을 기다렸다가 뒤집어 내보낸다
                    var first = _pendingPair.Value;
                    _pendingPair = null;
                    Emit(m);
                    Emit(first);
                    return;
                }
                Emit(m);
            }

            private void Emit(FaultedMessage m)
            {
                if (_policy.HoldThenFlush) Backlog.Add(m);
                else Delivered.Add(m);
            }

            /// <summary>HoldThenFlush 해제 — 시간이 아니라 호출 시점에 도착 순서대로 일괄 전달한다.</summary>
            internal void FlushHeld()
            {
                foreach (var m in Backlog) Delivered.Add(m);
                Backlog.Clear();
                if (_pendingPair != null)
                {
                    Delivered.Add(_pendingPair.Value);   // ReversePair 로 홀수 남은 마지막 1건
                    _pendingPair = null;
                }
            }

            /// <summary>기준선 리셋 — 준비 단계의 초기 상태 송신을 장애 대상에서 제외한다.</summary>
            internal void ResetBaseline()
            {
                Delivered.Clear();
                Backlog.Clear();
                Discarded.Clear();
                _policy.ResetForBaseline();   // 준비 단계 송신 수가 이후 패리티/드롭 위상을 바꾸지 않게 한다
                _pendingPair = null;           // 홀수로 남은 ReversePair 짝도 측정 창에 끌고 들어오지 않는다
            }

            /// <summary>전달된 집합을 운영 수신 경로로 재생한다 (wire 2/4 = 생성 클라이언트 허브, Replicate = 등록 테이블).</summary>
            internal void Replay()
            {
                foreach (var m in Delivered)
                {
                    switch (m.Wire)
                    {
                        case FaultedWire.OwnerUpdate:
                            InvokeClientWire("__OwnerUpdate_Requested", m.Payload, "wire 2");
                            break;
                        case FaultedWire.Destroy:
                            InvokeClientWire("__Destroy_Requested", m.Payload, "wire 4");
                            break;
                        case FaultedWire.Replicate:
                            UniNetDispatch.ClientHandlers()[m.MethodId].Handler(0, m.Payload).GetAwaiter().GetResult();
                            break;
                    }
                }
                UniNetEnvironment.PumpMain();   // 적용은 생성 수신기가 메인 큐에 넣은 뒤 실행된다
            }
        }

        /// <summary>Deterministic client→server loss — drops the n-th send before it reaches the server.</summary>
        private sealed class LossySender : IUniNetClientSender
        {
            internal readonly List<(int MethodId, byte[] Payload)> Attempts = new();
            internal readonly List<(int MethodId, byte[] Payload)> Delivered = new();
            private readonly int _dropEvery;
            private int _seq;

            internal LossySender(int dropEvery) => _dropEvery = dropEvery;

            public void UniNetSend(int methodId, byte[] payload, RpcDeliveryMode mode)
            {
                Attempts.Add((methodId, payload));
                int seq = ++_seq;
                if (_dropEvery > 0 && seq % _dropEvery == 0) return;   // 손실 — 서버에 도달하지 않는다
                Delivered.Add((methodId, payload));
            }
        }

        // ── harness ─────────────────────────────────────────────────────────────────────────

        private static Type FindHubType(string hubName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type hub = null;
                try
                {
                    foreach (var t in asm.GetTypes())
                        if (t.Name == hubName) { hub = t; break; }
                }
                catch (ReflectionTypeLoadException) { continue; }   // skip assemblies we cannot fully load (Unity dynamic)
                if (hub != null) return hub;
            }
            return null;
        }

        private static void InvokeClientWire(string name, byte[] payload, string what)
        {
            var hub = FindHubType("UniNetClientHub");
            Assert.IsNotNull(hub, "생성 UniNetClientHub 미발견 — 생성기 출력 확인 필요");
            var m = hub.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(m, $"생성 UniNetClientHub.{name} 미발견 — 생성기 출력 확인 필요");
            var task = (Task<byte[]>)m.Invoke(null, new object[] { payload });
            Assert.IsTrue(task.IsCompleted, $"{what} — 수신기는 동기 완료");
            Assert.AreEqual(0, task.Result.Length, $"{what} — 빈 응답");
        }

        /// <summary>Drives the GENERATED server wire-10 handler with the bytes the client actually produced.</summary>
        private static void InvokeServerResume(long senderConnId, byte[] payload, string what)
        {
            var hub = FindHubType("UniNetServerHub");
            Assert.IsNotNull(hub, "생성 UniNetServerHub 미발견 — 생성기 출력 확인 필요");
            var m = hub.GetMethod("__ResumeRequest_Requested", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(m, "생성 UniNetServerHub.__ResumeRequest_Requested 미발견 — 생성기 출력 확인 필요");
            var task = (Task<byte[]>)m.Invoke(null, new object[] { senderConnId, payload });
            Assert.IsTrue(task.IsCompleted, $"{what} — 핸들러는 동기 완료");
            Assert.AreEqual(0, task.Result.Length, $"{what} — 빈 응답");
        }

        private static RecordingChannel AttachApproved(NetworkServer server)
        {
            var ch = new RecordingChannel();
            server.AttachConnection(ch);
            server.OnClientVersionDeclared(ch.UniNetConnId, server.ExpectedProtocolVersion ?? "");   // CON-001 — fake channels must declare too
            UniNetEnvironment.PumpMain();
            return ch;
        }

        /// <summary>Score field of a single-Replicate delta: 봉투 [netId:8][subId:1][mask:4][score:4].</summary>
        private static int ScoreOf(byte[] envelope)
        {
            Assert.Greater(envelope.Length, 16, "단일 Replicate 봉투 길이 — [netId:8][subId:1][mask:4][score:4]");
            return BitConverter.ToInt32(envelope, 13);
        }

        /// <summary>운영 단일-Replicate 수신 경로로 델타 1건을 적용한다 (재전송/권위값 재배달).</summary>
        private static void ApplySingleReplicate(int methodId, byte[] envelope)
        {
            UniNetDispatch.ClientHandlers()[methodId].Handler(0, envelope).GetAwaiter().GetResult();
            UniNetEnvironment.PumpMain();
        }

        /// <summary>서버 측 scene 오브젝트 + 같은 netId 의 클라이언트 트윈 — 실제 송신/수신 경로를 그대로 쓴다.</summary>
        private (SpawnablePlayer serverTwin, SpawnablePlayer clientTwin, int replicateMethodId, NetworkClient client) StartReplicationTwin(
            NetworkServer server, string name)
        {
            var serverTwin = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, name);
            _created.Add(serverTwin.gameObject);
            UniNetEnvironment.PumpMain();

            var client = new NetworkClient();
            UniNetEnvironment.SetClient(client);
            var go = new GameObject(name + "-client");
            _created.Add(go);
            var clientTwin = go.AddComponent<SpawnablePlayer>();
            typeof(NetworkBehaviour).GetField("_sceneNetId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(clientTwin, serverTwin.NetId);   // 같은 scene netId — OwnerBaselineTests 선례
            client.Register(serverTwin.NetId, new object[] { clientTwin });

            int methodId = Fnv1a.MethodId("UniNet.Tests.SpawnablePlayer.__Replicate");
            Assert.IsTrue(UniNetDispatch.ClientHandlers().ContainsKey(methodId),
                "준비 — SpawnablePlayer 복제 수신기가 클라이언트 테이블에 등록됨");
            Assert.AreEqual(1, clientTwin.Score, "준비 — 클라 기본값");
            return (serverTwin, clientTwin, methodId, client);
        }

        // ── 1. loss — a dropped ResumeRequest must not wedge the retry path ──────────────────

        [Test]
        public void 손실된_재개_요청은_재시도_경로를_교착시키지_않는다()
        {
            var server = new NetworkServer { SessionGraceSeconds = 30 };
            UniNetEnvironment.SetServer(server);
            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "fault-resume");
            _created.Add(player.gameObject);
            var chA = AttachApproved(server);
            string token = server.SnapshotConnections()[0].SessionToken;
            long victimOwner = server.GetOwner(player.NetId);
            Assert.AreEqual(chA.UniNetConnId, victimOwner, "준비 — 피해자가 소유자");

            server.DetachConnection(chA);
            UniNetEnvironment.PumpMain();
            Assert.AreEqual(victimOwner, server.GetOwner(player.NetId), "준비 — 유예 세션 보존 (ADR-0034)");

            var chB = AttachApproved(server);

            // 클라: SessionNotFound 로 재시도 창을 무장하고, 첫 재전송을 '손실'시킨다.
            var client = new NetworkClient { SessionToken = token };
            UniNetEnvironment.SetClient(client);
            var sender = new LossySender(dropEvery: 1);
            UniNetEnvironment.SetClientSender(sender);

            client.ApplyResumeResult(false, (byte)GraceResumeResult.SessionNotFound, 30000.0);
            client.TickResumeRetry();

            Assert.AreEqual(1, sender.Attempts.Count, "재시도 경로가 실제로 wire 10 을 보냈다");
            Assert.AreEqual(UniNetWireIds.ResumeRequest, sender.Attempts[0].MethodId, "wire 10 재전송");
            Assert.AreEqual(0, sender.Delivered.Count, "주입된 손실 — 요청이 서버에 도달하지 않았다");
            Assert.AreEqual(GraceResumeResult.SessionNotFound, client.LastResumeResult, "손실 — 종결 결과 없음 (창 유지)");
            Assert.AreEqual(victimOwner, server.GetOwner(player.NetId), "손실된 요청 — 서버 상태 교착/오염 없음");
            Assert.AreEqual(1, server.SnapshotConnections().Count, "손실 — 연결/세션 생존");

            // 재전송(손실되지 않은 동일 바이트) — 손실이 세션을 소진하지 않았으므로 재개가 성립한다.
            InvokeServerResume(chB.UniNetConnId, sender.Attempts[0].Payload, "재전송된 재개 요청");
            UniNetEnvironment.PumpMain();
            Assert.AreEqual(chB.UniNetConnId, server.GetOwner(player.NetId),
                "재전송 성공 — 손실이 유예 세션을 소진하지 않았다 (교착 없음)");

            client.ApplyResumeResult(true, (byte)GraceResumeResult.Reattached, 0.0);   // 서버가 보낼 wire 14
            Assert.AreEqual(GraceResumeResult.Reattached, client.LastResumeResult, "종결 결과 적용");
            client.TickResumeRetry();
            Assert.AreEqual(1, sender.Attempts.Count, "종결 결과 수신 후 재시도 중지 — 무한 재전송 없음");
        }

        // ── 2. duplication — ownership/destroy notices are idempotent ──────────────────────

        [Test]
        public void 중복된_소유권과_파괴_통보는_멱등이다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var ch = new FaultInjectingChannel(new FaultPolicy { DuplicateEvery = 1 });   // 모든 메시지 2회 전달
            long connId = server.AttachConnection(ch);
            server.OnClientVersionDeclared(connId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            var player = ReplicationTestSupport.RegisterScene<SpawnablePlayer>(server, "fault-dup");
            _created.Add(player.gameObject);
            UniNetEnvironment.PumpMain();

            var client = new NetworkClient();
            UniNetEnvironment.SetClient(client);
            var go = new GameObject("fault-dup-client");
            _created.Add(go);
            var twin = go.AddComponent<SpawnablePlayer>();
            typeof(NetworkBehaviour).GetField("_sceneNetId", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(twin, player.NetId);
            client.Register(player.NetId, new object[] { twin });
            client.ApplyOwner(player.NetId, -12345);   // 기저선 — 첫 배정은 이벤트 없음 (NetworkClient 계약), 전달값과 겹치지 않는 값

            Assert.IsTrue(server.SetOwner(player.NetId, connId), "준비 — 소유권 통보 송신 (ADR-0030)");

            int owners = ch.Delivered.Count(m => m.Wire == FaultedWire.OwnerUpdate);
            Assert.GreaterOrEqual(owners, 2, "중복 주입 — 소유권 통보가 2회 이상 전달된다");
            Assert.AreEqual(0, owners % 2, "중복 주입 — 소유권 통보는 짝수 배수");
            Assert.IsNotNull(client.Get(player.NetId), "재생 전 — 클라 트윈 등록 상태");

            // 중복 통보의 계약 (NetworkClient 소스로 재확인):
            //   · ApplyOwner 는 첫 배정도 반복도 무음이다 — 첫 배정은 '기저선'이고, 같은 값의 재통보는 변화가 아니다.
            //   · OwnershipChanged 는 '서로 다른 값'당 정확 1회만 올라간다 (prev 가 존재하고 prev != 새 값일 때).
            //   · Unregister(파괴)는 상태 정리다 — 오브젝트 등록과 소유자 캐시를 함께 지우고(OWN-003) 이벤트를 올리지 않는다.
            // 그래서 이 픽스처는 두 단계로 재생한다: 소유권만 먼저(중복 → 1회 이벤트, 권위 값 유지), 그 뒤 파괴(권위 값 0).
            int ownershipEvents = 0;
            client.OwnershipChanged += (_, __, ___) => ownershipEvents++;

            // ── 1단계: 소유권 통보 2건(원본 1 + 중복 1)만 재생 ────────────────────────────────
            ch.Replay();

            Assert.AreEqual(connId, client.GetOwner(player.NetId), "소유권 적용 — 중복이어도 동일 값");
            int distinctOwnerValues = ch.Delivered
                .Where(m => m.Wire == FaultedWire.OwnerUpdate)
                .Select(m => BitConverter.ToInt64(m.Payload, 8))
                .Distinct()
                .Count();
            Assert.AreEqual(1, distinctOwnerValues, "준비 — 전달된 소유자 값은 하나 (중복은 같은 값)");
            Assert.AreEqual(distinctOwnerValues, ownershipEvents,
                $"중복 소유권 통보 — 서로 다른 값 {distinctOwnerValues}개에 이벤트 정확히 {distinctOwnerValues}회 (중복은 무해)");
            Assert.LessOrEqual(ownershipEvents, owners / 2, "이벤트 수가 전달 건수를 따라가지 않는다 — 중복은 멱등");
            Assert.AreEqual(0, client.FaultedPayloadCount, "중복 통보는 파싱 고장이 아니다");

            // 같은 집합을 한 번 더 재생 — 중복의 중복도 상태를 바꾸지 않는다 (멱등).
            ch.Replay();
            Assert.AreEqual(connId, client.GetOwner(player.NetId), "2차 재생 — 소유권 불변");
            Assert.AreEqual(distinctOwnerValues, ownershipEvents, "2차 재생 — 추가 소유권 이벤트 없음");

            // ── 2단계: 파괴 통보 (소유권 통보 뒤에 도착하는 실제 순서) ──────────────────────────
            Assert.IsTrue(server.DestroyObject(player.NetId), "준비 — 파괴 통보 송신");
            int destroys = ch.Delivered.Count(m => m.Wire == FaultedWire.Destroy);
            Assert.AreEqual(2, destroys, "중복 주입 — 파괴 통보는 원본 1 + 중복 1");

            // 전체 집합 재생(소유권 2 + 파괴 2). 파괴는 소유자 캐시까지 지우고 이벤트를 올리지 않으므로(OWN-003),
            // 재생 후 권위 상태는 "오브젝트 없음 + 소유자 0" 이다 — 파괴 뒤에 GetOwner 가 connId 를 계속 보고하는 것이
            // 오히려 계약 위반이다.
            ch.Replay();
            Assert.IsNull(client.Get(player.NetId), "파괴 적용 — 오브젝트 해제");
            Assert.AreEqual(0, client.GetOwner(player.NetId), "파괴 적용 — 소유자 캐시도 해제 (OWN-003)");
            Assert.AreEqual(distinctOwnerValues, ownershipEvents, "파괴 통보 — 추가 소유권 이벤트 없음 (Unregister 는 이벤트를 올리지 않는다)");
            Assert.AreEqual(0, client.FaultedPayloadCount, "중복 통보는 파싱 고장이 아니다 (파괴 단계)");

            // 중복의 중복 — 같은 집합 재생은 상태도 카운터도 바꾸지 않는다 (멱등).
            ch.Replay();
            Assert.IsNull(client.Get(player.NetId), "2차 재생 — 이미 해제된 오브젝트 (이중 파괴 무해)");
            Assert.AreEqual(0, client.GetOwner(player.NetId), "2차 재생 — 소유자 없음 유지");
            Assert.AreEqual(distinctOwnerValues, ownershipEvents, "2차 재생 — 추가 소유권 이벤트 없음");
            Assert.AreEqual(0, client.FaultedPayloadCount, "2차 재생 — 고장 카운터 불변");
        }

        // ── 3. reordering — last-write-wins, then the authoritative value converges ────────

        [Test]
        public void 재정렬된_델타_뒤의_권위값_재전달은_수렴한다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var ch = new FaultInjectingChannel(new FaultPolicy { ReversePair = true });
            long connId = server.AttachConnection(ch);
            server.OnClientVersionDeclared(connId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            var (serverTwin, clientTwin, methodId, client) = StartReplicationTwin(server, "fault-reorder");
            server.TickReplication(server.SnapshotObjects(), 0.9);   // 초기 baseline 을 확정적으로 내보낸다 (델타 없음)
            UniNetEnvironment.PumpMain();
            ch.ResetBaseline();                                       // 기준선 리셋 — 재정렬 대상은 아래 두 델타뿐

            serverTwin.Score = 5;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            serverTwin.Score = 9;
            server.TickReplication(server.SnapshotObjects(), 1.1);
            ch.FlushHeld();   // ReversePair 짝이 홀수로 남았다면 마지막 1건 전달

            var deltas = ch.Delivered.Where(m => m.Wire == FaultedWire.Replicate).ToList();
            Assert.AreEqual(2, deltas.Count, "준비 — 델타 2건이 전달 집합에 있다");
            Assert.AreEqual(9, ScoreOf(deltas[0].Payload), "재정렬 주입 — 최신 델타가 먼저 도착");
            Assert.AreEqual(5, ScoreOf(deltas[1].Payload), "재정렬 주입 — 이전 델타가 나중에 도착");

            ch.Replay();
            // 수신 계약은 마지막에 적용된 값이 이긴다 (버전 번호 없음) — 그래서 재정렬은 '가짜 최신값'을 만든다.
            // 프레임워크가 보장하는 것은 그 다음: 권위값이 다시 오면 반드시 수렴한다.
            Assert.AreEqual(5, clientTwin.Score, "재정렬 직후 — 마지막 적용값(이전 델타)이 남는다");
            Assert.AreEqual(0, client.FaultedPayloadCount, "재정렬 — 파싱 고장 없음");

            ApplySingleReplicate(methodId, deltas[0].Payload);   // 권위값 재전달
            Assert.AreEqual(9, clientTwin.Score, "권위값 재전달 — 최종 상태 수렴");

            ApplySingleReplicate(methodId, deltas[1].Payload);   // 뒤늦게 도착한 낡은 사본
            Assert.AreEqual(5, clientTwin.Score, "뒤늦은 낡은 사본은 값을 덮어쓴다 (문서화된 last-write-wins)");
            ApplySingleReplicate(methodId, deltas[0].Payload);
            Assert.AreEqual(9, clientTwin.Score, "권위값 재전달로 다시 수렴 — 반복 가능");
        }

        // ── 4. loss (server→client) — a dropped delta never corrupts, redelivery converges ──

        [Test]
        public void 폐기된_델타는_상태를_훼손하지_않고_재전송으로_수렴한다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var ch = new FaultInjectingChannel(new FaultPolicy { DropEvery = 2 });   // 2번째 메시지마다 폐기
            long connId = server.AttachConnection(ch);
            server.OnClientVersionDeclared(connId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            var (serverTwin, clientTwin, methodId, client) = StartReplicationTwin(server, "fault-drop");
            server.TickReplication(server.SnapshotObjects(), 0.9);   // 초기 baseline 확정 — 이후 틱에는 변화분만 실린다
            UniNetEnvironment.PumpMain();
            ch.ResetBaseline();

            serverTwin.Score = 5;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            serverTwin.Score = 9;
            server.TickReplication(server.SnapshotObjects(), 1.1);

            var deltas = ch.Delivered.Where(m => m.Wire == FaultedWire.Replicate).ToList();
            Assert.AreEqual(1, deltas.Count, "손실 주입 — 2번째 델타가 폐기됐다");
            Assert.AreEqual(1, ch.Discarded.Count(m => m.Wire == FaultedWire.Replicate), "폐기 집계 — 정책이 실제로 작동");
            Assert.AreEqual(5, ScoreOf(deltas[0].Payload), "전달된 것은 이전 델타");

            ch.Replay();
            Assert.AreEqual(5, clientTwin.Score, "폐기 후 — 도달한 값까지만 적용 (거짓 성공 없음)");
            Assert.AreEqual(0, client.FaultedPayloadCount, "폐기는 파싱 고장이 아니다");
            Assert.AreEqual(9, serverTwin.Score, "서버 권위값은 이미 최신 — 손실은 수신 측에만 영향");

            // 다음 권위값(11) — 운영 틱이 새 델타 1건을 보낸다 (같은 값을 다시 쓰면 델타가 생기지 않는다).
            serverTwin.Score = 11;
            server.TickReplication(server.SnapshotObjects(), 1.2);
            var latest = ch.Delivered.Where(m => m.Wire == FaultedWire.Replicate).ToList();
            Assert.AreEqual(2, latest.Count, "재전송 — 새 델타가 전달 집합에 추가됐다");
            Assert.AreEqual(11, ScoreOf(latest[latest.Count - 1].Payload), "재전송 — 최신 권위값");
            ApplySingleReplicate(methodId, latest[latest.Count - 1].Payload);
            Assert.AreEqual(11, clientTwin.Score, "재전송 — 최종 상태가 권위값으로 수렴");
            Assert.AreEqual(serverTwin.Score, clientTwin.Score, "재전송 — 클라 == 서버 권위값");
        }

        // ── 5. delay — hold-then-flush yields the same final state as no fault ─────────────

        [Test]
        public void 지연_후_일괄_전달은_무장애와_동일한_최종_상태를_만든다()
        {
            var server = new NetworkServer();
            UniNetEnvironment.SetServer(server);
            var ch = new FaultInjectingChannel(new FaultPolicy { HoldThenFlush = true });
            long connId = server.AttachConnection(ch);
            server.OnClientVersionDeclared(connId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();

            var (serverTwin, clientTwin, _, client) = StartReplicationTwin(server, "fault-hold");
            server.TickReplication(server.SnapshotObjects(), 0.9);   // 초기 baseline 확정
            UniNetEnvironment.PumpMain();
            ch.ResetBaseline();

            serverTwin.Score = 5;
            server.TickReplication(server.SnapshotObjects(), 1.0);
            serverTwin.Score = 9;
            server.TickReplication(server.SnapshotObjects(), 1.1);

            Assert.AreEqual(0, ch.Delivered.Count, "지연 주입 — 아직 아무것도 전달되지 않았다");
            Assert.GreaterOrEqual(ch.Backlog.Count, 2, "지연 주입 — 도착분은 대기열에 쌓인다");
            Assert.AreEqual(1, clientTwin.Score, "지연 — 클라는 아직 갱신되지 않는다 (거짓 관측 없음)");

            ch.FlushHeld();

            var deltas = ch.Delivered.Where(m => m.Wire == FaultedWire.Replicate).ToList();
            Assert.AreEqual(2, deltas.Count, "일괄 전달 — 두 델타가 도착 순서대로 전달된다");
            Assert.AreEqual(5, ScoreOf(deltas[0].Payload), "일괄 전달 — 순서 보존 (이전 먼저)");
            Assert.AreEqual(9, ScoreOf(deltas[1].Payload), "일괄 전달 — 순서 보존 (최신 마지막)");

            ch.Replay();
            Assert.AreEqual(serverTwin.Score, clientTwin.Score,
                "일괄 전달 후 — 클라 최종값이 서버 권위값으로 수렴 (무장애 실행과 동일)");
            Assert.AreEqual(9, clientTwin.Score, "일괄 전달 — 순서 보존이 값을 보존한다");
            Assert.AreEqual(0, client.FaultedPayloadCount, "지연 — 파싱 고장 없음");
        }
    }
}
