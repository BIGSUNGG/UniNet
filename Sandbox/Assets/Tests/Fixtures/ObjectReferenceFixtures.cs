using UniNet.Core;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    // ── UNI-F06 fixtures — 오브젝트 참조 직렬화. NetworkBehaviour 픽스처는 Fixtures 어셈블리에 둔다
    //    (Gen003EnumFixtures.cs 머리글: EditMode 어셈블리의 NB는 생성 등록이 누락된다).

    /// <summary>F06 — 참조 대상(구체 컴포넌트 타입)으로 쓰는 최소 NB.</summary>
    public sealed partial class RefTarget : NetworkBehaviour
    {
    }

    /// <summary>
    /// F06 — 참조를 담는 쪽. [Replicated] 필드(자기 타입 참조)와 RPC 인자(기반 타입 + 파생 타입)를 함께 둬서
    /// 선언 타입이 NetworkBehaviour 인지 파생 타입인지에 따라 같은 정체성 와이어를 타는지 검증한다.
    /// </summary>
    public sealed partial class RefHolder : NetworkBehaviour
    {
        public int LinkNotifyCount;

        /// <summary>자기 타입 참조 — 자기 참조·순환 참조 픽스처의 간선.</summary>
        [Replicated(Notify = nameof(OnLinkChanged))]
        public RefHolder Link;

        /// <summary>파생 타입 참조 필드 — 선언 타입이 달라도 같은 정체성 와이어를 탄다.</summary>
        [Replicated]
        public RefTarget Target;

        public int PairCalls;
        public NetworkBehaviour LastA;
        public RefTarget LastB;

        /// <summary>기반 타입 인자 + 파생 타입 인자 — 둘 다 정체성으로 직렬화된다.</summary>
        [ServerRpc]
        internal partial void RpcPair(NetworkBehaviour a, RefTarget b);

        private void RpcPair_Implementation(NetworkBehaviour a, RefTarget b)
        {
            PairCalls++;
            LastA = a;
            LastB = b;
        }

        private void OnLinkChanged(RefHolder previous) => LinkNotifyCount++;
    }
}
