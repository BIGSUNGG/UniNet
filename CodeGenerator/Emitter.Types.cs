using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

        // ── RPC argument codecs (GEN-004 — Vector/Quaternion/1-D collections) ───────────

        /// <summary>RPC-argument classification (GEN-004) — shared by the Parser's acceptance gate (IsRpcArgSupported)
        /// and the emit helpers below, so the two can never diverge (single source of truth).</summary>
        internal enum ArgKind { Unsupported, Scalar, Vector2, Vector3, Vector4, Quaternion, Array, List, NetworkBehaviour }

        internal enum MaskUse { Delta, Full }
    }
}
