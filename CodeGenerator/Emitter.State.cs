using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace UniNet.CodeGenerator
{
    /// <summary>Emits generated source — DRPC hub wiring, per-type dispatch, and replication handles.</summary>
        internal static partial class Emitter
    {

        const string Env = "global::UniNet.Core.Hosting.UniNetEnvironment";   // receive guards (RPC-002) also call Env.Client?.CountFaultedPayload() / Env.LogFault(ex) in their catch blocks
        const string Dispatch = "global::UniNet.Core.Hosting.UniNetDispatch";
        const string Writer = "global::MessageProtocol.Serialize.MessageBufferWriter";
        const string Reader = "global::MessageProtocol.Serialize.MessageBufferReader";
        const string TaskOfBytes = "global::System.Threading.Tasks.Task<byte[]>";
        const string Empty = "global::System.Array.Empty<byte>()";
    }
}
