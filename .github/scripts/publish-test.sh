#!/usr/bin/env bash
# Nightshift 테스트 빌드 게시 — 검증된 아티팩트를 프리릴리스 nightshift-test 하나에 덮어 올린다.
# 빌드하지 않는다. release 워크플로를 수동 실행하면서 test_build를 켰을 때 publish-test 잡이 부른다.
#
# 정식 게시(publish-release.sh)와 다른 점:
#   - 아무 브랜치의 커밋이어도 된다 (main이 아니어도). 게시된 최신과 버전을 비교하지 않는다
#   - 프리릴리스이고 latest가 아니다 → 사용자 업데이터(releases/latest)에도, 정식 게시의 버전 비교
#     (published_plugin_max — 프리릴리스 제외)에도 걸리지 않는다
#   - 태그 nightshift-test를 매번 지우고 이 커밋에 다시 만든다 — 받는 주소(사이트 /nightshift/test가
#     이 릴리스의 매니페스트를 읽어 zip으로 넘긴다)가 바뀌지 않게. 지우기 전에 그 릴리스가 프리릴리스인지
#     본다 (프리릴리스가 아니면 아무것도 지우지 않고 멈춘다)
# 같은 점: 자산 구성·sha256·빌드 커밋 재확인, Defender 검사 보고서(음성 팩 검사도, 봐주기 없음),
# 본문 끝 '파일 검증' 절, 게시 뒤 받는 주소 확인.
#
# env: SHA REF_NAME GH_TOKEN REPO   — 작업 폴더에 dist/ci (아티팩트)
set -euo pipefail

: "${SHA:?}" "${REF_NAME:?}" "${REPO:?}"
export REPO
SUMMARY=${GITHUB_STEP_SUMMARY:-/dev/null}
DIST=dist/ci
TEST_TAG=nightshift-test
SITE_TEST=https://simracing-utils.pages.dev/nightshift/test
# shellcheck source=release-lib.sh
. "$(dirname "$0")/release-lib.sh"

err() { echo "::error::$*"; exit 1; }
kv() { sed -n "s/^$1=//p" "$2" | head -n1; }

MAN="$DIST/assets/teamradio56-release.txt"
INFO="$DIST/meta/release-info.txt"
AV="$DIST/meta/av-scan.txt"
V=$(kv version "$MAN")
ZIP="$DIST/assets/teamradio56-plugin-$V.zip"      # 업데이터가 받는 zip
SETUP="$DIST/assets/Nightshift-plugin-$V.zip"     # 사람이 받는 zip (DLL 하나)
SHORT=${SHA:0:7}

# 1. 아티팩트 재확인 (verify-artifact 잡이 본 파일과 같은지) — 매니페스트는 빌드한 그대로 (tag=v<버전>)
mapfile -t files < <(find "$DIST/assets" -mindepth 1 -maxdepth 1 -printf "%f\n" | LC_ALL=C sort)
[ "${files[*]}" = "Nightshift-plugin-$V.zip teamradio56-plugin-$V.zip teamradio56-release.txt" ] || err "assets 구성이 다릅니다: ${files[*]}"
[ "$(kv tag "$MAN")" = "v$V" ] || err "매니페스트 tag $(kv tag "$MAN") ≠ v$V"
[ "$(sha256sum "$ZIP" | cut -d' ' -f1)" = "$(kv plugin_sha256 "$MAN")" ] || err "plugin_sha256 불일치"
[ "$(sha256sum "$SETUP" | cut -d' ' -f1)" = "$(kv setup_sha256 "$MAN")" ] || err "setup_sha256 불일치"
[ "$(kv commit "$INFO")" = "$SHA" ] || err "빌드 커밋 $(kv commit "$INFO") ≠ 이 실행의 커밋 $SHA"
AV_AUDIO_OPTIONAL=
why=$(av_report_problem "$AV" "$DIST/assets")
[ -z "$why" ] || err "백신 검사 보고서(av-scan.txt): $why — 게시하지 않습니다"

# 2. 지금 latest — 게시 뒤에도 그대로여야 한다
before=$(gh api "repos/$REPO/releases/latest" --jq .tag_name 2> /dev/null || true)
[ "$before" != "$TEST_TAG" ] || err "releases/latest가 $TEST_TAG 입니다 — 화면에서 정식 릴리스를 latest로 되돌린 뒤 다시"

# 3. 이전 테스트 빌드 — 프리릴리스일 때만 지운다 (태그까지)
rc=0
rel=$(gh_published_release "$TEST_TAG") || rc=$?
case "$rc" in
    0)
        [ "$(jq -r '.prerelease // false' <<< "$rel")" = true ] \
            || err "$TEST_TAG 릴리스가 프리릴리스가 아닙니다 — 지우지 않습니다. 화면에서 확인하세요"
        gh release delete "$TEST_TAG" --repo "$REPO" --cleanup-tag --yes
        ;;
    2) ;;
    *) err "릴리스 $TEST_TAG 를 확인하지 못했습니다 (gh api)" ;;
esac
# 릴리스 없이 태그만 남았으면(지난 실행이 중간에 멈춤) 태그도 지운다 — 새 태그는 이 커밋에
if gh api "repos/$REPO/git/matching-refs/tags/$TEST_TAG" --jq '.[].ref' | grep -qx "refs/tags/$TEST_TAG"; then
    gh api -X DELETE "repos/$REPO/git/refs/tags/$TEST_TAG" > /dev/null
fi

# 4. 게시 — 프리릴리스, latest 아님, 이 커밋에 태그. 본문 = 안내 + '파일 검증' 절
body=$(mktemp)
{
    echo "Nightshift 테스트 빌드 — 브랜치 \`$REF_NAME\` 커밋 \`$SHORT\`."
    echo
    echo "정식 릴리스가 아닙니다. 플러그인의 자동 업데이트에는 나오지 않고, 다음 테스트 빌드가 이 릴리스를 덮어씁니다."
    echo "받기: $SITE_TEST (zip 안의 Nightshift.SimHub.dll 을 SimHub 폴더에 넣습니다)"
    echo
    release_verify_section "$AV" "$DIST/assets" "$V"
} > "$body"
gh release create "$TEST_TAG" "$SETUP" "$ZIP" "$MAN" --repo "$REPO" \
    --title "Nightshift 테스트 빌드 $V ($REF_NAME @ $SHORT)" --notes-file "$body" \
    --prerelease --latest=false --target "$SHA"
rm -f "$body"

# 5. 받는 주소 확인 — 테스트 매니페스트가 이 버전이고, latest는 그대로
ok=false
for _ in 1 2 3 4 5 6 7 8 9 10; do
    tv=$(curl -fsSL "https://github.com/$REPO/releases/download/$TEST_TAG/teamradio56-release.txt" 2> /dev/null \
        | sed -n 's/^version=//p' || true)
    lt=$(gh api "repos/$REPO/releases/latest" --jq .tag_name 2> /dev/null || true)
    if [ "$tv" = "$V" ] && [ "$lt" = "$before" ]; then
        ok=true
        break
    fi
    sleep 6
done
[ "$ok" = true ] || err "게시 후 확인 실패 — 테스트 매니페스트 version='$tv' (기대 $V), latest='$lt' (전 '$before')"

{
    echo "### ✅ Nightshift 테스트 빌드: $V ($REF_NAME @ $SHORT)"
    echo
    echo "- 받기: $SITE_TEST"
    echo "- https://github.com/$REPO/releases/tag/$TEST_TAG (프리릴리스, latest 아님 — latest는 ${before:-없음} 그대로)"
} >> "$SUMMARY"
echo "✅ 테스트 빌드 $V 게시 완료 — $SITE_TEST"
