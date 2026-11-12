// Pure C# core — no engine references (compiles outside the Unity pipeline).
namespace UniNet.Core
{
    /// <summary>UniNet core assembly identification info.</summary>
    public static class UniNetInfo
    {
        /// <summary>
        /// Default protocol-handshake version (ADR-0028), NOT the package version — it is bumped only when the WIRE FORMAT
        /// changes, so a wire-compatible release keeps older clients connectable. Deliberately independent of
        /// package.json: 0.25.0 (rate caps, log throttling, counters) is wire-invariant and so stays at 0.24.0.
        /// </summary>
        public const string Version = "0.24.0";   // 0.24.0 — ADR-0056 RpcSender 주입(비소유 ServerRpc 발신자 컨텍스트·와이어 불변)·ADR-0057 additive 씬 동기화(LoadSceneAdditive/UnloadScene·와이어 11 [mode][scene] 확장 — 구버전 클라는 핸드셰이크 버전 불일치로 거부, 생성기 0.3.0)
    }
}
