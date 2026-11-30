using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared.Network;
using UniNet.Core;
using UniNet.Core.Hosting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UniNet.Unity
{
    internal sealed partial class UniNetDriver : MonoBehaviour
    {
        private static UniNetDriver _instance;

        /// <summary>Creates the driver if missing (once, at first network start). Hidden with HideAndDontSave so it survives scene reloads and is excluded from saves.</summary>
        public static void Ensure()
        {
            if (_instance != null) return;
            UniNetTime.LocalClock = () => Time.unscaledTimeAsDouble;   // P4 — swap the core clock for Unity's unscaled clock (shared process-wide)
            SceneManager.sceneLoaded += OnSceneLoaded;   // ADR-0025 — process-lifetime subscription; the driver survives scene reloads
            SceneManager.sceneUnloaded += OnSceneUnloaded;   // ADR-0057 — unload readiness reporting (paired unsubscribe in OnDestroy, F08 pattern)
            var go = new GameObject("UniNetDriver") { hideFlags = HideFlags.HideAndDontSave };
            _instance = go.AddComponent<UniNetDriver>();
        }

        /// <summary>ADR-0057 — reports a scene UNLOAD as ready (wire 12) so the server's transition gate completes. Mirrors the
        /// sceneLoaded registration+report hook (ADR-0025) for the unload direction; queued to the main pump like its sibling.</summary>
        private static void OnSceneUnloaded(Scene scene)
        {
            string sceneName = scene.name;
            UniNetEnvironment.QueueOnMain(() => UniNetManager.ReportSceneLoaded(sceneName));
        }

        private void OnDestroy()
        {
            // F08 — pair the ADR-0025 sceneLoaded subscription with this driver's ACTUAL lifetime: Ensure re-subscribes
            // when a destroyed singleton is recreated, so without this mirrored unsubscription every destroy/recreate
            // cycle accumulated a duplicate delegate (double registration runs and double scene-ready reports).
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;   // ADR-0057 — F08 mirrored unsubscribe
            if (ReferenceEquals(_instance, this)) _instance = null;   // a stale reference must not block the next Ensure
        }

        /// <summary>Late-scene registration (ADR-0025) — re-runs scene-object registration on every scene load so
        /// NetworkBehaviours in scenes loaded AFTER connecting (lobby → gameplay flow) become reachable on both ends.
        /// Idempotent: objects already registered under the current session are skipped, so only the newly loaded
        /// scene's objects register. Unloaded scenes leave stale dictionary entries behind — harmless (scene ids are
        /// unique per scene asset and never targeted again; the server sweep drops destroyed instances).</summary>
        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            string sceneName = scene.name;
            // Deferred to the next main-thread pump drain: a load initiated INSIDE an RPC dispatch (game-side
            // LoadScene in a multicast implementation) would otherwise re-run registration on the pump's callstack,
            // contending with network threads — listen-server clients deadlocked at the loading gate in production
            // (ck-darkness 3-EXE verification, 2026-10-08). The queue drains from a clean driver Update next frame.
            UniNetEnvironment.QueueOnMain(() =>
            {
                // F07 — a scene transition ends the previous scene's pooled instances: their prefab may not exist in the new
                // scene's context and their inactive bodies would linger for the whole session. Dropped before registration
                // so the fresh scene is the only thing being collected.
                NetworkObjectPool.Clear();
                int server = NetworkBehaviour.RegisterAllToServer();
                int client = NetworkBehaviour.RegisterAllToClient();
                if (server > 0 || client > 0)
                    Debug.Log($"[UniNet] 씬 로드 네트 등록 — {sceneName}: 서버 +{server}, 클라 +{client}");
                UniNetManager.ReportSceneLoaded(sceneName);   // ADR-0035 — auto-report after registration (server gate checks all connections ready)
            });
        }

        private static double _nextTimeSync;   // P4 — periodic TimeSync broadcast (assumes a single driver instance)
        private static double _nextPing;   // ADR-0029 — periodic client RTT probe (assumes a single driver instance)

        private void Update()
        {
            // An exception thrown by a game event handler (including lifecycle events) must not kill the pump — remaining
            // queued work resumes next frame (same pattern as the generated code's main-pump guard)
            try { UniNetEnvironment.PumpMain(); }
            catch (Exception e) { Debug.LogException(e); }
            var server = UniNetEnvironment.Server;
            if (server != null)
            {
                // ARCH-004 — a transport send throws: RaiseLifecycle deliberately rethrows the last subscriber's exception
                // (its documented contract) and channel sends can fail. Escaping Update() skipped the rest of the frame's
                // server work, so each stage below carries its own guard: a fault in one stage must not cancel the next.
                // The guards log the failing stage name (throttled 5 s) — a silent stage is indistinguishable from a stage
                // that had nothing to do.
                IReadOnlyList<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> objects = Array.Empty<(ulong, NetworkServer.ServerObjectEntry)>();
                List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> alive = null;
                try
                {
                    // UNI-PERF-008 — snapshot into the reused list (no per-frame array). PumpMain above may have run catch-up
                    // for a late joiner; catch-up fault-isolates destroyed entries itself (SEC-005), so this order is safe.
                    server.SnapshotObjects(ObjectsScratch);
                    objects = ObjectsScratch;   // once per frame — shared by the sweep and the tick (avoids a second copy)
                    alive = SweepDestroyed(server, objects);   // drop destroyed entries and tick only the living ones
                    RecordRewindHistory(alive, Time.unscaledTimeAsDouble);   // P4 — record positions for rewind-tracked objects
                }
                catch (Exception e) { LogThrottledFault("SweepDestroyed", e); }

                // A sweep fault leaves the surviving list partial (or null); the raw snapshot restores the tick's full input.
                try { server.TickReplication(alive ?? objects, Time.unscaledTimeAsDouble); }
                catch (Exception e) { LogThrottledFault("TickReplication", e); }

                try
                {
                    server.SweepGraceSessions(Time.unscaledTimeAsDouble);   // ADR-0034 — expire grace sessions
                    server.SweepUnapprovedConnections(Time.unscaledTimeAsDouble);   // CON-001 — kick undeclared connections at the same cadence
                    BroadcastTimeSync(server, Time.unscaledTimeAsDouble);   // P4 — time sync (once per second)
                }
                catch (Exception e) { LogThrottledFault("SessionSweep+TimeSync", e); }
            }

            // REC-001 — resume retry cadence: while a SessionNotFound retry window is armed (wire 14), re-send the
            // resume request at 0.5 s intervals until the window closes or a terminal result arrives
            try { UniNetEnvironment.Client?.TickResumeRetry(); }
            catch (Exception e) { LogThrottledFault("TickResumeRetry", e); }   // ARCH-004 — same boundary as the server block

            // ADR-0029 — client RTT probe: ping once per second while connected; the generated server hub echoes it
            // (wire 9) and the client handler EMA-smooths the round trip into NetworkClient.RoundTripTimeMs.
            // The probe piggybacks the current RTT so the server keeps a per-connection view (ServerConnection.RttMs).
            if (UniNetManager.IsClientConnected
                && Time.unscaledTimeAsDouble >= _nextPing
                && UniNetEnvironment.ClientSender != null)
            {
                _nextPing = Time.unscaledTimeAsDouble + 1.0;
                var w = MessageProtocol.Serialize.MessageBufferWriter.Create();
                byte[] probe;
                try
                {
                    w.WriteDouble(StopwatchElapsedSeconds());   // probe origin — Stopwatch domain: readable from any thread (the echo handler runs on the dispatch thread, where Unity clocks throw)
                    w.WriteDouble(UniNetEnvironment.Client.RoundTripTimeMs);
                    probe = w.ToArray();
                }
                finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)
                UniNetEnvironment.ClientSender.UniNetSend(global::UniNet.Core.Hosting.UniNetWireIds.RttPing, probe, global::DRPC.RpcDeliveryMode.ReliableOrdered);
            }

            // F09 — frame boundary for the profiler: closes this frame's totals and appends it to the window. One branch
            // when collection is off (the call returns immediately).
            try { NetworkProfiling.Sample(); }
            catch (Exception e) { LogThrottledFault("NetworkProfiling", e); }
        }

        private static double _overlayNextRefresh;
        private static string _overlayText = string.Empty;

        /// <summary>
        /// F09 overlay — a minimal on-screen summary (FPS, send/receive rates, message counts, object/RPC counts). Zero cost
        /// unless <see cref="NetworkProfilerOptions.Enabled"/> and <see cref="NetworkProfilerOptions.ShowOverlay"/> are both on:
        /// the text is rebuilt 4 times per second, not every frame. Deliberately OnGUI (the lowest-common-denominator IMGUI path)
        /// so the package needs no UI dependency.
        /// </summary>
        private void OnGUI()
        {
            if (!NetworkProfiling.OverlayVisible) return;

            double now = Time.unscaledTimeAsDouble;
            if (now >= _overlayNextRefresh)
            {
                _overlayNextRefresh = now + 0.25;
                _overlayText = BuildOverlayText();
            }
            if (_overlayText.Length == 0) return;

            GUI.Box(new Rect(8f, 8f, 300f, 96f), "UniNet Network Profiler");
            GUI.Label(new Rect(16f, 30f, 286f, 72f), _overlayText);
        }

        private static string BuildOverlayText()
        {
            NetworkProfilerSnapshot snapshot = NetworkProfiling.GetSnapshot();
            ComputeWindowRates(snapshot.Frames, out double sentKb, out double receivedKb, out long messages);
            float delta = Time.unscaledDeltaTime;
            return $"FPS {1f / (delta <= 0f ? 1f : delta):F0}   대역폭 {sentKb:F1} KB/s ↑ / {receivedKb:F1} KB/s ↓\n"
                + $"메시지 {messages} (전체 {snapshot.TotalMessagesSent} ↑ / {snapshot.TotalMessagesReceived} ↓)\n"
                + $"오브젝트 {snapshot.Objects.Length} · RPC {snapshot.Rpcs.Length} · 연결 {snapshot.Connections.Length}";
        }

        /// <summary>
        /// Overlay window rates — sums the sampled slots and divides by the sampled span. A slot with
        /// <see cref="NetworkProfilerFrame.Seconds"/> 0 is a not-yet-written window slot (default), so it contributes bytes
        /// (always 0) but no sample time. Internal so the EditMode suite pins the number itself, not the string.
        /// </summary>
        internal static void ComputeWindowRates(NetworkProfilerFrame[] frames, out double sentKBytesPerSecond,
            out double receivedKBytesPerSecond, out long messages)
        {
            double oldest = double.MaxValue;
            double newest = double.MinValue;
            long sent = 0L;
            long received = 0L;
            messages = 0L;
            foreach (NetworkProfilerFrame frame in frames)
            {
                sent += frame.BytesSent;
                received += frame.BytesReceived;
                messages += frame.MessagesSent;
                if (frame.Seconds <= 0.0) continue;   // not-yet-written window slot — no sample time
                if (frame.Seconds < oldest) oldest = frame.Seconds;
                if (frame.Seconds > newest) newest = frame.Seconds;
            }
            // The window holds the last N samples; rate = window bytes over the sampled span. Seconds is process uptime, so
            // the span is newest − oldest — summing the sample times would scale it with uptime. One sample has no span; it
            // reads as a one-second window (under-reporting is the safe direction for a rate display).
            double span = newest > oldest ? newest - oldest : 1.0;
            sentKBytesPerSecond = sent / span / 1024.0;
            receivedKBytesPerSecond = received / span / 1024.0;
        }

        private static double _nextFaultLog;   // ARCH-004 — 5 s throttle, same cadence as the Core fault loggers

        /// <summary>
        /// Logs a per-frame fault at most once per 5 s — the fault itself is never silently dropped (no counter here), but a
        /// fault that repeats every frame must not flood the console. The stage name rides the message so the throttled
        /// window names which stage died (the inner exception keeps the original stack).
        /// </summary>
        private static void LogThrottledFault(string stage, Exception e)
        {
            double now = StopwatchElapsedSeconds();
            if (now < _nextFaultLog) return;
            _nextFaultLog = now + 5.0;
            Debug.LogException(new InvalidOperationException($"[UniNet] '{stage}' 단계 예외 — 나머지 단계는 계속 실행된다", e));
        }

        /// <summary>Monotonic thread-safe clock (ADR-0029 RTT probe domain) — Stopwatch-based, independent of Unity's main-thread-only clocks.</summary>
        private static double StopwatchElapsedSeconds()
            => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        /// <summary>P4 time sync — periodically replicates the server-authoritative clock to every connection (UE ReplicatedWorldTimeSeconds equivalent).</summary>
        private static void BroadcastTimeSync(NetworkServer server, double serverTime)
        {
            if (serverTime < _nextTimeSync) return;
            _nextTimeSync = serverTime + 1.0;
            foreach (var conn in server.SnapshotConnections())
                if (!conn.Disconnected)
                    conn.Channel.SendTimeSync(serverTime);
        }

        /// <summary>P4 — records positions of rewind-tracked objects (NetworkRewindHistory) in server-domain time.
        /// F03 — when pose history is enabled, records a full pose AND the position sample, enforcing the MaxObjects
        /// budget with a pre-count pass (objects that already own a buffer keep recording; the budget only limits new
        /// allocations). The position history keeps running on purpose: it holds 128 samples (≈2.1 s) against the pose
        /// buffer's Depth (≈1.07 s default), and <see cref="NetworkBehaviour.GetHistoryPosition"/> falls back to it for
        /// queries outside the pose window — freezing it would answer those with stale poses (F03 P2/P5).
        /// Off keeps the original single-pass position loop untouched.</summary>
        private static void RecordRewindHistory(IReadOnlyList<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> objects, double serverTime)
        {
            var pose = UniNetHitboxHistory.Options;
            if (pose.Enabled)
            {
                int allocated = 0;
                foreach (var (_, entry) in objects)
                    if (entry.Instance is NetworkBehaviour nb && nb.NetworkRewindHistory && nb.HasPoseHistory)
                        allocated++;
                int slots = Math.Max(0, pose.MaxObjects) - allocated;
                foreach (var (_, entry) in objects)
                    if (entry.Instance is NetworkBehaviour nb && nb.NetworkRewindHistory)
                    {
                        nb.RecordHitboxSample(serverTime, ref slots);
                        nb.RecordRewindSample(serverTime);
                    }
                return;
            }
            foreach (var (_, entry) in objects)
                if (entry.Instance is NetworkBehaviour nb && nb.NetworkRewindHistory)
                    nb.RecordRewindSample(serverTime);
        }

        private static readonly List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> AliveScratch = new();
        private static readonly List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> ObjectsScratch = new();   // UNI-PERF-008 — reused frame snapshot

        /// <summary>
        /// Detects network objects that vanished via a plain Destroy, replicates their destruction, and returns only the living entries.
        /// Prevents a same-frame tick from touching a destroyed component's transform and blowing up the whole tick with a MissingReferenceException.
        /// ponytail: full O(n) scan every frame — swap for destroyed-event hooks if object counts grow. Scratch list reused (single driver instance assumed).
        /// </summary>
        private static List<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> SweepDestroyed(
            NetworkServer server, IReadOnlyList<(ulong NetId, NetworkServer.ServerObjectEntry Entry)> objects)
        {
            AliveScratch.Clear();
            foreach (var (netId, entry) in objects)
            {
                if (entry.Instance is UnityEngine.Object u && u == null)
                    server.DestroyObject(netId);
                else
                    AliveScratch.Add((netId, entry));
            }
            return AliveScratch;
        }
    }
}
