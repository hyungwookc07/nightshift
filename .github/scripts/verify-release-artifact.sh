#!/usr/bin/env bash
# Windows 빌드 아티팩트(게시될 바로 그 파일)로 사용자 업데이트 흐름을 재현한다:
# 매니페스트 → 플러그인 zip 교체 → audio-<pack> 릴리스에서 음성 팩 설치.
#
#   verify-release-artifact.sh <dist/ci> <음성 팩 내려받을 폴더> [기술자]
#
# 기술자 = 빌드가 쓴 audio_pack.txt (기본 voice_lines/audio_pack.txt — 이번 실행이 새 팩을
# 렌더했으면 그 아티팩트의 audio_pack.txt). 매니페스트의 audio_* 줄을 이것과 대조한다.
# env PUBLISH=true면 음성 팩을 못 받는 것도 실패 (dry run은 경고 후 팩 설치 흐름만 뺀다).
# env EXPECT_PACK: 매니페스트의 audio_pack이 이 팩이어야 한다 (새 팩 렌더 실행).
# Windows 빌드의 Defender 검사 보고서(meta/av-scan.txt)가 이 zip·매니페스트 바이트와 매니페스트가
# 가리키는 음성 팩 zip(audio_*)을 깨끗하다고 했는지도 본다 (publish와 같은 규칙 — 단 dry run은 팩을
# 검사하지 못했으면(팩 릴리스 확인 실패) 경고만). 요약에는 릴리스 본문에 붙을 '파일 검증' 절을 미리 보여 준다.
set -euo pipefail

DIST=${1:?dist dir}
AUDIO=${2:?audio dir}
DESC=${3:-voice_lines/audio_pack.txt}
REPO=${REPO:?}
SUMMARY=${GITHUB_STEP_SUMMARY:-/dev/null}
export REPO
# shellcheck source=release-lib.sh
. "$(dirname "$0")/release-lib.sh"

err() { echo "::error::$*"; exit 1; }
kv() { sed -n "s/^$1=//p" "$2" | head -n1; }

MAN="$DIST/assets/teamradio56-release.txt"
INFO="$DIST/meta/release-info.txt"
[ -f "$MAN" ] || err "아티팩트에 매니페스트가 없습니다: $MAN"
[ -f "$INFO" ] || err "아티팩트에 release-info.txt가 없습니다: $INFO"
[ -f "$DIST/meta/release-notes.md" ] || err "아티팩트에 release-notes.md가 없습니다"

V=$(kv version "$MAN")
ZIP="teamradio56-plugin-$V.zip"
SETUP="Nightshift-plugin-$V.zip"
mapfile -t files < <(find "$DIST/assets" -mindepth 1 -maxdepth 1 -printf "%f\n" | LC_ALL=C sort)
[ "${files[*]}" = "$SETUP $ZIP teamradio56-release.txt" ] \
    || err "assets에는 $SETUP, $ZIP 과 teamradio56-release.txt만 있어야 합니다: ${files[*]}"

for k in tag version plugin_sha256 plugin_asset setup_sha256 setup_asset audio_pack audio_tag; do
    [ "$(kv "$k" "$MAN")" = "$(kv "$k" "$INFO")" ] \
        || err "release-info.txt의 $k($(kv "$k" "$INFO")) ≠ 매니페스트($(kv "$k" "$MAN"))"
done
[ "$(kv tag "$MAN")" = "v$V" ] || err "매니페스트 tag ≠ v$V"
[ "$(kv plugin_asset "$MAN")" = "$ZIP" ] || err "plugin_asset ≠ $ZIP"
[ "$(kv setup_asset "$MAN")" = "$SETUP" ] || err "setup_asset ≠ $SETUP"
sha=$(sha256sum "$DIST/assets/$ZIP" | cut -d' ' -f1)
[ "$sha" = "$(kv plugin_sha256 "$MAN")" ] || err "plugin_sha256 ≠ zip 실제 해시 $sha"
ssha=$(sha256sum "$DIST/assets/$SETUP" | cut -d' ' -f1)
[ "$ssha" = "$(kv setup_sha256 "$MAN")" ] || err "setup_sha256 ≠ zip 실제 해시 $ssha"
AV="$DIST/meta/av-scan.txt"
AV_AUDIO_OPTIONAL=
[ "${PUBLISH:-false}" = true ] || AV_AUDIO_OPTIONAL=1
why=$(av_report_problem "$AV" "$DIST/assets")
[ -z "$why" ] || err "백신 검사 보고서(av-scan.txt): $why"
AV_AUDIO_N=$(grep -c '^audio_file=' "$AV" || true)
if [ "$AV_AUDIO_N" = 0 ]; then
    echo "::warning::Defender 보고서에 음성 팩 zip이 없습니다 — dry run이라 계속합니다 (게시 실행이면 publish가 거부)"
    AV_AUDIO_NOTE="검사 안 함 (dry run — 팩 zip을 받지 못함, 게시면 거부)"
else
    AV_AUDIO_NOTE="zip ${AV_AUDIO_N}개 + 푼 내용 깨끗함 (매니페스트 audio_sha256과 일치)"
fi
[ -f "$DESC" ] || err "기술자가 없습니다: $DESC"
if [ -n "${EXPECT_PACK:-}" ] && [ "$(kv audio_pack "$MAN")" != "$EXPECT_PACK" ]; then
    err "매니페스트 audio_pack $(kv audio_pack "$MAN") ≠ 이번 실행이 렌더한 팩 $EXPECT_PACK"
fi

AUDIO_TAG=$(kv audio_tag "$MAN")
IFS=, read -r -a names <<< "$(kv audio_assets "$MAN")"
# 변경분 zip도 받는다 — 설치 흐름 검사가 이전 팩 사용자의 변경분 경로도 돈다
if [ -n "$(kv audio_delta_asset "$MAN")" ]; then
    names+=("$(kv audio_delta_asset "$MAN")")
fi
AUDIO_ARGS=(--audio-dir "$AUDIO")
mkdir -p "$AUDIO"
for n in "${names[@]}"; do
    [ -f "$AUDIO/$n" ] && continue
    if ! curl -fsSL --retry 5 --retry-all-errors -o "$AUDIO/$n" \
        "https://github.com/$REPO/releases/download/$AUDIO_TAG/$n"; then
        rm -f "$AUDIO/$n"
        if [ "${PUBLISH:-false}" = true ]; then
            err "음성 팩 $AUDIO_TAG/$n 을(를) 받지 못했습니다"
        fi
        echo "::warning::음성 팩 $AUDIO_TAG/$n 없음 — dry run이라 팩 설치 흐름은 건너뜁니다"
        AUDIO_ARGS=()
        break
    fi
done

dotnet build simhub/tests/TeamRadio56.Replay/TeamRadio56.Replay.csproj -c Release -v q --nologo
simhub/tests/TeamRadio56.Replay/bin/Release/net8.0/teamradio56-replay \
    --release-check "$DESC" --manifest "$MAN" ${AUDIO_ARGS[@]+"${AUDIO_ARGS[@]}"}

{
    echo "### 아티팩트 검증 — $(kv tag "$MAN")"
    echo
    echo "- $SETUP sha256 \`$ssha\`"
    echo "- $ZIP sha256 \`$sha\`"
    echo "- 음성 팩 $(kv audio_pack "$MAN") ($AUDIO_TAG): $([ ${#AUDIO_ARGS[@]} -gt 0 ] && echo '설치 흐름 확인' || echo '건너뜀') · Defender: $AV_AUDIO_NOTE"
    echo "- SimHub: $(kv simhub_wpf_version "$INFO") (SimHub.Plugins $(kv simhub_plugins_version "$INFO"))"
    echo "- Defender 검사: 엔진 $(kv engine_version "$AV") · 서명 $(kv antivirus_signature_version "$AV") ($(kv signature_updated "$AV")) · 자체 시험 $(kv selftest "$AV") ($(kv selftest_threat "$AV")) · zip 안의 시험 파일 $(kv selftest_archive "$AV") · $(kv result "$AV") · 파일 $(kv scanned_files "$AV")개 + 압축 푼 $(kv extracted_files "$AV")개"
    echo
    echo "<details><summary>릴리스 본문에 붙을 '파일 검증' 절 (미리 보기)</summary>"
    echo
    release_verify_section "$AV" "$DIST/assets" "$V"
    echo
    echo "</details>"
} >> "$SUMMARY"
