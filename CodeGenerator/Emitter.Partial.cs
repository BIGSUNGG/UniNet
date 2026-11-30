using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

        // ── user type partial extensions ─────────────────────────

        static void EmitTypePartials(StringBuilder sb, List<TypeModel> models, string ns)
        {
            foreach (var m in models)
            {
                if (m.Namespace != null)
                {
                    sb.AppendLine($"namespace {m.Namespace}");
                    sb.AppendLine("{");
                }

                // GEN-002 — nested NetworkBehaviour: wrap the body in the containing class chain (outermost first) so the
                // emitted partial merges with the user's nested declaration. Emitting it top-level instead spawned a
                // phantom type whose members never merged with the real one (CS1061 at call sites, CS0101 on name clash).
                // Containers must be partial too — a non-partial container would collide with this emit (CS0260).
                foreach (var outer in m.ContainingTypes)
                {
                    sb.AppendLine($"    partial class {outer}");
                    sb.AppendLine("    {");
                }

                sb.AppendLine($"    partial class {m.Name}");
                sb.AppendLine("    {");
                sb.AppendLine("        internal object[] __uninetSeen;");
                sb.AppendLine();

                foreach (var rpc in m.Rpcs)
                {
                    int id = Fnv.MethodId(rpc.IdKey);
                    string callArgs = rpc.Parameters.Count > 0 ? ", " + ArgList(rpc) : "";

                    // F13 — public bodies keep the user's parameter names; generated locals there take a safe name only
                    // on an actual collision with this RPC's parameters (private surfaces use ordinal aliases instead).
                    var taken = new HashSet<string>();
                    foreach (var p in rpc.Parameters) taken.Add(p.Name);
                    string serverL = SafeLocal("server", taken), senderL = SafeLocal("sender", taken);
                    string connL = SafeLocal("conn", taken), chL = SafeLocal("ch", taken);
                    string ownerL = SafeLocal("owner", taken), connIdL = SafeLocal("connId", taken);

                    // argument encoder (shared by all RPC kinds)
                    sb.AppendLine($"        internal static byte[] __UniNetEncode_{rpc.Name}(ulong netId, byte subId{PrivateParamsSignature(rpc)})");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var w = {Writer}.Create();");   // R1-F09 — pooled writer: try/finally below (the codecs take it by ref — CS1657 forbids using var here)
                    sb.AppendLine("            try");
                    sb.AppendLine("            {");
                    sb.AppendLine("                w.WriteUInt64(netId);");
                    sb.AppendLine("                w.WriteByte(subId);");
                    var argIndex = 0;
                    foreach (var p in rpc.Parameters)
                    {
                        string alias = ArgAlias(argIndex++);   // F13 — private surface parameter, never the user's name
                        if (p.IsMessage)
                            sb.AppendLine($"                global::MessageProtocol.Serialize.MessageSerializer.SerializeToWriter({alias}, ref w);   // [Message] — includes the MessageId header (polymorphism)");
                        else
                        {
                            // GEN-004 — Vector/Quaternion/1-D collection args emit multi-statement codecs (EmitArgWrite)
                            var writes = EmitArgWrite(p.Type, alias)
                                ?? throw new System.InvalidOperationException($"generator bug: unsupported RPC argument '{p.Type.ToDisplayString()}' reached emit — the Parser's IsRpcArgSupported gate missed it");
                            foreach (var stmt in writes)
                                sb.AppendLine("                " + stmt);
                        }
                    }
                    sb.AppendLine("                return w.ToArray();");
                    sb.AppendLine("            }");
                    sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)");
                    sb.AppendLine("        }");
                    sb.AppendLine();

                    if (rpc.Kind == RpcKind.Server)
                    {
                        sb.AppendLine($"        {rpc.Accessibility} partial void {rpc.Name}({ParamsDeclaration(rpc)})");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            var {serverL} = {Env}.Server;");
                        sb.AppendLine($"            if ({serverL} != null && this.IsServer)");
                        sb.AppendLine("            {");
                        if (rpc.HasValidate)
                            sb.AppendLine($"                {Env}.QueueOnMain(async () => await __UniNetServerDispatch_{rpc.Name}(this, 0{callArgs}));");
                        else
                            sb.AppendLine($"                {Env}.QueueOnMain(() => __UniNetServerDispatch_{rpc.Name}(this, 0{callArgs}));");
                        sb.AppendLine("                return;");
                        sb.AppendLine("            }");
                        sb.AppendLine($"            var {senderL} = {Env}.ClientSender;");
                        sb.AppendLine($"            if ({senderL} != null)");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                {senderL}.UniNetSend({id}, __UniNetEncode_{rpc.Name}(this.NetId, this.SubId{callArgs}), global::DRPC.RpcDeliveryMode.{rpc.Delivery});");
                        sb.AppendLine("                return;");
                        sb.AppendLine("            }");
                        sb.AppendLine("            // offline — run the implementation locally");
                        if (rpc.HasValidate)
                            sb.AppendLine($"            _ = __UniNetServerDispatch_{rpc.Name}(this, 0{callArgs});");
                        else
                            sb.AppendLine($"            __UniNetServerDispatch_{rpc.Name}(this, 0{callArgs});");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                        sb.AppendLine($"        internal static {(rpc.HasValidate ? "async global::System.Threading.Tasks.Task" : "void")} __UniNetServerDispatch_{rpc.Name}({m.Name} o, long senderConnId{PrivateParamsSignature(rpc)})");
                        sb.AppendLine("        {");
                        sb.AppendLine("            try");
                        sb.AppendLine("            {");
                        if (rpc.RequireOwnership)
                        {
                            // ServerRpc ownership enforcement (see ADR-0016) — senderConnId 0 is the local authority path (server/host/offline direct call) and is excluded from the check.
                            sb.AppendLine("                if (senderConnId != 0)");
                            sb.AppendLine("                {");
                            sb.AppendLine($"                    var server = {Env}.Server;");
                            sb.AppendLine("                    long owner = server != null ? server.GetOwner(o.NetId) : 0;");
                            sb.AppendLine("                    if (owner != senderConnId)");
                            sb.AppendLine("                    {");
                            sb.AppendLine("                        if (global::UniNet.Core.Hosting.NetworkServer.ReportServerRpcRejection(senderConnId))   // log rate limit — first per sender + one per 5s globally");
                            sb.AppendLine($"                            UnityEngine.Debug.LogWarning($\"[UniNet] ServerRpc 거부 — 비소유 발신: {rpc.IdKey} netId={{o.NetId}} sender={{senderConnId}} owner={{owner}}\");");
                            sb.AppendLine("                        return;");
                            sb.AppendLine("                    }");
                            sb.AppendLine("                }");
                        }
                        // ADR-0056 — the trailing RpcSender parameter (when declared) is injected from the transport-assigned
                        // senderConnId — never serialized, never client-supplied. Local authority calls pass 0 (IsLocal).
                        string senderArg = "new global::UniNet.Core.Hosting.RpcSender(senderConnId)";
                        string validateSuffix = rpc.ValidateHasSender ? ", " + senderArg : "";
                        string implSuffix = rpc.ImplHasSender ? ", " + senderArg : "";
                        if (rpc.HasValidate)
                            sb.AppendLine($"                if (!await o.{rpc.Name}_Validate({PrivateArgList(rpc)}{validateSuffix})) return;");
                        if (rpc.RequireOwnership && rpc.HasValidate)
                        {
                            // ARCH-001 — Validate is an await point: the pre-await ownership check only proves that the sender was
                            // the owner when the frame ARRIVED. A transfer (or disconnect) landing inside the await must not let the
                            // old owner run the implementation, so re-check on the far side of the gap. Same drop path/counter as
                            // the arrival check (no new observable).
                            sb.AppendLine("                if (senderConnId != 0)");
                            sb.AppendLine("                {");
                            sb.AppendLine($"                    var server = {Env}.Server;");
                            sb.AppendLine("                    long owner = server != null ? server.GetOwner(o.NetId) : 0;");
                            sb.AppendLine("                    if (owner != senderConnId)");
                            sb.AppendLine("                    {");
                            sb.AppendLine("                        if (global::UniNet.Core.Hosting.NetworkServer.ReportServerRpcRejection(senderConnId))");
                            sb.AppendLine($"                            UnityEngine.Debug.LogWarning($\"[UniNet] ServerRpc 거부 — Validate 대기 중 소유권 이탈: {rpc.IdKey} netId={{o.NetId}} sender={{senderConnId}} owner={{owner}}\");");
                            sb.AppendLine("                        return;");
                            sb.AppendLine("                    }");
                            sb.AppendLine("                }");
                        }
                        sb.AppendLine($"                o.{rpc.Name}_Implementation({PrivateArgList(rpc)}{implSuffix});");
                        sb.AppendLine("            }");
                        sb.AppendLine("            catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                    else if (rpc.Kind == RpcKind.Client)
                    {
                        sb.AppendLine($"        {rpc.Accessibility} partial void {rpc.Name}({ParamsDeclaration(rpc)})");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            var {serverL} = {Env}.Server;");
                        sb.AppendLine($"            if ({serverL} != null && this.IsServer)");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                foreach (var {connL} in {serverL}.SnapshotConnections())");
                        sb.AppendLine($"                    if ({connL}.CanReceiveGameData && {connL}.Channel is global::UniNet.Core.Hosting.IUniNetSystemChannel {chL})   // FR-01 — approved, not disconnected, not scene-held (system handshake unaffected)");
                        sb.AppendLine($"                        {chL}.UniNetSend({id}, __UniNetEncode_{rpc.Name}(this.NetId, this.SubId{callArgs}), global::DRPC.RpcDeliveryMode.{rpc.Delivery});");
                        sb.AppendLine("            }");
                        sb.AppendLine("            // called on a client: server-authoritative — nothing to send");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                        // RPC-001 — targeted companion {Name}To(connId, args): single-connection send (FishNet TargetRpc parity).
                        // Same methodId/payload/delivery as the broadcast (encode reuse) — wire unchanged, receiver side untouched.
                        // F13 — the recipient parameter keeps the name connId unless a user argument already owns it.
                        sb.AppendLine($"        {rpc.Accessibility} void {rpc.Name}To(long {connIdL}{ParamsSignature(rpc)})");   // regular method — no user declaration pairs with it (CS0759); collision = CS0111 (accepted, R2)
                        sb.AppendLine("        {");
                        sb.AppendLine($"            var {serverL} = {Env}.Server;");
                        sb.AppendLine($"            if ({serverL} != null && this.IsServer)");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                foreach (var {connL} in {serverL}.SnapshotConnections())");
                        sb.AppendLine("                {");
                        sb.AppendLine($"                    if ({connL}.ConnId != {connIdL}) continue;");
                        sb.AppendLine($"                    if (!{connL}.CanReceiveGameData || !({connL}.Channel is global::UniNet.Core.Hosting.IUniNetSystemChannel {chL})) return;   // FR-01 — known but unapproved/scene-held/unsendable: no exception, no send, no queue/replay");
                        sb.AppendLine($"                    {chL}.UniNetSend({id}, __UniNetEncode_{rpc.Name}(this.NetId, this.SubId{callArgs}), global::DRPC.RpcDeliveryMode.{rpc.Delivery});");
                        sb.AppendLine("                    return;   // targeted — exactly one send");
                        sb.AppendLine("                }");
                        sb.AppendLine("                return;   // unknown connId — no exception, no send");
                        sb.AppendLine("            }");
                        sb.AppendLine("            // called on a client: server-authoritative — nothing to send");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                        // RPC-001 — targeted companion {Name}ToOwner(args): owner-only send (UE owner ClientRpc parity). Reuses the To path.
                        sb.AppendLine($"        {rpc.Accessibility} void {rpc.Name}ToOwner({ParamsDeclaration(rpc)})");   // regular method — same reasoning as To
                        sb.AppendLine("        {");
                        sb.AppendLine($"            var {serverL} = {Env}.Server;");
                        sb.AppendLine($"            if ({serverL} != null && this.IsServer)");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                var {ownerL} = {serverL}.GetOwner(this.NetId);");
                        sb.AppendLine($"                if ({ownerL} == 0)");
                        sb.AppendLine("                {");
                        sb.AppendLine($"                    UnityEngine.Debug.LogWarning($\"[UniNet] {m.Name}.{rpc.Name}ToOwner — 소유자 미배정(netId={{this.NetId}}): 송신 생략\");   // low-frequency programming error signal — no rate limit");
                        sb.AppendLine("                    return;");
                        sb.AppendLine("                }");
                        sb.AppendLine($"                {rpc.Name}To({ownerL}{callArgs});");
                        sb.AppendLine("                return;");
                        sb.AppendLine("            }");
                        sb.AppendLine("            // called on a client: server-authoritative — nothing to send");
                        sb.AppendLine("        }");
                        sb.AppendLine();
sb.AppendLine($"        internal static void __UniNetClientDispatch_{rpc.Name}({m.Name} o{PrivateParamsSignature(rpc)})");
sb.AppendLine("        {");
sb.AppendLine("            try");
sb.AppendLine("            {");
sb.AppendLine($"            o.{rpc.Name}_Implementation({PrivateArgList(rpc)});");
sb.AppendLine("            }");
sb.AppendLine("            catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }   // protects the main-thread pump — mirrors the server dispatch");
sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                    else // Multicast
                    {
                        sb.AppendLine($"        {rpc.Accessibility} partial void {rpc.Name}({ParamsDeclaration(rpc)})");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            {rpc.Name}_Implementation({ArgList(rpc)});   // always runs locally (server included)");
                        sb.AppendLine($"            var {serverL} = {Env}.Server;");
                        sb.AppendLine($"            if ({serverL} != null && this.IsServer)");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                foreach (var {connL} in {serverL}.SnapshotConnections())");
                        sb.AppendLine($"                    if ({connL}.CanReceiveGameData && {connL}.Channel is global::UniNet.Core.Hosting.IUniNetSystemChannel {chL})   // FR-01 — local execution above is unaffected; network send only to eligible connections");
                        sb.AppendLine($"                        {chL}.UniNetSend({id}, __UniNetEncode_{rpc.Name}(this.NetId, this.SubId{callArgs}), global::DRPC.RpcDeliveryMode.{rpc.Delivery});");
                        sb.AppendLine("            }");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                        sb.AppendLine($"        internal static void __UniNetClientDispatch_Multicast_{rpc.Name}({m.Name} o{PrivateParamsSignature(rpc)})");
                        sb.AppendLine("        {");
                        sb.AppendLine("            if (o.IsServer) return;   // host: already ran locally on the server — prevents double execution");
                        sb.AppendLine("            try");
                        sb.AppendLine("            {");
                        sb.AppendLine($"                o.{rpc.Name}_Implementation({PrivateArgList(rpc)});");
                        sb.AppendLine("            }");
                        sb.AppendLine("            catch (global::System.Exception e) { UnityEngine.Debug.LogException(e); }   // protects the main-thread pump — mirrors the server dispatch");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                }

                if (m.HasReplicatedFields)
                {
                    sb.AppendLine($"        internal const uint __UniNetDeltaMaskOwner = {DeltaMask(m, MaskUse.Delta, owner: true)}u;");
                    sb.AppendLine($"        internal const uint __UniNetDeltaMaskOther = {DeltaMask(m, MaskUse.Delta, owner: false)}u;");
                    sb.AppendLine($"        internal const uint __UniNetFullMaskOwner = {DeltaMask(m, MaskUse.Full, owner: true)}u;");
                    sb.AppendLine($"        internal const uint __UniNetFullMaskOther = {DeltaMask(m, MaskUse.Full, owner: false)}u;");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static object[] __UniNetSnapshot({m.Name} o)");
                    sb.AppendLine($"            => new object[] {{ {SnapshotFields(m)} }};");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static byte[] __UniNetWriteDelta({m.Name} o, object[] seen, uint includeMask)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            uint mask = 0;");
                    foreach (var f in m.ReplicatedFields)
                    {
                        if (f.IsCollection)
                            sb.AppendLine($"            if (__UniNetCollDirty_{f.Name}(o.{f.Name}, seen != null && seen.Length > {f.Index} ? seen[{f.Index}] : null)) mask |= {1u << f.Index}u;");
                        else if (f.SerializerType != null && f.HasCustomEquals)
                        {
                            // custom Equals replaces object.Equals — quantization-identical values skip the resend (see ADR-0020).
                            // Per-field variable name (__s{index}) — two or more custom-Equals fields must not collide (CS0128).
                            // Null on EITHER side is handled framework-side (never passed to the user Equals): null↔null suppresses
                            // the resend, null↔value forces it — but the `o.field == null` half is emitted ONLY for nullable-capable
                            // types: a value type without operator== would fail CS0019, and the check is always false there anyway.
                            string nullGuard = f.CanBeNull ? $"__s{f.Index} == null || o.{f.Name} == null" : $"__s{f.Index} == null";
                            sb.AppendLine($"            var __s{f.Index} = seen != null && seen.Length > {f.Index} ? seen[{f.Index}] : null;");
                            sb.AppendLine($"            if ({nullGuard} ? !object.Equals(o.{f.Name}, __s{f.Index}) : !{f.SerializerType}.Equals(o.{f.Name}, ({KeywordOrGlobal(f.Type)})__s{f.Index})) mask |= {1u << f.Index}u;");
                        }
                        else if (f.IsNetworkBehaviourRef)
                            // F06 — identity, not Unity value equality: ReferenceEquals forces a delta when a destroyed reference
                            // is cleared to null (Unity's Equals reports those as equal, which would silently drop the clear).
                            sb.AppendLine($"            if (!global::System.Object.ReferenceEquals(o.{f.Name}, seen != null && seen.Length > {f.Index} ? seen[{f.Index}] : null)) mask |= {1u << f.Index}u;");
                        else
                            sb.AppendLine($"            if (!object.Equals(o.{f.Name}, seen != null && seen.Length > {f.Index} ? seen[{f.Index}] : null)) mask |= {1u << f.Index}u;");
                    }
                    sb.AppendLine("            mask &= includeMask;   // per-audience condition (OwnerOnly/SkipOwner) + InitialOnly excluded");
                    sb.AppendLine("            if (mask == 0) return null;");
                    sb.AppendLine($"            var w = {Writer}.Create();");   // R1-F09 — pooled writer: try/finally below (the codecs take it by ref — CS1657 forbids using var here)
                    sb.AppendLine("            try");
                    sb.AppendLine("            {");
                    sb.AppendLine("                w.WriteUInt32(mask);");
                    foreach (var f in m.ReplicatedFields)
                    {
                        if (f.IsCollection)
                            sb.AppendLine($"                if ((mask & {1u << f.Index}u) != 0) __UniNetCollWrite_{f.Name}(ref w, o.{f.Name}, seen != null && seen.Length > {f.Index} ? seen[{f.Index}] : null);   // FastArray element delta (ADR-0020)");
                        else if (f.SerializerType != null)
                            sb.AppendLine($"                if ((mask & {1u << f.Index}u) != 0) {f.SerializerType}.Write(ref w, o.{f.Name});   // custom serializer — user wire format");
                        else if (f.IsNetworkBehaviourRef)
                            sb.AppendLine($"                if ((mask & {1u << f.Index}u) != 0) global::UniNet.Unity.UniNetReference.Write(ref w, o.{f.Name});   // F06 — reference identity (netId+subId)");
                        else if (f.IsMessage)
                            sb.AppendLine($"                if ((mask & {1u << f.Index}u) != 0) global::MessageProtocol.Serialize.MessageSerializer.SerializeToWriter(o.{f.Name}, ref w);");
                        else
                            sb.AppendLine($"                if ((mask & {1u << f.Index}u) != 0) w.{WriteCall(f.Type)}(" + WriteValue(f.Type, "o." + f.Name) + ");");
                    }
                    sb.AppendLine("                return w.ToArray();");
                    sb.AppendLine("            }");
                    sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static byte[] __UniNetWriteFull({m.Name} o, uint includeMask)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            if (includeMask == 0) return null;");
                    sb.AppendLine($"            var w = {Writer}.Create();");   // R1-F09 — pooled writer: try/finally below (the codecs take it by ref — CS1657 forbids using var here)
                    sb.AppendLine("            try");
                    sb.AppendLine("            {");
                    sb.AppendLine("                w.WriteUInt32(includeMask);");
                    foreach (var f in m.ReplicatedFields)
                    {
                        if (f.IsCollection)
                            sb.AppendLine($"                if ((includeMask & {1u << f.Index}u) != 0) __UniNetCollWriteFull_{f.Name}(ref w, o.{f.Name});   // FastArray full state (ADR-0020)");
                        else if (f.SerializerType != null)
                            sb.AppendLine($"                if ((includeMask & {1u << f.Index}u) != 0) {f.SerializerType}.Write(ref w, o.{f.Name});   // custom serializer — user wire format");
                        else if (f.IsNetworkBehaviourRef)
                            sb.AppendLine($"                if ((includeMask & {1u << f.Index}u) != 0) global::UniNet.Unity.UniNetReference.Write(ref w, o.{f.Name});   // F06 — reference identity (netId+subId)");
                        else if (f.IsMessage)
                            sb.AppendLine($"                if ((includeMask & {1u << f.Index}u) != 0) global::MessageProtocol.Serialize.MessageSerializer.SerializeToWriter(o.{f.Name}, ref w);");
                        else
                            sb.AppendLine($"                if ((includeMask & {1u << f.Index}u) != 0) w.{WriteCall(f.Type)}(" + WriteValue(f.Type, "o." + f.Name) + ");");
                    }
                    sb.AppendLine("                return w.ToArray();");
                    sb.AppendLine("            }");
                    sb.AppendLine("            finally { w.Dispose(); }   // R1-F09 — the rented buffer returns on every path (ToArray already copied)");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static void __UniNetApplyIn({m.Name} o, ref global::MessageProtocol.Serialize.MessageBufferReader reader)");
                    sb.AppendLine("        {");
                    sb.AppendLine("            uint mask = reader.ReadUInt32();");
                    foreach (var f in m.ReplicatedFields)
                    {
                        string t = FieldDisplay(f);
                        sb.AppendLine($"            if ((mask & {1u << f.Index}u) != 0)");
                        sb.AppendLine("            {");
                        if (f.IsCollection)
                        {
                            sb.AppendLine($"                {t} prev = __UniNetCollCopy_{f.Name}(o.__uninetSeen != null && o.__uninetSeen.Length > {f.Index} ? o.__uninetSeen[{f.Index}] : null, o.{f.Name});");
                            sb.AppendLine($"                __UniNetCollApply_{f.Name}(o, ref reader);");
                        }
                        else
                        {
                            sb.AppendLine($"                {t} prev = o.__uninetSeen != null && o.__uninetSeen.Length > {f.Index} && o.__uninetSeen[{f.Index}] != null ? ({t})o.__uninetSeen[{f.Index}] : o.{f.Name};");
                            if (f.SerializerType != null)
                            {
                                sb.AppendLine($"                var __v = {f.SerializerType}.Read(ref reader);");
                                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = __v;   // host keeps the server-authoritative original");
                            }
                            else if (f.IsNetworkBehaviourRef)
                            {
                                sb.AppendLine($"                var __v = global::UniNet.Unity.UniNetReference.Read<{t}>(ref reader);   // F06 — unresolved/dead identity → null + UnresolvedCount");
                                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = __v;   // host keeps the server-authoritative original");
                            }
                            else if (f.IsMessage)
                            {
                                sb.AppendLine($"                var __v = ({t})global::MessageProtocol.Serialize.MessageSerializer.DeserializeFromReader(ref reader);");
                                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = __v;   // host keeps the server-authoritative original — avoids reference-swap churn");
                            }
                            else
                            {
                                sb.AppendLine("                var __v = " + ReadValue(f.Type, "reader") + ";");
                                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = __v;   // host keeps the server-authoritative original");
                            }
                        }
                        if (f.NotifyMethod != null)
                            sb.AppendLine($"                o.{f.NotifyMethod}(prev);");
                        sb.AppendLine("            }");
                    }
                    sb.AppendLine($"            o.__uninetSeen = new object[] {{ {SnapshotFields(m)} }};");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static void __UniNetInitSeen({m.Name} o)");
                    sb.AppendLine($"            => o.__uninetSeen = new object[] {{ {SnapshotFields(m)} }};");
                    sb.AppendLine();
                    sb.AppendLine($"        internal static void __UniNetApplyDelta({m.Name} o, byte[] delta)");
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var r = new {Reader}(delta);");
                    sb.AppendLine("            __UniNetApplyIn(o, ref r);");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                    // UNI-F07 — pooled reuse: back to "freshly instantiated" values. A value left over from the previous life
                    // would otherwise survive whenever the new life's baseline does not carry that field (OwnerOnly seen by a
                    // non-owner, SkipOwner seen by the owner) — a state leak the wire cannot repair.
                    sb.AppendLine($"        internal static void __UniNetResetState({m.Name} o)");
                    sb.AppendLine("        {");
                    foreach (var f in m.ReplicatedFields)
                        sb.AppendLine($"            o.{f.Name} = {ResetValue(f)};");
                    sb.AppendLine("            o.__uninetSeen = null;   // re-seeded by InitClientSnapshot/InitSnapshot on the next life");
                    sb.AppendLine("        }");

                    foreach (var f in m.ReplicatedFields)
                        if (f.IsCollection)
                            EmitCollectionHelpers(sb, m, f);
                }

                sb.AppendLine("    }");
                for (var i = m.ContainingTypes.Count - 1; i >= 0; i--)   // close the containing chain innermost-first (GEN-002)
                    sb.AppendLine("    }");
                if (m.Namespace != null) sb.AppendLine("}");
                sb.AppendLine();
            }
        }

        /// <summary>Display type of a replicated field — collections compose the element display (keyword primitives must not follow global::, CS1001).</summary>
        static string FieldDisplay(FieldModel f)
            => f.IsCollection
                ? (f.IsArray
                    ? KeywordOrGlobal(f.ElementType!) + "[]"
                    : "global::System.Collections.Generic.List<" + KeywordOrGlobal(f.ElementType!) + ">")
                : KeywordOrGlobal(f.Type);

        /// <summary>UNI-F07 reset value — an empty collection (a fresh instantiate's inline initializer shape) or the type default.</summary>
        static string ResetValue(FieldModel f)
            => f.IsArray
                ? "global::System.Array.Empty<" + KeywordOrGlobal(f.ElementType!) + ">()"
                : f.IsCollection
                    ? "new global::System.Collections.Generic.List<" + KeywordOrGlobal(f.ElementType!) + ">()"
                    : "default";
    }
}
