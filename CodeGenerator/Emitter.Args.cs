using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {
        /// <summary>Public entry point for SafeName (used when emitting handlers).</summary>
        public static string SafeNameOf(TypeModel m)
        {
            var sb = new System.Text.StringBuilder(m.FullName.Length);
            foreach (var c in m.FullName)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }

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

        /// <summary>GEN-004 — single acceptance gate for RPC arguments: exactly the types EmitArgWrite/EmitArgRead can
        /// serialize, plus [Message] (which the emit call sites serialize via MessageSerializer before these helpers run).
        /// Collections are one-dimensional only, with a supported element (primitive/string/enum/[Message]/Vector·Quaternion);
        /// nested collections stay Unsupported (the Parser reports UNINET002).</summary>
        internal static bool IsRpcArgSupported(ITypeSymbol type)
            => ClassifyArg(type) != ArgKind.Unsupported || Parser.IsMessageType(type);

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
                case ArgKind.NetworkBehaviour:
                    s.Add($"global::UniNet.Unity.UniNetReference.Write(ref w, {name});");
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

        /// <summary>GEN-004 — the statements that read ONE RPC argument from the reader variable `r` into `var {name}` (mirror of EmitArgWrite — same wire, same unsupported-type contract).</summary>
        internal static List<string>? EmitArgRead(ITypeSymbol type, string name)
        {
            var s = new List<string>();
            switch (ClassifyArg(type))
            {
                case ArgKind.Scalar:
                    s.Add("var " + name + " = " + ReadValue(type, "r") + ";");
                    return s;
                case ArgKind.NetworkBehaviour:
                    s.Add($"var {name} = global::UniNet.Unity.UniNetReference.Read<{KeywordOrGlobal(type)}>(ref r);");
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
    }
}
