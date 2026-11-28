using System.IO;
using MessageProtocol.Serialize;
using NUnit.Framework;
using UniNet.Core.Hosting;
using DRPC;

namespace UniNet.Tests
{
    /// <summary>
    /// F09 network profiler — collection must cost nothing while off, count what actually leaves the send path when on,
    /// and expose a window/TopN/CSV view that matches the collected samples exactly.
    /// </summary>
    [TestFixture]
    public sealed class NetworkProfilerTests
    {
        private const int GameMethodId = 120;

        private string _csvPath;

        [SetUp]
        public void ResetProfiler()
        {
            global::UniNet.Generated.__UniNetRegistration.Register();
            NetworkProfiling.ResetForTests();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
        }

        [TearDown]
        public void ClearProfiler()
        {
            NetworkProfiling.ResetForTests();
            UniNetEnvironment.SetServer(null);
            UniNetEnvironment.SetClient(null);
            if (_csvPath != null && File.Exists(_csvPath)) File.Delete(_csvPath);
            _csvPath = null;
        }

        // ---- off ------------------------------------------------------------------------------------------------

        [Test]
        public void 기본값은_꺼짐이고_수집도_오버레이도_없다()
        {
            Assert.That(NetworkProfiling.Options.Enabled, Is.False);
            Assert.That(NetworkProfiling.Options.ShowOverlay, Is.False);
            Assert.That(NetworkProfiling.Options.SampleWindowFrames, Is.EqualTo(120));
            Assert.That(NetworkProfiling.Options.CsvOutputPath, Is.Null);
            Assert.That(NetworkProfiling.OverlayVisible, Is.False, "오버레이는 수집이 켜져야만 그려진다");
            Assert.That(ReferenceEquals(UniNet.Unity.UniNetManager.NetworkProfiler, NetworkProfiling.Options), Is.True,
                "UniNetManager.NetworkProfiler 는 이 설정 객체를 그대로 노출한다");
        }

        [Test]
        public void 꺼져_있으면_아무것도_세지_않고_채널도_감싸지_않는다()
        {
            NetworkServer server = new NetworkServer();
            RecordingChannel channel = Connect(server);

            Assert.That(ReferenceEquals(channel, Connection(server).Channel), Is.True,
                "수집이 꺼져 있으면 송신 채널은 원본 그대로여야 한다(핫패스 분기 0)");

            Send(Connection(server), 2UL, Payload(2UL, 4));
            Send(Connection(server), 2UL, Payload(2UL, 4));
            NetworkProfiling.Sample();

            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.TotalBytesSent, Is.EqualTo(0));
            Assert.That(snapshot.TotalMessagesSent, Is.EqualTo(0));
            foreach (NetworkProfilerChannelEntry entry in snapshot.Channels)
            {
                Assert.That(entry.Bytes, Is.EqualTo(0));
                Assert.That(entry.Messages, Is.EqualTo(0));
            }
            Assert.That(channel.RpcSends.Count, Is.EqualTo(2), "전송 자체는 그대로 나간다");
        }

        // ---- on -------------------------------------------------------------------------------------------------

        [Test]
        public void 켜면_송신_바이트와_메시지가_채널_RPC_별로_잡힌다()
        {
            NetworkServer server = new NetworkServer();
            RecordingChannel channel = Connect(server);
            NetworkProfiling.Options.Enabled = true;

            byte[] payload = Payload(7UL, 6);
            Send(Connection(server), 7UL, payload);
            Send(Connection(server), 7UL, payload);
            NetworkProfiling.Sample();

            long expected = payload.Length * 2L;
            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.TotalBytesSent, Is.EqualTo(expected));
            Assert.That(snapshot.TotalMessagesSent, Is.EqualTo(2));
            Assert.That(snapshot.Channels[(int)UniNetTrafficChannel.Rpc].Bytes, Is.EqualTo(expected));
            Assert.That(snapshot.Channels[(int)UniNetTrafficChannel.Rpc].Messages, Is.EqualTo(2));
            Assert.That(snapshot.Rpcs.Length, Is.EqualTo(1));
            Assert.That(snapshot.Rpcs[0].MethodId, Is.EqualTo(GameMethodId));
            Assert.That(snapshot.Rpcs[0].Calls, Is.EqualTo(2));
            Assert.That(snapshot.Rpcs[0].Bytes, Is.EqualTo(expected));
            Assert.That(snapshot.Connections.Length, Is.EqualTo(1));
            Assert.That(snapshot.Connections[0].ConnId, Is.EqualTo(channel.UniNetConnId));
            Assert.That(snapshot.Connections[0].BytesSent, Is.EqualTo(expected));
            Assert.That(snapshot.Objects.Length, Is.EqualTo(1), "페이로드 선두의 netId 로 오브젝트에 귀속된다");
            Assert.That(snapshot.Objects[0].NetworkObjectId, Is.EqualTo(7UL));
            Assert.That(channel.RpcSends.Count, Is.EqualTo(2), "프로파일러는 페이로드를 바꾸지 않고 그대로 흘려보낸다");
            Assert.That(ReferenceEquals(channel.RpcSends[0].payload, payload), Is.True);
        }

        [Test]
        public void 프레임_배열_길이는_창_크기와_같다()
        {
            NetworkProfiling.Options.Enabled = true;
            NetworkProfiling.Options.SampleWindowFrames = 5;
            NetworkServer server = new NetworkServer();
            RecordingChannel channel = Connect(server);

            for (int i = 0; i < 3; i++)
            {
                Send(Connection(server), 3UL, Payload(3UL, 2));
                NetworkProfiling.Sample();
            }

            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.Frames.Length, Is.EqualTo(5), "창 크기 그대로 — 아직 채워지지 않은 슬롯은 0");
            Assert.That(snapshot.Frames[0].BytesSent, Is.GreaterThan(0));
            Assert.That(snapshot.Frames[2].BytesSent, Is.GreaterThan(0));
            Assert.That(snapshot.Frames[3].BytesSent, Is.EqualTo(0));
            Assert.That(channel.RpcSends.Count, Is.EqualTo(3));
        }

        [Test]
        public void 오브젝트_상위_N_은_송신량_내림차순이다()
        {
            NetworkProfiling.Options.Enabled = true;
            NetworkProfiling.TopObjectCount = 2;
            NetworkServer server = new NetworkServer();
            RecordingChannel channel = Connect(server);

            Send(Connection(server), 11UL, Payload(11UL, 1));
            Send(Connection(server), 12UL, Payload(12UL, 9));
            Send(Connection(server), 13UL, Payload(13UL, 40));
            NetworkProfiling.Sample();

            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.Objects.Length, Is.EqualTo(2), "TopN 밖의 오브젝트는 잘린다");
            Assert.That(snapshot.Objects[0].NetworkObjectId, Is.EqualTo(13UL));
            Assert.That(snapshot.Objects[1].NetworkObjectId, Is.EqualTo(12UL));
            Assert.That(snapshot.Objects[0].BytesSent, Is.GreaterThanOrEqualTo(snapshot.Objects[1].BytesSent));
            Assert.That(channel.RpcSends.Count, Is.EqualTo(3));
        }

        [Test]
        public void 창이_차면_CSV_헤더와_행을_기록한다()
        {
            _csvPath = Path.Combine(Path.GetTempPath(), $"uninet-profiler-{System.Guid.NewGuid():N}.csv");
            NetworkProfiling.Options.Enabled = true;
            NetworkProfiling.Options.SampleWindowFrames = 2;
            NetworkProfiling.Options.CsvOutputPath = _csvPath;
            NetworkServer server = new NetworkServer();
            Connect(server);

            byte[] payload = Payload(5UL, 4);
            Send(Connection(server), 5UL, payload);
            NetworkProfiling.Sample();
            Send(Connection(server), 5UL, payload);
            NetworkProfiling.Sample();   // 창이 가득 참 — 자동 기록

            Assert.That(File.Exists(_csvPath), Is.True, "창이 닫히면 CsvOutputPath 로 기록된다");
            string[] lines = File.ReadAllLines(_csvPath);
            Assert.That(lines.Length, Is.EqualTo(3), "헤더 1줄 + 프레임 2줄");
            Assert.That(lines[0], Is.EqualTo("seconds,bytesSent,bytesReceived,messagesSent,messagesReceived,serializeMs"));
            Assert.That(lines[1].Split(',').Length, Is.EqualTo(6));
            Assert.That(lines[1].Split(',')[1], Is.EqualTo(payload.Length.ToString()),
                "프레임당 기록되는 값은 그 프레임에 나간 페이로드 바이트 합");
        }

        [Test]
        public void 수신_바이트는_기존_트래픽_카운터_델타로_잡힌다()
        {
            NetworkProfiling.Options.Enabled = true;
            NetworkClient client = new NetworkClient();
            UniNetEnvironment.SetClient(client);

            client.TrafficStats.OnReceived(100);
            client.TrafficStats.OnSent(30);
            NetworkProfiling.Sample();

            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.TotalBytesReceived, Is.EqualTo(100));
            Assert.That(snapshot.TotalMessagesReceived, Is.EqualTo(1));
            Assert.That(snapshot.TotalBytesSent, Is.EqualTo(30), "클라이언트 → 서버 송신도 델타로 합산된다");
            Assert.That(snapshot.Frames[0].BytesReceived, Is.EqualTo(100));
        }

        [Test]
        public void 창이_되감겨도_프레임은_오래된_순서다()
        {
            NetworkProfiling.Options.Enabled = true;
            NetworkProfiling.Options.SampleWindowFrames = 3;   // 링 크기보다 많은 프레임을 주입해 한 바퀴 되감는다
            NetworkServer server = new NetworkServer();
            RecordingChannel channel = Connect(server);

            for (int i = 1; i <= 5; i++)
            {
                Send(Connection(server), 9UL, Payload(9UL, i));   // 프레임마다 1바이트씩 커진다 (길이 10..14)
                NetworkProfiling.Sample();
            }

            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            Assert.That(snapshot.Frames.Length, Is.EqualTo(3));
            Assert.That(snapshot.Frames[0].BytesSent, Is.EqualTo(12), "가장 오래된 = 3번째 표본");
            Assert.That(snapshot.Frames[1].BytesSent, Is.EqualTo(13), "4번째 표본");
            Assert.That(snapshot.Frames[2].BytesSent, Is.EqualTo(14), "가장 새로운 = 5번째 표본");
            Assert.That(snapshot.Frames[0].Seconds, Is.LessThan(snapshot.Frames[1].Seconds), "[0] 이 가장 오래된 시각");
            Assert.That(snapshot.Frames[1].Seconds, Is.LessThan(snapshot.Frames[2].Seconds), "시간 오름차순");
            Assert.That(channel.RpcSends.Count, Is.EqualTo(5));
        }

        [Test]
        public void 오버레이_대역폭은_표본_시각_차로_계산한다()
        {
            // 업타임 600초·표본 창 1초·프레임당 1 KiB. 표본 시각을 전부 더하면(수정 전 코드) span 1801.5초가 되어
            // 0.0 KB/s 로 표시됐다 — 창 평균은 3 KiB / 1 s = 3 KB/s 다.
            var frames = new[]
            {
                new NetworkProfilerFrame(600.0, 1024, 0, 1, 0, 0.0),
                new NetworkProfilerFrame(600.5, 1024, 0, 1, 0, 0.0),
                new NetworkProfilerFrame(601.0, 1024, 2048, 1, 0, 0.0),
            };

            UniNet.Unity.UniNetDriver.ComputeWindowRates(frames, out double sentKb, out double receivedKb, out long messages);

            Assert.That(sentKb, Is.EqualTo(3.0).Within(1e-9), "3 KiB / 1 초 = 3 KB/s");
            Assert.That(receivedKb, Is.EqualTo(2.0).Within(1e-9), "2 KiB / 1 초 = 2 KB/s");
            Assert.That(messages, Is.EqualTo(3L));
        }

        [Test]
        public void 오버레이는_표본이_없으면_0_이고_한_표본은_1초로_나눈다()
        {
            UniNet.Unity.UniNetDriver.ComputeWindowRates(new NetworkProfilerFrame[3], out double emptySent, out double emptyReceived,
                out long emptyMessages);
            Assert.That(emptySent, Is.EqualTo(0.0), "표본 0 — 0 KB/s");
            Assert.That(emptyReceived, Is.EqualTo(0.0));
            Assert.That(emptyMessages, Is.EqualTo(0L));

            // 표본 1개는 시각 차가 없으므로 1초 창으로 읽는다(과소 보고가 과대 보고보다 안전하다).
            var single = new[] { new NetworkProfilerFrame(600.0, 2048, 0, 2, 0, 0.0) };
            UniNet.Unity.UniNetDriver.ComputeWindowRates(single, out double sentKb, out _, out _);
            Assert.That(sentKb, Is.EqualTo(2.0).Within(1e-9));
        }

        [Test]
        public void 오버레이는_설정이_켜져야만_그려진다()
        {
            NetworkProfiling.Options.Enabled = true;
            Assert.That(NetworkProfiling.OverlayVisible, Is.False, "ShowOverlay=false 면 OnGUI 는 첫 줄에서 반환한다");
            NetworkProfiling.Options.ShowOverlay = true;
            Assert.That(NetworkProfiling.OverlayVisible, Is.True);
            NetworkProfiling.Options.Enabled = false;
            Assert.That(NetworkProfiling.OverlayVisible, Is.False, "수집이 꺼지면 오버레이도 꺼진다");
        }

        // ---- helpers --------------------------------------------------------------------------------------------

        private static NetworkServer.ServerConnection Connection(NetworkServer server) => server.SnapshotConnections()[0];

        private static RecordingChannel Connect(NetworkServer server)
        {
            var channel = new RecordingChannel();
            server.AttachConnection(channel);
            server.OnClientVersionDeclared(channel.UniNetConnId, server.ExpectedProtocolVersion ?? "");
            UniNetEnvironment.PumpMain();
            return channel;
        }

        private static void Send(NetworkServer.ServerConnection connection, ulong netId, byte[] payload)
            => connection.Channel.UniNetSend(GameMethodId, payload, RpcDeliveryMode.ReliableOrdered);

        /// <summary>Generated client-RPC payload shape: netId (8) + sub id (1) + args.</summary>
        private static byte[] Payload(ulong netId, int argumentBytes)
        {
            var writer = MessageBufferWriter.Create();
            try
            {
                writer.WriteUInt64(netId);
                writer.WriteByte(0);
                if (argumentBytes > 0) writer.WriteBytes(new byte[argumentBytes]);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }
    }
}
