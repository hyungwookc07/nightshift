# 개발 문서 — teamradio56

사용자 문서는 [README.md](../README.md) / [README.ko.md](../README.ko.md)와
[INSTALL.md](INSTALL.md)에 있다. 이 문서는 저장소를 고치거나 빌드·릴리스하는 사람을 위한 것이다.
(README·INSTALL에 있던 개발자용 내용 — 파이썬 앱, 구조, 마일스톤, 릴리스, 공유 메모리 특성 — 을
이리로 옮겼다.)

## 문서 지도

| 문서 | 내용 |
|---|---|
| [simhub/README.md](../simhub/README.md) | SimHub 플러그인(C#): 빌드, 컴파일 검증, 소스 업데이트(`update.bat`), **릴리스 만들기(메인테이너)**, 설정 화면, 포팅 현황·리플레이 회귀, 음성 팩 배포 파일 규약, 오버레이 프로퍼티, 생성물 재생성 |
| [NIGHTSHIFT.md](NIGHTSHIFT.md) | Nightshift 통합 플러그인으로 키우는 구조와 순서 (무전 + 대시보드 데이터 + 대시 설치·업데이트) |
| [ARCHITECTURE.md](ARCHITECTURE.md) | 파이썬 앱의 계층 구조 |
| [DATA_SOURCES.md](DATA_SOURCES.md) | 공유 메모리 / REST 데이터 소스 |
| 이 문서 | 파이썬 앱 설치·실행·리플레이·패키징, 음성 팩 렌더, 저장소 구조, 릴리스 요약, 버전별 변경 메모, 마일스톤, 공유 메모리 특성 |

## 플러그인과 파이썬 앱

- **사용자에게 배포하는 것은 SimHub 플러그인**(`simhub/`, C#)이다. 항상 C# 내장 엔진 하나로 돌고,
  무전을 고른 목소리의 음성 팩 하나로 낸다 — 영어 Kokoro(George) 또는 한국어 Supertonic 3 남성·여성
  (`voices.py`). 파이썬이 필요 없다.
- **저장소 루트의 파이썬 앱**은 레퍼런스 구현(리플레이 회귀의 기준)이자 음성 팩을 렌더하는 도구다.
  사용자에게는 필요 없다.

SimHub 플러그인은 0.18부터 일부러 가볍게 간다 ("lite"): 파이썬 엔진 모드, 온라인(edge)·
Windows 목소리, 목소리 섞임, LLM 설정이 없다. 그런 실험 기능 — Anthropic API(본인 키)로 만드는
LLM 멘트, edge·ElevenLabs 목소리, 랩 후 섹터 피드백 — 은 개발·음성 팩 렌더용으로 유지하는 파이썬
앱에만 있다. 예전 플러그인 설정의 해당 항목은 무시된다. 한국어 무전은 0.18에 뺐다가 미리 렌더한
Supertonic 3 음성 팩(남성 M1 · 여성 F4)으로 돌아왔다 — 파이썬 앱의 한국어는 여전히 edge로 말한다.

**한국어 음성 팩 렌더** (Supertonic 3, AI 합성 음성 — 모델 라이선스 OpenRAIL-M):

```bash
pip install -r tools/requirements-pack-ko.txt
python tools/pregen_audio.py --voice ko-m1            # 통문장 (모델은 models/supertonic-3에 받는다)
python tools/pregen_audio.py --voice ko-m1 --segments  # 문장 세그먼트 + 조립 자산
python tools/pack_audio.py build --voice ko-m1 --cache audio_cache --pack supertonic3-ko-m1-v001 --out dist/audio/supertonic3-ko-m1-v001
python speech_ko.py --pack                             # 합성 입력 읽기 변환 셀프테스트 + 팩 문장 전체
```

배포 팩은 Actions → audio-pack (voice=ko-m1|ko-f4)이 만든다 — [simhub/README.md](../simhub/README.md)
"목소리별 음성 팩".

플러그인과 파이썬 앱을 **동시에 돌리지 않는다** — 둘 다 무전을 낸다. 파이썬 앱과 런처는 플러그인이
쥔 뮤텍스(`Local\teamradio56-plugin`)를 보면 스스로 물러난다.

## 파이썬 앱

### 요구사항

- Windows 10/11 (공유 메모리 모드) — 리플레이 모드는 OS 무관
- Python 3.11 이상 — 파이썬 앱·음성 팩 도구에만 필요 (SimHub 플러그인은 불필요)
- LMU + [rF2 Shared Memory Map Plugin](https://github.com/TheIronWolfModding/rF2SharedMemoryMapPlugin)
  (설치는 [INSTALL.md](INSTALL.md#선택-rf2-공유-메모리-플러그인)). 파이썬 앱은 지금도 rF2 플러그인
  버퍼(`$rFactor2SMMP_*$`, `rf2data.py`)만 읽는다 — LMU 내장 공유 메모리(`LMU_Data`)는 SimHub
  플러그인(C#)만 읽는다 ([DATA_SOURCES.md](DATA_SOURCES.md#lmu-내장-공유-메모리-lmu_data)).

### 설치

```bat
git clone https://github.com/hyungwookc07/nightshift.git
cd teamradio56
pip install pipenv
pipenv install
pipenv run python main.py        :: 또는 pipenv shell 후 python main.py
```

pipenv 대신 venv를 쓴다면:

```bat
cd teamradio56
python -m venv venv
venv\Scripts\activate
pip install -r requirements.txt
copy config.yaml.example config.yaml
python main.py
```

### 설정

```bat
copy config.yaml.example config.yaml
```

`config.yaml`은 커밋하지 않는다. 열어서 필요한 항목을 수정한다. 최소한 아래를 확인한다.

- `llm.api_key` — Anthropic API 키 (또는 환경변수 `ANTHROPIC_API_KEY` 설정)
- `tts.engine` — 설정에 없으면 기본 `kokoro` (음성 팩 재생, 인터넷 불필요). 예시 파일은
  `edge`(무료, 인터넷 필요)로 되어 있다. ElevenLabs 사용 시 `elevenlabs` + 키 입력.
  **세션당 한 목소리**: 고른 목소리로 낼 수 없는 멘트는 다른 목소리로 읽지 않고 로그(`[무전]`)와
  자막으로만 남긴다 — kokoro는 음성 팩에 없는 멘트, edge는 오프라인이라 합성하지 못한 멘트.
  kokoro 음성 팩(`audio_cache\`)이 없으면 세션 전체를 edge로, 한국어 무전은 항상 edge로 말한다.
  다른 목소리로라도 듣고 싶으면 `tts.allow_fallback: true` (목소리가 섞인다).
  kokoro 음성 팩은 임의 문장을 말할 수 없어서, kokoro로 말할 때는 LLM 멘트를 요청하지 않고
  템플릿 멘트를 쓴다 (`pip install kokoro-onnx`로 로컬 런타임이 있거나 edge면 LLM 사용)
- `voice.volume`, 각종 `thresholds` — 취향대로

### 실행

```bat
pipenv run python main.py
```

게임보다 먼저 실행해도 된다. 게임/세션이 시작되면 자동으로 붙는다. 게임이나 세션을 기다리는 동안
콘솔에 `게임 대기 중...` / `세션 대기 중...`이 나오고, 세션에 들어가면 상태 라인이 출력된다.

#### 게임과 자동 동시 실행 (Steam 시작 옵션)

> **SimHub 플러그인을 쓴다면 이 설정은 하지 않는다** (이미 했다면 시작 옵션을 지운다).
> 플러그인이 내장 엔진으로 직접 무전을 내므로, 이 런처까지 쓰면 무전이 두 번(서로 다른
> 목소리로) 나온다. 0.14부터 런처와 파이썬 앱은 플러그인이 돌고 있으면 스스로 물러나지만,
> 지우는 편이 확실하다.

플러그인 없이 독립 실행만 쓸 때, 매번 따로 켜기 귀찮으면 Steam이 게임을 켤 때 teamradio56을
같이 띄우게 할 수 있다:

1. Steam 라이브러리 → **Le Mans Ultimate** 우클릭 → **속성** → 일반
2. **시작 옵션**에 입력 (경로는 실제 설치 위치로):

```
"D:\teamradio56\launch_with_lmu.bat" %command%
```

이후 Steam에서 게임을 실행하면 teamradio56이 최소화 창으로 같이 뜨고, 게임을 끄면 20초 뒤
(디브리핑/저장 마무리 시간) 자동 종료된다. 시작 옵션을 지우면 원래대로 돌아간다.

### 게임 없이 테스트 (리플레이 모드)

실주행 중 `--record`로 녹화해 두면, 게임 없이 전체 파이프라인을 재생·테스트할 수 있다.

```bat
python main.py --record data\myrace.jsonl     :: 주행하며 녹화
python main.py --replay data\myrace.jsonl     :: 재생 (게임 불필요)
python main.py --replay data\myrace.jsonl --speed 10   :: 10배속
```

녹화 파일이 없으면 합성 레이스 데이터를 만들어 테스트할 수 있다:

```bat
python tools\make_test_replay.py data\test.jsonl
python main.py --replay data\test.jsonl --speed 5
```

### 단일 exe로 패키징 (선택)

파이썬 없이 배포하고 싶다면 PyInstaller로 단일 실행 파일을 만들 수 있다.

```bat
pipenv install --dev
pipenv run pyinstaller teamradio56.spec
```

- 결과물: `dist\teamradio56.exe`
- `config.yaml`을 exe와 같은 폴더에 두고 실행한다. `audio_cache\`, `data\`도
  실행 위치 기준으로 생성된다.
- 사전 생성 오디오 캐시(`python tools\pregen_audio.py`)를 미리 만들어
  `audio_cache\` 폴더째 함께 배포하면 첫 실행부터 긴급 콜이 지연 없이 나온다.

### 음성 팩 렌더

영어 kokoro 팩(`tts.engine: kokoro`)은 제작자 PC(`pip install kokoro-onnx`)에서 두 번 돌려 만든다:

```bat
python tools\pregen_audio.py --engine kokoro
python tools\pregen_audio.py --segments --tiers 1,2,3
```

배포할 파일은 `*_rfx3.wav`(통문장), `*_seg1.wav`(문장 세그먼트), `_seg1_*.wav`(조립 자산 4개)이다.
효과 전 원본 `*.wav`는 넣지 않는다. 파이썬 엔진은 조립한 멘트를 `audio_cache\_assembled\`에
최근 200개까지 저장해 재사용한다 (배포 대상 아님).

릴리스용 음성 팩은 GitHub Actions의 `audio-pack` 워크플로가 렌더·게시한다 (기술자는
`voice_lines/audio_pack.txt`). 배포 파일 규약과 세그먼트 버전은
[simhub/README.md](../simhub/README.md)의 해당 절을 본다.

### 파이썬 앱 문제 해결

| 증상 | 확인 사항 |
|------|-----------|
| 계속 `게임 대기 중...` | 플러그인 DLL 위치, `" Enabled": 1` (공백 포함), 게임이 64비트인지 |
| `세션 대기 중...` | 게임은 연결됨. 메뉴가 아니라 실제 세션(주행 화면)에 들어가야 함 |
| 음성이 안 나옴 | `voice.enabled: true`, Edge TTS는 인터넷 필요, 볼륨 설정 |
| LLM 멘트가 안 나옴 | `ANTHROPIC_API_KEY` 설정 여부, 콘솔의 API 오류 로그 |

## 저장소 구조

```
main.py            # 메인 루프 (5Hz 폴링 + 랩 이벤트 디스패치)
telemetry.py       # 공유 메모리 읽기 / 리플레이 / 녹화
rf2data.py         # rF2 공유 메모리 ctypes 구조체 (pyRfactor2SharedMemory 기반)
state.py           # 세션 상태 + 랩 히스토리 축적
analyzers/
  fuel.py          # 연료 소모/남은 랩/피트 윈도우
  tyres.py         # 타이어 온도 불균형/마모 추세/예상 수명
  pace.py          # 랩타임 추세/갭 변화율
  traffic.py       # 상대 차량 접근 감지 (5Hz)
vehicle_class.py   # 클래스 문자열 → 계열/서열/호칭 (단일 출처)
events.py          # 이벤트 우선순위 큐 (중복 제거, 쿨다운)
voice.py           # 멘트 생성 (사전 생성 풀 / 실시간 LLM 이원화)
tts.py             # TTS 재생 스레드 + 오디오 캐시
config.py          # config.yaml 로드
messages.py        # 문장 표 (en/ko) + 슬롯 헬퍼
voice_lines/       # 멘트 풀 YAML + 음성 팩 기술자 (audio_pack.txt)
tools/             # 리플레이 생성·검사, 음성 팩 렌더, 코드 생성기
simhub/            # SimHub 플러그인 + C# 엔진 (simhub/README.md)
```

전체 계층은 [ARCHITECTURE.md](ARCHITECTURE.md).

## 검증 (게이트)

- `bash simhub/verify/build-check.sh` — SimHub 없이 스텁으로 전체 C# 컴파일 + 경량판 가드
- `bash simhub/verify/replay-check.sh` — 리플레이 회귀 (C#이 파이썬과 같은 판단·문장을 내는지,
  레이스 종료 오라클, 기대 콜 대조). LMU 내장 공유 메모리 교차 검증(`tools/lmu_native_blob.py` 합성
  덤프 ↔ C# 리더, rF2 동등성, 원천 대체 규칙)과 릴리스 흐름 오프라인 검사(`release-flow-check.sh`)도
  여기서 부른다
- `pwsh -NoProfile -File simhub/verify/ps-check.ps1 update.ps1 release.ps1 simhub/ci/scan-defender.ps1` —
  PowerShell 5 호환 정적 검사 (`"$n개"`처럼 변수 뒤에 한글이 붙어 변수 이름이 되는 실수도 잡는다).
  `pwsh -NoProfile -File simhub/ci/scan-defender.ps1 -SelfTest` — 릴리스 백신 게이트의 순수 함수
  (둘 다 `replay-check.sh`가 부른다)
- CI(`.github/workflows/ci.yml`)는 `build-check.sh`와 `replay-check.sh`를 돌린다

자세한 내용과 환경 변수는 [simhub/README.md](../simhub/README.md)를 본다.

## 릴리스

자세한 절차는 [simhub/README.md](../simhub/README.md)의 "릴리스 만들기 (메인테이너)" 절.
관련 파일: `.github/workflows/release.yml`, `.github/workflows/audio-pack.yml`,
`voice_lines/audio_pack.txt`, `release.bat` / `release.ps1`, `update.bat`(소스 빌드 + DLL 복사).

요약: 릴리스(플러그인 zip + `teamradio56-release.txt` 매니페스트)는 한 단계다 —
`Nightshift.Version`(`Nightshift.cs`)과 같은 `vX.Y.Z` 태그를 main 커밋에 push하거나 GitHub 화면에서
그 릴리스를 만들면, GitHub Actions가 실제 SimHub 어셈블리로 플러그인을 빌드하고, 멘트 집합이
바뀌었으면 음성 팩(별도 `audio-<pack>` 프리릴리스)을 먼저 렌더·게시해(이전 팩에 없는 문장만) 기술자를
main에 커밋한 뒤 릴리스를 채운다. 태그를 push할 수 없으면 main 커밋을 `release/vX.Y.Z`
브랜치로 push해도 같다 (태그는 게시할 때 생김). dry run은 `release-dry/**` 브랜치 push, 음성 팩만
따로 만들 때는 `audio-pack` 워크플로. 실패한 실행은 플러그인 릴리스를 남기지 않는다 — 네트워크·
권한·승인처럼 코드 밖 원인이면 원인을 풀고 Re-run failed jobs. Re-run은 같은 태그 커밋을 다시
빌드하므로, 코드를 고쳐야 하면 main에 고친 뒤 태그를 지우고 main 최신 커밋에 다시 push한다
(GitHub 화면에서 만든 릴리스면 그 릴리스와 태그를 지우고 다시 만든다). 이미 게시한 음성 팩은
다시 렌더하지 않는다. `v0.17.0`은 손으로 만든 빈 릴리스이고 0.17.1이 첫 실제 릴리스다.

사용자에게 가는 주소는 simrut 사이트다 — 받기 `simracing-utils.pages.dev/nightshift/download`, 플러그인
업데이터의 확인 주소 `…/nightshift/releases`(`UpdateService.DefaultReleasesUrl`). 사이트 워커(simrut
`site/public/_worker.js`)가 이 저장소의 GitHub 릴리스로 302를 돌려줄 뿐이고, 파일·백신 검사·빌드 출처
증명은 그대로 GitHub 릴리스에 있다. 그래서 사이트 주소를 쓰는 버전을 처음 게시하기 전에 simrut 의 워커가
main 에 들어가 배포돼 있어야 한다 (preflight가 사이트에서 latest 매니페스트가 나오는지 본다).

PC에서 미리 받아 볼 **테스트 빌드**는 Actions → release → Run workflow에서 `test_build`를 켜거나 (아무
브랜치) `release-test/**` 브랜치를 push한다. 같은 관문을 지난 파일이 프리릴리스 `nightshift-test`를
덮어쓰고(latest 아님, 자동 업데이트에 안 나옴), `…/nightshift/test`(사이트 메뉴의 테스트 탭)가 그 zip을 낸다. 자세한 것은 simhub/README.md의 같은 절.

소스로 빌드해 쓰는 경우는 `update.bat` 더블클릭 (pull + 빌드 + DLL 복사).

### 게시 전 관문 — 백신 검사와 빌드 출처 증명

둘 다 게시 실행과 dry run(`release-dry/**` 브랜치 push)에서 똑같이 돈다. dry run은 게시하지 않으므로
새 관문은 dry run으로 먼저 시험한다. publish 잡은 둘 다 통과해야 돈다. 새 음성 팩은 따로 audio-pack의
scan 잡이 **팩을 공개하기 전에** 검사한다 (아래 '음성 팩').

**Microsoft Defender 검사** (build 잡, `simhub/ci/scan-defender.ps1`) — `release.ps1`이 zip·매니페스트를
만든 직후, 아티팩트를 올리기 전. Windows 러너 이미지는 속도 때문에 Defender를 느슨하게 둔다 (실시간
보호 끔, `C:\`·`D:\` 제외 경로, 압축 파일 검사 끔, 시작 시 서명 갱신 끔). 그래서 '아무것도 안
나옴'을 믿지 않는다:

1. WinDefend 서비스가 돌고 있어야 한다 (아니면 시작, 못 하면 실패). `Get-MpComputerStatus` 요약을 로그에 남긴다.
2. 제외 항목(경로·확장자·프로세스)을 전부 지운다 (일회용 러너). 그래도 검사 대상을 덮는 제외 경로·확장자가
   남아 있으면 실패.
3. 압축 파일 검사를 켜고(`DisableArchiveScanning $false`) 다시 읽어 확인한다.
4. 서명 갱신 (`Update-MpSignature` → `MpCmdRun -SignatureUpdate` → `-SignatureUpdate -MMPC`, 3회). 그다음
   서명이 3일 이내여야 한다 — 갱신이 조용히 실패해도 여기서 걸린다.
5. **자체 시험**: 검사 대상과 같은 드라이브의 작업 폴더(`dist\av-scan\selftest`, 압축 푼 파일도
   `dist\av-scan` 아래)에 EICAR 표준 시험 파일을 만들어 검사한다. 탐지(종료 코드 2 + 위협 목록)가 아니면
   "검사기가 동작하지 않음"으로 멈춘다 — 그 상태의 '깨끗함'은 의미가 없다. EICAR 문자열은 조각을 이어
   실행 중에만 만든다 (저장소에 완성된 문자열이 있으면 체크아웃 자체가 백신에 걸린다 —
   `release-flow-check.sh`가 막는다). zip 안의 EICAR도 검사해 압축 검사가 되는지 보고서에 남긴다
   (zip은 풀어서도 검사하므로 이건 경고만).
6. 대상: `dist\ci\assets`의 파일 각각, 플러그인 zip을 새 폴더에 푼 내용(풀린 파일 수 = zip 항목 수),
   그리고 **매니페스트가 가리키는 음성 팩**의 zip 각각과 푼 wav (`-AudioDir`, 매 실행 — dry run도).
   새 팩을 렌더한 실행이면 그 아티팩트(`dist\audio\<pack>`), 아니면 preflight의
   `check-audio-release.sh`가 공개 주소에서 받아 기술자 sha256과 맞춘 지금 팩(아티팩트
   `teamradio56-audio-current` → `dist\audio-current`, 약 190 MB). 압축은 .NET `ZipFile`로 푼다
   (`Expand-Archive`는 수천 개 wav에 느리다). `MpCmdRun -Scan -ScanType 3 -File <경로> -DisableRemediation`
   — 종료 코드 0이면서 위협 표시가 없을 때만 깨끗함, 2는 위협, 그 밖은 검사 오류 (둘 다 실패). 끝나고
   `Get-MpThreatDetection`에 대상 경로가 있어도 실패.
7. 보고서 `dist/ci/meta/av-scan.txt` (key=value, UTF-8, LF) — 엔진·서명 버전, 서명 시각, `selftest=detected`,
   `result=clean`, 게시 자산마다 `asset=<이름>,<sha256>,<크기>`, 음성 팩 zip마다 `audio_file=<이름>,<sha256>,<크기>`.
   전부 통과했을 때만 쓴다. 실행 요약에도 한 절.

리눅스 게이트에서는 Defender가 없으므로 `scan-defender.ps1 -SelfTest`가 순수 함수(EICAR 조립 68바이트·
sha256, 제외 판정, `MpCmdRun` 출력 판정, 보고서 형식)만 시험하고, `-SampleReport`로 만든 보고서를 bash
검사기에 넣어 형식 계약을 본다 (견본 보고서는 게시 쪽이 거부한다).

**바이트 묶기** — 보고서는 아티팩트에 함께 실린다. verify-artifact(`verify-release-artifact.sh`),
attest(`attest-check.sh files`), publish(`publish-release.sh`)가 각각 보고서가 있고 `result=clean`,
`selftest=detected`, 서명이 검사 시각 기준 3일 이내, `asset=` 줄의 집합이 게시할 파일(zip + 매니페스트)과
같고 sha256·크기도 같은지, `audio_file=` 줄이 매니페스트의 `audio_assets`·`audio_sha256`·`audio_size`와
같은지 본다 (`release-lib.sh`의 `av_report_problem`). 하나라도 어긋나면 게시하지 않는다 — 검사한
바이트가 곧 게시하는(또는 매니페스트가 가리키는) 바이트다. 플러그인은 팩 zip의 sha256을 확인하고
설치하므로 검사하지 않은 팩 파일은 설치되지 않는다. 봐주는 경우는 하나뿐: dry run에서 팩 릴리스를 확인하지
못해 팩 zip을 받지 못했으면(보고서에 `audio_file=` 줄이 없음) verify-artifact·attest가 경고만 한다
(`AV_AUDIO_OPTIONAL`). publish는 봐주지 않는다. 게시 자산은 여전히 zip과 매니페스트 둘뿐이다 (보고서는
`meta/`에 있어 올라가지 않는다).

**음성 팩** — 팩은 플러그인 릴리스와 따로 `audio-<pack>` 릴리스로 공개되므로 두 번 본다:

- **공개 전** (audio-pack의 scan 잡, windows-2025): pack 잡이 만든 zip을 `scan-defender.ps1 -AudioDir`로
  검사하고 보고서를 아티팩트 `teamradio56-audio-scan-<pack>`으로 올린다. publish 잡은 scan이 성공해야
  돌고(조건에 상태 함수 없음 — 정적 검사가 막는다), `publish-audio.sh`가 아무것도 올리기 전에 보고서의
  `audio_file=` 줄을 기술자의 `asset=` 줄(이름·sha256·크기)과 대조한다 (`av_pack_report_problem`).
  어긋나거나 위협이면 초안·기술자 커밋·공개가 전혀 없다. 릴리스 실행이 부른 경우든 단독 실행이든,
  `dry_run`이든 같다.
- **매 플러그인 릴리스** (build 잡): 위 6번처럼 매니페스트가 가리킬 팩을 지금 서명으로 다시 본다.
  다음 릴리스는 팩을 새로 렌더하지 않으므로, 이 검사가 없으면 공개 뒤 서명이 바뀌어 잡히는 팩을
  아무도 다시 보지 않는다. 이미 공개된 팩이라 여기서 잡히면 플러그인 게시만 멈춘다 — 팩을 거둬들이는
  절차는 아래 '백신이 파일을 잡으면'.

`release-dry/**` dry run은 팩을 렌더하지 않으므로 scan 잡은 돌지 않는다. 같은 스크립트의 음성 팩 경로
(`-AudioDir`, 약 190 MB 압축 풀기·항목 수 확인·`audio_file=` 줄)는 dry run의 build 잡이 지금 팩으로
시험한다. scan 잡 자체를 시험하려면 Actions → audio-pack을 `dry_run`으로 돌린다 (이전 팩에 없는 문장만 렌더).

**빌드 출처 증명** (attest 잡) — verify-artifact가 통과하면 같은 아티팩트를 받아 위 확인을 다시 하고,
`actions/attest-build-provenance`(v4.2.2, SHA 고정)로 zip 두 개와 매니페스트에 SLSA 빌드 출처 증명을 남긴 뒤,
릴리스 본문이 안내하는 명령 그대로(`gh attestation verify <파일> -R <저장소>`) 확인한다 (증명 API가 바로
안 보일 수 있어 10초 간격 6번). `id-token: write`·`attestations: write`는 이 잡에만 있다 (빌드·코드 실행
없음). 실패하면 publish가 돌지 않는다. dry run도 증명을 남긴다 — 릴리스·태그·자산은 만들지 않지만,
증명 기록은 저장소의 attestations에 (공개 저장소라 Sigstore 공개 투명성 로그에도) 남는다.

**릴리스 본문** — publish가 생성한 본문 끝에 '파일 검증' 절을 붙인다: 게시 파일별 SHA-256 표, Defender
엔진·서명 버전·서명 시각과 자체 시험, 매니페스트가 가리키는 음성 팩(`audio-<pack>`의 zip 수)도 같은
검사를 거쳤다는 줄, 사용자가 확인하는 법 (PowerShell
`Get-FileHash .\Nightshift-plugin-<버전>.zip -Algorithm SHA256`,
`gh attestation verify Nightshift-plugin-<버전>.zip -R hyungwookc07/nightshift`). 이어받기에서 화면에
쓴 본문은 그 아래에 남는다. 같은 절을 verify-artifact 실행 요약에서 미리 볼 수 있다 (dry run 포함).

`release-flow-check.sh`는 이 흐름을 가짜 gh로 돌리고(보고서 없음·깨끗하지 않음·자체 시험 없음·sha256
불일치·음성 팩을 검사하지 않음·팩 zip sha256 불일치 → 게시 거부, 팩 게시도 같은 이유로 초안·기술자 커밋
없이 거부, preflight가 지금 팩 zip을 넘김, 본문의 SHA-256·확인 명령), 워크플로를 정적으로 본다 — 모든
`uses:`가 40자리 SHA 고정, build 잡의 검사 단계가 업로드 앞(조건·`continue-on-error` 없음)이고 음성 팩을
넘김, audio-pack의 publish가 scan을 기다림, attest 잡 권한이 정확히 셋, publish가 attest 성공을 기다림,
인라인 PowerShell은 ASCII만(러너의 임시 .ps1을 PowerShell 5가 ANSI로 읽을 수 있다)이고 `ps-check.ps1`을
통과.

#### 백신이 파일을 잡으면

멈추는 곳은 둘이다. **release build 잡**("Microsoft Defender 검사 실패")이면 플러그인 아티팩트가 올라가지
않아 플러그인은 게시되지 않는다. **audio-pack scan 잡**이면 publish가 돌지 않아 새 팩은 초안·기술자
커밋·공개 어느 것도 없다. 직접 만든 DLL이나 TTS wav의 오탐일 가능성이 크지만, 확인하기 전에는 게시하지
않는다.

1. **게시하지 않는다.** 검사 단계를 끄거나 건너뛰지 않는다 (조건·`continue-on-error` 추가 금지 — 정적
   검사가 막는다). 손으로 올리는 대체 경로(`release.bat`)로 돌아가지도 않는다.
2. 로그에서 위협 이름, 파일 경로(압축 푼 파일이면 그 경로), sha256을 본다. **sha256은 잡힌 그 파일을
   가리키는 값**이다 (기록, Microsoft 제출·조회용). 로컬 빌드와 비교하지 않는다 — 빌드가 재현 가능하지
   않아 같은 커밋이어도 해시가 다르다 (DLL에 빌드 경로(PDB)가, zip 항목에 빌드 시각이 들어가고, 로컬은
   설치된 SimHub을 참조한다). 실패한 build는 아티팩트를 올리지 않는다 (잡힌 파일을 공개 아티팩트로
   퍼뜨리지 않는다).
   - **DLL·플러그인 zip**: 같은 커밋을 로컬에서 `release.bat -NoPublish`로 빌드해 최신 서명의 Defender로
     검사한다 (`Update-MpSignature` 뒤 `MpCmdRun.exe -Scan -ScanType 3 -File <경로> -DisableRemediation`).
     오염을 의심하면 해시가 아니라 파일 목록·크기, 디컴파일한 내용(ILSpy 등), 참조한 SimHub·어셈블리
     버전을 비교하고, 최근 바뀐 의존성·빌드 도구·커밋을 살핀다.
   - **음성 팩**: 잡힌 바이트가 그대로 남아 있다 — scan 잡이면 아티팩트 `teamradio56-audio-<pack>`(30일),
     release build면 공개된 `audio-<pack>` 릴리스나 아티팩트 `teamradio56-audio-current`. 로그의 sha256과
     같은 그 zip(또는 그 안의 wav)을 쓴다.
3. 오탐으로 판단되면 [Microsoft Security Intelligence 제출 페이지](https://www.microsoft.com/wdsi/filesubmission)에
   그 파일을 오탐(incorrectly detected)으로 제출한다 (DLL은 로컬 빌드도 잡히면 그 파일, 팩은 잡힌 zip·wav).
   서명이 고쳐지면 Re-run failed jobs로 다시 검사한다 (build는 같은 커밋을 다시 빌드하고, scan 잡은 같은
   팩 아티팩트를 다시 검사한다 — 렌더는 다시 하지 않는다).
4. **release build에서 음성 팩이 잡히면** 그 팩은 이미 공개돼 있고, 지금 게시된 플러그인 릴리스의
   매니페스트가 사용자를 그 팩으로 보낸다 (공개 전 검사 뒤 서명이 바뀌었거나, 공개 전 검사가 생기기 전에
   낸 팩 — `kokoro-v017`까지). Re-run은 팩을 거둬들이지
   않는다. 판단이 설 때까지 팩을 숨긴다:
   `gh release edit audio-<pack> --repo hyungwookc07/nightshift --draft=true`. 그동안 플러그인 안의 팩
   설치·업데이트는 실패하고(이미 설치한 사용자는 그대로), main에서 내는 릴리스는 preflight가 "초안"으로
   거부한다 — 해결 전에는 릴리스하지 않는다.
   - 오탐으로 확인되고 서명이 고쳐지면 `gh release edit audio-<pack> --repo hyungwookc07/nightshift
     --draft=false --prerelease --latest=false`로 되살리고 Re-run failed jobs.
   - 오탐이 아니거나 기다릴 수 없으면 **새 팩 ID**로 다시 낸다: Actions → audio-pack을 main에서
     `pack=<다음 ID>`로 실행 (공개 전에 scan 잡을 거친다, 기술자는 main에 커밋) → 그 뒤 main에서 릴리스.
     같은 ID로 다시 렌더하지 않는다 (이미 받은 사용자는 팩 ID가 같아 다시 받지 않는다). 기술자를 옛 팩으로
     되돌리지도 않는다 (멘트 집합이 달라 릴리스가 팩을 다시 렌더하게 되고, 숨긴 팩의 ID를 다시 쓸 수 있다).
     숨긴 `audio-<pack>`은 초안으로 둔다 (그 ID는 다시 쓰지 않는다).
5. "검사기가 동작하지 않습니다"(EICAR 미탐지), 서명 갱신·신선도 실패, 서비스 시작 실패는 위협이 아니라
   러너 문제다 — Re-run failed jobs. 계속되면 러너 이미지의 Defender 설정이 바뀐 것이니 로그의 상태
   요약을 보고 `scan-defender.ps1`을 고친다.

## 버전별 업데이트 메모 (플러그인)

- **0.16** — 플러그인이 [GitHub 릴리스](https://github.com/hyungwookc07/nightshift/releases)에서
  직접 업데이트한다 (설정 화면 → **업데이트** → [업데이트 확인] → [플러그인 업데이트](끝나면 SimHub
  재시작) 또는 [음성 팩 업데이트]). 버튼을 누르기 전에는 아무것도 설치하지 않는다. 설정 화면에
  **업데이트** 절이 없는 0.15 이하(또는 소스 빌드)는 최신 릴리스(0.17 이상)를 한 번 손으로 설치한다
  (릴리스 zip의 DLL 두 개를 SimHub 폴더에 복사).
- **0.17** — 새 음성 팩(`kokoro-v016`, 약 175 MB). 플러그인이 음성 팩이 없거나 옛 팩을 찾으면
  [음성 팩 업데이트]를 띄우고, 설치가 끝나면 엔진이 스스로 다시 시작해 바로 적용한다. 그 전까지
  설치된 팩에 없는 멘트(팩이 없으면 전부)는 말하지 않고 자막으로만 나간다.
- **0.18** — 파이썬 엔진 옆의 오디오 캐시는 찾지 않는다. 그걸 쓰던 경우 [음성 팩 업데이트]로 DLL 옆에
  새로 받거나 설정의 **음성 팩 폴더**에 그 경로를 넣는다.
- **0.19** — 음성 팩 `kokoro-v017` (zip 8개, 약 185 MB / 화면 표기 약 176 MB).
- **0.20** — LMU 1.2+ 내장 공유 메모리(`LMU_Data`)를 직접 읽어 rF2 Shared Memory Map
  Plugin(DLL)이 선택이 된다 (게임 Settings → Gameplay → Enable Plugins + 재시작). DLL은 대체 수단으로
  남고, 있으면 피트 제한속도·페널티 메시지를 거기서 보충한다. 실차 확인 전 ([DATA_SOURCES.md](DATA_SOURCES.md#lmu-내장-공유-메모리-lmu_data)).
  음성 팩은 `kokoro-v017` 그대로.
- **0.20.1** — 설정 화면의 항목·섹션 설명은 늘 보이는 글씨 대신 마우스를 올리면 뜬다 (ⓘ). 엔진이 시작할
  때만 읽는 설정을 바꾸면 [엔진 재시작] 옆에 반영 안내가 뜬다. 음성 팩은 `kokoro-v017` 그대로.

## 개발 마일스톤

- [x] v0.1 — 공유 메모리 연결, 연료/랩타임/갭 콘솔 출력, 게임 미실행 시 대기, 리플레이 모드
- [x] v0.2 — 랩 완료 분석(연료/페이스) + 이벤트 큐 + 템플릿 멘트 TTS
- [x] v0.3 — 트래픽 분석기 + 사전 생성 변형 풀 + 오디오 캐시
- [x] v0.4 — 실시간 LLM 멘트 (Anthropic API, 페르소나/서사) — 실험 기능
- [x] v0.5 — 타이어 분석기, 레이스 JSON 저장, PyInstaller 패키징

### 자연스러움 개선 (v0.6)

(여기의 LLM 항목은 실험 기능이며 켜야 동작한다.)

- [x] 트래픽 per-car 상태 머신 — 상태 전이 시에만 발화, 같은 차 멘트는 서사로 연결
  ("붙는다" → "옆이야" → "지나갔어"), 다중 차량은 위협도 순 한 문장 종합
- [x] 클래스 정규화 — 게임 클래스 문자열(`mVehicleClass`)을 계열로 묶는다 (`Hyper`/`HY`/`LMH`/
  `LMDh` → 하이퍼카, `LMP2_ELMS`/`LMP2 Pro-Am` → LMP2, `LMP3`, `LMGTE Am` → GTE, `LMGT3` → GT3).
  빠른 계열(하이퍼카 > LMP2 > LMP3 > GTE > GT3)이거나 한 랩 앞선 같은 클래스만 "빠른 트래픽"
  접근 예고를 하고, 같은 계열은 배틀 상대라 "faster car"라고 부르지 않는다. 모르는 클래스
  문자열은 관측 페이스(클래스별 베스트 랩 중앙값, 2% 여유)로만 가르고, 그것도 없으면 빠른 차도
  백마커도 아니며 클래스 이름 없이 말한다 (다중 종합은 "car"/"차"). 내 클래스와 같은 클래스의
  차도 내 클래스 이름으로 부르지 않는다 — "Car behind.", "He's there.", 랩 돌리러 오는 클래스
  리더는 "Traffic behind, 3 seconds.", 두 대면 "two cars behind" / "one car, one Hypercar behind"
  (vehicle_class.spoken_class — 단일 클래스 경기에서 "LMP3 right behind"가 나오던 문제). 세션마다 처음 본 클래스
  문자열을 계열·서열·호칭과 함께 로그에 남긴다 (`클래스 진단:` 줄 — 실제 LMU 문자열 확인용)
- [x] 변형 풀 톤 태그(캐주얼/긴박) + `scripts/generate_variants.py` (LLM 일괄 재생성)
- [x] 브리지 기법 — 긴급 캐시 콜(지연 0) 직후 LLM 후속 설명을 비동기로 이어붙임,
  상황 종료 시 자동 폐기. 재생 미세 랜덤화(0~300ms, 볼륨 ±5%)
- [x] 레이스 서사 문맥 유지(진행 중 이슈) + LLM 전략 엔진 (판단 시점에만 트리거,
  시간당 호출 예산으로 2시간 레이스 30회 이내)
- [x] 발화 억제 강화 (LLM PASS=침묵) + 발화 로그 `data/speech_log.jsonl`
- [x] 트레이닝 모드 — 랩 직후 섹터 델타 피드백, 세션 종료 LLM 디브리핑,
  트랙 재방문 시 과거 기록 대비 추세 코멘트

### 레이스 정보 확장 (v0.7)

- [x] 레이스 컨트롤 — FCY/세이프티카 발동·피트 오픈·리스타트 콜(내구레이스 전략 핵심),
  섹터 로컬 옐로, 그린/체커, 남은 시간 마일스톤, 마지막 랩, 피트 리미터 미작동 경고
- [x] 실제 WEC/IMSA 엔지니어 같은 세션 브리핑 — 트랙 이름 대신 항상 무전 체크로 열고 세션마다
  다르게: 연습(길이·노면/비·빌드업 런 계획), 퀄리(아웃랩 공간 확보·트랙 리미트·"한 랩에 다",
  연료 없음), 웜업(차 점검), 레이스(클래스 N대 중 스타트 순위·연료·포메이션 랩과 그린 콜·스타트
  스포터·첫 랩 침착), 중간 합류 변형 (연습·퀄리·웜업은 차가 이미 나가 있을 때만 중간 합류 — 진행 중인
  세션에 차고에서 붙으면 남은 시간으로 전체 브리핑). 문장 슬롯마다 변형 2~5개를 스냅샷 값의 FNV-1a
  해시(상위 비트로 줄여 슬롯끼리 독립)로 골라 파이썬과 C#이 같은 문장을 말하면서도 세션마다 달라진다
- [x] 체커와 그 뒤 — 체커 콜은 결과 등급(우승·클래스 우승·포디움·스타트 대비 상승/비슷/하락,
  중간 합류면 결과만)별 변형이고 실제 클래스 순위를 말한다. 이어서 쿨다운 랩 콜(아직 달리는 빠른
  차 경고 포함), 요약 한 번(클래스 패스티스트 랩 또는 베스트 랩 순위), 피트인 인사(ESC로 차고에 바로
  돌아가면 생략). 내 피니시 뒤에는 전략·연료·타이어·라이벌·순위·정기 리포트를 끄고 안전 콜(피트
  리미터·옐로·휠 탈락·나란히/빠른 차 접근)만 남긴다
- [x] 클래스 순위 — 멀티클래스에서 진짜 순위(클래스 내) 계산, 변동 시에만 콜
- [x] 블루 플래그 / 백마커 — mFlag(블루) 엣지 + 랩 델타 기반 이중 감지.
  랩 앞선 리더가 오면 양보 안내, 내가 잡는 백마커는 "배틀 아님" 예고
- [x] 라이벌 인텔 — 동클래스 경쟁자 피트 진입 감지(언더컷/오버컷 판단),
  클래스 앞뒤 차와 페이스 비교("랩당 0.7초 빨라, 8랩쯤 뒤에 온다")
- [x] 차량 컨디션 — 수온/유온/과열, 브레이크 온도 경고
- [x] 데미지 자동 점검 — 충격 8초 뒤 덴트/휠/펑크/공기압을 데이터로 훑어
  결과 리포트 ("가벼운 자국뿐, 그대로 가" / "공기압 빠지는 중, 박스 준비").
  휠 탈락 즉시 콜, 슬로우 펑처 상시 감시 포함 — 확인은 드라이버가 아니라 툴이 한다.
  얼라인("직선에서 핸들 쏠림")은 차가 실제로 곧게 가는(요레이트가 작고 미끄러지지 않는 —
  고속 스위퍼는 빠지고, 리어 토가 틀어져 비스듬히 곧게 가는 차는 들어가는) 샘플의 조향
  중앙값을 첫 충격 전과 뒤로 비교한다. 충격 전 기준이 없으면 그 충격만 판정하지 않고(기준을
  다시 모아 다음 충격은 판정), 타이어가 펑크면 콜하지 않는다.
  프론트 윙("프론트 에어로 N밀리 하락")은 스플리터 높이를 같은 속도끼리 비교한다 — 150km/h
  이상, 제동 중이 아닌 샘플을 10km/h 속도 구간으로 묶어 첫 충격 전과 뒤를 맞춘다. 멀쩡한 차도
  속도(공력 하중)와 브레이크 다이브로 높이가 15mm 넘게 움직여서, 느린 구간 접촉 뒤 긴 직선을
  달린 것은 손상이 아니다. 기준 없음·펑크·충격당 한 번 판정 규칙은 얼라인과 같고, 콜은 그 충격의
  점검 리포트 뒤에 나간다. 판정이 끝나 리포트 쿨다운을 기다리는 윙·얼라인 콜은 그 사이 새 충격의
  점검 리포트를 먼저 보내고, 타이어 펑크·공기압 누출 중엔 붙든다
- [x] 연료 세이브 코칭 — 노피트 경계 상황에서 목표 소모량 대비 델타 지시
- [x] 웻/드라이 크로스오버 — 노면 웻니스 기준 타이어 전환 판단 트리거
- [x] HUD 대체 정기 무전 (옵션) — HUD를 끄고 몰입 주행할 때 `reports` 설정으로
  매 랩 랩타임 콜 + N랩마다 순위/갭/연료/타이어 리포트. 기본 꺼짐

### SimHub 플러그인 & C# 포팅 (v0.8~v0.18)

- [x] v0.8~v0.17 — 이중언어(한국어/English) 설정 화면의 SimHub 플러그인. 파이썬 엔진을 자식
  프로세스로 돌리거나 **C# 내장 엔진**으로 돌았다 — 분석기 9종 전부, 세션 브리핑, 멘트 풀, 캐시
  오디오(Kokoro), edge 목소리용 런타임 합성, 한국어 무전, 앱 안 업데이터. 리플레이 회귀로 파이썬
  엔진과 대조(수락된 이벤트가 en/ko 모두 문장 텍스트까지 동일). 실험 기능인 LLM 멘트는 파이썬
  모드가 필요했다.
- [x] v0.18 경량판("lite") — 플러그인은 내장 엔진·영어 무전·Kokoro 음성 팩만 남김 (업데이터,
  오버레이, 이중언어 설정 화면은 그대로). 파이썬 엔진 모드, edge·Windows 목소리, 목소리 섞임,
  LLM 설정, 한국어 무전은 플러그인에서 빼고 파이썬 앱에만 둠. 음성 팩이 없으면 자막만 나가고
  설정 화면이 [음성 팩 업데이트]를 안내. 리플레이 회귀의 파이썬 ↔ C# 대조는 en만

## 공유 메모리 미지원 항목과 실차 특성

공유 메모리 미지원 항목(가상 에너지, 날씨 예보, 피트 전략)은 LMU 내장
REST API(localhost, 게임 UI가 쓰는 로컬 서버)로 보충 예정 — `resttelemetry.py`에
자동 비활성 폴러가 준비돼 있고, 게임 실행 중 `tools/probe_rest.py`로 실제
응답을 수집하면 파싱을 확정한다. 하이브리드 배터리는 양쪽 다 없음.
(REST 소스는 파이썬 앱 전용이고 플러그인에는 없다.)

플러그인은 LMU 1.2+ 내장 공유 메모리(`LMU_Data`)를 우선 읽고 없으면 rF2 플러그인 버퍼를 읽는다.
두 경로가 복사하는 차량 레코드는 게임이 쓰는 같은 구조체라 아래 특성은 양쪽에 똑같이 해당한다
(내장 경로의 출처·빈 필드·확인 안 된 것: [DATA_SOURCES.md](DATA_SOURCES.md#lmu-내장-공유-메모리-lmu_data)).

실차(LMU)에서 확인된 공유 메모리 특성 — 코드가 이에 맞게 방어적으로 동작:

- `mEstimatedLapTime`: 전 차량이 동일한 트랙 기본값으로 채워짐 → 사용하지 않고
  상위 클래스 판정은 클래스 계열 서열(Hypercar > LMP2 > LMP3 > GTE > GT3)로, 모르는 클래스
  문자열은 실제 베스트 랩 중앙값으로 대체
- `mSectorFlag`: 상시로 들어오는 11은 쓰레기가 아니라 LMU의 "깨끗함"이다 (1 = 옐로, 인덱스 i =
  섹터 i+1 — lmu-pitwall 인게임 측정, LmuOverlay 검증 목록; rF2 헤더 기준 깨끗함은 0). 예전
  `0 → 1..2` 전이 조건은 LMU의 11 → 1을 못 잡아 섹터 옐로 콜이 한 번도 안 나갔다 → 이제 파이썬·C#
  모두 원시값 1만 옐로로 보고 `옐로 아님 → 1` 엣지에서만 콜한다 (2·255 등 나머지는 옐로 아님, 첫
  샘플은 기록만). 버스가 거절한 엣지(다른 섹터 콜 뒤 종류 쿨다운 45초)는 섹터가 1인 동안 매 틱 다시
  시도하고, 같은 섹터 120초는 수락된 콜 기준이다. FCY(페이즈 6) 중엔 FCY 콜이 맡고 섹터 콜은
  억제하되 직전 값은 계속 갱신한다. `mYellowFlagState`는 억제 조건이 아니다 — LMU는 그린 복귀 뒤에도
  리스타트 준비 6을 잠깐 남기는데, 그때 리스타트 랩 로컬 옐로는 바로 콜한다.
  회귀: `tools/make_sector_flag_replays.py` (`sector_yellow_*` 리플레이 + 기대 콜, 억제 조건·기록
  시점·재시도 변이를 리플레이가 잡는지도 확인)
- `mBrakeTemp`: 섭씨로 그대로 쓴다. **확인 필요:** TinyPedal·lmu-pitwall은 켈빈으로 보고 273.15를
  뺀다 — 맞다면 브레이크 온도 경고 문턱이 약 273도 어긋나 있다. 이번 작업에서는 바꾸지 않았다
- Extended `mCurrentPitSpeedLimit`: 0으로 미기입되는 경우 있음 → 80km/h 폴백
- `mWear`: 새 타이어가 1.0 (남은 수명 비율 방향) — 실차 확인 완료
- 고스트 차량 플래그 없음 → 속도 추정으로 정지/서행 차량 필터링. 프라이빗 연습/퀄리는 그래도
  유령 참가자를 내보내므로 트래픽 콜은 기본값이 레이스 세션 전용
- 출발 전 그리드 대기 중에도 세션 시계가 흐름 → 브리핑은 경과 시간이 아니라 게임 페이즈로
  레이스 스타트와 중간 합류를 가른다

## 이후 확장 아이디어

STT 양방향 무전, 멀티 스틴트 연료 계획 최적화.

## 크레딧

- 공유 메모리 플러그인/레이아웃: The Iron Wolf
- LMU 내장 공유 메모리 레이아웃 교차 확인: [pyLMUSharedMemory](https://github.com/TinyPedal/pyLMUSharedMemory)
  (MIT), [lmu-pitwall](https://github.com/Swizzjack/lmu-pitwall) (MIT) — 사실만 참고, 코드는 직접 작성
- 파이썬 구조체 매핑 참조: [pyRfactor2SharedMemory](https://github.com/TonyWhitley/pyRfactor2SharedMemory)
