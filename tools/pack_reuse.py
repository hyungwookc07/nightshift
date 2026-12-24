"""
이전 음성 팩의 클립 다시 쓰기 — 새 팩을 만들 때 바뀐 문장만 렌더하게 한다 (audio-pack 워크플로).

클립 이름은 목소리·톤·문장·효과 버전의 해시라 이름이 같으면 같은 소리다. 이전 팩 zip에서 지금
멘트 집합에도 있는 클립을 꺼내 audio_cache에 두면 pregen_audio.py가 그 문장을 건너뛴다.
이름에 드러나지 않는 렌더 설정(말 속도, 읽기 변환, 효과 필터, 모델, 라이브러리 버전 …)이 바뀌면 옛
소리와 새 소리가 섞이므로, 이전 팩을 만든 커밋과 지금의 렌더 지문을 비교해 다르면 전부 새로 렌더한다.

  fingerprint --root DIR --voice ID     그 소스 트리의 렌더 지문 (표준 라이브러리만)
  seed --prev-dir DIR --cache DIR --voice ID [--list FILE]
                                        이전 팩 zip → 캐시. 넣은 이름을 FILE에 (샤드가 올리기 전에 지운다)
  selftest

지문은 주석·빈 줄을 보지 않는다 (ast). 렌더 코드에 새 파일이나 함수가 끼면 PARTS에 더할 것 — 찾지 못한
이름은 오류로 멈춘다.
"""

from __future__ import annotations

import argparse
import ast
import hashlib
import os
import re
import sys
import tempfile
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# (파일, 이름들) — 이름이 None이면 파일 전체. .py가 아니면 내용 그대로
_COMMON = (
    ("radiofx.py", None),
    ("tts.py", ("RadioFXEngine",)),
    ("tools/pregen_audio.py", ("_render_segment",)),
    ("tools/requirements-ci.txt", None),
)
PARTS = {
    "kokoro": _COMMON + (
        ("tts.py", ("KokoroEngine",)),
        ("messages.py", ("speech_text", "_DECIMAL")),
        ("tools/requirements-pack.txt", None),
    ),
    "supertonic3": _COMMON + (
        ("tts.py", ("SupertonicEngine",)),
        ("speech_ko.py", None),
        ("tools/requirements-pack-ko.txt", None),
        (".github/scripts/supertonic-models.sh", None),
    ),
}


class ReuseError(Exception):
    pass


def _read(root: str, rel: str) -> str:
    try:
        with open(os.path.join(root, rel), encoding="utf-8-sig") as f:
            return f.read().replace("\r\n", "\n")
    except OSError as e:
        raise ReuseError(f"{rel}: {e}") from None


def _names_of(node) -> set:
    if isinstance(node, (ast.ClassDef, ast.FunctionDef)):
        return {node.name}
    if isinstance(node, ast.Assign):
        return {t.id for t in node.targets if isinstance(t, ast.Name)}
    return set()


def _py_part(text: str, rel: str, names) -> str:
    tree = ast.parse(text)
    if names is None:
        return ast.dump(tree)
    out = []
    for want in names:
        hit = [n for n in tree.body if want in _names_of(n)]
        if len(hit) != 1:
            raise ReuseError(f"{rel}에서 {want}를 찾지 못함 ({len(hit)}개)")
        out.append(ast.dump(hit[0]))
    return "\n".join(out)


def _noise(text: str) -> str:
    """config.py의 tts.radio_noise 기본값 — CI는 config.yaml 없이 렌더한다."""
    hits = [ast.dump(v) for n in ast.walk(ast.parse(text)) if isinstance(n, ast.Dict)
            for k, v in zip(n.keys, n.values)
            if isinstance(k, ast.Constant) and k.value == "radio_noise"]
    if len(hits) != 1:
        raise ReuseError(f"config.py에서 radio_noise 기본값을 찾지 못함 ({len(hits)}개)")
    return hits[0]


def fingerprint(root: str, engine: str) -> str:
    h = hashlib.sha256()

    def add(label, body):
        h.update(f"{label}\0{len(body)}\0{body}\0".encode("utf-8"))

    for rel, names in PARTS[engine]:
        text = _read(root, rel)
        add(f"{rel}:{names}", _py_part(text, rel, names) if rel.endswith(".py") else text)
    add("radio_noise", _noise(_read(root, "config.py")))
    if engine == "kokoro":
        shas = re.findall(r"^\s*(KOKORO_\w+_SHA256):\s*([0-9a-f]{64})\s*$",
                          _read(root, ".github/workflows/audio-pack.yml"), re.M)
        if len(shas) != 2:
            raise ReuseError(f"audio-pack.yml에서 코코로 모델 sha256 2개를 찾지 못함 ({len(shas)}개)")
        add("models", repr(sorted(shas)))
    return h.hexdigest()


def seed(prev_dir: str, cache: str, wanted) -> list:
    """이전 팩 zip의 클립 중 wanted에 있는 것을 캐시에 푼다 (이미 있는 파일은 두고 넘어간다).
    zip이 기술자와 같은지는 부르는 쪽이 pack_audio.py verify로 먼저 본다."""
    wanted = set(wanted)
    zips = sorted(n for n in os.listdir(prev_dir) if n.endswith(".zip"))
    if not zips:
        raise ReuseError(f"이전 팩 zip이 없음: {prev_dir}")
    os.makedirs(cache, exist_ok=True)
    done = []
    for zname in zips:
        with zipfile.ZipFile(os.path.join(prev_dir, zname)) as zf:
            for info in zf.infolist():
                # wanted는 폴더 없는 파일 이름뿐이라 zip 밖 경로가 끼지 못한다
                dst = os.path.join(cache, info.filename)
                if info.filename not in wanted or os.path.exists(dst):
                    continue
                with zf.open(info) as src, open(dst, "wb") as f:
                    f.write(src.read())
                done.append(info.filename)
    return sorted(done)


def selftest() -> int:
    fails = []

    def check(cond, what):
        if not cond:
            fails.append(what)

    for engine in PARTS:
        base = fingerprint(ROOT, engine)
        check(base == fingerprint(ROOT, engine), f"{engine}: 같은 트리 = 같은 지문")

        def changed(rel, old, new):
            """파일 하나만 고친 트리의 지문이 달라지는가."""
            with tempfile.TemporaryDirectory() as tmp:
                files = {r for r, _ in PARTS[engine]} | {"config.py", ".github/workflows/audio-pack.yml"}
                for r in files:
                    text = _read(ROOT, r)
                    if r == rel:
                        check(old in text, f"셀프테스트가 바꿀 문자열이 없음: {rel}: {old!r}")
                        text = text.replace(old, new, 1)
                    os.makedirs(os.path.dirname(os.path.join(tmp, r)) or tmp, exist_ok=True)
                    with open(os.path.join(tmp, r), "w", encoding="utf-8") as f:
                        f.write(text)
                return fingerprint(tmp, engine) != base

        check(not changed("tts.py", "\nclass RadioFXEngine", "\n# 주석\nclass RadioFXEngine"),
              f"{engine}: 주석은 지문을 바꾸지 않음")
        check(not changed("tts.py", "class AudioPlayer:", "class AudioPlayer:\n    X = 1\n"),
              f"{engine}: 렌더와 무관한 클래스는 지문을 바꾸지 않음")
        check(changed("radiofx.py", "SEG_SPEED = 1.10", "SEG_SPEED = 1.11"), f"{engine}: 세그먼트 말 속도")
        check(changed("config.py", '"radio_noise": 0.004', '"radio_noise": 0.005'), f"{engine}: 배경 노이즈")
        check(changed("tools/requirements-ci.txt", "numpy==", "numpy==9"), f"{engine}: 라이브러리 버전")
        if engine == "kokoro":
            check(changed("tts.py", '"urgent": 1.15}', '"urgent": 1.2}'), "kokoro: 톤별 말 속도")
            check(changed("messages.py", 'replace("GT3s"', 'replace("GT4s"'), "kokoro: 읽기 변환")
            check(changed(".github/workflows/audio-pack.yml", "KOKORO_MODEL_SHA256: 7", "KOKORO_MODEL_SHA256: 8"),
                  "kokoro: 모델 파일")
        else:
            check(changed("tts.py", "TOTAL_STEPS = 16", "TOTAL_STEPS = 8"), "supertonic3: 품질 단계")

    with tempfile.TemporaryDirectory() as tmp:
        prev, cache = os.path.join(tmp, "prev"), os.path.join(tmp, "cache")
        os.makedirs(prev)
        os.makedirs(cache)
        with zipfile.ZipFile(os.path.join(prev, "a_1of2.zip"), "w") as z:
            z.writestr("keep.wav", b"old")
            z.writestr("gone.wav", b"old")
        with zipfile.ZipFile(os.path.join(prev, "a_2of2.zip"), "w") as z:
            z.writestr("have.wav", b"old")
            z.writestr("../evil.wav", b"old")
        with open(os.path.join(cache, "have.wav"), "wb") as f:
            f.write(b"mine")
        got = seed(prev, cache, {"keep.wav", "have.wav", "new.wav"})
        check(got == ["keep.wav"], f"지금 집합에 있고 캐시에 없는 클립만: {got}")
        check(sorted(os.listdir(cache)) == ["have.wav", "keep.wav"], "빠진 문장의 클립은 풀지 않음")
        with open(os.path.join(cache, "have.wav"), "rb") as f:
            check(f.read() == b"mine", "이미 있는 클립은 덮지 않음")
        check(not os.path.exists(os.path.join(tmp, "evil.wav")), "zip 밖 경로는 풀지 않음")

    for f in fails:
        print(f"❌ {f}")
    if not fails:
        print("✅ 이전 팩 다시 쓰기 셀프테스트 통과 (렌더 지문 · 클립 꺼내기)")
    return 1 if fails else 0


def main(argv=None) -> int:
    p = argparse.ArgumentParser(description="이전 음성 팩의 클립 다시 쓰기")
    sub = p.add_subparsers(dest="cmd", required=True)
    f = sub.add_parser("fingerprint")
    f.add_argument("--root", default=ROOT)
    f.add_argument("--voice", required=True)
    s = sub.add_parser("seed")
    s.add_argument("--prev-dir", required=True)
    s.add_argument("--cache", required=True)
    s.add_argument("--voice", required=True)
    s.add_argument("--list", default=None)
    sub.add_parser("selftest")
    args = p.parse_args(argv)

    if args.cmd == "selftest":
        return selftest()
    sys.path.insert(0, ROOT)
    import voices
    try:
        if args.cmd == "fingerprint":
            print(fingerprint(args.root, voices.get(args.voice).engine))
            return 0
        sys.path.insert(0, os.path.join(ROOT, "tools"))
        from pack_audio import asset_names, expected_names
        # 조립 자산은 pregen_audio.py --segments가 매번 다시 쓴다 (시드 고정, 같은 바이트)
        wanted = expected_names(voice_id=args.voice) - set(asset_names())
        names = seed(args.prev_dir, args.cache, wanted)
        if args.list:
            with open(args.list, "w", encoding="utf-8", newline="\n") as out:
                out.writelines(n + "\n" for n in names)
        print(f"이전 팩에서 다시 쓰는 클립 {len(names)}개 / 필요한 {len(wanted)}개 "
              f"→ 새로 렌더할 것 {len(wanted) - len(names)}개")
        return 0
    except ReuseError as e:
        print(f"❌ {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
