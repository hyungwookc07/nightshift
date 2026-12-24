#!/usr/bin/env bash
# 리플레이 회귀 — C# 포팅이 파이썬과 같은 판단을 내는지 검증.
#
# data/replays/*.jsonl.gz 각각에 대해:
#   1) 파이썬 기준값 생성 (tools/replay_calls.py)
#   2) C# 러너 실행 (tests/TeamRadio56.Replay)
#   3) 수락 이벤트 시퀀스 비교 (순서·타이밍·데이터·결정적 멘트 'say' 완전 일치 요구)
#   4) 레이스 종료 오라클 — 남은 랩 트레이스 파이썬 ↔ C# 일치, race_end_* 리플레이는
#      체커 뒤까지 가고 정답(.truth.json)과 마지막 랩·체커 콜(등급)·체커 뒤 무전(쿨다운·
#      요약·피트인)·피니시 뒤 침묵까지 대조 (tools/make_race_end_replays.py가 만들고
#      --check로 재생성 대조; <이름>.config.json은 두 하니스가 읽는 설정 덮어쓰기)
#   (iRacing — --iracing-selftest: 가짜 SDK 메모리로 리더·엔진을 끝에서 끝으로, C#만)
#   5) 기대 콜 — <이름>.expect.json이 있는 리플레이(rival_pit, align*, wing*, session_*, traffic_class_*,
#      sector_yellow_*)는 수락 콜을 정답 목록과 파이썬·C# 각각 대조 (tools/expect_calls.py — 세션
#      브리핑은 문장까지, 트래픽 클래스는 변형 풀의 풀·슬롯(클래스 호칭)까지, 섹터 옐로는 콜 문장까지;
#      생성기 tools/make_rival_pit_replay.py · tools/make_align_replay.py · tools/make_wing_replay.py ·
#      tools/make_session_replays.py · tools/make_traffic_class_replay.py ·
#      tools/make_sector_flag_replays.py --check)
#
# 무전 언어는 en·ko 둘 다 대조한다 (플러그인 목소리 en-george = kokoro, ko-m1·ko-f4 = supertonic3 —
# voices.py · RadioVoices). 멘트 풀·팩 파일명·문장 세그먼트·커버리지 퍼즈·리플레이 콜·커버리지 100%.
# 파이썬 단독 앱의 edge 목소리는 파이썬 자체 검사(셀프테스트)로만 돈다.
#
# 사용법:  bash simhub/verify/replay-check.sh
#
# 환경 변수 (CI가 쓴다):
#   TEAMRADIO56_STRICT=1         도구가 없어 건너뛰던 검사(pwsh, numpy/soundfile)를 실패로
#   TEAMRADIO56_REQUIRE_CACHE=1  audio_cache/*_rfx3.wav가 없으면 실패 (실캐시 Resolve 필수)
#   TEAMRADIO56_AUDIO_DIR=폴더   음성 팩 zip 폴더 — release.ps1 -AudioDir 대조 + 팩 설치 흐름
#                                (영어 팩. 다른 목소리면 그 기술자·멘트 집합으로 zip만 대조)
#   TEAMRADIO56_VOICE=ID         audio_cache·AUDIO_DIR가 이 목소리의 팩 (voices.py, 기본 en-george —
#                                audio-pack 워크플로가 렌더한 목소리를 준다)
#   TEAMRADIO56_JOBS=N           동시에 돌릴 검사 묶음 수 (기본: 코어 수)
set -euo pipefail

cd "$(dirname "$0")/../.."      # 저장소 루트

VOICE=${TEAMRADIO56_VOICE:-en-george}
python3 -I voices.py env "$VOICE" > /dev/null || { echo "❌ TEAMRADIO56_VOICE=$VOICE 모르는 목소리"; exit 1; }

echo "▶ C# 리플레이 러너 빌드"
dotnet build simhub/tests/TeamRadio56.Replay/TeamRadio56.Replay.csproj \
    -c Release -v q --nologo

RUNNER=simhub/tests/TeamRadio56.Replay/bin/Release/net8.0/teamradio56-replay
OUT=$(mktemp -d)
trap 'rm -rf "$OUT"' EXIT

fail=0
STRICT=${TEAMRADIO56_STRICT:-0}

# 선택 도구가 없을 때 — 로컬은 건너뛰고, CI(STRICT)는 조용히 빠지지 않게 실패
skip_or_fail() {
    if [ "$STRICT" = 1 ]; then
        echo "❌ $1 (TEAMRADIO56_STRICT=1)"
        fail=1
    else
        echo "⏭  $1"
    fi
}

check_names() {
echo
echo "▶ C# 멘트 풀 생성물 최신 (tools/gen_csharp_phrases.py --check)"
if ! python3 tools/gen_csharp_phrases.py --check; then
    fail=1
fi

echo
echo "▶ 멘트 풀 / 슬롯 포매팅 대조 (en, 사전 캐시 텍스트 전체 집합)"
python3 tools/dump_pregen.py --lang en --out "$OUT/py_pregen.txt"
"$RUNNER" --dump-pregen --out "$OUT/cs_pregen.txt"
if [ -s "$OUT/py_pregen.txt" ] && diff -q "$OUT/py_pregen.txt" "$OUT/cs_pregen.txt" > /dev/null; then
    echo "✅ 일치 — $(wc -l < "$OUT/py_pregen.txt")개 텍스트 동일"
else
    echo "❌ 멘트 풀 불일치 (또는 빈 출력):"
    diff "$OUT/py_pregen.txt" "$OUT/cs_pregen.txt" | head -20
    fail=1
fi

# 파이썬 덤프는 "톤 kokoro edge 텍스트" — edge 열은 파이썬 단독 앱 전용이라 C#과는 kokoro 열만
echo
echo "▶ 음성 팩 파일명 규약 대조 (kokoro md5 앞 20자 등)"
python3 tools/dump_pregen.py --cache-names --out "$OUT/py_names_full.txt"
cut -f1,2,4 "$OUT/py_names_full.txt" > "$OUT/py_names.txt"
"$RUNNER" --dump-cache-names --out "$OUT/cs_names.txt"
if [ -s "$OUT/py_names.txt" ] && diff -q "$OUT/py_names.txt" "$OUT/cs_names.txt" > /dev/null; then
    echo "✅ 일치 — $(wc -l < "$OUT/py_names.txt")개 파일명 동일"
else
    echo "❌ 캐시 파일명 불일치 (또는 빈 출력) — 플러그인이 음성 팩을 못 찾게 됩니다:"
    diff "$OUT/py_names.txt" "$OUT/cs_names.txt" | head -10
    fail=1
fi

# 문장 단위 사전 생성 (en 전용) — 문장 집합과 세그먼트 파일명 대조. 3단계는 HUD 리포트.

echo
echo "▶ 문장 단위 사전 생성 대상 대조 (en, 단계 1~3)"
python3 tools/dump_pregen.py --sentences --tiers 1,2,3 \
    --out "$OUT/py_sent.txt"
"$RUNNER" --dump-sentences --tier 3 --out "$OUT/cs_sent.txt"
if diff -q "$OUT/py_sent.txt" "$OUT/cs_sent.txt" > /dev/null; then
    echo "✅ 일치 — $(wc -l < "$OUT/py_sent.txt")개 문장 동일"
else
    echo "❌ 문장 집합 불일치 — 조립 멘트가 세그먼트 캐시를 못 찾게 됩니다:"
    diff "$OUT/py_sent.txt" "$OUT/cs_sent.txt" | head -20
    fail=1
fi

echo
echo "▶ 세그먼트 파일명 규약 대조 (_seg1.wav)"
python3 tools/dump_pregen.py --seg-names --tiers 1,2,3 \
    --out "$OUT/py_seg_names.txt"
"$RUNNER" --dump-seg-names --tier 3 --out "$OUT/cs_seg_names.txt"
if diff -q "$OUT/py_seg_names.txt" "$OUT/cs_seg_names.txt" > /dev/null; then
    echo "✅ 일치 — $(wc -l < "$OUT/py_seg_names.txt")개 파일명 동일"
else
    echo "❌ 세그먼트 파일명 불일치:"
    diff "$OUT/py_seg_names.txt" "$OUT/cs_seg_names.txt" | head -10
    fail=1
fi
}

# 한국어 목소리 팩 — 같은 열거기를 ko로 돌린 결과가 파이썬 ↔ C# 같아야 한다 (목소리마다 클립 키가 다르다)
check_ko_names() {
echo
echo "▶ 한국어 멘트 풀 · 팩 파일명 · 문장 세그먼트 대조 (ko-m1 · ko-f4)"
ko_names_ok=1
for voice in ko-m1 ko-f4; do
    python3 tools/dump_pregen.py --voice "$voice" --out "$OUT/py_pregen_$voice.txt" 2> /dev/null
    "$RUNNER" --voice "$voice" --dump-pregen --out "$OUT/cs_pregen_$voice.txt" 2> /dev/null
    python3 tools/dump_pregen.py --voice "$voice" --cache-names --out "$OUT/py_names_full_$voice.txt" 2> /dev/null
    cut -f1,2,4 "$OUT/py_names_full_$voice.txt" > "$OUT/py_names_$voice.txt"
    "$RUNNER" --voice "$voice" --dump-cache-names --out "$OUT/cs_names_$voice.txt" 2> /dev/null
    python3 tools/dump_pregen.py --voice "$voice" --sentences --tiers 1,2,3 \
        --out "$OUT/py_sent_$voice.txt" 2> /dev/null
    "$RUNNER" --voice "$voice" --dump-sentences --tier 3 --out "$OUT/cs_sent_$voice.txt" 2> /dev/null
    python3 tools/dump_pregen.py --voice "$voice" --seg-names --tiers 1,2,3 \
        --out "$OUT/py_seg_$voice.txt" 2> /dev/null
    "$RUNNER" --voice "$voice" --dump-seg-names --tier 3 --out "$OUT/cs_seg_$voice.txt" 2> /dev/null
    for k in pregen names sent seg; do
        if [ -s "$OUT/py_${k}_$voice.txt" ] && cmp -s "$OUT/py_${k}_$voice.txt" "$OUT/cs_${k}_$voice.txt"; then
            :
        else
            echo "❌ $voice $k 불일치 (또는 빈 출력):"
            diff "$OUT/py_${k}_$voice.txt" "$OUT/cs_${k}_$voice.txt" | head -10
            ko_names_ok=0
        fi
    done
done
if [ "$ko_names_ok" = 1 ]; then
    echo "✅ 일치 — 통문장 $(wc -l < "$OUT/py_pregen_ko-m1.txt")개 · 문장 $(wc -l < "$OUT/py_sent_ko-m1.txt")개," \
        "목소리 2개의 파일명까지 동일"
    # 두 목소리는 문장이 같고 파일명만 달라야 한다 (한 폴더에 섞여도 서로 가리지 않게)
    if cmp -s "$OUT/py_names_ko-m1.txt" "$OUT/py_names_ko-f4.txt" \
        || ! cmp -s <(cut -f1,3 "$OUT/py_names_ko-m1.txt" | sort) <(cut -f1,3 "$OUT/py_names_ko-f4.txt" | sort); then
        echo "❌ ko-m1 · ko-f4 팩은 같은 문장에 다른 파일명이어야 합니다"
        ko_names_ok=0
    fi
fi
[ "$ko_names_ok" = 1 ] || fail=1
}

# CI 음성 팩 렌더는 N개 잡이 --shard K/N로 나눠 렌더하고 합친다 — 빠지거나 겹치면
# 팩에 구멍이 나거나(렌더 후 게이트에서야 발견) 시간이 낭비된다
check_shards() {
echo
echo "▶ 음성 팩 렌더 샤드 분할 (--shard K/3 합집합 = 전체, 겹침 없음 — en kokoro · ko supertonic3)"
shard_ok=1
for pass in whole segments ko-whole ko-segments; do
    SHARD_ARGS=(--config __defaults_only__ --engine kokoro --dry-run)
    case "$pass" in
        ko-*) SHARD_ARGS=(--config __defaults_only__ --voice ko-m1 --dry-run) ;;
    esac
    if [ "${pass#ko-}" = segments ]; then
        SHARD_ARGS+=(--segments --tiers 1,2,3)
    fi
    python3 tools/pregen_audio.py "${SHARD_ARGS[@]}" | grep '^  ' | sort > "$OUT/shard_all_$pass.txt"
    : > "$OUT/shard_union_$pass.txt"
    for k in 1 2 3; do
        python3 tools/pregen_audio.py "${SHARD_ARGS[@]}" --shard "$k/3" | grep '^  ' \
            >> "$OUT/shard_union_$pass.txt"
    done
    sort "$OUT/shard_union_$pass.txt" -o "$OUT/shard_union_$pass.txt"
    if [ -s "$OUT/shard_all_$pass.txt" ] && cmp -s "$OUT/shard_all_$pass.txt" "$OUT/shard_union_$pass.txt"; then
        echo "✅ $pass: $(wc -l < "$OUT/shard_all_$pass.txt")개 = 샤드 3개 합집합"
    else
        echo "❌ $pass: 샤드 합집합이 전체와 다름 (빠짐 '<' / 겹침·추가 '>'):"
        diff "$OUT/shard_all_$pass.txt" "$OUT/shard_union_$pass.txt" | head -10
        shard_ok=0
    fi
done
[ "$shard_ok" = 1 ] || fail=1
}

# 한국어 합성 입력 — 숫자·영문을 읽을 글자로 (P3 "피 쓰리", 2.4초 "이 점 사 초"). 팩 문장 전부가
# 변환돼야 렌더가 이상한 소리를 내지 않는다 (키·자막은 원문이라 C# 대응은 없다)
check_ko_speech() {
echo
echo "▶ 한국어 읽기 변환 (speech_ko 셀프테스트 + 한국어 팩 문장 전체)"
python3 speech_ko.py --pack || fail=1
}

# 커버리지 퍼즈 — 순수 조립 함수에 도메인 안팎 값을 넣어 가상 음성 팩으로 판정.
# 도메인 안 값은 통문장/조립으로, 밖은 억제·클램프·허용된 무음으로만 나가야 한다.
check_fuzz() {
echo
echo "▶ 커버리지 퍼즈 (가상 음성 팩, 파이썬 ↔ C#, $1)"
local lang=$1
python3 tools/coverage_fuzz.py gen --seed 56 --out "$OUT/fuzz_cases_$lang.jsonl"
python3 tools/coverage_fuzz.py eval --cases "$OUT/fuzz_cases_$lang.jsonl" --lang "$lang" \
    --out "$OUT/fuzz_py_$lang.tsv"
"$RUNNER" --lang "$lang" --fuzz-eval "$OUT/fuzz_cases_$lang.jsonl" \
    --out "$OUT/fuzz_cs_$lang.tsv"
if ! python3 tools/coverage_fuzz.py check --py "$OUT/fuzz_py_$lang.tsv" \
    --cs "$OUT/fuzz_cs_$lang.tsv" --lang "$lang"; then
    fail=1
fi
}

# 생성된 오디오 캐시가 로컬에 있으면 실제 Resolve까지 확인 (선택 게이트)
check_cache() {
if [ -d audio_cache ] && ls audio_cache/*_rfx3.wav > /dev/null 2>&1; then
    echo
    echo "▶ 실캐시 Resolve 확인 (audio_cache/, 목소리 $VOICE)"
    if ! "$RUNNER" --voice "$VOICE" --check-cache audio_cache --tier 3; then
        fail=1
    fi
elif [ "${TEAMRADIO56_REQUIRE_CACHE:-0}" = 1 ]; then
    echo
    echo "❌ audio_cache/*_rfx3.wav 없음 — 실캐시 Resolve 필수 (TEAMRADIO56_REQUIRE_CACHE=1)"
    fail=1
fi
}

# 숫자 표기 — C#이 파이썬과 같은 숫자를 말해야 사전 생성 문장과 맞는다
check_tables() {
echo
echo "▶ 고정소수점 표기 대조 (Messages.PyFixed ↔ 파이썬 f-string)"
python3 tools/fixed_check.py --in "$OUT/fixed_in.tsv" --expect "$OUT/fixed_py.txt"
"$RUNNER" --fixed-check "$OUT/fixed_in.tsv" --out "$OUT/fixed_cs.txt"
if diff -q "$OUT/fixed_py.txt" "$OUT/fixed_cs.txt" > /dev/null; then
    echo "✅ 일치 — $(wc -l < "$OUT/fixed_py.txt")개 표기 동일 (반올림 경계 포함)"
else
    echo "❌ 숫자 표기 불일치:"
    paste "$OUT/fixed_in.tsv" "$OUT/fixed_py.txt" "$OUT/fixed_cs.txt" \
        | awk -F'\t' '$3 != $4' | head -10
    fail=1
fi

# 클래스 정규화 — 실제 LMU 클래스 문자열 후보를 계열·서열·호칭·빠른 클래스·진단 로그로
# 판정한 결과가 파이썬 vehicle_class와 C# VehicleClass에서 바이트 단위로 같아야 한다
echo
echo "▶ 클래스 정규화 대조 (vehicle_class ↔ VehicleClass)"
python3 tools/class_check.py --in "$OUT/class_in.tsv" --expect "$OUT/class_py.tsv"
"$RUNNER" --class-check "$OUT/class_in.tsv" --out "$OUT/class_cs.tsv"
if [ -s "$OUT/class_py.tsv" ] && cmp -s "$OUT/class_py.tsv" "$OUT/class_cs.tsv"; then
    echo "✅ 일치 — $(wc -l < "$OUT/class_py.tsv")줄 동일 (계열·서열·호칭·같은 클래스·빠른 클래스·무전 호칭·진단·페이스)"
else
    echo "❌ 클래스 정규화 불일치 (또는 빈 출력):"
    diff "$OUT/class_py.tsv" "$OUT/class_cs.tsv" | head -10
    fail=1
fi
}

# 업데이터 Core — 매니페스트·버전 비교·DLL 교체/롤백·zip-slip·sha·음성 팩 표식.
# 로드된 DLL 이름 바꾸기 자체는 Windows 전용이라 가짜 파일 조작으로 흉내 낸다.
check_update() {
echo
echo "▶ 업데이터 셀프테스트 (임시 폴더, 네트워크 없음 — HTTP는 로컬 서버)"
if ! "$RUNNER" --update-selftest; then
    fail=1
fi
}

# 한 목소리 정책 — 플러그인 목소리는 kokoro 음성 팩 하나. 팩에 없는 콜, 팩이 없거나
# 설치가 끊긴 세션의 콜은 다른 목소리로 새지 않고 무음(자막만)
check_voice() {
echo
echo "▶ 한 목소리 정책 셀프테스트 (C#, kokoro 음성 팩 전용)"
if ! "$RUNNER" --voice-selftest; then
    fail=1
fi
}

check_voice_table() {
echo
echo "▶ 한 목소리 정책 셀프테스트 (파이썬 — edge·ko·섞임 허용 포함, 단독 앱 정책)"
if ! python3 tools/voice_policy_selftest.py; then
    fail=1
fi

# 파이썬 결정표(engine × lang × pack) 중 플러그인에 해당하는 kokoro·en 4행만 대조한다.
# 파이썬 단독 앱이 팩 없이 edge로 대신 말하는 자리가 플러그인에선 무음(none)이어야 하고,
# 사유(note)는 같은 문자열이어야 한다.
echo
echo "▶ 음성 팩 상태 결정표 대조 (파이썬 kokoro·en 행 ↔ C#)"
python3 tools/voice_policy_selftest.py --dump-table --out "$OUT/py_voice_table_all.tsv"
awk -F'\t' -v OFS='\t' '$1 == "kokoro" && $2 == "en" { v = ($4 == "edge") ? "none" : $4; print $3, v, $5 }' \
    "$OUT/py_voice_table_all.tsv" > "$OUT/py_voice_table.tsv"
"$RUNNER" --dump-voice-table --out "$OUT/cs_voice_table.tsv"
if [ "$(wc -l < "$OUT/py_voice_table.tsv")" != 4 ]; then
    echo "❌ 파이썬 결정표에서 kokoro·en 4행을 찾지 못함 (형식이 바뀌었나?):"
    head -5 "$OUT/py_voice_table_all.tsv"
    fail=1
elif diff -q "$OUT/py_voice_table.tsv" "$OUT/cs_voice_table.tsv" > /dev/null; then
    echo "✅ 일치 — 팩 상태 4종 (ok/partial → kokoro, incomplete/none → 무음) 사유까지 동일"
else
    echo "❌ 음성 팩 상태 결정표 불일치 (팩 상태 / 목소리 / 사유):"
    diff "$OUT/py_voice_table.tsv" "$OUT/cs_voice_table.tsv" | head -10
    fail=1
fi
if ! python3 tools/voice_policy_selftest.py --pack-fixtures "$OUT/packstate" \
    || ! "$RUNNER" --pack-state-check "$OUT/packstate"; then
    fail=1
fi
}

# 설정 파일 호환 — 예전 버전의 키(EngineMode=python, EdgeVoice, VoiceLanguage=ko …)가
# 남은 teamradio56.settings.txt를 오류 없이 읽고, 다음 저장 때 지운다
check_settings() {
echo
echo "▶ 설정 파일 호환 셀프테스트 (옛 키 무시)"
if ! "$RUNNER" --settings-selftest; then
    fail=1
fi
}

# 아이패드 터치패드 — 명령 해석·키 이름·사설망 판정, 루프백 서버에 페이지 요청과 WebSocket 명령
check_touch() {
echo
echo "▶ 터치패드 셀프테스트 (명령 · WebSocket 서버)"
if ! "$RUNNER" --touch-selftest; then
    fail=1
fi
}

# Data 모듈 — 대시용 값(DashData). 만든 스냅샷의 경우들, 그리고 리플레이 전부를 틱마다 넣어
# 값이 범위 안인지와 아는 리플레이에서 클래스·연료가 실제로 채워지는지. C#만
check_data() {
echo
echo "▶ Data 모듈 셀프테스트 (대시용 값 — 만든 경우 + 리플레이 전부)"
if ! "$RUNNER" --data-selftest data/replays; then
    fail=1
fi
}

# Dashboards 모듈 — 사이트 목록 읽기(simrut 이 내는 파일의 사본 simhub/tests/fixtures/dash_catalog_sample.json 포함),
# DashTemplates 설치(바뀐 파일만, 실패하면 되돌리기), 설치 기록·상태, 컨트롤러. 가짜 다운로더, C#만
check_dash() {
echo
echo "▶ 대시보드 셀프테스트 (목록 · 설치 · 되돌리기 · 기록)"
if ! "$RUNNER" --dash-selftest simhub/tests/fixtures/dash_catalog_sample.json; then
    fail=1
fi
}

# iRacing — 가짜 SDK 메모리(헤더·변수 표·세션 정보 YAML·값 줄 버퍼)를 틱마다 써 넣고 리더 → 엔진
# (가상 시계) → 수락 콜까지 본다: 리더 상태·찢긴 읽기·없는 변수·YAML·페이즈·갭·녹화 왕복, 스타트
# 스포터·레이스 중 좌우(게임 신호)·좌우 콜 끔·깃발·멀티클래스(예상 랩)·체커. 파이썬 단독 앱은
# LMU 전용이라 대조 없이 C#만
check_iracing() {
echo
echo "▶ iRacing 셀프테스트 (가짜 SDK 메모리 → 리더 → 엔진 → 콜)"
if ! "$RUNNER" --iracing-selftest; then
    fail=1
fi
}

# LMU 내장 공유 메모리(LMU_Data) — 기계가 읽는 명세(docs/lmu_native_layout.json)로 파이썬이 합성
# 덤프를 만들고, 실제 C# 리더가 읽은 스냅샷을 파이썬이 같은 명세로 계산한 기대값과 대조한다 (C#
# 오프셋·타입 실수를 C# 코드와 독립적으로 잡는다). 같은 상태를 rF2 플러그인 버퍼로 읽은 스냅샷과도
# 같아야 하고(동등성), 원천 선택·대체 규칙(매핑 없음·찢김·멈춤·값 검증 …)은 러너 셀프테스트로
check_lmu() {
echo
echo "▶ LMU 내장 공유 메모리 교차 검증 (명세 → 합성 덤프 → C# 리더 · rF2 동등성 · 대체 규칙)"
LMU="$OUT/lmu"
if python3 -I tools/lmu_native_blob.py verify-spec \
    && python3 -I tools/lmu_native_blob.py pack --dir "$LMU"; then
    "$RUNNER" --lmu-native-dump "$LMU/native.bin" --extended "$LMU/rf2_extended.bin" \
        --out "$LMU/cs_native.tsv" \
        && python3 -I tools/lmu_native_blob.py check --expect "$LMU/expected.tsv" \
            --got "$LMU/cs_native.tsv" --label "내장 덤프 → 스냅샷 (+ rF2 Extended 보충)" \
        || fail=1
    "$RUNNER" --lmu-native-dump "$LMU/native.bin" --out "$LMU/cs_native_noext.tsv" \
        && python3 -I tools/lmu_native_blob.py check --expect "$LMU/expected_noext.tsv" \
            --got "$LMU/cs_native_noext.tsv" --label "내장 덤프 → 스냅샷 (DLL 없음)" \
        || fail=1
    "$RUNNER" --rf2-dump "$LMU/rf2_scoring.bin" "$LMU/rf2_telemetry.bin" \
        --extended "$LMU/rf2_extended.bin" --out "$LMU/cs_rf2.tsv" \
        && python3 -I tools/lmu_native_blob.py check --expect "$LMU/expected.tsv" \
            --got "$LMU/cs_rf2.tsv" --label "같은 상태의 rF2 버퍼 → 스냅샷" \
        || fail=1
    if [ -s "$LMU/cs_native.tsv" ] && cmp -s "$LMU/cs_native.tsv" "$LMU/cs_rf2.tsv"; then
        echo "✅ 동등성 — 내장 메모리와 rF2 버퍼가 같은 스냅샷 ($(wc -l < "$LMU/cs_rf2.tsv")줄 바이트 동일)"
    else
        echo "❌ 내장 메모리와 rF2 버퍼의 스냅샷이 다름:"
        diff "$LMU/cs_native.tsv" "$LMU/cs_rf2.tsv" | head -10 || true
        fail=1
    fi
    "$RUNNER" --lmu-native-selftest "$LMU/native.bin" --extended "$LMU/rf2_extended.bin" || fail=1
else
    fail=1
fi
}

# 릴리스 도구 — 음성 팩 기술자와 매니페스트 형식을 Core 파서로 대조하고, pwsh가 있으면
# release.ps1을 검증 모드(빌드·게시 없음)로 돌려 그 출력으로 사용자 업데이트 흐름을 재현한다.
# TEAMRADIO56_AUDIO_DIR에 팩 zip 폴더를 주면 음성 팩 설치 흐름까지 돈다 (선택).
check_release_tools() {
echo
echo "▶ 릴리스 도구 (voice_lines/audio_pack.txt · release.ps1 · release.bat)"
if ! "$RUNNER" --release-check voice_lines/audio_pack.txt; then
    fail=1
fi
# bat은 CRLF여야 cmd가 줄을 제대로 읽고, ps1은 BOM이 있어야 Windows PowerShell 5가 한글을 읽는다
for bat in update.bat release.bat; do
    if [ "$(grep -c $'\r$' "$bat")" != "$(wc -l < "$bat")" ] || [ -n "$(tail -c1 "$bat")" ]; then
        echo "❌ $bat 줄 끝이 CRLF가 아닙니다"
        fail=1
    fi
done
for ps in update.ps1 release.ps1 simhub/ci/install-simhub.ps1 simhub/ci/scan-defender.ps1; do
    if [ "$(head -c3 "$ps" | od -An -tx1 | tr -d ' ')" != "efbbbf" ]; then
        echo "❌ $ps 에 UTF-8 BOM이 없습니다"
        fail=1
    fi
done
PWSH=$(command -v pwsh || true)
if [ -z "$PWSH" ] && [ -x "$HOME/.dotnet/tools/pwsh" ]; then
    PWSH="$HOME/.dotnet/tools/pwsh"
fi
if [ -n "$PWSH" ]; then
    if ! "$PWSH" -NoProfile -NonInteractive -File simhub/verify/ps-check.ps1 \
        update.ps1 release.ps1 simhub/ci/install-simhub.ps1 simhub/ci/scan-defender.ps1 simhub/verify/ps-check.ps1; then
        fail=1
    fi
    # 릴리스 백신 게이트(Windows 러너 전용)의 순수 함수 — EICAR 조립(68바이트·sha256), 제외 판정,
    # MpCmdRun 출력 판정, 보고서 형식. Defender는 건드리지 않는다
    if ! "$PWSH" -NoProfile -NonInteractive -File simhub/ci/scan-defender.ps1 -SelfTest; then
        fail=1
    fi
    mkdir -p "$OUT/rel/dlls"
    printf 'MZ release-check core' > "$OUT/rel/dlls/Nightshift.Core.dll"
    printf 'MZ release-check simhub' > "$OUT/rel/dlls/Nightshift.SimHub.dll"
    REL_AUDIO=()
    if [ -n "${TEAMRADIO56_AUDIO_DIR:-}" ] && [ "$VOICE" = en-george ]; then
        REL_AUDIO=(-AudioDir "$TEAMRADIO56_AUDIO_DIR")
    elif [ -n "${TEAMRADIO56_AUDIO_DIR:-}" ]; then
        # 다른 목소리 팩 — release.ps1은 그 팩을 이번 릴리스에 올리지 않는다(audio-<pack>에만). zip이 그
        # 목소리 기술자(렌더가 갱신한 voice_lines의 것)·지금 멘트 집합과 같은지만 본다
        VDESC=$(python3 -I voices.py env "$VOICE" | sed -n 's/^DESC=//p')
        if python3 tools/pack_audio.py expected --voice "$VOICE" --out "$OUT/voice_expected.txt" 2> /dev/null \
            && python3 -I tools/pack_audio.py verify --dir "$TEAMRADIO56_AUDIO_DIR" --descriptor "$VDESC" \
                --expect-names "$OUT/voice_expected.txt" > "$OUT/voice_verify.log" 2>&1; then
            echo "✅ $VOICE 음성 팩 zip — $VDESC · 지금 멘트 집합과 일치"
        else
            echo "❌ $VOICE 음성 팩 zip이 기술자($VDESC)·멘트 집합과 다릅니다:"
            cat "$OUT/voice_verify.log"
            fail=1
        fi
    fi
    if "$PWSH" -NoProfile -NonInteractive -File release.ps1 -TestDllDir "$OUT/rel/dlls" \
        -OutDir "$OUT/rel/out" -Notes "릴리스 도구 검증" ${REL_AUDIO[@]+"${REL_AUDIO[@]}"} \
        > "$OUT/rel/log.txt" 2>&1; then
        echo "✅ release.ps1 검증 모드 실행 — $(ls "$OUT/rel/out" | wc -l)개 파일"
        REL_CHECK_AUDIO=()
        if [ -n "${TEAMRADIO56_AUDIO_DIR:-}" ] && [ "$VOICE" = en-george ]; then
            REL_CHECK_AUDIO=(--audio-dir "$TEAMRADIO56_AUDIO_DIR")
        fi
        if ! "$RUNNER" --release-check voice_lines/audio_pack.txt \
            --manifest "$OUT/rel/out/teamradio56-release.txt" \
            ${REL_CHECK_AUDIO[@]+"${REL_CHECK_AUDIO[@]}"}; then
            fail=1
        fi
    else
        echo "❌ release.ps1 검증 모드 실패:"
        cat "$OUT/rel/log.txt"
        fail=1
    fi

    # Actions가 쓰는 -Ci 경로 — 메타 파일, 태그 대조, 한글 요약은 UTF-8 파일로.
    # 실패 경로는 멈춤(Read-Host) 없이 바로 끝나야 한다 (러너가 무한 대기하지 않게).
    REL_NUM=$(sed -n 's/.*public const string Version = "\([0-9]*\.[0-9]*\.[0-9]*\).*/\1/p' \
        simhub/src/TeamRadio56.SimHub/Nightshift.cs)
    printf '릴리스 도구 검증 (CI)\n둘째 줄\n' > "$OUT/rel/notes.txt"
    if "$PWSH" -NoProfile -NonInteractive -File release.ps1 -Ci -TestDllDir "$OUT/rel/dlls" \
        -OutDir "$OUT/rel/ci/assets" -MetaDir "$OUT/rel/ci/meta" -ExpectTag "v$REL_NUM" \
        -NotesFile "$OUT/rel/notes.txt" > "$OUT/rel/ci.log" 2>&1 \
        && grep -qx "tag=v$REL_NUM" "$OUT/rel/ci/meta/release-info.txt" \
        && grep -q '^title=teamradio56 ' "$OUT/rel/ci/meta/release-info.txt" \
        && grep -qx "plugin_sha256=$(sha256sum "$OUT/rel/ci/assets/teamradio56-plugin-$REL_NUM.zip" | cut -d' ' -f1)" \
            "$OUT/rel/ci/meta/release-info.txt" \
        && grep -q '^릴리스 도구 검증 (CI) 둘째 줄$' "$OUT/rel/ci/meta/release-notes.md" \
        && grep -qx 'notes=릴리스 도구 검증 (CI) 둘째 줄' "$OUT/rel/ci/assets/teamradio56-release.txt"; then
        echo "✅ release.ps1 -Ci 검증 모드 — 메타·태그·한글 요약 파일"
    else
        echo "❌ release.ps1 -Ci 검증 모드 실패:"
        cat "$OUT/rel/ci.log"
        fail=1
    fi
    # 같은 실행이 새 음성 팩을 렌더한 릴리스 — 아티팩트의 기술자(-AudioPackFile)로 매니페스트를 만든다
    sed -e 's/^pack=.*/pack=kokoro-v999/' -e 's/^tag=.*/tag=audio-kokoro-v999/' \
        voice_lines/audio_pack.txt > "$OUT/rel/new_pack.txt"
    if "$PWSH" -NoProfile -NonInteractive -File release.ps1 -Ci -TestDllDir "$OUT/rel/dlls" \
        -OutDir "$OUT/rel/ci3/assets" -MetaDir "$OUT/rel/ci3/meta" -ExpectTag "v$REL_NUM" \
        -AudioPackFile "$OUT/rel/new_pack.txt" > "$OUT/rel/ci3.log" 2>&1 \
        && grep -qx 'audio_pack=kokoro-v999' "$OUT/rel/ci3/assets/teamradio56-release.txt" \
        && grep -qx 'audio_tag=audio-kokoro-v999' "$OUT/rel/ci3/meta/release-info.txt" \
        && "$RUNNER" --release-check "$OUT/rel/new_pack.txt" \
            --manifest "$OUT/rel/ci3/assets/teamradio56-release.txt" > "$OUT/rel/ci3-check.log" 2>&1; then
        echo "✅ release.ps1 -Ci -AudioPackFile — 새 팩 기술자로 매니페스트"
    else
        echo "❌ release.ps1 -Ci -AudioPackFile 실패:"
        cat "$OUT/rel/ci3.log" "$OUT/rel/ci3-check.log" 2> /dev/null || true
        fail=1
    fi
    # 한국어 목소리 팩 — 가짜 ko-m1 기술자(변경분 포함)를 -VoicePackDir로 주면 매니페스트에 audio_ko_m1_* 줄이
    # 그대로 들어가고(ReleaseCheck --voice-dir가 대조), 줄 없는 ko-f4는 빠진다. 기술자와 다르면 ReleaseCheck가 거부.
    # 저장소 기술자의 줄(이미 낸 팩)과 무관하게 — 주석만 가져다 쓴 가짜 폴더 두 개(vd: ko-m1 팩, vd0: 팩 없음)
    mkdir -p "$OUT/rel/vd" "$OUT/rel/vd0"
    for vf in audio_pack_ko_m1.txt audio_pack_ko_f4.txt; do
        grep '^#' "voice_lines/$vf" > "$OUT/rel/vd0/$vf"
    done
    cp "$OUT/rel/vd0/audio_pack_ko_f4.txt" "$OUT/rel/vd/"
    VSHA=$(printf ko | sha256sum | cut -d' ' -f1)
    { cat "$OUT/rel/vd0/audio_pack_ko_m1.txt"
      printf 'pack=supertonic3-ko-m1-v002\ntag=audio-supertonic3-ko-m1-v002\n'
      printf 'asset=teamradio56_supertonic3_ko_m1_v002_1of2.zip,%s,100\n' "$VSHA"
      printf 'asset=teamradio56_supertonic3_ko_m1_v002_2of2.zip,%s,50\n' "$VSHA"
      printf 'delta=supertonic3-ko-m1-v001,teamradio56_supertonic3_ko_m1_v002_delta.zip,%s,20\n' "$VSHA"
    } > "$OUT/rel/vd/audio_pack_ko_m1.txt"
    if "$PWSH" -NoProfile -NonInteractive -File release.ps1 -Ci -TestDllDir "$OUT/rel/dlls" \
        -OutDir "$OUT/rel/ko/assets" -MetaDir "$OUT/rel/ko/meta" -ExpectTag "v$REL_NUM" \
        -VoicePackDir "$OUT/rel/vd" > "$OUT/rel/ko.log" 2>&1 \
        && grep -qx 'audio_ko_m1_pack=supertonic3-ko-m1-v002' "$OUT/rel/ko/assets/teamradio56-release.txt" \
        && grep -qx 'audio_ko_m1_delta_size=20' "$OUT/rel/ko/assets/teamradio56-release.txt" \
        && ! grep -q '^audio_ko_f4_' "$OUT/rel/ko/assets/teamradio56-release.txt" \
        && "$RUNNER" --release-check voice_lines/audio_pack.txt --voice-dir "$OUT/rel/vd" \
            --manifest "$OUT/rel/ko/assets/teamradio56-release.txt" > "$OUT/rel/ko-check.log" 2>&1 \
        && ! "$RUNNER" --release-check voice_lines/audio_pack.txt --voice-dir "$OUT/rel/vd0" \
            --manifest "$OUT/rel/ko/assets/teamradio56-release.txt" > "$OUT/rel/ko-neg.log" 2>&1 \
        && grep -q 'ko-m1: 기술자에 팩이 없으면 매니페스트에도 없음' "$OUT/rel/ko-neg.log"; then
        echo "✅ release.ps1 -VoicePackDir — 한국어 목소리 팩 줄(변경분 포함), 기술자와 다르면 거부"
    else
        echo "❌ release.ps1 한국어 목소리 팩 줄 실패:"
        cat "$OUT/rel/ko.log" "$OUT/rel/ko-check.log" "$OUT/rel/ko-neg.log" 2> /dev/null | tail -30 || true
        fail=1
    fi
    # 한국어 팩 기술자 줄은 release.ps1과 voices.py가 같은 목록이어야 한다 (빠진 목소리는 매니페스트에 안 들어간다)
    for vf in $(python3 -c 'import voices; print(" ".join(v.descriptor.split("/")[-1] for v in voices.VOICES if v.engine != "kokoro"))'); do
        if ! grep -q "\"$vf\"" release.ps1 || [ ! -f "voice_lines/$vf" ]; then
            echo "❌ release.ps1 또는 voice_lines에 $vf 가 없습니다 (voices.py 목소리)"
            fail=1
        fi
    done

    # 변경분 음성 팩 — 작은 가짜 팩 두 개(이전 test-v001 · 새 test-v002)와 변경분 zip을 pack_audio로 만들고,
    # release.ps1이 매니페스트에 audio_delta_*를 쓰고 -AudioDir에서 변경분 zip을 확인하는지, 사용자 흐름이
    # 전체 설치와 이전 팩 사용자의 변경분 설치를 둘 다 해내는지 (ReleaseCheck DeltaFlow) 본다
    if python3 -I - "$OUT/rel/delta" > "$OUT/rel/delta-make.log" 2>&1 <<'DELTA'
import os, sys
sys.path.insert(0, "tools")
import pack_audio as pa
out = sys.argv[1]
cache = os.path.join(out, "cache")
os.makedirs(cache)
first = ("_seg1_click.wav", "_seg1_tail.wav")
old = {"_seg1_click.wav": 40, "_seg1_tail.wav": 40, "a_rfx3.wav": 900, "b_seg1.wav": 700}
new = dict(old, **{"c_seg1.wav": 800, "d_rfx3.wav": 600})
for n, z in new.items():
    pa._wav(os.path.join(cache, n), z)
prev_dir, pack_dir = os.path.join(out, "prev"), os.path.join(out, "pack")
prev_assets = pa.build_pack(cache, "test-v001", prev_dir, old, 1500, first)
assets = pa.build_pack(cache, "test-v002", pack_dir, new, 1500, first)
delta = pa.build_delta(cache, "test-v002", "test-v001", pa.zip_entries(prev_dir, prev_assets), new, pack_dir, 1500)
assert delta is not None
text = "pack=test-v001\ntag=audio-test-v001\n" + "".join("asset={},{},{}\n".format(*a) for a in prev_assets)
pa.write_atomic(os.path.join(out, "audio_pack.txt"), pa.rewrite_descriptor(text, "test-v002", "audio-test-v002", assets, delta))
DELTA
    then
        DELTA_LINE=$(grep '^delta=' "$OUT/rel/delta/audio_pack.txt")
        if python3 -I tools/pack_audio.py verify --dir "$OUT/rel/delta/pack" \
                --descriptor "$OUT/rel/delta/audio_pack.txt" > "$OUT/rel/delta-verify.log" 2>&1 \
            && "$PWSH" -NoProfile -NonInteractive -File release.ps1 -TestDllDir "$OUT/rel/dlls" \
                -OutDir "$OUT/rel/ci4/assets" -Notes "변경분 검증" \
                -AudioPackFile "$OUT/rel/delta/audio_pack.txt" -AudioDir "$OUT/rel/delta/pack" \
                > "$OUT/rel/ci4.log" 2>&1 \
            && grep -qx 'audio_delta_from=test-v001' "$OUT/rel/ci4/assets/teamradio56-release.txt" \
            && grep -qx "audio_delta_asset=$(cut -d, -f2 <<< "$DELTA_LINE")" "$OUT/rel/ci4/assets/teamradio56-release.txt" \
            && grep -qx "audio_delta_sha256=$(cut -d, -f3 <<< "$DELTA_LINE")" "$OUT/rel/ci4/assets/teamradio56-release.txt" \
            && "$RUNNER" --release-check "$OUT/rel/delta/audio_pack.txt" \
                --manifest "$OUT/rel/ci4/assets/teamradio56-release.txt" --audio-dir "$OUT/rel/delta/pack" \
                > "$OUT/rel/ci4-check.log" 2>&1 \
            && grep -q '변경분 test-v001 → test-v002 설치 흐름 확인' "$OUT/rel/ci4-check.log"; then
            echo "✅ 변경분 음성 팩 — pack_audio verify · release.ps1 audio_delta_* · 이전 팩 사용자 변경분 설치"
        else
            echo "❌ 변경분 음성 팩 흐름 실패:"
            cat "$OUT/rel/delta-verify.log" "$OUT/rel/ci4.log" "$OUT/rel/ci4-check.log" 2> /dev/null | tail -40 || true
            fail=1
        fi
        # 변경분 zip을 빼먹은 -AudioDir은 release.ps1이 거부해야 한다
        mkdir -p "$OUT/rel/delta/nodelta"
        cp "$OUT/rel/delta/pack/"*of*.zip "$OUT/rel/delta/nodelta/"
        if "$PWSH" -NoProfile -NonInteractive -File release.ps1 -TestDllDir "$OUT/rel/dlls" \
            -OutDir "$OUT/rel/ci5/assets" -Notes "변경분 검증" \
            -AudioPackFile "$OUT/rel/delta/audio_pack.txt" -AudioDir "$OUT/rel/delta/nodelta" \
            > "$OUT/rel/ci5.log" 2>&1; then
            echo "❌ release.ps1이 변경분 zip 없는 -AudioDir을 받아들였습니다"
            fail=1
        elif grep -q 'teamradio56_test_v002_from_test_v001.zip' "$OUT/rel/ci5.log"; then
            echo "✅ release.ps1 — 변경분 zip 없는 -AudioDir 거부"
        else
            echo "❌ release.ps1이 변경분 zip 없는 -AudioDir을 다른 이유로 거부:"
            tail -5 "$OUT/rel/ci5.log"
            fail=1
        fi
    else
        echo "❌ 변경분 음성 팩 가짜 팩 만들기 실패:"
        cat "$OUT/rel/delta-make.log"
        fail=1
    fi
    if timeout 60 "$PWSH" -NoProfile -NonInteractive -File release.ps1 -Ci -TestDllDir "$OUT/rel/dlls" \
        -OutDir "$OUT/rel/ci2/assets" -MetaDir "$OUT/rel/ci2/meta" -ExpectTag v0.0.0 \
        > "$OUT/rel/ci2.log" 2>&1; then
        echo "❌ release.ps1 -Ci가 다른 태그(v0.0.0)를 거부하지 않음"
        fail=1
    elif [ "$?" -ne 1 ]; then
        echo "❌ release.ps1 -Ci 태그 거부가 종료 코드 1이 아님 (멈춤/시간 초과?)"
        cat "$OUT/rel/ci2.log"
        fail=1
    else
        echo "✅ release.ps1 -Ci 태그 불일치 거부 (멈춤 없음)"
    fi
else
    skip_or_fail "release.ps1 실행 검사 건너뜀 — pwsh 없음 (dotnet tool install -g PowerShell)"
fi
}

# 음성 팩 zip 도구 — 분할·이름·기술자 갱신·verify 거부 규칙 (합성 wav, 캐시 불필요)
check_pack_tool() {
echo
echo "▶ 음성 팩 도구 셀프테스트 (tools/pack_audio.py)"
if ! python3 tools/pack_audio.py selftest; then
    fail=1
fi
# 새 팩이 이전 팩의 클립을 다시 써도 되는지 가르는 렌더 지문과 클립 꺼내기
if ! python3 tools/pack_reuse.py selftest; then
    fail=1
fi
}

# release 워크플로 판단 — 게시/이어받기/dry run, 새 음성 팩 필요 여부와 ID, 게시 호출 순서.
# 가짜 gh/curl/git으로 돌린다 (GitHub Actions는 로컬에서 못 돌리므로 스크립트만이라도)
check_release_flow() {
echo
echo "▶ 릴리스 흐름 (preflight · 음성 팩 판단 · 게시 — 가짜 gh/curl/git, 네트워크 없음)"
if command -v jq > /dev/null; then
    if ! bash simhub/verify/release-flow-check.sh; then
        fail=1
    fi
else
    skip_or_fail "건너뜀 — jq 없음"
fi
}

# 무전 효과 출력 고정 — 배포 캐시(_rfx3)를 만드는 체인의 리팩터 가드
check_radiofx() {
echo
echo "▶ 무전 효과(radiofx) 출력 md5 대조"
if python3 -c "import numpy, soundfile" > /dev/null 2>&1; then
    if ! python3 tools/radiofx_selftest.py; then
        fail=1
    fi
else
    skip_or_fail "건너뜀 — numpy/soundfile 미설치"
fi
}

# 문장 세그먼트 조립 — 파이썬 radio_assemble과 C# RadioAssembler 출력 바이트 대조
check_assemble() {
echo
echo "▶ 세그먼트 조립 바이트 대조 (radio_assemble ↔ RadioAssembler)"
mkdir -p "$OUT/asm"
if python3 tools/assemble_check.py --dir "$OUT/asm" \
    && "$RUNNER" --assemble-check "$OUT/asm"; then
    asm_n=$(wc -l < "$OUT/asm/messages.tsv")
    asm_bad=0
    for ((i = 0; i < asm_n; i++)); do
        py="$OUT/asm/py/$i.wav"
        cs="$OUT/asm/cs/$i.wav"
        if [ ! -e "$py" ] && [ ! -e "$cs" ]; then
            continue                    # 양쪽 다 미스 — 통과
        fi
        if [ ! -e "$py" ] || [ ! -e "$cs" ] || ! cmp -s "$py" "$cs"; then
            echo "❌ 조립 결과 다름 — #$i: $(sed -n "$((i + 1))p" "$OUT/asm/messages.tsv")"
            asm_bad=1
        fi
    done
    if [ "$asm_bad" -eq 0 ]; then
        echo "✅ 일치 — $asm_n건 바이트 동일 (미스 포함)"
    else
        fail=1
    fi
else
    echo "❌ 조립 대조 실행 실패"
    fail=1
fi
}

check_regen_race_end() {
echo
echo "▶ 레이스 종료 리플레이 재생성 대조"
python3 tools/make_race_end_replays.py --check || fail=1
}

check_regen_rest() {
echo
echo "▶ 경쟁자 피트 리플레이 재생성 대조"
python3 tools/make_rival_pit_replay.py --check || fail=1

echo
echo "▶ 얼라인 리플레이 재생성 대조 (스위퍼 직전 접촉 · 기준 없음 · 펑크 · 경미 · 심각 · 게이트 하나 어김 · 기준 재수집 · 리어 토 게걸음 · 대기 콜 중 다음 충격 리포트)"
python3 tools/make_align_replay.py --check || fail=1

echo
echo "▶ 윙 리플레이 재생성 대조 (정적 필드 · 펑크 · 중속 접촉 뒤 긴 직선 · 스플리터 손상 · 기준 재수집 · 대기 콜 중 다음 충격 리포트)"
python3 tools/make_wing_replay.py --check || fail=1

echo
echo "▶ 세션 브리핑 리플레이 재생성 대조 (연습·퀄리·웜업, 시작·중간 합류)"
python3 tools/make_session_replays.py --check || fail=1

echo
echo "▶ 트래픽 클래스 리플레이 재생성 대조 (Hyper·LMP3·LMP2 계열·모르는 클래스 페이스·LMP3 단일 클래스·같은 클래스 섞인 다중 종합)"
python3 tools/make_traffic_class_replay.py --check || fail=1

echo
echo "▶ 섹터 옐로 리플레이 재생성 대조 (LMU 11 → 1 · 첫 샘플 · rF2 0 → 1 · 1 아닌 값 · FCY 억제 · 같은 섹터 120초 · 두 섹터 동시)"
python3 tools/make_sector_flag_replays.py --check || fail=1
}

# 브리핑 변형(FNV-1a 시드)·체커 콜 등급·체커 뒤 무전 규칙·피니시 뒤 침묵 (파이썬 단위 검사 —
# C#은 퍼즈·리플레이 대조가 같은 결과를 요구한다)
check_radio_flow() {
echo
echo "▶ 무전 흐름 셀프테스트 (브리핑 변형 · 체커 등급 · 피니시 뒤 침묵)"
python3 tools/radio_flow_selftest.py || fail=1
}

# 리플레이 하나 — 인자: data/replays/*.jsonl.gz
check_replay() {
    replay=$1
    name=$(basename "$replay" .jsonl.gz)
    truth="data/replays/$name.truth.json"
    echo
    echo "▶ 리플레이: $name (en)"
    python3 tools/replay_calls.py --replay "$replay" --lang en \
        --out "$OUT/py_${name}_en.jsonl" --race-end-trace "$OUT/py_${name}_trace.jsonl"
    "$RUNNER" --replay "$replay" --out "$OUT/cs_${name}_en.jsonl" \
        --race-end-trace "$OUT/cs_${name}_trace.jsonl"
    if ! python3 tools/compare_calls.py \
        "$OUT/py_${name}_en.jsonl" "$OUT/cs_${name}_en.jsonl"; then
        fail=1
    fi

    # 기대 콜 — 두 엔진이 같이 틀려도 잡히게 생성기가 적은 정답과 직접 대조
    expect="data/replays/$name.expect.json"
    if [ -f "$expect" ]; then
        echo
        echo "▶ 기대 콜 대조: $name"
        if ! python3 tools/expect_calls.py --expect "$expect" \
            --calls "$OUT/py_${name}_en.jsonl" --calls "$OUT/cs_${name}_en.jsonl"; then
            fail=1
        fi
    fi

    # 남은 랩 트레이스 파이썬 ↔ C#, 정답이 있으면 마지막 랩·체커 콜까지
    echo
    echo "▶ 레이스 종료 오라클: $name"
    ORACLE_ARGS=(--calls "$OUT/py_${name}_en.jsonl" --calls "$OUT/cs_${name}_en.jsonl"
                 --trace "$OUT/py_${name}_trace.jsonl" --trace "$OUT/cs_${name}_trace.jsonl")
    if [ -f "$truth" ]; then
        ORACLE_ARGS+=(--truth "$truth")
    fi
    if ! python3 tools/race_end_oracle.py "${ORACLE_ARGS[@]}"; then
        fail=1
    fi

    # 코코로 커버리지 (en) — 발화가 전부 통문장 클립이나 문장 세그먼트로 나가야 한다.
    # 템플릿·톤이 사전 생성 도메인을 벗어나면 런타임에선 말하지 않고 자막만 나가므로 여기서 막는다.
    echo
    echo "▶ 코코로 커버리지: $name (en, 통문장 + 문장 세그먼트, 기준 100%)"
    cov="$OUT/cov_$name.txt"
    if "$RUNNER" --replay "$replay" --coverage --tier 3 \
        --min 100 > "$cov"; then
        echo "✅ $(grep '^발화 ' "$cov")"
    else
        echo "❌ 커버리지 미달 — 미스 멘트:"
        grep -E '^  miss |빠진 문장' "$cov" | head -40 || true
        grep -E '^발화 |^❌' "$cov" || true
        fail=1
    fi

    # 한국어 — 같은 리플레이를 ko로: 파이썬 ↔ C# 콜 대조 + 한국어 음성 팩 커버리지 100%
    echo
    echo "▶ 리플레이: $name (ko — 콜 대조 · 음성 팩 커버리지)"
    python3 tools/replay_calls.py --replay "$replay" --lang ko \
        --out "$OUT/py_${name}_ko.jsonl" 2> "$OUT/py_${name}_ko.log" || { cat "$OUT/py_${name}_ko.log"; fail=1; }
    "$RUNNER" --lang ko --replay "$replay" --out "$OUT/cs_${name}_ko.jsonl" 2> /dev/null || fail=1
    if ! python3 tools/compare_calls.py \
        "$OUT/py_${name}_ko.jsonl" "$OUT/cs_${name}_ko.jsonl"; then
        fail=1
    fi
    cov_ko="$OUT/cov_${name}_ko.txt"
    if "$RUNNER" --lang ko --replay "$replay" --coverage --tier 3 --min 100 > "$cov_ko"; then
        echo "✅ ko $(grep '^발화 ' "$cov_ko")"
    else
        echo "❌ ko 커버리지 미달 — 미스 멘트:"
        grep -E '^  miss |빠진 문장' "$cov_ko" | head -40 || true
        fail=1
    fi
}

# ── 실행 ─────────────────────────────────────────────────────────────────
# 검사끼리는 $OUT 안의 파일 이름이 겹치지 않아 서로 기다릴 것이 없다. 묶음마다 하위 셸 하나로 코어 수만큼
# 동시에 돌리고, 출력은 섞이지 않게 묶음별 파일에 받아 두었다가 아래 순서대로 찍는다.
# TEAMRADIO56_JOBS=1이면 하나씩.
JOBS=${TEAMRADIO56_JOBS:-$(nproc)}
mkdir -p "$OUT/job"
names=()

job() {            # <이름> <함수> [인자…]
    local n=$1
    shift
    while [ "$(jobs -rp | wc -l)" -ge "$JOBS" ]; do
        wait -n || true
    done
    names+=("$n")
    # 결과는 파일로 — 묶음이 중간에 죽어도(set -e) EXIT에서 남고, 파일이 없으면 실패로 본다.
    # '|| rc=$?' 꼴로 받으면 묶음 안의 set -e가 꺼진다
    (
        trap 'echo $? > "$OUT/job/$n.rc"' EXIT
        fail=0
        "$@"
        exit "$fail"
    ) > "$OUT/job/$n.log" 2>&1 &
}

report() {         # 지금까지 시작한 묶음을 시작한 순서대로 기다려 찍는다
    local n rc
    wait
    for n in "${names[@]}"; do
        cat "$OUT/job/$n.log"
        rc=$(cat "$OUT/job/$n.rc" 2> /dev/null || echo 없음)
        if [ "$rc" != 0 ]; then
            echo "❌ 검사 묶음 실패: $n (종료 코드 $rc)"
            fail=1
        fi
    done
    names=()
}

# 실제 시계·소켓을 쓰는 셀프테스트는 다른 검사가 CPU를 나눠 쓰면 시간 판정이 흔들릴 수 있어 혼자 돌린다
check_update
check_voice
check_touch
check_iracing

# 오래 걸리는 것부터 — 마지막에 하나만 남아 기다리지 않게
job release_flow check_release_flow
job fuzz_en check_fuzz en
job fuzz_ko check_fuzz ko
job release_tools check_release_tools
job regen_race_end check_regen_race_end
for n in names ko_names shards ko_speech tables voice_table settings data dash lmu \
    pack_tool radiofx assemble regen_rest radio_flow cache; do
    job "$n" "check_$n"
done
for replay in data/replays/*.jsonl.gz; do
    job "replay_$(basename "$replay" .jsonl.gz)" check_replay "$replay"
done
report

echo
if [ "$fail" -ne 0 ]; then
    echo "❌ 리플레이 회귀 실패 — 포팅이 파이썬과 다른 판단을 냈습니다"
    exit 1
fi
echo "✅ 리플레이 회귀 전체 통과"
