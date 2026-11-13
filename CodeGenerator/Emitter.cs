using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

        /// <summary>Underlying primitive of an enum type (GEN-003) — an enum shares the wire with its backing integer; null for non-enums.</summary>
        static INamedTypeSymbol? EnumUnderlying(ITypeSymbol type)
            => type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol named ? named.EnumUnderlyingType : null;

        static ArgKind ClassifyArg(ITypeSymbol type)
        {
            if (WriteCall(type) != null) return ArgKind.Scalar;   // primitives, string, enums (underlying-codec, GEN-003)
            if (type is INamedTypeSymbol named)
            {
                switch (named.ToDisplayString())   // Unity value types — plain name comparison (no SpecialType exists for them)
                {
                    case "UnityEngine.Vector2": return ArgKind.Vector2;
                    case "UnityEngine.Vector3": return ArgKind.Vector3;
                    case "UnityEngine.Vector4": return ArgKind.Vector4;
                    case "UnityEngine.Quaternion": return ArgKind.Quaternion;
                }
                if (named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>"
                    && named.TypeArguments.Length == 1)
                    return ArgElementSupported(named.TypeArguments[0]) ? ArgKind.List : ArgKind.Unsupported;
            }
            if (type is IArrayTypeSymbol array && array.Rank == 1)   // multidimensional arrays stay unsupported
                return ArgElementSupported(array.ElementType) ? ArgKind.Array : ArgKind.Unsupported;
            return ArgKind.Unsupported;
        }

        /// <summary>GEN-004 — collection element rule: primitive/string/enum (underlying codec), [Message], or a Unity vector/quaternion. Nested collections are rejected.</summary>
        static bool ArgElementSupported(ITypeSymbol element)
            => WriteCall(element) != null
                || Parser.IsMessageType(element)
                || ClassifyArg(element) is ArgKind.Vector2 or ArgKind.Vector3 or ArgKind.Vector4 or ArgKind.Quaternion;

        /// <summary>GEN-004 — element write statements: reference-type elements carry a null flag; [Message] rides MessageSerializer, vectors ride the float decomposition, everything else the scalar codec.</summary>
        static void ArgElementWrite(List<string> s, ITypeSymbol element, string e)
        {
            if (element.IsReferenceType)
            {
                s.Add($"w.WriteBoolean({e} == null);");
                s.Add($"if ({e} != null)");
                s.Add("{");
                ArgElementWriteCore(s, element, e, "    ");
                s.Add("}");
            }
            else
                ArgElementWriteCore(s, element, e, "");
        }

        static void ArgElementWriteCore(List<string> s, ITypeSymbol element, string e, string pad)
        {
            if (Parser.IsMessageType(element))
                s.Add($"{pad}global::MessageProtocol.Serialize.MessageSerializer.SerializeToWriter({e}, ref w);");
            else
            {
                switch (ClassifyArg(element))
                {
                    case ArgKind.Scalar:
                        s.Add($"{pad}w.{WriteCall(element)}({WriteValue(element, e)});");
                        break;
                    case ArgKind.Vector2:
                        s.Add($"{pad}w.WriteSingle({e}.x);");
                        s.Add($"{pad}w.WriteSingle({e}.y);");
                        break;
                    case ArgKind.Vector3:
                        s.Add($"{pad}w.WriteSingle({e}.x);");
                        s.Add($"{pad}w.WriteSingle({e}.y);");
                        s.Add($"{pad}w.WriteSingle({e}.z);");
                        break;
                    case ArgKind.Vector4:
                    case ArgKind.Quaternion:
                        s.Add($"{pad}w.WriteSingle({e}.x);");
                        s.Add($"{pad}w.WriteSingle({e}.y);");
                        s.Add($"{pad}w.WriteSingle({e}.z);");
                        s.Add($"{pad}w.WriteSingle({e}.w);");
                        break;
                    default:
                        throw new System.InvalidOperationException("generator bug: unsupported RPC element type reached emit — ArgElementSupported gate missed");
                }
            }
        }

        /// <summary>GEN-004 — read EXPRESSION for one collection element (mirror of ArgElementWrite; null flag for reference-type elements).</summary>
        static string ArgElementRead(ITypeSymbol element)
        {
            string t = KeywordOrGlobal(element);
            string core = Parser.IsMessageType(element)
                ? $"({t})global::MessageProtocol.Serialize.MessageSerializer.DeserializeFromReader(ref r)"
                : ClassifyArg(element) switch
                {
                    ArgKind.Scalar => ReadValue(element, "r"),
                    ArgKind.Vector2 => "new global::UnityEngine.Vector2(r.ReadSingle(), r.ReadSingle())",
                    ArgKind.Vector3 => "new global::UnityEngine.Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())",
                    ArgKind.Vector4 => "new global::UnityEngine.Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle())",
                    ArgKind.Quaternion => "new global::UnityEngine.Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle())",
                    _ => throw new System.InvalidOperationException("generator bug: unsupported RPC element type reached emit — ArgElementSupported gate missed"),
                };
            return element.IsReferenceType ? $"r.ReadBoolean() ? ({t})null : {core}" : core;
        }

        public static string Emit(List<TypeModel> models, string assemblyName)
        {
            // Generated code for library assemblies (UniNet.*) is isolated in a separate namespace —
            // this avoids name collisions (CS0433) with registration classes in game assemblies; registration is triggered by the RuntimeInitializeOnLoadMethod itself.
            bool isLibrary = assemblyName is "UniNet.Core" or "UniNet.Unity";   // isolate runtime libraries only (test and game assemblies keep public registration)
            string ns = isLibrary ? "UniNet.Generated.Hosting" : "UniNet.Generated";
            string regVisibility = isLibrary ? "internal" : "public";
            string regType = isLibrary ? "__UniNetRegistration_Host" : "__UniNetRegistration";

            var sb = new StringBuilder(24 * 1024);
            sb.AppendLine($"// <auto-generated>Generated by the UniNet code generator ({assemblyName}) — do not edit manually</auto-generated>");
            sb.AppendLine();
            sb.AppendLine("#pragma warning disable CS0618");
            sb.AppendLine();

            EmitHubs(sb, models, ns, regVisibility, regType, isLibrary);
            sb.AppendLine();
            EmitReplicationHandlers(sb, models, ns);
            sb.AppendLine();
            EmitTypePartials(sb, models, ns);

            return sb.ToString();
        }

        // ── hubs & registration ──────────────────────────────────

        static void EmitHubs(StringBuilder sb, List<TypeModel> models, string ns, string regVisibility, string regType, bool isLibrary)
        {
            sb.AppendLine($"namespace {ns}");
            sb.AppendLine("{");
            sb.AppendLine("    /// <summary>UniNet generated server hub — created per connection. Registers receive handlers for methods from all assemblies via the global dispatch table.</summary>");
            sb.AppendLine("    internal sealed class UniNetServerHub : global::DRPC.Server.Network.ServerHub<global::DRPC.Shared.Interface.IServerProcedureDeclarations, global::DRPC.Shared.Interface.IClientProcedureDeclarations>, global::UniNet.Core.Hosting.IUniNetSystemChannel");
            sb.AppendLine("    {");
            sb.AppendLine("        public UniNetServerHub(global::System.Func<global::DRPC.Shared.Network.HubBase, global::Communication.Shared.Sessions.ISession> sessionFactory) : base(sessionFactory)");
            sb.AppendLine("        {");
            sb.AppendLine($"            foreach (var kv in {Dispatch}.ServerHandlers())");
            sb.AppendLine("            {");
            sb.AppendLine("                MethodCallActions.Add(kv.Key, data =>");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var __srv = {Env}.Server;");
            // R2-F02 (audit) — a NULL frame must be dropped BEFORE the traffic counter and before every gate: the old
            // `data.Length` dereference threw a NullReferenceException straight out of the wrapper, past the quiet-drop
            // contract the sibling system wires already follow (data?.Length ?? 0). The drop is counted like any other
            // malformed game ServerRpc and the traffic counter stays null-safe as belt and braces.
            // R3-F07 (audit) — the drop goes through the SAME single call as every other malformed path
            // (ReportMalformedServerRpc: count + throttled log decision), so this path can no longer count without ever being
            // able to log: a null frame is a real defect signal (a broken/forged sender), and it is now reported once per
            // sender under the shared throttle instead of being invisible forever.
            sb.AppendLine("                    if (data == null)   // R2-F02 - null frame: quiet drop before the counter and the gates (same contract as the system wires)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        if (__srv != null && __srv.ReportMalformedServerRpc(UniNetConnId, \"NullFrame\"))   // R3-F07 - one call: counts every drop AND decides the throttled log");
            sb.AppendLine("                            UnityEngine.Debug.LogWarning($\"[UniNet] ServerRpc 드롭 — malformed (NullFrame): connId={UniNetConnId}\");");
            sb.AppendLine($"                        return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                    }");
            sb.AppendLine("                    __srv?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 (null-safe: the guard above already returned)");
            sb.AppendLine("                    if (__srv != null && !__srv.IsVersionApproved(UniNetConnId))   // CON-001 - undeclared connections get no game ServerRpc (wires 7/8/10/12/15 register separately and bypass this gate - the handshake must survive it)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        __srv.ReportUnapprovedServerRpc(UniNetConnId);   // quiet drop - the global counter is the only observable");
            sb.AppendLine("                        return global::System.Threading.Tasks.Task.FromResult(global::System.Array.Empty<byte>());");
            sb.AppendLine("                    }");
            sb.AppendLine("                    if (__srv != null && !__srv.AllowsServerRpc(UniNetConnId))   // ADR-0032 - per-connection rate limit");
            sb.AppendLine("                    {");
            sb.AppendLine("                        if (global::UniNet.Core.Hosting.NetworkServer.ReportRateLimitDrop(UniNetConnId))   // rate-limit drops log on their OWN throttled set (ownership rejections keep theirs)");
            sb.AppendLine("                            UnityEngine.Debug.LogWarning($\"[UniNet] ServerRpc 드롭 — 레이트리밋 초과: connId={UniNetConnId}\");");
            sb.AppendLine("                        return global::System.Threading.Tasks.Task.FromResult(global::System.Array.Empty<byte>());   // dropped - empty response (one-way calls discard it anyway)");
            sb.AppendLine("                    }");
            sb.AppendLine("                    if (__srv != null && __srv.MaxServerRpcPayloadBytes > 0 && data.Length > __srv.MaxServerRpcPayloadBytes)   // S1 (R1-F22) - payload bound checked BEFORE parsing: an oversized game ServerRpc never reaches the reader");
            sb.AppendLine("                    {");
            sb.AppendLine("                        __srv.ReportOversizedServerRpc(UniNetConnId);   // quiet drop - the counters are the ONLY observable (OversizedServerRpcDrops / GetOversizedServerRpcDrops)");
            sb.AppendLine("                        return global::System.Threading.Tasks.Task.FromResult(global::System.Array.Empty<byte>());");
            sb.AppendLine("                    }");
            sb.AppendLine("                    return kv.Value.Handler(UniNetConnId, data);   // per-connection hub - injects the sender's connId");
            sb.AppendLine("                });");
            sb.AppendLine("                MethodDeliveryModes[kv.Key] = kv.Value.Mode;");
            sb.AppendLine("            }");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.VersionDeclaration, data => __VersionDeclaration_Requested(UniNetConnId, data));   // ADR-0028 — client protocol version declaration");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.VersionDeclaration] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.RttPing, data => __Ping_Requested(UniNetConnId, data));   // ADR-0029 — client RTT probe echo");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.RttPing] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.ResumeRequest, data => __ResumeRequest_Requested(UniNetConnId, data));   // ADR-0034 — grace-session resume");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.ResumeRequest] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.SceneLoaded, data => __SceneLoaded_Requested(UniNetConnId, data));   // ADR-0035 — client scene-loaded report");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.SceneLoaded] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.IntentionalLeave, data => __IntentionalLeave_Requested(UniNetConnId, data));   // REC-002 — client voluntary-leave notice");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.IntentionalLeave] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>ID the server assigned to this connection (set on AttachConnection) — identifies ServerRpc senders.</summary>");
            sb.AppendLine("        public long UniNetConnId { get; set; }");
            sb.AppendLine();

            foreach (var m in models)
                foreach (var rpc in m.Rpcs)
                    if (rpc.Kind == RpcKind.Server)
                        EmitRequestedHandler(sb, m, rpc, "Server");

            // system channel implementation
            sb.AppendLine("        public void SendWelcome(long connId, string serverVersion, string sessionToken)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");   // R1-F09 — pooled writer: returned in the finally below
            sb.AppendLine("            byte[] p1;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteInt64(connId);");
            sb.AppendLine("                w.WriteString(serverVersion);   // ADR-0028");
            sb.AppendLine("                w.WriteString(sessionToken);   // ADR-0034/0041 — opaque 256-bit Base64 reattach identity (empty = none)");
            sb.AppendLine("                p1 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p1.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.Welcome, p1, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendOwnerUpdate(ulong netId, long ownerConnId)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p2;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteUInt64(netId);");
            sb.AppendLine("                w.WriteInt64(ownerConnId);");
            sb.AppendLine("                p2 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p2.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.OwnerUpdate, p2, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendReplicate(ulong netId, byte subId, int methodId, byte[] payload)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] pr;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteUInt64(netId);");
            sb.AppendLine("                w.WriteByte(subId);");
            sb.AppendLine("                w.WriteBytes(payload);");
            sb.AppendLine("                pr = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(pr.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(methodId, pr, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendReplicateBatch(byte[] blob, global::DRPC.RpcDeliveryMode mode)");
            sb.AppendLine("        {");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(blob.Length);   // ADR-0029 — one counted message per batch");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.ReplicateBatch, blob, mode));   // wire 13 — batched replication (reliable + unreliable batches per tick)");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendResumeResult(bool ok, byte result, double retryableRemainingMs)   // REC-001 — wire 14, implements IUniNetSystemChannel");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p14;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteBoolean(ok);");
            sb.AppendLine("                w.WriteByte(result);");
            sb.AppendLine("                w.WriteDouble(retryableRemainingMs);");
            sb.AppendLine("                p14 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p14.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.ResumeResult, p14, global::DRPC.RpcDeliveryMode.ReliableOrdered));   // wire 14 — resume result to THIS connection");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendSpawn(ulong netId, float px, float py, float pz, float qx, float qy, float qz, float qw, ulong prefabId, byte subCount, ulong[] typeKeys, byte[][] states)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p3;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteUInt64(netId);");
            sb.AppendLine("                w.WriteSingle(px); w.WriteSingle(py); w.WriteSingle(pz);");
            sb.AppendLine("                w.WriteSingle(qx); w.WriteSingle(qy); w.WriteSingle(qz); w.WriteSingle(qw);");
            sb.AppendLine("                w.WriteUInt64(prefabId);   // spawnable prefab identity (ADR-0024) — the client instantiates this prefab");
            sb.AppendLine("                w.WriteByte(subCount);");
            sb.AppendLine("                for (int i = 0; i < subCount; i++)");
            sb.AppendLine("                {");
            sb.AppendLine("                    w.WriteUInt64(typeKeys[i]);");
            sb.AppendLine("                    w.WriteInt32(states[i] != null ? states[i].Length : 0);");
            sb.AppendLine("                    if (states[i] != null) w.WriteBytes(states[i]);");
            sb.AppendLine("                }");
            sb.AppendLine("                p3 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p3.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.Spawn, p3, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void SendDestroy(ulong netId)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p4;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteUInt64(netId);");
            sb.AppendLine("                p4 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p4.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.Destroy, p4, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>P4 time sync — periodically sends the server-authoritative time (UniNetTime domain, in seconds).</summary>");
            sb.AppendLine("        public void SendTimeSync(double serverTime)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p5;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteDouble(serverTime);");
            sb.AppendLine("                p5 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p5.Length);   // ADR-0029");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.TimeSync, p5, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Tells the client why the session is ending (ADR-0027) — SendAndFlush waits until the notice is on the wire, because SendAsync only queues and a queued notice dies with the closing transport.</summary>");
            sb.AppendLine("        public global::System.Threading.Tasks.Task SendDisconnectNoticeAsync(global::UniNet.Core.UniNetDisconnectReason reason)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] payload;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteByte((byte)reason);");
            sb.AppendLine("                payload = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(payload.Length);   // ADR-0029");
            sb.AppendLine("            return Session.SendAndFlushAsync(new global::DRPC.Shared.Message.ProcedureCallRequestMessage(0, global::UniNet.Core.Hosting.UniNetWireIds.DisconnectNotice, payload), global::DRPC.Shared.Network.RpcDeliveryMap.ToSendOptions(global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void UniNetSend(int methodId, byte[] payload, global::DRPC.RpcDeliveryMode mode)");
            sb.AppendLine($"            => FireAndForget({Env}.Server?.TrafficStats is {{ }} __st ? __CountedSend(methodId, payload, mode, __st) : SendRPC(methodId, payload, mode));   // ADR-0029");
            sb.AppendLine("        private global::System.Threading.Tasks.Task __CountedSend(int methodId, byte[] payload, global::DRPC.RpcDeliveryMode mode, global::UniNet.Core.Hosting.UniNetTrafficCounters stats)");
            sb.AppendLine("        {");
            sb.AppendLine("            stats.OnSent(payload.Length);   // ADR-0029");
            sb.AppendLine("            return SendRPC(methodId, payload, mode);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Wire message 10 (ADR-0034) — grace-session resume request. Reattaches ownership on the main thread.</summary>");
            sb.AppendLine("        /// <summary>Wire message 11 (ADR-0035) — server tells clients to load a scene.</summary>");
            sb.AppendLine("        public void SendLoadScene(string sceneName)");
            sb.AppendLine("            => SendLoadScene(sceneName, global::UniNet.Core.Hosting.SceneLoadMode.Replace);   // legacy surface — interface default forwards here from the mode variant");
            sb.AppendLine();
            sb.AppendLine("        public void SendLoadScene(string sceneName, global::UniNet.Core.Hosting.SceneLoadMode mode)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p11;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteByte((byte)mode);   // ADR-0057 — [mode][sceneName] on the wire (Replace/Additive/Unload)");
            sb.AppendLine("                w.WriteString(sceneName);");
            sb.AppendLine("                p11 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Server?.TrafficStats.OnSent(p11.Length);");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.LoadScene, p11, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Wire message 12 (ADR-0035) — client reports the scene is loaded.</summary>");
            sb.AppendLine($"        private static {TaskOfBytes} __SceneLoaded_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var server = {Env}.Server;");
            sb.AppendLine("            server?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 — entry point, BEFORE any guard/parse (a rejected report stays observable as a packet)");
            sb.AppendLine("            if (server != null && !server.AllowsSystemWire(senderConnId))   // pre-auth rate cap — the system wires bypass the CON-001 approval gate by design, so they carry their own per-connection limit");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            if (server != null && !server.IsVersionApproved(senderConnId))   // CON-001 — an undeclared connection owns nothing and receives no data, so its report can do no work; drop it BEFORE queueing");
            sb.AppendLine("            {");
            sb.AppendLine("                server.ReportUnapprovedSystemWire();   // quiet drop — the counter is the only observable");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            if (data == null || data.Length > global::UniNet.Core.Hosting.NetworkServer.MaxSceneLoadedPayloadBytes)   // format bound (int32 UTF8 length prefix + scene name) checked BEFORE parsing — oversized = flood/garbage");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            long generation = server?.CaptureSceneLoadGeneration(senderConnId) ?? -1;   // capture at dispatch receipt, not main-queue processing");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                var scene = r.ReadString();");
            sb.AppendLine("                if (r.Remaining != 0)   // decode mismatch — a valid report consumes the whole payload, never queue trailing bytes");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                }");
            sb.AppendLine($"                {Env}.QueueOnMain(() => server?.OnClientSceneLoaded(senderConnId, scene, generation));   // ADR-0035 / SCN-003");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception)   // malformed/short payload — quiet drop: this is pre-auth, so an unlimited remote-triggered stack-trace log would be a free console-flooding lever");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __ResumeRequest_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var server = {Env}.Server;   // hoisted — the quiet catch below counts the drop on the same reference");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 — entry point, BEFORE any guard/parse: rejected (oversized/malformed/forged) requests stay observable in the byte/packet counters (reflection-null data counts as a 0-byte packet)");
            sb.AppendLine("                if (server != null && !server.AllowsSystemWire(senderConnId))   // pre-auth rate cap — the system wires bypass the CON-001 approval gate by design, so they carry their own per-connection limit");
            sb.AppendLine("                    return global::System.Threading.Tasks.Task.FromResult(" + Empty + ");");
            sb.AppendLine("                if (data == null || data.Length > global::UniNet.Core.Hosting.NetworkServer.MaxResumeRequestPayloadBytes)   // ADR-0041 — format bound (int32 UTF8 length prefix + token = 48 bytes) checked BEFORE parsing: oversized = flood/garbage");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine("                    return global::System.Threading.Tasks.Task.FromResult(" + Empty + ");   // quiet drop — an unauthenticated path; per-message exceptions here would hand an attacker a free console-flooding lever");
            sb.AppendLine("                }");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                string token = r.ReadString();");
            sb.AppendLine($"                {Env}.QueueOnMain(() => server?.ResumeSession(token, senderConnId));   // ADR-0034 — main thread (ownership mutation); wrong/guessed tokens cannot consume the session (ADR-0041)");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception)   // malformed (truncated payload / forged length prefix — the reader throws BEFORE allocating the declared length) — quiet drop for the same flood reason; the entry-point OnReceived above already counted the traffic");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.ReportMalformedSystemWire();   // the only observable for this quiet drop");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Wire message 8 (ADR-0029) — client RTT probe. Records the client-reported RTT and echoes the clock back (wire 9).</summary>");
            sb.AppendLine($"        private {TaskOfBytes} __Ping_Requested(long senderConnId, byte[] data)");   // instance — SendRPC/FireAndForget are hub instance members
            sb.AppendLine("        {");
            sb.AppendLine($"            var server = {Env}.Server;   // hoisted — the guards and the quiet catch all observe the same reference");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 — entry point, BEFORE any guard/parse (a rejected probe stays observable as a packet)");
            sb.AppendLine("                if (server != null && !server.AllowsSystemWire(senderConnId))   // pre-auth rate cap — the system wires bypass the CON-001 approval gate by design, so they carry their own per-connection limit");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                if (data == null || data.Length > global::UniNet.Core.Hosting.NetworkServer.MaxRttReportPayloadBytes)   // format bound (two doubles = 16 bytes + headroom) checked BEFORE parsing — oversized = flood/garbage");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                }");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                double clientClock = r.ReadDouble();");
            sb.AppendLine("                double clientRttMs = r.ReadDouble();");
            sb.AppendLine("                if (r.Remaining != 0)   // decode mismatch — a valid probe consumes the whole payload exactly");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                }");
            sb.AppendLine("                server?.OnClientRttReported(senderConnId, clientRttMs);");
            sb.AppendLine($"                var w = {Writer}.Create();");
            sb.AppendLine("                byte[] p8;");
            sb.AppendLine("                try");
            sb.AppendLine("                {");
            sb.AppendLine("                    w.WriteDouble(clientClock);   // echo the probe origin so the client computes the round trip");
            sb.AppendLine("                    p8 = w.ToArray();");
            sb.AppendLine("                }");
            sb.AppendLine("                finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine("                server?.TrafficStats.OnSent(p8.Length);   // ADR-0029");
            sb.AppendLine("                FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.RttPong, p8, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception)   // malformed/short payload — quiet drop: pre-auth path, an unlimited remote-triggered stack-trace log would be a free console-flooding lever");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.ReportMalformedSystemWire();   // the only observable for this quiet drop");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Wire message 7 (ADR-0028/CON-002) — compares the client's declared protocol version and carries the game credential; a mismatch kicks with VersionMismatch (NetworkServer.OnClientVersionDeclared). The credential is read CONDITIONALLY (Remaining > 0): legacy clients send one string, current clients always append a second (possibly empty) one — cross-version reads stay well-formed.</summary>");
            sb.AppendLine($"        private static {TaskOfBytes} __VersionDeclaration_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var server = {Env}.Server;   // hoisted — traffic counting, the pre-auth guards and the quiet catch share one reference");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 — entry point, BEFORE any guard/parse (a rejected declaration stays observable as a packet)");
            sb.AppendLine("                if (server != null && !server.AllowsSystemWire(senderConnId))   // pre-auth rate cap — the system wires bypass the CON-001 approval gate by design, so they carry their own per-connection limit");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                if (data == null || data.Length > global::UniNet.Core.Hosting.NetworkServer.MaxVersionDeclarationPayloadBytes)");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});   // over-cap declaration quietly dropped — an unauthenticated peer must not drive parsing or allocations (ADR-0041 precedent)");
            sb.AppendLine("                }");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                var version = r.ReadString();");
            sb.AppendLine("                var credential = string.Empty;");
            sb.AppendLine("                if (r.Remaining > 0)   // legacy clients sent only the version — a missing tail reads as an empty credential (CON-002)");
            sb.AppendLine("                    credential = r.ReadString() ?? string.Empty;");
            sb.AppendLine("                if (r.Remaining != 0)   // decode mismatch — a valid declaration consumes the whole payload");
            sb.AppendLine("                {");
            sb.AppendLine("                    server?.ReportMalformedSystemWire();");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                }");
            sb.AppendLine("                if (server != null && !server.OnClientVersionDeclared(senderConnId, version, credential))");
            sb.AppendLine("                if (global::UniNet.Core.Hosting.NetworkServer.ShouldLogVersionMismatch(senderConnId))   // own throttle: first per sender + one per 5 s");
            sb.AppendLine("                {");
            sb.AppendLine("                    string __safeVersion = global::UniNet.Core.Hosting.NetworkServer.SanitizeLogText(version, 64);   // client-supplied: sanitize + cap before it reaches the log");
            sb.AppendLine("                    UnityEngine.Debug.LogWarning($\"[UniNet] 프로토콜 버전 불일치 — 거부: connId={senderConnId} client={__safeVersion} server={server.ExpectedProtocolVersion} (ADR-0028)\");");
            sb.AppendLine("                }");
            sb.AppendLine($"            return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception)   // malformed/short payload — quiet drop: pre-auth path, an unlimited remote-triggered stack-trace log would be a free console-flooding lever");
            sb.AppendLine("            {");
            sb.AppendLine("                server?.ReportMalformedSystemWire();   // the only observable for this quiet drop");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Wire message 15 (REC-002) — the client announces a voluntary stop (ClientStop) so the server skips the grace save");
            sb.AppendLine("        /// for this departure: the leaving client burns its resume token, so a preserved session could never be resumed and would only");
            sb.AppendLine("        /// block orphan adoption. The 0-byte payload's content is IGNORED by contract — the sender's identity rides the channel");
            sb.AppendLine("        /// (UniNetConnId), so a garbage payload can never act on anyone else's session; nothing is parsed or allocated from it.");
            sb.AppendLine("        /// A missing notice (close race) keeps today's grace behavior — best-effort downgrade, wire-6 notice precedent.</summary>");
            sb.AppendLine($"        private static {TaskOfBytes} __IntentionalLeave_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var server = {Env}.Server;");
            sb.AppendLine("                server?.TrafficStats.OnReceived(data?.Length ?? 0);   // ADR-0029 — counted before any guard, like wire 10");
            sb.AppendLine("                if (server != null && !server.AllowsSystemWire(senderConnId))   // pre-auth rate cap — the system wires bypass the CON-001 approval gate by design, so they carry their own per-connection limit");
            sb.AppendLine($"                    return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("                server?.OnIntentionalLeave(senderConnId);   // dispatch thread — volatile flag; the detach path reads it on the main queue");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception)   // best-effort notice — isolated quietly like wire 10's rejection path");
            sb.AppendLine("            {");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            EmitArrayCountReader(sb);
            EmitFireAndForget(sb);
            sb.AppendLine("    }");
            sb.AppendLine();

            // ── client hub ──
            sb.AppendLine("    /// <summary>UniNet generated client hub — system receive handlers + global client table dispatch + sender slot registration.</summary>");
            sb.AppendLine("    internal sealed class UniNetClientHub : global::DRPC.Client.Network.ClientHub<global::DRPC.Shared.Interface.IServerProcedureDeclarations, global::DRPC.Shared.Interface.IClientProcedureDeclarations>, global::UniNet.Core.Hosting.IUniNetClientSender");
            sb.AppendLine("    {");
            // Single source of truth for the wire-13 entry floor: [netId 8][subId 1][methodId 4][len 4] = 17 B. Keep in sync
            // with the writer that builds batches (NetworkServer.FlushBatch) — if the entry layout ever grows, both move.
            sb.AppendLine("        private const int __UniNetBatchEntryMinBytes = 17;   // R1-F13 — minimum wire-13 entry size; sync with FlushBatch's entry layout");
            sb.AppendLine("        public UniNetClientHub(global::System.Func<global::DRPC.Shared.Network.HubBase, global::Communication.Shared.Sessions.ISession> sessionFactory) : base(sessionFactory)");
            sb.AppendLine("        {");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.Welcome, __Welcome_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.Welcome] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.OwnerUpdate, __OwnerUpdate_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.OwnerUpdate] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.Spawn, __Spawn_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.Spawn] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.Destroy, __Destroy_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.Destroy] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.TimeSync, __TimeSync_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.TimeSync] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.DisconnectNotice, __DisconnectNotice_Requested);");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.DisconnectNotice] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.RttPong, __Pong_Requested);   // ADR-0029 — RTT probe echo (server-originated)");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.RttPong] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine("            MethodCallActions.Add(global::UniNet.Core.Hosting.UniNetWireIds.LoadScene, __LoadScene_Requested);   // ADR-0035 — server scene transition");
            sb.AppendLine("            MethodDeliveryModes[global::UniNet.Core.Hosting.UniNetWireIds.LoadScene] = global::DRPC.RpcDeliveryMode.ReliableOrdered;");
            sb.AppendLine($"            foreach (var kv in {Dispatch}.ClientHandlers())");
            sb.AppendLine("            {");
            sb.AppendLine("                MethodCallActions.Add(kv.Key, data =>");
            sb.AppendLine("                {");
            sb.AppendLine($"                    {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine("                    return kv.Value.Handler(0, data);   // server-originated — trusted sender (connId 0)");
            sb.AppendLine("                });");
            sb.AppendLine("                MethodDeliveryModes[kv.Key] = kv.Value.Mode;");
            sb.AppendLine("            }");
            sb.AppendLine($"            {Env}.SetClientSender(this);");
            sb.AppendLine("            SendVersionDeclaration();   // ADR-0028 — declare the protocol version on connect");
            sb.AppendLine("            SendResumeRequest();   // ADR-0034 — resume grace session if we have a stored token");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        private void SendResumeRequest()");
            sb.AppendLine("        {");
            sb.AppendLine($"            var c = {Env}.Client;");
            sb.AppendLine("            if (c == null || string.IsNullOrEmpty(c.SessionToken)) return;   // fresh connection — no resume (empty token = no session, ADR-0041)");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p10;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                w.WriteString(c.SessionToken);   // ADR-0034/0041 — opaque token, never a counter");
            sb.AppendLine("                p10 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Client?.TrafficStats.OnSent(p10.Length);");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.ResumeRequest, p10, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        /// <summary>Declares the local protocol version and game credential to the server (ADR-0028 + CON-002, wire 7) — sent on connect so the server can reject mismatched builds with a VersionMismatch kick and run its approval callback on the credential. Always writes BOTH strings (credential empty when unset); legacy servers stop reading after the version, so the extra tail is harmless to them.</summary>");
            sb.AppendLine("        private void SendVersionDeclaration()");
            sb.AppendLine("        {");
            sb.AppendLine($"            var w = {Writer}.Create();");
            sb.AppendLine("            byte[] p7;");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                w.WriteString({Env}.LocalProtocolVersion ?? global::UniNet.Core.UniNetInfo.Version);");
            sb.AppendLine($"                w.WriteString({Env}.LocalCredential ?? string.Empty);   // CON-002 — game credential; empty when unset");
            sb.AppendLine("                p7 = w.ToArray();");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — pooled writer returned (ToArray already copied)");
            sb.AppendLine($"            {Env}.Client?.TrafficStats.OnSent(p7.Length);   // ADR-0029 — the declaration is a client send too");
            sb.AppendLine("            FireAndForget(SendRPC(global::UniNet.Core.Hosting.UniNetWireIds.VersionDeclaration, p7, global::DRPC.RpcDeliveryMode.ReliableOrdered));");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __Welcome_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine($"                {Env}.Client?.SetLocalConnId(r.ReadInt64());");
            sb.AppendLine($"                if ({Env}.Client != null) {{ {Env}.Client.ServerProtocolVersion = r.ReadString(); {Env}.Client.SessionToken = r.ReadString(); }}   // ADR-0028 version + ADR-0034/0041 opaque token (legacy servers lack both — the catch keeps the Welcome alive)");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload (legacy Welcome without the version) — isolated like the other system handlers");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __OwnerUpdate_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                ulong netId = r.ReadUInt64();");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine("                long owner = r.ReadInt64();");
            sb.AppendLine($"                {Env}.Client?.ApplyOwner(netId, owner);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // RPC-002 — a malformed/short OwnerUpdate must die at the handler boundary like its sibling system handlers, not escape into DRPC dispatch; the fault counter keeps the drop observable even when fault logging is a no-op");
            sb.AppendLine("            {");
            sb.AppendLine($"                {Env}.Client?.CountFaultedPayload();");
            sb.AppendLine($"                {Env}.LogFault(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __Spawn_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                ulong netId = r.ReadUInt64();");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine("                float px = r.ReadSingle(); float py = r.ReadSingle(); float pz = r.ReadSingle();");
            sb.AppendLine("                float qx = r.ReadSingle(); float qy = r.ReadSingle(); float qz = r.ReadSingle(); float qw = r.ReadSingle();");
            sb.AppendLine("                ulong prefabId = r.ReadUInt64();   // spawnable prefab identity (ADR-0024)");
            sb.AppendLine("                byte subCount = r.ReadByte();");
            sb.AppendLine("                var typeKeys = new ulong[subCount];");
            sb.AppendLine("                var states = new byte[subCount][];");
            sb.AppendLine("                for (int i = 0; i < subCount; i++)");
            sb.AppendLine("                {");
            sb.AppendLine("                    typeKeys[i] = r.ReadUInt64();");
            sb.AppendLine("                    int len = r.ReadInt32();");
            sb.AppendLine("                    states[i] = len > 0 ? r.ReadBytes(len).ToArray() : global::System.Array.Empty<byte>();");
            sb.AppendLine("                }");
            sb.AppendLine($"                {Env}.QueueOnMain(() =>");
            sb.AppendLine("                {");
            sb.AppendLine("                    try { global::UniNet.Unity.UniNetSpawn.Apply(netId, px, py, pz, qx, qy, qz, qw, prefabId, subCount, typeKeys, states); }");
            sb.AppendLine("                    catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }   // protects the main-thread pump");
            sb.AppendLine("                });");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated per connection");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __Destroy_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                ulong netId = r.ReadUInt64();");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine($"                {Env}.QueueOnMain(() => global::UniNet.Unity.UniNetSpawn.Remove(netId));");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — same isolation as the spawn handler");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine($"        private static {TaskOfBytes} __TimeSync_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine("                double serverTime = r.ReadDouble();");
            sb.AppendLine("                // Unity's clock is main-thread only — route ApplyServerTime through the main queue (same pattern as the spawn handler)");
            sb.AppendLine("                global::UniNet.Core.Hosting.UniNetEnvironment.QueueOnMain(() =>");
            sb.AppendLine("                    global::UniNet.Core.Hosting.UniNetTime.ApplyServerTime(serverTime));");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated like the system handlers");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __LoadScene_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                var mode = (global::UniNet.Core.Hosting.SceneLoadMode)r.ReadByte();   // ADR-0057");
            sb.AppendLine("                var scene = r.ReadString();");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);");
            sb.AppendLine($"                {Env}.QueueOnMain(() =>");
            sb.AppendLine("                {");
            sb.AppendLine("                    if (mode == global::UniNet.Core.Hosting.SceneLoadMode.Additive)");
            sb.AppendLine("                        global::UniNet.Unity.UniNetManager.OnSceneAdditiveRequested(scene);   // ADR-0057");
            sb.AppendLine("                    else if (mode == global::UniNet.Core.Hosting.SceneLoadMode.Unload)");
            sb.AppendLine("                        global::UniNet.Unity.UniNetManager.OnSceneUnloadRequested(scene);   // ADR-0057");
            sb.AppendLine("                    else");
            sb.AppendLine("                        global::UniNet.Unity.UniNetManager.OnSceneTransitionRequested(scene);   // ADR-0035 (Replace)");
            sb.AppendLine("                });");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __Pong_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                double clientClock = r.ReadDouble();");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine($"                if ({Env}.Client != null)");
            sb.AppendLine("                {");
            sb.AppendLine("                    double nowSec = global::System.Diagnostics.Stopwatch.GetTimestamp() / (double)global::System.Diagnostics.Stopwatch.Frequency;   // thread-safe probe domain (ADR-0029) — Unity clocks are main-thread only and this handler runs on the dispatch thread");
            sb.AppendLine("                    double rttMs = (nowSec - clientClock) * 1000.0;   // ADR-0029 probe round trip");
            sb.AppendLine("                    if (rttMs < 0) rttMs = 0;   // clock clamp, never report a negative trip");
            sb.AppendLine($"                    double prev = {Env}.Client.RoundTripTimeMs;");
            sb.AppendLine($"                    {Env}.Client.RoundTripTimeMs = prev < 0 ? rttMs : prev + 0.25 * (rttMs - prev);   // EMA");
            sb.AppendLine("                }");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated like the other system handlers");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} __DisconnectNotice_Requested(byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine($"                {Env}.Client?.TrafficStats.OnReceived(data.Length);   // ADR-0029");
            sb.AppendLine("                var reason = (global::UniNet.Core.UniNetDisconnectReason)r.ReadByte();");
            sb.AppendLine("                if (global::UniNet.Core.Hosting.UniNetEnvironment.Client != null)");
            sb.AppendLine("                    global::UniNet.Core.Hosting.UniNetEnvironment.Client.LastDisconnectReason = reason;   // ADR-0027 — read by UniNetManager when the transport Disconnected fires");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated like the system handlers");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            foreach (var m in models)
                foreach (var rpc in m.Rpcs)
                    if (rpc.Kind != RpcKind.Server)
                        EmitRequestedHandler(sb, m, rpc, "Client");

            foreach (var m in models)
            {
                if (!m.HasReplicatedFields) continue;
                sb.AppendLine($"        internal static {TaskOfBytes} __Replicate_{SafeNameOf(m)}_Requested(long senderConnId, byte[] data)");
                sb.AppendLine("        {");
                sb.AppendLine("            try");
                sb.AppendLine("            {");
                sb.AppendLine($"                var r = new {Reader}(data);");
                sb.AppendLine("                ulong netId = r.ReadUInt64();");
                sb.AppendLine("                byte subId = r.ReadByte();");
                sb.AppendLine("                byte[] delta = r.ReadBytes(r.Remaining).ToArray();");
                sb.AppendLine($"                var o = {Env}.Client?.Get(netId, subId) as {TypeDisplay2(m)};");
                sb.AppendLine("                if (o != null)");
                sb.AppendLine($"                    {Env}.QueueOnMain(() =>");
                sb.AppendLine("                    {");
                sb.AppendLine("                        try");
                sb.AppendLine("                        {");
                sb.AppendLine($"                            {TypeDisplay2(m)}.__UniNetApplyDelta(o, delta);");
                sb.AppendLine("                        }");
                sb.AppendLine("                        catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }   // version mismatch (e.g. unregistered MessageId) — protects the main-thread pump");
                sb.AppendLine("                    });");
                sb.AppendLine("                return EmptyResponse();");
                sb.AppendLine("            }");
                sb.AppendLine("            catch (global::System.Exception ex)   // RPC-002 — malformed/short payload dies at the handler boundary like the batch receiver's outer catch; the QueueOnMain apply keeps its own inner guard so the double defense matches the batch path");
                sb.AppendLine("            {");
                sb.AppendLine($"                {Env}.Client?.CountFaultedPayload();");
                sb.AppendLine($"                {Env}.LogFault(ex);");
                sb.AppendLine("                return EmptyResponse();");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            // wire 13 — batched replication receiver: routes (netId, subId, methodId, payload) entries through the
            // global applier registry, so any assembly's copy can apply every registered type
            // R1-F13 — one (offset,length) slice struct per entry instead of 4 parallel arrays + a payload copy each.
            sb.AppendLine("        /// <summary>wire 13 — one batch entry as a slice of the received frame: no per-entry payload copy (R1-F13).</summary>");
            sb.AppendLine("        private readonly struct __UniNetBatchEntry");
            sb.AppendLine("        {");
            sb.AppendLine("            public readonly ulong NetId;");
            sb.AppendLine("            public readonly byte SubId;");
            sb.AppendLine("            public readonly int MethodId;");
            sb.AppendLine("            public readonly int Offset;");
            sb.AppendLine("            public readonly int Length;");
            sb.AppendLine("            public __UniNetBatchEntry(ulong netId, byte subId, int methodId, int offset, int length)");
            sb.AppendLine("            {");
            sb.AppendLine("                NetId = netId; SubId = subId; MethodId = methodId; Offset = offset; Length = length;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        internal static " + TaskOfBytes + " __ReplicateBatch_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                int count = r.ReadUInt16();");
            sb.AppendLine("                if (count > r.Remaining / __UniNetBatchEntryMinBytes)   // R1-F13 — a forged count dies BEFORE the array allocation instead of renting one from remote input");
            sb.AppendLine("                    throw new global::System.IO.InvalidDataException(\"[UniNet] 배치 엔트리 개수가 남은 페이로드를 초과합니다\");");
            sb.AppendLine("                var entries = new __UniNetBatchEntry[count];   // ONE struct array of (offset,length) slices — no 4 parallel arrays, no per-entry payload copy");
            sb.AppendLine("                for (int i = 0; i < count; i++)");
            sb.AppendLine("                {");
            sb.AppendLine("                    ulong netId = r.ReadUInt64();");
            sb.AppendLine("                    byte subId = r.ReadByte();");
            sb.AppendLine("                    int methodId = r.ReadInt32();");
            sb.AppendLine("                    int len = r.ReadInt32();");
            sb.AppendLine("                    int offset = 0;");
            sb.AppendLine("                    if (len > 0)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        offset = data.Length - r.Remaining;   // payload start inside the ORIGINAL frame");
            sb.AppendLine("                        r.ReadBytes(len);   // view only — advances and bounds-checks (EndOfStreamException on a forged length); the bytes are NOT copied");
            sb.AppendLine("                    }");
            sb.AppendLine("                    else len = 0;   // zero/negative length = an explicitly empty payload (the previous Array.Empty<byte>() contract)");
            sb.AppendLine("                    entries[i] = new __UniNetBatchEntry(netId, subId, methodId, offset, len);");
            sb.AppendLine("                }");
            sb.AppendLine("                // OWNERSHIP — the slices point INTO `data`, so the frame must outlive the main-queue hop: DRPC hands each");
            sb.AppendLine("                // dispatch its own ProcedureCallRequestMessage.ParameterData, deserialized into a FRESH byte[] per message");
            sb.AppendLine("                // (never a pooled or reused buffer), and nothing rewrites it after dispatch. Holding the reference here is");
            sb.AppendLine("                // therefore safe, and it is what lets the per-entry copy go (R1-F13).");
            sb.AppendLine("                var frame = data;");
            sb.AppendLine($"                {Env}.QueueOnMain(() =>");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var client = {Env}.Client;");
            sb.AppendLine("                    for (int i = 0; i < entries.Length; i++)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        var entry = entries[i];");
            sb.AppendLine("                        try");
            sb.AppendLine("                        {");
            sb.AppendLine("                            var o = client?.Get(entry.NetId, entry.SubId);");
            sb.AppendLine("                            if (o == null || !global::UniNet.Core.Hosting.UniNetBatchRegistry.TryGet(entry.MethodId, out var apply))   // FR-06 — no live object at the slot or unregistered methodId: observed, never a silent skip");
            sb.AppendLine("                            {");
            sb.AppendLine($"                                {Env}.CountDroppedReplicateEntry();");
            sb.AppendLine("                                continue;");
            sb.AppendLine("                            }");
            sb.AppendLine("                            if (entry.Length == 0) continue;   // an explicitly empty payload applies nothing");
            sb.AppendLine("                            var rr = new " + Reader + "(new global::System.ReadOnlySpan<byte>(frame, entry.Offset, entry.Length));   // decode the slice in place — no copy");
            sb.AppendLine("                            apply(o, ref rr);");
            sb.AppendLine("                        }");
            sb.AppendLine("                        catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }   // version mismatch — protects the main-thread pump and the rest of the batch");
            sb.AppendLine("                    }");
            sb.AppendLine("                });");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated per connection");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            // REC-001 — wire 14 receiver: applies the resume result on the client (dispatch thread — the event fires
            // there; subscribers marshal). Registered via RegisterClient(14, ...) alongside wire 13.
            sb.AppendLine("        /// <summary>Wire 14 (REC-001) — grace-session resume result: applies it to the client and raises ResumeResultReceived.</summary>");
            sb.AppendLine("        internal static " + TaskOfBytes + " __ResumeResult_Requested(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                bool ok = r.ReadBoolean();");
            sb.AppendLine("                byte reason = r.ReadByte();");
            sb.AppendLine("                double retryMs = r.ReadDouble();");
            sb.AppendLine($"                {Env}.Client?.ApplyResumeResult(ok, reason, retryMs);   // sets LastResumeResult, arms/disarms the retry window, raises the event (dispatch thread)");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated per connection");
            sb.AppendLine("            {");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("                return EmptyResponse();");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine("        public void UniNetSend(int methodId, byte[] payload, global::DRPC.RpcDeliveryMode mode)");
            sb.AppendLine($"            => FireAndForget({Env}.Client?.TrafficStats is {{ }} __st ? __CountedSend(methodId, payload, mode, __st) : SendRPC(methodId, payload, mode));   // ADR-0029");
            sb.AppendLine("        private global::System.Threading.Tasks.Task __CountedSend(int methodId, byte[] payload, global::DRPC.RpcDeliveryMode mode, global::UniNet.Core.Hosting.UniNetTrafficCounters stats)");
            sb.AppendLine("        {");
            sb.AppendLine("            stats.OnSent(payload.Length);   // ADR-0029");
            sb.AppendLine("            return SendRPC(methodId, payload, mode);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        private static {TaskOfBytes} EmptyResponse()");
            sb.AppendLine($"            => global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine();
            EmitArrayCountReader(sb);
            EmitFireAndForget(sb);
            sb.AppendLine("    }");
            sb.AppendLine();

            // factory + registration hook
            sb.AppendLine("    internal sealed class __UniNetHubFactory : global::UniNet.Core.Hosting.UniNetHubFactory");
            sb.AppendLine("    {");
            sb.AppendLine("        public override global::DRPC.Shared.Network.HubBase CreateServerHub(global::Communication.Shared.Channels.IMessageChannel channel)");
            sb.AppendLine("            => new UniNetServerHub(h => global::DRPC.Shared.Network.HubSessionFactory.CreateRudpSession(channel, h));");
            sb.AppendLine();
            sb.AppendLine("        public override global::DRPC.Shared.Network.HubBase CreateClientHub(global::Communication.Shared.Channels.IMessageChannel channel)");
            sb.AppendLine("            => new UniNetClientHub(h => global::DRPC.Shared.Network.HubSessionFactory.CreateRudpSession(channel, h));");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine($"    {regVisibility} static class {regType}");
            sb.AppendLine("    {");
            sb.AppendLine("        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterAssembliesLoaded)]");
            sb.AppendLine("        public static void Register()");
            sb.AppendLine("        {");
            sb.AppendLine($"            {Env}.RegisterHubFactory(new __UniNetHubFactory());");

            foreach (var m in models)
            {
                foreach (var rpc in m.Rpcs)
                {
                    string table = rpc.Kind == RpcKind.Server ? "Server" : "Client";
                    sb.AppendLine($"            {Dispatch}.Register{table}({Fnv.MethodId(rpc.IdKey)}, {(rpc.Kind == RpcKind.Server ? "UniNetServerHub" : "UniNetClientHub")}.__Req_{SafeNameOf(m)}_{rpc.Name}, global::DRPC.RpcDeliveryMode.{rpc.Delivery});");
                }
                if (m.HasReplicatedFields)
                {
                    sb.AppendLine($"            {Dispatch}.RegisterClient({Fnv.MethodId(m.FullName + ".__Replicate")}, UniNetClientHub.__Replicate_{SafeNameOf(m)}_Requested, global::DRPC.RpcDeliveryMode.ReliableOrdered);");
                    sb.AppendLine($"            global::UniNet.Core.Hosting.UniNetTypeRegistry.Register(typeof({TypeDisplay2(m)}), new __{SafeNameOf(m)}Replication());");
                    sb.AppendLine($"            global::UniNet.Core.Hosting.UniNetBatchRegistry.Register({Fnv.MethodId(m.FullName + ".__Replicate")}, (global::System.Object o, ref {Reader} r) => {TypeDisplay2(m)}.__UniNetApplyIn(({TypeDisplay2(m)})o, ref r));   // batched replication (wire 13)");
                }
                sb.AppendLine($"            global::UniNet.Core.Hosting.UniNetSpawnRegistry.Register(typeof({TypeDisplay2(m)}), global::UniNet.Core.Hosting.Fnv1a.Hash64(\"{m.FullName}\"));   // sub-slot verification key (ADR-0024 — prefab-identity spawning, no factory)");
            }

            sb.AppendLine($"            {Dispatch}.RegisterClient(global::UniNet.Core.Hosting.UniNetWireIds.ReplicateBatch, UniNetClientHub.__ReplicateBatch_Requested, global::DRPC.RpcDeliveryMode.ReliableOrdered);   // wire 13 — batched replication (idempotent across assemblies)");

            sb.AppendLine($"            {Dispatch}.RegisterClient(global::UniNet.Core.Hosting.UniNetWireIds.ResumeResult, UniNetClientHub.__ResumeResult_Requested, global::DRPC.RpcDeliveryMode.ReliableOrdered);   // REC-001 — wire 14, resume result (idempotent across assemblies)");

            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
        }

        static void EmitRequestedHandler(StringBuilder sb, TypeModel m, RpcModel rpc, string side)
        {
            string dispatchPrefix = rpc.Kind == RpcKind.Multicast ? "__UniNetClientDispatch_Multicast_" : "__UniNetClientDispatch_";
            string callArgs = rpc.Parameters.Count > 0 ? ", " + PrivateArgList(rpc) : "";   // F13 — restore locals are ordinal aliases, the dispatch call names them the same way
            string envSlot = side == "Server" ? $"{Env}.Server" : $"{Env}.Client";

            string reqName = $"__Req_{SafeNameOf(m)}_{rpc.Name}";
            sb.AppendLine($"        internal static {TaskOfBytes} {reqName}(long senderConnId, byte[] data)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                var r = new {Reader}(data);");
            sb.AppendLine("                ulong netId = r.ReadUInt64();");
            sb.AppendLine("                byte subId = r.ReadByte();");
            var argIndex = 0;
            foreach (var p in rpc.Parameters)
            {
                string alias = ArgAlias(argIndex++);   // F13 — restored arguments never reuse the user's parameter names
                if (p.IsMessage)
                    sb.AppendLine($"                var {alias} = ({KeywordOrGlobal(p.Type)})global::MessageProtocol.Serialize.MessageSerializer.DeserializeFromReader(ref r);");
                else
                {
                    // GEN-004 — Vector/Quaternion/1-D collection args read back through the mirrored codec (EmitArgRead)
                    var reads = EmitArgRead(p.Type, alias)
                        ?? throw new System.InvalidOperationException($"generator bug: unsupported RPC argument '{p.Type.ToDisplayString()}' reached emit — the Parser's IsRpcArgSupported gate missed it");
                    foreach (var stmt in reads)
                        sb.AppendLine("                " + stmt);
                }
            }
            // FR-03 — the frame is exactly [netId][subId][args]: a fully-decoded-but-misaligned payload (wrong collection
            // count, trailing bytes) must never reach the game implementation. MessageBufferReader throws on over-read
            // (the catch below isolates that); this check rejects the under-consumed case the reader cannot detect.
            sb.AppendLine("                if (r.Remaining != 0)");
            sb.AppendLine("                    throw new global::System.IO.InvalidDataException($\"[UniNet] RPC payload decode mismatch — {r.Remaining} trailing byte(s); implementation not invoked\");");
            sb.AppendLine($"                var o = {envSlot}?.Get(netId, subId) as {TypeDisplay2(m)};");
            sb.AppendLine("                if (o != null)");
            sb.AppendLine("                {");
            if (rpc.Kind == RpcKind.Server)
            {
                string dispatchCall = $"{TypeDisplay2(m)}.__UniNetServerDispatch_{rpc.Name}(o, senderConnId{callArgs})";
                if (rpc.HasValidate)
                    sb.AppendLine($"                    {Env}.QueueOnMain(async () => await {dispatchCall});");
                else
                    sb.AppendLine($"                    {Env}.QueueOnMain(() => {dispatchCall});");
            }
            else
                sb.AppendLine($"                    {Env}.QueueOnMain(() => {TypeDisplay2(m)}.{dispatchPrefix}{rpc.Name}(o{callArgs}));");
            sb.AppendLine("                }");
            sb.AppendLine($"                else {Env}.CountDroppedReplicateEntry();   // FR-06 — no live object at (netId, subId): observed (DroppedReplicateEntries), never a silent skip");
            sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
            sb.AppendLine("            }");
            if (side == "Server")
            {
                // S2 (audit R1-F23) — malformed game ServerRpc: quiet drop. The old catch logged a full stack trace PER PACKET,
                // which an approved-but-malicious client could drive at will; the counter is now the only unconditional
                // observable (same contract the pre-auth system wires already follow).
                // R2-F04 (audit) — the drop is now attributed: the catch passes the EXCEPTION TYPE NAME as the cause, and the
                // throttled decision (own sender+cause set, own 5 s window, 8192 cap, monotonic clock) allows one warning per
                // sender+cause plus at most one global every 5 s. Operators can distinguish a developer defect (a serializer
                // mismatch — always the same type, always the same sender) from hostile garbage (varying types, many senders)
                // without handing an attacker a per-packet log lever. The counter still counts EVERY drop.
                sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — quiet drop (S2/R1-F23) + throttled cause log (R2-F04): an approved client could otherwise drive one stack trace per packet");
                sb.AppendLine("            {");
                sb.AppendLine($"                if ({envSlot}?.ReportMalformedServerRpc(senderConnId, ex.GetType().Name) == true)   // R3-F07 - ONE call counts this drop and decides the throttled log (own sender+cause set, own 5 s window; first drop per sender+cause, then at most one global log per 5 s)");
                sb.AppendLine("                    UnityEngine.Debug.LogWarning($\"[UniNet] ServerRpc 드롭 — malformed ({ex.GetType().Name}): connId={senderConnId}\");");
                sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
                sb.AppendLine("            }");
            }
            else
            {
                sb.AppendLine("            catch (global::System.Exception ex)   // malformed/short payload — isolated per connection");
                sb.AppendLine("            {");
                sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
                sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromResult({Empty});");
                sb.AppendLine("            }");
            }
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        static void EmitArrayCountReader(StringBuilder sb)
        {
            sb.AppendLine($"        private static int __UniNetReadArrayCount(ref {Reader} r)");
            sb.AppendLine("        {");
            sb.AppendLine("            int count = r.ReadUInt16();");
            sb.AppendLine("            if (count > r.Remaining)");
            sb.AppendLine("                throw new global::System.IO.InvalidDataException(\"[UniNet] RPC 배열 개수가 남은 페이로드를 초과합니다\");");
            sb.AppendLine("            return count;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        static void EmitFireAndForget(StringBuilder sb)
        {
            // After Stop/reconnect, leftover sends on an already-closed session fail with InvalidOperationException —
            // benign shutdown noise with no functional impact, so downgrade to a warning; other exceptions keep their level (never swallowed).
            sb.AppendLine("        private void FireAndForget(global::System.Threading.Tasks.Task task)");
            sb.AppendLine("            => task.ContinueWith(t =>");
            sb.AppendLine("        {");
            sb.AppendLine("            var ex = t.Exception?.InnerException ?? (global::System.Exception)t.Exception;");
            sb.AppendLine("            if (ex is global::System.InvalidOperationException)");
            sb.AppendLine("                UnityEngine.Debug.LogWarning(\"[UniNet] 송신 실패(정지·재접속 경로의 정상 종료 노이즈): \" + ex.Message);");
            sb.AppendLine("            else");
            sb.AppendLine("                UnityEngine.Debug.LogException(ex);");
            sb.AppendLine("        }, global::System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);");
        }

        // ── replication handlers ─────────────────────────────────

        static void EmitReplicationHandlers(StringBuilder sb, List<TypeModel> models, string ns)
        {
            sb.AppendLine($"namespace {ns}");
            sb.AppendLine("{");
            foreach (var m in models)
            {
                if (!m.HasReplicatedFields) continue;
                sb.AppendLine($"    internal sealed class __{SafeNameOf(m)}Replication : global::UniNet.Core.Hosting.UniNetReplicationHandler");
                sb.AppendLine("    {");
                sb.AppendLine($"        public __{SafeNameOf(m)}Replication()");
                sb.AppendLine("        {");
                sb.AppendLine($"            MethodId = {Fnv.MethodId(m.FullName + ".__Replicate")};");
                sb.AppendLine("            HasFields = true;");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        public override void InitSnapshot(global::UniNet.Core.Hosting.NetworkServer.SubObjectEntry sub)");
                sb.AppendLine($"            => sub.Snapshot = {TypeDisplay2(m)}.__UniNetSnapshot(({TypeDisplay2(m)})sub.Instance);");
                sb.AppendLine();
                sb.AppendLine("        public override void InitClientSnapshot(object instance)");
                sb.AppendLine($"            => {TypeDisplay2(m)}.__UniNetInitSeen(({TypeDisplay2(m)})instance);");
                sb.AppendLine();
                sb.AppendLine("        public override (byte[] Owner, byte[] Others) CompareAndWriteDelta(global::UniNet.Core.Hosting.NetworkServer.SubObjectEntry sub)");
                sb.AppendLine("        {");
                sb.AppendLine($"            var o = ({TypeDisplay2(m)})sub.Instance;");
                sb.AppendLine($"            byte[] owner = {TypeDisplay2(m)}.__UniNetWriteDelta(o, sub.Snapshot, {TypeDisplay2(m)}.__UniNetDeltaMaskOwner);");
                sb.AppendLine($"            byte[] others = {TypeDisplay2(m)}.__UniNetDeltaMaskOther == {TypeDisplay2(m)}.__UniNetDeltaMaskOwner");
                sb.AppendLine($"                ? owner   // no conditional fields — reuse the same payload (computed once on the hot path)");
                sb.AppendLine($"                : {TypeDisplay2(m)}.__UniNetWriteDelta(o, sub.Snapshot, {TypeDisplay2(m)}.__UniNetDeltaMaskOther);");
                sb.AppendLine($"            if (owner != null || others != null) sub.Snapshot = {TypeDisplay2(m)}.__UniNetSnapshot(o);");
                sb.AppendLine("            return (owner, others);");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        public override byte[] WriteFull(object instance, bool isOwner)");
                sb.AppendLine($"            => {TypeDisplay2(m)}.__UniNetWriteFull(({TypeDisplay2(m)})instance, isOwner ? {TypeDisplay2(m)}.__UniNetFullMaskOwner : {TypeDisplay2(m)}.__UniNetFullMaskOther);");
                sb.AppendLine();
                sb.AppendLine("        public override void ApplyDelta(object instance, ref global::MessageProtocol.Serialize.MessageBufferReader reader)");
                sb.AppendLine($"            => {TypeDisplay2(m)}.__UniNetApplyIn(({TypeDisplay2(m)})instance, ref reader);");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
            sb.AppendLine("}");
        }

        static string SnapshotFields(TypeModel m)
        {
            var parts = new List<string>();
            foreach (var f in m.ReplicatedFields)
            {
                if (f.IsCollection)
                {
                    // shadow snapshot — a List copy so element-level diffing works (FastArray, ADR-0020); null field counts as empty
                    parts.Add($"(o.{f.Name} == null ? new global::System.Collections.Generic.List<{KeywordOrGlobal(f.ElementType!)}>() : new global::System.Collections.Generic.List<{KeywordOrGlobal(f.ElementType!)}>(o.{f.Name}))");
                }
                else
                    parts.Add($"o.{f.Name}");
            }
            return string.Join(", ", parts);
        }
    }
}
