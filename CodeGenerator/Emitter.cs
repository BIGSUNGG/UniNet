using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
    internal static class Emitter
    {
        /// <summary>Public entry point for SafeName (used when emitting handlers).</summary>
        public static string SafeNameOf(TypeModel m)
        {
            var sb = new System.Text.StringBuilder(m.FullName.Length);
            foreach (var c in m.FullName)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

        const string Env = "global::UniNet.Core.Hosting.UniNetEnvironment";   // receive guards (RPC-002) also call Env.Client?.CountFaultedPayload() / Env.LogFault(ex) in their catch blocks
        const string Dispatch = "global::UniNet.Core.Hosting.UniNetDispatch";
        const string Writer = "global::MessageProtocol.Serialize.MessageBufferWriter";
        const string Reader = "global::MessageProtocol.Serialize.MessageBufferReader";
        const string TaskOfBytes = "global::System.Threading.Tasks.Task<byte[]>";
        const string Empty = "global::System.Array.Empty<byte>()";

        /// <summary>Underlying primitive of an enum type (GEN-003) — an enum shares the wire with its backing integer; null for non-enums.</summary>
        static INamedTypeSymbol? EnumUnderlying(ITypeSymbol type)
            => type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol named ? named.EnumUnderlyingType : null;

        /// <summary>Type → MessageBufferWriter write-method name (null for unsupported types). Enums resolve to their backing integer's codec (GEN-003).</summary>
        public static string? WriteCall(ITypeSymbol type)
        {
            if (EnumUnderlying(type) is { } underlying) type = underlying;   // GEN-003 — enum rides the existing underlying-codec mapping (wire bytes identical)
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean: return "WriteBoolean";
                case SpecialType.System_SByte: return "WriteSByte";
                case SpecialType.System_Byte: return "WriteByte";
                case SpecialType.System_Int16: return "WriteInt16";
                case SpecialType.System_UInt16: return "WriteUInt16";
                case SpecialType.System_Int32: return "WriteInt32";
                case SpecialType.System_UInt32: return "WriteUInt32";
                case SpecialType.System_Int64: return "WriteInt64";
                case SpecialType.System_UInt64: return "WriteUInt64";
                case SpecialType.System_Single: return "WriteSingle";
                case SpecialType.System_Double: return "WriteDouble";
                case SpecialType.System_String: return "WriteString";
                default: return null;
            }
        }

        /// <summary>Type → MessageBufferReader read-method name. Enums resolve to their backing integer's codec (GEN-003).</summary>
        public static string? ReadCall(ITypeSymbol type)
        {
            if (EnumUnderlying(type) is { } underlying) type = underlying;   // GEN-003 — same resolution as WriteCall so the null checks stay symmetric
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean: return "ReadBoolean";
                case SpecialType.System_SByte: return "ReadSByte";
                case SpecialType.System_Byte: return "ReadByte";
                case SpecialType.System_Int16: return "ReadInt16";
                case SpecialType.System_UInt16: return "ReadUInt16";
                case SpecialType.System_Int32: return "ReadInt32";
                case SpecialType.System_UInt32: return "ReadUInt32";
                case SpecialType.System_Int64: return "ReadInt64";
                case SpecialType.System_UInt64: return "ReadUInt64";
                case SpecialType.System_Single: return "ReadSingle";
                case SpecialType.System_Double: return "ReadDouble";
                case SpecialType.System_String: return "ReadString";
                default: return null;
            }
        }

        /// <summary>Argument expression for a write call — C# has no implicit enum→underlying conversion, so enums need an explicit narrowing cast (GEN-003); non-enums pass through untouched.</summary>
        public static string WriteValue(ITypeSymbol type, string value)
            => EnumUnderlying(type) is { } underlying ? $"({KeywordOrGlobal(underlying)}){value}" : value;

        /// <summary>Read expression — the underlying integer read converts back with an explicit cast (GEN-003). Out-of-range values pass through unvalidated (server-authoritative validation is the user's _Validate concern).</summary>
        public static string ReadValue(ITypeSymbol type, string receiver)
            => EnumUnderlying(type) != null ? $"({KeywordOrGlobal(type)})({receiver}.{ReadCall(type)}())" : $"{receiver}.{ReadCall(type)}()";

        // ── RPC argument codecs (GEN-004 — Vector/Quaternion/1-D collections) ───────────

        /// <summary>RPC-argument classification (GEN-004) — shared by the Parser's acceptance gate (IsRpcArgSupported)
        /// and the emit helpers below, so the two can never diverge (single source of truth).</summary>
        internal enum ArgKind { Unsupported, Scalar, Vector2, Vector3, Vector4, Quaternion, Array, List }

        /// <summary>GEN-004 — single acceptance gate for RPC arguments: exactly the types EmitArgWrite/EmitArgRead can
        /// serialize, plus [Message] (which the emit call sites serialize via MessageSerializer before these helpers run).
        /// Collections are one-dimensional only, with a supported element (primitive/string/enum/[Message]/Vector·Quaternion);
        /// nested collections stay Unsupported (the Parser reports UNINET002).</summary>
        internal static bool IsRpcArgSupported(ITypeSymbol type)
            => ClassifyArg(type) != ArgKind.Unsupported || Parser.IsMessageType(type);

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

        /// <summary>
        /// GEN-004 — the statements that serialize ONE RPC argument onto the writer variable `w`. Returns null for
        /// unsupported types — the Parser's IsRpcArgSupported gate shares this classification, so null here signals a
        /// generator bug, never user code. Wire: Vector2/3/4·Quaternion = uncompressed float decomposition (WriteSingle
        /// per component, same codec as the system wires); T[]·List&lt;T&gt; = null flag (Boolean), then length prefix
        /// (UInt16), then elements in order — reference-type elements carry their own null flag.
        /// </summary>
        internal static List<string>? EmitArgWrite(ITypeSymbol type, string name)
        {
            var s = new List<string>();
            switch (ClassifyArg(type))
            {
                case ArgKind.Scalar:
                    s.Add($"w.{WriteCall(type)}({WriteValue(type, name)});");
                    return s;
                case ArgKind.Vector2:
                    s.Add($"w.WriteSingle({name}.x);");
                    s.Add($"w.WriteSingle({name}.y);");
                    return s;
                case ArgKind.Vector3:
                    s.Add($"w.WriteSingle({name}.x);");
                    s.Add($"w.WriteSingle({name}.y);");
                    s.Add($"w.WriteSingle({name}.z);");
                    return s;
                case ArgKind.Vector4:
                case ArgKind.Quaternion:   // uncompressed 16 B — quantization is a follow-up concern (plan risk note)
                    s.Add($"w.WriteSingle({name}.x);");
                    s.Add($"w.WriteSingle({name}.y);");
                    s.Add($"w.WriteSingle({name}.z);");
                    s.Add($"w.WriteSingle({name}.w);");
                    return s;
                case ArgKind.Array:
                case ArgKind.List:
                {
                    var array = type as IArrayTypeSymbol;
                    var element = array != null ? array.ElementType : ((INamedTypeSymbol)type).TypeArguments[0];
                    string count = array != null ? $"{name}.Length" : $"{name}.Count";
                    s.Add($"w.WriteBoolean({name} == null);");
                    s.Add($"if ({name} != null)");
                    s.Add("{");
                    // FR-03 — the length prefix is UInt16: an over-long collection must be rejected explicitly BEFORE serialization,
                    // never silently truncated to (count mod 65536).
                    s.Add($"    if ({count} > global::System.UInt16.MaxValue)");
                    s.Add($"        throw new global::System.ArgumentException(\"[UniNet] RPC collection argument exceeds 65535 elements (\" + {count} + \") — refusing to truncate\");");
                    s.Add($"    w.WriteUInt16((ushort){count});");
                    s.Add($"    for (int __i = 0; __i < {count}; __i++)");
                    s.Add("    {");
                    ArgElementWrite(s, element, $"{name}[__i]");
                    s.Add("    }");
                    s.Add("}");
                    return s;
                }
                default:
                    return null;   // Unsupported ([Message] never reaches here — emit call sites branch on IsMessage first)
            }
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

        /// <summary>GEN-004 — the statements that read ONE RPC argument from the reader variable `r` into `var {name}` (mirror of EmitArgWrite — same wire, same unsupported-type contract).</summary>
        internal static List<string>? EmitArgRead(ITypeSymbol type, string name)
        {
            var s = new List<string>();
            switch (ClassifyArg(type))
            {
                case ArgKind.Scalar:
                    s.Add("var " + name + " = " + ReadValue(type, "r") + ";");
                    return s;
                case ArgKind.Vector2:
                    s.Add($"var {name} = new global::UnityEngine.Vector2(r.ReadSingle(), r.ReadSingle());");
                    return s;
                case ArgKind.Vector3:
                    s.Add($"var {name} = new global::UnityEngine.Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());");
                    return s;
                case ArgKind.Vector4:
                    s.Add($"var {name} = new global::UnityEngine.Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());");
                    return s;
                case ArgKind.Quaternion:
                    s.Add($"var {name} = new global::UnityEngine.Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());");
                    return s;
                case ArgKind.Array:
                {
                    var element = ((IArrayTypeSymbol)type).ElementType;
                    // Reject impossible lengths before allocation; never clamp a malformed terminal array into success.
                    // Supported elements consume at least one byte (ID-message header, scalar, vector, or null flag).
                    // Keep the count local inside the generated helper, outside user-argument scopes.
                    s.Add($"var {name} = r.ReadBoolean() ? null : new {KeywordOrGlobal(element)}[__UniNetReadArrayCount(ref r)];");
                    s.Add($"if ({name} != null)");
                    s.Add("{");
                    s.Add($"    for (int __i = 0; __i < {name}.Length; __i++)");
                    s.Add($"        {name}[__i] = {ArgElementRead(element)};");
                    s.Add("}");
                    return s;
                }
                case ArgKind.List:
                {
                    var element = ((INamedTypeSymbol)type).TypeArguments[0];
                    // FR-03 — the UInt16 prefix is the element COUNT, not a capacity hint: read it into a local and Add that
                    // many elements (the old `new List<T>(prefix)` + `i < Count` loop read Count==0 and desynchronized every
                    // subsequent argument).
                    s.Add($"var {name} = r.ReadBoolean() ? null : new global::System.Collections.Generic.List<{KeywordOrGlobal(element)}>();");
                    s.Add($"if ({name} != null)");
                    s.Add("{");
                    s.Add("    int __n = r.ReadUInt16();");
                    s.Add("    for (int __i = 0; __i < __n; __i++)");
                    s.Add($"        {name}.Add({ArgElementRead(element)});");
                    s.Add("}");
                    return s;
                }
                default:
                    return null;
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

        internal enum MaskUse { Delta, Full }

        /// <summary>Sendable field mask per receiving audience — deltas exclude InitialOnly, full state includes it.</summary>
        static uint DeltaMask(TypeModel m, MaskUse use, bool owner)
        {
            uint mask = 0;
            foreach (var f in m.ReplicatedFields)
            {
                if (use == MaskUse.Delta && f.IsInitialOnly) continue;
                if (owner ? f.IsSkipOwner : f.IsOwnerOnly) continue;
                mask |= 1u << f.Index;
            }
            return mask;
        }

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

        // ── parameter assembly helpers ────────────────────

        // ── FastArray collection helpers (ADR-0020) ───────────

        /// <summary>Emits the per-field static helpers for a collection field: dirty check, delta-op encoder, full-state encoder,
        /// client-side replayer, and prev-copy for RepNotify. Wire (delta): [tag=0][opCount:u16]{[op:u8][idx:u16][elem]}*;
        /// ops 0=Set 1=Insert 2=RemoveAt 3=Clear. Wire (full): [tag=1][count:u32][elem]*.</summary>
        static void EmitCollectionHelpers(StringBuilder sb, TypeModel m, FieldModel f)
        {
            string T = KeywordOrGlobal(f.ElementType!);
            string roList = $"global::System.Collections.Generic.IReadOnlyList<{T}>";
            string listOf = $"global::System.Collections.Generic.List<{T}>";
            bool elemNullable = f.ElementType!.IsReferenceType;   // value types never carry the null flag
            string limit = $"\"[UniNet] FastArray 필드 '{f.Name}' 요소 수 상한(65535) 초과 — 요소를 줄이거나 분할하세요\"";

            // element write statement for expression `e` (null flag only for reference elements)
            void ElemWrite(string e)
            {
                if (elemNullable)
                {
                    sb.AppendLine($"                w.WriteBoolean({e} == null);");
                    sb.AppendLine($"                if ({e} != null)");
                    sb.AppendLine("                {");
                }
                if (f.SerializerType != null)
                    sb.AppendLine($"                    {f.SerializerType}.Write(ref w, {e});");
                else if (f.ElemIsMessage)
                    sb.AppendLine($"                    global::MessageProtocol.Serialize.MessageSerializer.SerializeToWriter({e}, ref w);");
                else
                    sb.AppendLine($"                    w.{WriteCall(f.ElementType!)}({WriteValue(f.ElementType!, e)});");
                if (elemNullable)
                    sb.AppendLine("                }");
            }

            string ElemRead()
            {
                string core = f.SerializerType != null
                    ? $"{f.SerializerType}.Read(ref reader)"
                    : f.ElemIsMessage
                        ? $"({T})global::MessageProtocol.Serialize.MessageSerializer.DeserializeFromReader(ref reader)"
                        : ReadValue(f.ElementType!, "reader");
                return elemNullable ? $"(reader.ReadBoolean() ? ({T})null : {core})" : core;
            }

            // ── dirty check ──
            sb.AppendLine($"        internal static bool __UniNetCollDirty_{f.Name}({roList} cur, object seen)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var old = seen as {listOf};");
            sb.AppendLine("            int n = cur != null ? cur.Count : 0;");
            sb.AppendLine("            if (old == null) return n > 0;   // no snapshot yet — empty is clean, anything else sends");
            sb.AppendLine("            if (old.Count != n) return true;");
            sb.AppendLine("            for (int i = 0; i < n; i++)");
            sb.AppendLine("                if (!object.Equals(cur[i], old[i])) return true;   // [Message] elements: reference comparison — replace to change");
            sb.AppendLine("            return false;");
            sb.AppendLine("        }");
            sb.AppendLine();

            // ── delta encoder (tag 0) ──
            sb.AppendLine($"        internal static void __UniNetCollWrite_{f.Name}(ref {Writer} w, {roList} cur, object seen)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var old = seen as {listOf};");
            sb.AppendLine("            int curN = cur != null ? cur.Count : 0, oldN = old != null ? old.Count : 0;");
            sb.AppendLine("            if (curN > 65535 || oldN > 65535)");
            sb.AppendLine($"                throw new global::System.InvalidOperationException({limit});   // caught by the tick isolation (ADR-0020)");
            sb.AppendLine("            w.WriteByte(0);   // delta tag");
            sb.AppendLine("            int p = 0;   // common prefix");
            sb.AppendLine("            while (p < curN && p < oldN && object.Equals(cur[p], old[p])) p++;");
            sb.AppendLine("            int s = 0;   // common suffix (non-overlapping)");
            sb.AppendLine("            while (s < curN - p && s < oldN - p && object.Equals(cur[curN - 1 - s], old[oldN - 1 - s])) s++;");
            sb.AppendLine("            int curMid = curN - p - s, oldMid = oldN - p - s;");
            sb.AppendLine("            int __CountSets()");
            sb.AppendLine("            {");
            sb.AppendLine("                int c = 0;");
            sb.AppendLine("                for (int k = 0; k < curMid; k++)");
            sb.AppendLine("                    if (!object.Equals(cur[p + k], old[p + k])) c++;");
            sb.AppendLine("                return c;");
            sb.AppendLine("            }");
            sb.AppendLine("            int ops = curN == 0 && oldN > 0 ? 1   // Clear");
            sb.AppendLine("                : oldMid == curMid ? __CountSets()   // same length — per-element Sets");
            sb.AppendLine("                : oldMid + curMid;   // remove middle + insert middle (append-only stays plain Inserts)");
            sb.AppendLine("            if (ops > 65535)");
            sb.AppendLine($"                throw new global::System.InvalidOperationException({limit});");
            sb.AppendLine("            w.WriteUInt16((ushort)ops);");
            sb.AppendLine("            if (ops == 0) return;");
            sb.AppendLine("            if (curN == 0) { w.WriteByte(3); return; }   // Clear");
            sb.AppendLine("            if (oldMid == curMid)");
            sb.AppendLine("            {");
            sb.AppendLine("                for (int k = 0; k < curMid; k++)");
            sb.AppendLine("                    if (!object.Equals(cur[p + k], old[p + k]))");
            sb.AppendLine("                    {");
            sb.AppendLine("                        w.WriteByte(0);   // Set");
            sb.AppendLine("                        w.WriteUInt16((ushort)(p + k));");
            sb.AppendLine($"                        var e = cur[p + k];");
            ElemWrite("e");
            sb.AppendLine("                    }");
            sb.AppendLine("            }");
            sb.AppendLine("            else");
            sb.AppendLine("            {");
            sb.AppendLine("                for (int k = 0; k < oldMid; k++)");
            sb.AppendLine("                {");
            sb.AppendLine("                    w.WriteByte(2);   // RemoveAt");
            sb.AppendLine("                    w.WriteUInt16((ushort)p);");
            sb.AppendLine("                }");
            sb.AppendLine("                for (int k = 0; k < curMid; k++)");
            sb.AppendLine("                {");
            sb.AppendLine("                    w.WriteByte(1);   // Insert");
            sb.AppendLine("                    w.WriteUInt16((ushort)(p + k));");
            sb.AppendLine($"                    var e = cur[p + k];");
            ElemWrite("e");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            // ── full-state encoder (tag 1) — spawns / catch-up / InitialOnly baselines ──
            sb.AppendLine($"        internal static void __UniNetCollWriteFull_{f.Name}(ref {Writer} w, {roList} cur)");
            sb.AppendLine("        {");
            sb.AppendLine("            int n = cur != null ? cur.Count : 0;");
            sb.AppendLine("            if (n > 65535)");
            sb.AppendLine($"                throw new global::System.InvalidOperationException({limit});");
            sb.AppendLine("            w.WriteByte(1);   // full tag");
            sb.AppendLine("            w.WriteUInt32((uint)n);");
            sb.AppendLine("            for (int i = 0; i < n; i++)");
            sb.AppendLine("            {");
            sb.AppendLine($"                var e = cur[i];");
            ElemWrite("e");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine();

            // ── client-side replayer (reads tag + payload; applies only on clients — host keeps the original) ──
            sb.AppendLine($"        internal static void __UniNetCollApply_{f.Name}({m.Name} o, ref {Reader} reader)");
            sb.AppendLine("        {");
            sb.AppendLine("            byte tag = reader.ReadByte();");
            sb.AppendLine("            if (tag == 1)");
            sb.AppendLine("            {");
            sb.AppendLine("                uint n = reader.ReadUInt32();");
            // capacity bound — each element is at least 1 byte on the wire, so a count beyond the remaining payload
            // is garbage (forged/truncated packet): clamp the pre-allocation to the real payload size instead of
            // trusting n (a huge n would OOM the client before the read loop ever fails)
            sb.AppendLine("                var list = new " + listOf + "((int)global::System.Math.Min(n, (uint)reader.Remaining));");
            sb.AppendLine("                for (uint i = 0; i < n; i++)");
            sb.AppendLine($"                    list.Add({ElemRead()});");
            if (f.IsArray)
                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = list.ToArray();   // host keeps the server-authoritative original");
            else
                sb.AppendLine($"                if (!o.IsServer) o.{f.Name} = list;   // host keeps the server-authoritative original");
            sb.AppendLine("                return;");
            sb.AppendLine("            }");
            sb.AppendLine("            ushort ops = reader.ReadUInt16();");
            sb.AppendLine("            bool apply = !o.IsServer;");
            if (f.IsArray)
            {
                sb.AppendLine($"            var buf = apply ? new {listOf}(o.{f.Name} ?? new {T}[0]) : null;   // T[] replays through a list buffer");
            }
            else
            {
                sb.AppendLine($"            if (apply && o.{f.Name} == null) o.{f.Name} = new {listOf}();");
            }
            sb.AppendLine("            for (int k = 0; k < ops; k++)");
            sb.AppendLine("            {");
            sb.AppendLine("                byte op = reader.ReadByte();");
            sb.AppendLine("                if (op == 3)");
            sb.AppendLine("                {");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) buf!.Clear();");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.Clear();");
            sb.AppendLine("                    continue;");
            sb.AppendLine("                }");
            sb.AppendLine("                ushort idx = reader.ReadUInt16();");
            sb.AppendLine("                if (op == 0)");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var e = {ElemRead()};");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) buf![(int)idx] = e;");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}![(int)idx] = e;");
            sb.AppendLine("                }");
            sb.AppendLine("                else if (op == 1)");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var e = {ElemRead()};");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) buf!.Insert((int)idx, e);");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.Insert((int)idx, e);");
            sb.AppendLine("                }");
            sb.AppendLine("                else if (op == 2)");
            sb.AppendLine("                {");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) buf!.RemoveAt((int)idx);");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.RemoveAt((int)idx);");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            if (f.IsArray)
                sb.AppendLine($"            if (apply) o.{f.Name} = buf!.ToArray();");
            sb.AppendLine("        }");
            sb.AppendLine();

            // ── prev copy for RepNotify (shallow copy of the last-applied state) ──
            sb.AppendLine($"        internal static {FieldDisplay(f)} __UniNetCollCopy_{f.Name}(object seen, {FieldDisplay(f)} cur)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var old = seen as {listOf};");
            if (f.IsArray)
            {
                sb.AppendLine($"            if (old != null) return old.ToArray();");
                sb.AppendLine($"            return cur == null ? new {T}[0] : ({T}[])cur.Clone();");
            }
            else
            {
                sb.AppendLine($"            if (old != null) return new {listOf}(old);");
                sb.AppendLine($"            return cur == null ? new {listOf}() : new {listOf}(cur);");
            }
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        static string ParamsSignature(RpcModel rpc)
        {
            if (rpc.Parameters.Count == 0) return "";
            var parts = new List<string>();
            foreach (var p in rpc.Parameters)
                parts.Add(", " + TypeDisplay2(p) + " " + Escaped(p.Name));
            return string.Concat(parts);
        }

        static string ParamsDeclaration(RpcModel rpc)
        {
            var parts = new List<string>();
            foreach (var p in rpc.Parameters)
                parts.Add(TypeDisplay2(p) + " " + Escaped(p.Name));
            return string.Join(", ", parts);
        }

        static string ArgList(RpcModel rpc)
        {
            var parts = new List<string>();
            foreach (var p in rpc.Parameters)
                parts.Add(Escaped(p.Name));
            return string.Join(", ", parts);
        }

        // ── F13 identifier isolation (AUDIT-20261027) ─────────────
        // Legal user parameter names (netId/subId/o/senderConnId frame fields, w/r codec locals, server/sender/
        // conn/ch/owner body locals, __n/__i loop locals, keyword @event) must never collide with the generated
        // plumbing, and must never be rejected as unsupported types either. Two layers keep them apart:
        //   * PRIVATE surfaces (encoder/dispatch/receiver) use deterministic ordinal aliases (__arg0, __arg1, ...) —
        //     user names never enter private scope, so no protocol parameter/local can collide and the __n/__i
        //     collection loop locals can no longer be shadowed either.
        //   * PUBLIC surfaces (the partial RPC implementation, To/ToOwner companions) keep the user's parameter
        //     names (named-argument call sites keep binding); generated locals inside those bodies take a safe
        //     name ONLY on an actual collision with this RPC's parameter names.

        /// <summary>F13 — renders a user parameter name as a valid C# identifier. Keyword names (e.g. @event) lose
        /// their escape in symbol.Name, so it is restored at every declaration/reference emit site.</summary>
        static string Escaped(string name)
            => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) == Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
                && Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetContextualKeywordKind(name) == Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
                    ? name : "@" + name;

        /// <summary>F13 — ordinal alias for one data parameter on private generated surfaces (deterministic; user names can never collide with it).</summary>
        static string ArgAlias(int index) => "__arg" + index;

        /// <summary>F13 — a generated body-local name that stays usable even when a user parameter shadows the preferred one.</summary>
        static string SafeLocal(string name, HashSet<string> taken)
        {
            while (taken.Contains(name)) name = "__" + name;
            return name;
        }

        static string PrivateParamsSignature(RpcModel rpc)
        {
            var parts = new List<string>();
            for (var i = 0; i < rpc.Parameters.Count; i++)
                parts.Add(", " + TypeDisplay2(rpc.Parameters[i]) + " " + ArgAlias(i));
            return string.Concat(parts);
        }

        static string PrivateArgList(RpcModel rpc)
        {
            var parts = new List<string>();
            for (var i = 0; i < rpc.Parameters.Count; i++)
                parts.Add(ArgAlias(i));
            return string.Join(", ", parts);
        }

        static string TypeDisplay2(TypeModel m) => "global::" + m.FullName;


        static string TypeDisplay2(ParamModel p) => KeywordOrGlobal(p.Type);

        static string KeywordOrGlobal(ITypeSymbol type)
        {
            // GEN-004 — arrays and constructed generics: `global::int[]` is invalid C# (keyword after alias
            // qualifier), so these need dedicated rendering before the SpecialType switch.
            if (type is IArrayTypeSymbol arr)
                return KeywordOrGlobal(arr.ElementType) + "[]";
            if (type is INamedTypeSymbol { Arity: > 0 })
                return type.ToDisplayString(Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat);
            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean: return "bool";
                case SpecialType.System_SByte: return "sbyte";
                case SpecialType.System_Byte: return "byte";
                case SpecialType.System_Int16: return "short";
                case SpecialType.System_UInt16: return "ushort";
                case SpecialType.System_Int32: return "int";
                case SpecialType.System_UInt32: return "uint";
                case SpecialType.System_Int64: return "long";
                case SpecialType.System_UInt64: return "ulong";
                case SpecialType.System_Single: return "float";
                case SpecialType.System_Double: return "double";
                case SpecialType.System_String: return "string";
                default: return "global::" + type.ToDisplayString();
            }
        }
    }
}
