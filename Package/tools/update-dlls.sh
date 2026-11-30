#!/usr/bin/env bash
# 기반 스택 DLL을 nupkg에서 추출해 패키지에 동봉한다 (ADR-0021 — DLL 캡슐 UPM).
# 사용: Package/tools/update-dlls.sh
# 요구: unzip, dotnet SDK (UniNet.CodeGenerator 빌드), 로컬 NuGet 소스(C:/Projects/DS/unity-nuget)
set -euo pipefail

NUGET_SOURCE="C:/Projects/DS/unity-nuget"                 # DS 로컬 NuGet 소스
PKG_ROOT="$(cd "$(dirname "$0")/.." && pwd)"               # Package/
DEPS="$PKG_ROOT/Runtime/Dependencies"
ANALYZERS="$PKG_ROOT/Runtime/UniNet.Unity/Analyzers"
REPO_ROOT="$(cd "$PKG_ROOT/.." && pwd)"

# 기반 스택 버전 고정 — 갱신 시 여기만 바꾼다
declare -A VERSIONS=(
  [Communication.Network.RUDP.Client]=3.4.1
  [Communication.Network.RUDP.Server]=3.4.1
  [Communication.Network.RUDP.Shared]=3.4.1
  # DRPC 3.11 의 TCP 전송 선택(F09)이 Communication 의 TCP 어셈블리를 참조한다 — 동봉 없이는 Unity 가 로드 실패한다.
  [Communication.Network.TCP.Client]=3.4.1
  [Communication.Network.TCP.Server]=3.4.1
  [Communication.Network.TCP.Shared]=3.4.1
  [Communication.Shared]=3.4.1
  [DRPC.Attribute]=3.11.1
  [DRPC.Client]=3.11.1
  [DRPC.Server]=3.11.1
  [DRPC.Shared]=3.11.1
  [DRPC.CodeGenerator]=3.11.1
  [MessageProtocol]=3.6.4
  [MessageProtocol.CodeGenerator]=3.6.4
  [MessageProtocol.Core]=3.6.4
  [LiteNetLib]=2.1.4
  [BouncyCastle.Cryptography]=2.7.0
  # DRPC 3.9.0 관측성(Meter/ActivitySource) 하드 의존 — Unity 6000.0 Managed 미제공이라 동봉 필수
  [System.Diagnostics.DiagnosticSource]=8.0.1
  [System.Runtime.CompilerServices.Unsafe]=6.0.0
)

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

extract() {  # extract <pkg> <inner-path> <dest-dir>
  local pkg="$1" inner="$2" dest="$3"
  local nupkg="$NUGET_SOURCE/$pkg.${VERSIONS[$pkg]}.nupkg"
  [ -f "$nupkg" ] || { echo "MISSING: $nupkg"; exit 1; }
  unzip -o -j -q "$nupkg" "$inner" -d "$dest"
}

echo "== lib DLL → $DEPS"
for pkg in Communication.Network.RUDP.Client Communication.Network.RUDP.Server Communication.Network.RUDP.Shared Communication.Network.TCP.Client Communication.Network.TCP.Server Communication.Network.TCP.Shared Communication.Shared DRPC.Attribute DRPC.Client DRPC.Server DRPC.Shared LiteNetLib MessageProtocol MessageProtocol.Core; do
  extract "$pkg" "lib/netstandard2.1/*.dll" "$DEPS"
done
extract BouncyCastle.Cryptography "lib/netstandard2.0/*.dll" "$DEPS"
# DRPC 3.9.0·Communication 3.0.0 은 System.Diagnostics.DiagnosticSource(Activity/Meter)를 직접 참조하고
# 그 netstandard2.0 빌드가 System.Runtime.CompilerServices.Unsafe 를 요구한다 — 두 DLL 모두 동봉한다.
extract System.Diagnostics.DiagnosticSource "lib/netstandard2.0/*.dll" "$DEPS"
extract System.Runtime.CompilerServices.Unsafe "lib/netstandard2.0/*.dll" "$DEPS"

echo "== 소스 생성기 → $ANALYZERS"
extract DRPC.CodeGenerator "analyzers/dotnet/cs/*.dll" "$ANALYZERS"
extract MessageProtocol.CodeGenerator "analyzers/dotnet/cs/*.dll" "$ANALYZERS"

echo "== UniNet.CodeGenerator 빌드"
dotnet build "$REPO_ROOT/CodeGenerator/UniNet.CodeGenerator.csproj" -c Release
cp "$REPO_ROOT/CodeGenerator/bin/Release/netstandard2.0/UniNet.CodeGenerator.dll" "$ANALYZERS/"

# 문서에 박힌 의존성 버전을 핀과 동기화한다 (드리프트 재발 방지 — validate-package.sh 가 대조한다).
sync_doc_versions() {
  local mp com rpc f
  mp="${VERSIONS[MessageProtocol]}"; com="${VERSIONS[Communication.Shared]}"; rpc="${VERSIONS[DRPC.Shared]}"
  for f in "$REPO_ROOT/Document/architecture.md" "$REPO_ROOT/Document/deployment.md" "$REPO_ROOT/Document/plan.md"; do
    [ -f "$f" ] || continue
    sed -i       -e "s/DRPC \([0-9][0-9.]*\)/DRPC $rpc/g"       -e "s/MessageProtocol \([0-9][0-9.]*\)/MessageProtocol $mp/g"       -e "s/Communication(RUDP) \([0-9][0-9.]*\)/Communication(RUDP) $com/g"       -e "s/Communication \([0-9][0-9.]*\)/Communication $com/g"       -e "s/| MessageProtocol | [0-9][0-9.]* |/| MessageProtocol | $mp |/"       -e "s/| Communication | [0-9][0-9.]* |/| Communication | $com |/"       -e "s/| DRPC | [0-9][0-9.]* |/| DRPC | $rpc |/"       -e "s/DRPC\.CodeGenerator [0-9][0-9.]*/DRPC.CodeGenerator $rpc/g"       -e "s/MessageProtocol\.CodeGenerator [0-9][0-9.]*/MessageProtocol.CodeGenerator $mp/g" "$f"
  done
  echo "== 문서 버전 동기화: DRPC $rpc · Communication $com · MessageProtocol $mp"
}

sync_doc_versions

echo "완료 — Unity 리프레시 후 EditMode/PlayMode 테스트, 이후 커밋. (.meta의 RoslynAnalyzer 라벨은 기존 파일명 유지 시 자동 승계)"
