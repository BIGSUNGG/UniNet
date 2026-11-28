using System.Threading.Tasks;
using UniNet.Core;
using UniNet.Unity;

namespace UniNet.Tests
{
    /// <summary>
    /// ARCH-001 fixture — the Validate gate resolves only when the test releases it, so ownership can be moved while the
    /// dispatch is parked on the await. That is the exact window the post-await ownership re-check exists for.
    /// </summary>
    public sealed partial class AuditDeferPlayer : NetworkBehaviour
    {
        /// <summary>Number of times RpcPunch ran — a transfer during Validate must leave this at 0.</summary>
        public int PunchCalls;

        /// <summary>Release switch read by the Validate gate (the test resolves it to un-park the dispatch).</summary>
        public TaskCompletionSource<bool> Gate = new();

        [ServerRpc(Validate = true)]
        internal partial void RpcPunch(int amount);

        private async Task<bool> RpcPunch_Validate(int amount)
        {
            await Gate.Task;
            return true;
        }

        private void RpcPunch_Implementation(int amount)
        {
            PunchCalls++;
        }
    }
}
