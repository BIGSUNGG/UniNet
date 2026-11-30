using UniNet.Core;
using UniNet.Unity;
using UnityEngine;

namespace UniNet.Tests
{
    // ── UNI-F07 픽스처 — 오브젝트 풀링. NB 픽스처는 Fixtures 어셈블리에 둔다 (EditMode 쪽 NB는 생성 등록이 누락된다).

    /// <summary>
    /// F07 — 풀 재사용 프로브. 계약 콜백 횟수(Spawn/Despawn/PoolReset), 스폰 기준선이 항상 실어 나르지 못하는 복제 필드
    /// (OwnerOnly는 비소유자에게, SkipOwner는 소유자에게 오지 않는다), 컬렉션·참조(F06) 필드, 복제되지 않는 내부 캐시를
    /// 한 인스턴스에 모아 "이전 생애의 값이 새 생애로 새는지"를 한 번에 관찰한다.
    /// </summary>
    public sealed partial class PoolProbe : NetworkBehaviour
    {
        /// <summary>계약 콜백 횟수 — 인스턴스가 재사용되면 누적된다(재사용 판별에도 쓴다).</summary>
        public int SpawnCalls;
        public int DespawnCalls;
        public int PoolResetCalls;

        /// <summary>소유자에게만 오는 값 — 비소유자 기준선은 이 필드를 싣지 않는다.</summary>
        [Replicated(ReplicateCondition.OwnerOnly)]
        public int Secret;

        /// <summary>소유자에게는 오지 않는 값 — 소유자 기준선은 이 필드를 싣지 않는다.</summary>
        [Replicated(ReplicateCondition.SkipOwner)]
        public int Shout;

        /// <summary>누구에게나 오는 값.</summary>
        [Replicated]
        public int Shared;

        /// <summary>컬렉션 필드 — 리셋이 빈 배열로 되돌려야 한다.</summary>
        [Replicated]
        public int[] Tally = new int[0];

        /// <summary>F06 참조 필드 — 리셋이 null로 되돌려야 한다.</summary>
        [Replicated]
        public NetworkBehaviour Buddy;

        /// <summary>복제되지 않는 내부 캐시 — OnNetworkPoolReset 에서 정리하는 게임 상태의 대표.</summary>
        public int GameCache;

        /// <summary>OnNetworkSpawn 에서 서버가 채우는 값 — 서버가 스폰 메시지 직전에 콜백을 돌리는지(콜백 상태가 기준선에 실리는지) 검증한다.</summary>
        [Replicated]
        public int SpawnSeed;

        protected override void OnNetworkSpawn()
        {
            SpawnCalls++;
            if (IsServer) SpawnSeed = 42;   // 서버가 세팅한 값이 그대로 스폰 기준선에 실려야 한다
        }

        protected override void OnNetworkDespawn() => DespawnCalls++;

        protected override void OnNetworkPoolReset()
        {
            PoolResetCalls++;
            GameCache = 0;
        }
    }
}
