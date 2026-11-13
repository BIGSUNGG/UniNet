using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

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
