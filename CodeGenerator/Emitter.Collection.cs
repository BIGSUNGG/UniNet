using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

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
            string indexLimit = $"\"[UniNet] FastArray 필드 '{f.Name}' 델타 인덱스가 컬렉션 범위를 벗어났습니다\"";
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
                // PERF-003 — the live array is written in place while the op sequence keeps the length; the List buffer (the
                // old always-copy path) is promoted only by Insert/RemoveAt/Clear, i.e. only when the length really changes.
                sb.AppendLine($"            var arr = apply ? (o.{f.Name} ?? new {T}[0]) : null;");
                sb.AppendLine($"            {listOf} buf = null;");
            }
            else
            {
                sb.AppendLine($"            if (apply && o.{f.Name} == null) o.{f.Name} = new {listOf}();");
            }
            sb.AppendLine("            for (int k = 0; k < ops; k++)");
            sb.AppendLine("            {");
            sb.AppendLine("                byte op = reader.ReadByte();");
            if (f.IsArray)
                sb.AppendLine("                int count = apply ? (buf != null ? buf.Count : arr!.Length) : 0;");
            else
                sb.AppendLine($"                int count = apply ? o.{f.Name}!.Count : 0;");
            sb.AppendLine("                if (op == 3)");
            sb.AppendLine("                {");
            if (f.IsArray)
                sb.AppendLine("                    if (apply && count > 0) { if (buf == null) buf = new " + listOf + "(arr!); buf.Clear(); }");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.Clear();");
            sb.AppendLine("                    continue;");
            sb.AppendLine("                }");
            sb.AppendLine("                ushort idx = reader.ReadUInt16();");
            // SEC-002 — the index arrives from the remote peer: Set/RemoveAt must address an existing slot, Insert may
            // append (idx == count). An out-of-range index is a forged/corrupt delta — report it as malformed data so the
            // existing per-entry isolation (batch: per entry; single: per message) counts and drops exactly one payload.
            sb.AppendLine("                if (apply && (op == 1 ? idx > count : idx >= count))");
            sb.AppendLine("                    throw new global::System.IO.InvalidDataException(" + indexLimit + ");");
            sb.AppendLine("                if (op == 0)");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var e = {ElemRead()};");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) { if (buf != null) buf[(int)idx] = e; else arr![(int)idx] = e; }");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}![(int)idx] = e;");
            sb.AppendLine("                }");
            sb.AppendLine("                else if (op == 1)");
            sb.AppendLine("                {");
            sb.AppendLine($"                    var e = {ElemRead()};");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) { if (buf == null) buf = new " + listOf + "(arr!); buf.Insert((int)idx, e); }");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.Insert((int)idx, e);");
            sb.AppendLine("                }");
            sb.AppendLine("                else if (op == 2)");
            sb.AppendLine("                {");
            if (f.IsArray)
                sb.AppendLine("                    if (apply) { if (buf == null) buf = new " + listOf + "(arr!); buf.RemoveAt((int)idx); }");
            else
                sb.AppendLine($"                    if (apply) o.{f.Name}!.RemoveAt((int)idx);");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            if (f.IsArray)
                sb.AppendLine($"            if (apply) o.{f.Name} = buf != null ? buf.ToArray() : arr;");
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
    }
}
