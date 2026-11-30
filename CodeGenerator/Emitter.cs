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
                if (IsNetworkBehaviourRef(named)) return ArgKind.NetworkBehaviour;   // F06 — object/component reference rides its NetId+SubId identity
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
            => !IsNetworkBehaviourRef(element)   // F06 — references are scalar arguments/fields only; an element identity has no null-flag slot of its own
                && (WriteCall(element) != null
                    || Parser.IsMessageType(element)
                    || ClassifyArg(element) is ArgKind.Vector2 or ArgKind.Vector3 or ArgKind.Vector4 or ArgKind.Quaternion);

        /// <summary>F06 — a reference type whose base chain reaches <c>UniNet.Unity.NetworkBehaviour</c> (the concrete type or any derived component). Network identity lives on the base, so a derived field serializes identically.</summary>
        internal static bool IsNetworkBehaviourRef(ITypeSymbol? type)
        {
            for (var t = type as INamedTypeSymbol; t != null; t = t.BaseType)
                if (t.ToDisplayString() == "UniNet.Unity.NetworkBehaviour") return true;
            return false;
        }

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
                sb.AppendLine();
                sb.AppendLine("        public override void ResetState(object instance)");
                sb.AppendLine($"            => {TypeDisplay2(m)}.__UniNetResetState(({TypeDisplay2(m)})instance);");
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
