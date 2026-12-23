# Nightshift 통합 플러그인 — 구조

teamradio56 플러그인을 Nightshift 대시보드 시리즈의 SimHub 플러그인으로 키운다. 무전은 Nightshift 의
일부가 되고, 대시보드가 쓰는 계산 값과 대시 설치·업데이트가 더해진다. 이 문서는 구조와 순서를 정한다.
**지금: 1단계(이름과 틀), 2단계(Data 모듈)의 첫 값, 3단계(Dashboards 모듈)의 설치·업데이트까지 코드에
들어갔다** — 아래 "순서".

## 정한 것

- **플러그인 하나, 저장소 하나.** 무전·데이터·대시 관리는 같은 릴리스로 나간다. 사용자는 하나만 설치한다.
- **대시보드 파일(콘텐츠)은 이 저장소에 두지 않는다.** 사이트가 내는 목록(`catalog.json`)으로만 이어진다.
  대시를 고쳐도 플러그인을 다시 낼 필요가 없고, 플러그인을 고쳐도 사이트는 그대로다.
- **SimHub 쪽만 맡는다.** MOZA(Pit House) 휠 화면은 다루지 않는다.
- **대시는 플러그인 없이도 돈다.** 플러그인이 내는 값이 없으면 그 칸만 `-` 가 된다.

## 구조

```
simhub/src/
  TeamRadio56.Core            SimHub 무관 (net48 + net8). DLL 이름은 유지 — 아래 "이름"
    Telemetry/                공유 메모리 → Snapshot. 모든 모듈이 같이 쓴다. 클래스 계열(VehicleClass)도
                              여기 — 무전과 Data 가 같이 쓰므로 Logic/ 에서 옮겼다
    Logic/                    Radio 모듈 = 지금의 무전 엔진. 폴더 이름은 4단계에서 Radio/ 로
    Data/                     대시보드용 계산 값 (DashData)
    Dashboards/               새로: 사이트 목록 → DashTemplates 설치·업데이트
    Update/                   플러그인 자체 업데이트 + 음성 팩 (지금 그대로)
    Config/ Diagnostics/      설정 파일, 로그 (지금 그대로)
  TeamRadio56.SimHub
    Nightshift.cs             플러그인 클래스 (예전 TeamRadio56Plugin.cs)
    설정 화면                  탭: 상태 · 대시보드 · 데이터 · 팀라디오 · 업데이트
                              (다 들어갔다. 상태 탭은 모듈마다 요약 칸. 데이터 탭은 낸 속성 전부의 지금
                              값 — SimHub에 내는 목록과 같은 목록. 대시보드 탭은 아래 Dashboards)
    Theme.cs                  설정 화면 모양 — 대시 시리즈와 같은 색·잘린 모서리 칸 (아래 "설정 화면 모양")
```

규칙:

- **모듈끼리 서로 참조하지 않는다.** 같이 쓰는 것은 Telemetry, Update, Config, Diagnostics 뿐이다.
  그래야 나중에 하나를 떼어 내도 어렵지 않다.
- **Core 는 지금처럼 SimHub 을 참조하지 않는다.** 새 모듈도 net8 에서 리플레이로 테스트한다.
  SimHub 에서 값을 받아야 하는 부분(GameData 읽기)은 플러그인 쪽에서 평범한 값으로 바꿔 Core 에 넘긴다.
- **모듈마다 켜고 끈다.** 무전이 꺼져 있으면 엔진과 음성 워커를 띄우지 않는다 (설정 키 `RadioEnabled`,
  `Nightshift.SetRadioEnabled`). 스포터·순위 같은 오버레이 속성은 공유 메모리에서 바로 계산하므로 계속 나온다.
- **무전은 사용자가 들인다.** 무전 코드는 DLL 안에 있지만(합쳐 400 KB 남짓) 무게는 음성 팩(약 190 MB)이다.
  새 설치(설정 파일 없음)는 팀라디오 꺼짐으로 시작하고, 꺼져 있는 동안 음성 팩 이야기를 하지 않는다. 켜는 순간
  음성 팩이 없으면 받을지 묻는다. teamradio56 에서 올라온 사용자(설정 파일 있음)는 켜진 채로 둔다.
  무전 코드를 별도 DLL 로 떼는 일은 5단계(매니페스트의 DLL 목록) 뒤, 아낄 만큼 커질 때 한다.
- 설정 화면은 지금처럼 XAML 없이 코드로 조립하고, 문자열은 `Loc.cs` 의 ko/en 표에 둔다
  (`verify/build-check.sh` 의 키 검사가 그대로 적용된다).

## 모듈

### Radio

지금 무전 엔진 그대로. 바뀐 것은 설정 화면이 "팀라디오" 탭 하나로 들어간 것, 켜기 스위치, 오버레이 속성
이름뿐이다 (아래 "이름").

### Data

대시가 지금 JS 바인딩으로 계산하는 값을 플러그인이 한 번 계산해(5 Hz) 속성으로 낸다. 바인딩이 짧아지고,
대시마다 같은 식을 되풀이하지 않는다. 바인딩은 매 프레임 도는 일이라 그 수가 곧 대시의 무게다.

입력은 세 가지다.

- SimHub 정규화 값(GameData) — 모든 게임
- SimHub 의 LMU 원시 값(GameRawData) — 가상 에너지처럼 지금 리더(Telemetry/)가 읽지 않는 것
- 자체 Snapshot — LMU·rF2·iRacing 공유 메모리에서 이미 읽는 값

**들어간 것 — 지난 틱을 기억하지 않는 값** (`Core/Data/DashData.cs`, 자체 Snapshot 만으로 계산):

| 속성 | 뜻 | 모르면 |
|---|---|---|
| `Car.Class` | 내 차 클래스 계열 `Hypercar` `LMP2` `LMP3` `GTE` `GT3` — 무전과 같은 `VehicleClass` 규칙 | 모르는 클래스, 세션 밖 → null |
| `Fuel.Pct` | 남은 연료 / 탱크 용량 × 100, 0.1 단위, 100 에서 자름 | 용량 0, 연료 음수·NaN → null |
| `PitLimiter` | LMU·rF2 `mSpeedLimiter`, iRacing 엔진 경고의 리미터 비트 | 내 차 텔레메트리 없음 → null |

- 오버레이 속성(-1·0 으로 모름을 나타냄)과 달리 null 을 낸다. 값은 다 계산한 뒤 한 번에 바꿔, 읽는 쪽이
  지우고 채우는 사이를 보지 않게 한다.
- 테스트: `teamradio56-replay --data-selftest data/replays` (replay-check 가 돌린다). 만든 스냅샷의 경우들,
  리플레이 전부의 범위, 아는 리플레이(traffic_class_hyper → Hypercar, traffic_class_lmp3 → LMP3,
  race_full → GT3 이고 연료 % 가 줄어든다)에서 실제로 채워지는지.
- 아직 자체 리더가 읽는 게임(LMU·rF2·iRacing)에서만 나온다. 다른 게임은 null 이다. SimHub GameData
  (`PitLimiterOn`, `MaxFuel` …)를 합치는 일은 아래 남은 후보와 같이 한다.
- iRacing 의 GTP 는 `VehicleClass` 가 계열로 묶지 않아 null 이다. 무전의 클래스 규칙과 파이썬 대조
  (`tools/class_check.py`)가 걸려 있어, 넓힐 때는 그쪽과 같이 고친다.

**남은 후보** — Nightshift iPad 가 JS 로 계산하는 것들이다 (이름은 안):

| 속성 | 뜻 | 지금 대시가 하는 일 |
|---|---|---|
| `Energy.Pct` | 가상 에너지 % | 원시 값이 분수인지 퍼센트인지 판별 |
| `Energy.PerLap` `Energy.LapsLeft` | 결승선마다 잰 랩당 에너지, 남은 랩 | 줄을 지날 때의 값을 `root[]` 에 저장해 계산 |
| `Fuel.LapsLeft` | 믿을 만할 때만 남은 랩 (`Fuel.Pct` 는 들어감) | LMU 가 주행 중에도 보내는 0 값 거르기 |
| `Race.LapsLeft` `Race.TotalLaps` | 랩제는 남은 랩, 시간제는 추정 | 남은 시간과 랩타임으로 추정 |
| `Finish.Margin` `Finish.StopsDue` | 완주 때 남는(모자란) 랩, 남은 피트 횟수 | 위 값들을 합쳐 계산 |
| `PitLimiter` | (들어감, 자체 리더 값) 다른 게임용으로 SimHub `PitLimiterOn` 과 합치기 | 두 값을 OR |
| `EngineOn` | 시동 — Snapshot 에 없다. SimHub `EngineStarted` 나 rF2 `mIgnitionStarter` | 여러 표기(0, false, "False" …) 비교 |

- 값을 모르면 null 을 낸다. 추측해서 채우지 않는다.
- 랩당 에너지는 한 바퀴를 온전히 본 랩만 센다. 중간에 본 랩, 충전이 낀 랩은 빼고, 세션이 바뀌면(랩이
  줄어들면) 잊는다. 지금 대시의 규칙 그대로다.
- `data/replays` 로 net8 테스트를 만든다.

### Dashboards

**들어간 것** (`Core/Dashboards/`, 설정 화면의 대시보드 탭):

- 사이트가 빌드할 때 `https://simracing-utils.pages.dev/dashboards/catalog.json` 을 만든다 (simrut
  `site/scripts/catalog.mjs`). 대시마다 slug, 이름, 소개(ko/en), 파일 주소, 사이트 페이지(ko/en), DashTemplates
  폴더, sha256, 크기, 필요하면 `min_plugin`, 시리즈면 `series`. `dashboards` 에는 SimHub 형식만 싣는다. 형식 번호 `format: 1`.
- **LED 프로파일은 `leds` 목록에** (0.23.0). simrut `leds/<slug>/` 의 SimHub LED 프로파일(`.ledsprofile`)을 slug, 이름, 소개,
  기기(ko/en), 파일 주소(`/leds/<slug>/<file>`), 저장할 파일 이름, sha256, 크기, `series`, 그림으로 싣는다. 플러그인은
  MOZA 판처럼 **받아서 저장만** 한다(`MozaEntry.IsLeds`, 같은 `SaveMoza`) — 사용자가 SimHub 기기 설정의 LEDs 에서
  가져온다. SimHub 이 프로파일을 기기 설정 파일 안에 두고 실행 중에 다시 쓰므로 플러그인이 직접 넣지 않는다.
  Nightshift 시리즈만 Nightshift 쪽에 카드로 나온다.
- **자유 칸은 `slots` 에** (0.24.0). simrut `data/slots.json` 을 목록 옆 `slots`(items: key·이름 ko/en, groups: id·칸마다
  이름·기본 항목·고를 수 있는 항목)로 싣고, 자유 칸이 있는 SimHub 항목과 판은 묶음 id 를 `slots` 에 적는다(Wheel
  `wheel`, 310 Apex 판 `wheel-mini`, Duo `duo`). 항목·판마다 `slot_rects`(칸 자리, 카드 그림 기준 0~1 의 x·y·w·h, 생성기 결과에서 catalog.mjs 가 뽑음)도 싣는다. 카드의 [칸 바꾸기]를 펼치면 카드 그림 위에 칸 테두리가 그려지고, 칸을 눌러 오른쪽 항목 버튼에서 고른다(칸 자리가 없거나 이상하면 칸 이름 버튼 목록). 고른 것은 설정
  `Slots`(`SlotPicks`, "wheel.1=fuel;duo.2=best", 기본값과 같은 칸은 적지 않음)에 저장돼 SimHub 속성 `Nightshift.Slots`
  로 나간다. 대시가 그 값을 읽어 칸의 캡션·숫자·색·경고 모서리를 바꾸므로 **다시 설치하지 않는다.** 값이 없거나(옛
  플러그인, 플러그인 꺼짐) 모르는 항목이면 대시는 기본값을 띄운다. 항목의 바인딩 식은 simrut
  `dashboards/nightshift-wheel/slots.mjs`. 이상한 묶음은 그것만 빼고, 그 묶음을 적은 대시는 자유 칸 없이 보인다.
- **MOZA 판은 따로 `moza` 목록에.** 같은 모양의 MOZA Pit House 대시(`.mzdash`)는 `dashboards` 옆의 `moza` 에
  slug, 이름, 소개, 파일 주소, 페이지, 저장할 파일 이름(`file`), sha256, 크기, `series` 로 싣는다. 칸을 따로 둔 것은
  `dashboards` 의 항목을 전부 SimHub 대시로 설치하는 옛 플러그인이 MOZA 파일을 보지 않게 하려고다(모르는 칸은
  무시하므로). 사이트 meta.json 의 `pair` 로 같은 배치의 두 판을 짝짓는다 — SimHub 항목엔 `moza: <slug>`, MOZA
  항목엔 `simhub: <slug>`. 플러그인은 **둘이 서로를 가리킬 때만** 짝으로 본다.
  - 짝이 있는 SimHub 카드에 [MOZA 판 받기]가 붙는다. 짝 없는 Nightshift 시리즈 MOZA 대시는 Nightshift 쪽에
    받기만 하는 카드로 나온다. 시리즈가 아닌 MOZA 대시(9X8, LMP2)는 플러그인에 보이지 않는다 — 사이트에서 받는다.
  - 받기(`DashController.SaveMoza`): 저장 대화상자(처음엔 다운로드 폴더, 사이트의 파일 이름) → 작업 폴더에 받기 →
    크기·sha256 확인 → 고른 곳의 `.nightshift-part` 에 쓴 뒤 바꿔 끼운다. 확인에 실패하면 고른 곳을 건드리지 않는다.
    **플러그인은 MOZA 판을 설치하지 않는다** — Pit House 의 대시 폴더나 기기에 쓰는 공개된 방법이 없다. 저장한 뒤
    경로, Pit House 의 Import 로 가져오라는 안내(같은 이름이 있으면 조용히 거부되니 먼저 지우라고), [폴더에서 보기].
  - MOZA 항목 검사: slug, 이름, 파일 이름(폴더 없는 이름, 영숫자로 시작, 영숫자·공백·`_ . ( ) -`, `.mzdash`·`.zip`,
    Windows 예약 이름 아님), sha256, 크기, 같은 호스트. SimHub 항목과 slug 가 겹치면 뺀다(화면이 slug 로 진행을 찾는다).
- **카드 그림.** 두 목록 모두 대시마다 `shot`(사이트 meta.json 의 screenshot, PNG), `shot_sha256`, `shot_size` 를
  싣는다(사이트 빌드가 PNG 가 아니거나 2 MiB 를 넘는 그림을 막는다). 플러그인은 목록을 받은 뒤 그림을 한 장씩
  작업 폴더의 `shots/<sha256>.png` 로 받아 크기·해시를 확인한 것만 남기고, 받아 둔 것은 해시만 다시 본다. 목록에서
  빠지거나 바뀐 그림 파일은 지운다. 그림은 보이는 데만 쓰므로 주소가 다른 곳이거나 해시·크기가 이상하면 항목을
  빼지 않고 그림 없이 보인다. 카드는 왼쪽에 그림(아직 없으면 같은 크기의 빈 칸), 누르면 사이트 페이지.
- **Nightshift 시리즈와 그 밖의 대시는 한 탭 안에서 나눠 본다.** 사이트 meta.json 의 `"series": "nightshift"` 가
  목록의 `series` 로 온다. **대시보드** 탭 맨 위의 전환(탭 머리와 같은 모양) **NIGHTSHIFT ////** 은 그 시리즈만,
  **그 밖의 대시보드** 는 나머지만 보인다 — 한 번에 한쪽만, 쪽마다 개수, 쪽 안은 목록 순서. 플러그인 이름도
  Nightshift 라 "Nightshift" 탭과 "대시보드" 탭을 나란히 두니 무엇이 다른지 헷갈려서 탭을 하나로 합쳤다
  (2026-12-08). 목록은 하나라서 한 번 받고, [목록 새로고침]도 같은 목록을 다시 받는다. 표시용 태그("Nightshift")에
  기대지 않으려고 칸을 따로 뒀다. `series` 가 이상한 값이면 항목을 빼지 않고 시리즈 없음으로 본다(그 밖의
  대시보드에 나온다) — 어느 쪽에 보일지만 정하는 칸이라서. 상태 탭의 대시보드 칸은 두 쪽을 합쳐 세고, 누르면
  대시보드 탭을 열되 업데이트가 한쪽에만 있으면 그쪽을 보인다(아니면 보던 쪽 그대로).
- 플러그인(`DashCatalog`)은 형식 번호가 1이 아니거나 JSON 이 끝까지 오지 않았으면 목록 전체를 읽지 않고, 항목
  하나가 이상하면(폴더 이름, sha256, 크기 0·64 MB 초과, 목록과 다른 scheme·호스트의 파일 주소, 앞 항목과 겹치는
  폴더) 그 항목만 뺀다. 폴더 이름은 영숫자로 시작하는 영숫자·공백·`_ . -` 만, Windows 예약 이름 아님.
- 설치(`DashInstaller`): 받기 → 크기·sha256 확인 → zip 항목이 전부 `<폴더>/` 아래이고 `<폴더>/<폴더>.djson` 이
  있는지 → `DashTemplates/<폴더>` 에 **바뀐 파일만** `.nsnew` 로 다 쓴 뒤, 파일마다 원래 것을 `.nsold` 로 비키고
  제자리에 넣는다. 하나라도 실패하면 바꾼 것을 전부 되돌려 반쯤 설치된 대시를 남기지 않는다. 내용이 같은 파일
  (SimHub 이 쥐고 있을 수 있는 글꼴)은 건드리지 않고, zip 에 없는 파일은 지우지 않는다. 남은 `.nsnew`·`.nsold*`
  는 다음 목록 받기 때 정리한다.
- **버전 번호 대신 해시를 쓴다.** 플러그인 폴더의 `nightshift_dashboards.txt` 에 폴더마다 slug, 설치한 zip 의
  sha256, 설치 직후 `.djson` 의 sha256 을 적는다. 상태: 설치 안 됨 / 설치됨 / 업데이트 있음(목록의 sha256 이
  다름) / 고친 흔적 있음(`.djson` 이 기록과 다름) / 이미 있음(기록 없이 폴더가 있음 — 직접 가져온 것). 뒤의
  둘은 덮어쓰기 전에 묻는다.
- 목록은 대시보드 탭을 처음 열 때(와 [목록 새로고침]) 받는다. 시작할 때는 받지 않는다. 기기마다 어떤 대시를
  띄울지는 SimHub 에서 고른다 (공개 API 가 없다).
- 테스트: `teamradio56-replay --dash-selftest simhub/tests/fixtures/dash_catalog_sample.json` (replay-check 가 돌린다).
  MOZA 목록·짝, 저장(덮어쓰기, 불일치면 건드리지 않음, 남는 임시 파일 없음), 카드 그림(받기·해시·캐시·정리)도 본다.
  `simhub/tests/fixtures/dash_catalog_sample.json` 은 simrut 이 실제로 내는 목록의 사본이다 — 목록 형식을 넓히면 사본도 새로
  복사해 플러그인이 읽는지 본다.

- **기기별 판 (0.22.0).** 같은 배치를 화면 크기·장비별로 따로 만든 판을 SimHub 항목의 `variants` 에 싣는다
  (simrut `site/scripts/catalog.mjs` 머리말). 판마다 id, 기기 이름(ko/en), 가로·세로, 형식(simhub/moza), 그리고
  SimHub 판은 주소·폴더·sha256·크기·그림, MOZA 판은 `moza` 목록 항목의 slug·sha256. 항목 자신이 `default: true` 인
  판으로 그 안에 있어, 옛 플러그인은 칸을 무시하고 항목만 설치한다. `DashCatalog` 은 기본 판이 아닌 SimHub 판마다
  항목을 하나 더 만들어(slug `<카드 slug>@<id>`, 자기 폴더) `AllEntries` 에 넣는다 — 설치·상태·기록·정리는 예전 항목과
  똑같이 돈다. 카드는 `Entries` 그대로. 판 하나가 이상하면(폴더 겹침, 다른 호스트, 목록에 없는 MOZA, sha256 다름)
  그 판만 빼고, 기본 판이 없거나 남은 판이 하나면 판 없이 예전 카드로. 카드에는 '기기' 콤보가 생기고, 고른 적이
  없으면 설치된 판, 그것도 없으면 기본 판을 보인다. MOZA 판을 고르면 카드가 [MOZA 판 받기] 카드가 되고, 판으로 묶인
  MOZA 대시는 따로 카드를 만들지 않는다. 판마다 폴더가 달라 두 화면의 판을 나란히 설치할 수 있다.

아직 아닌 것: 삭제, 시작할 때 업데이트 알림.

**대시를 올릴 때 플러그인은 다시 내지 않는다.** 대시를 더하거나 고치면 사이트만 다시 배포하고, 깔린
플러그인은 다음에 목록을 받을 때 새 대시와 바뀐 해시를 본다. 플러그인을 다시 내야 하는 때는 대시가
플러그인의 새 속성을 쓸 때뿐이고, 그것도 아래 규칙으로 목록에 드러낸다.

- **필요한 최소 플러그인 버전(`min_plugin`).** 목록의 대시마다 `min_plugin`(숫자부 `x.y.z`)을 둘 수 있다.
  `Nightshift.*` 속성을 쓰지 않는 대시는 비워 둔다 (어떤 버전이든, 플러그인이 없어도 된다).
  - 값은 대시 소스(simrut `dashboards/<slug>/meta.json`)에 적고 사이트가 목록에 옮긴다. 대시 파일이
    `Nightshift.` 속성을 쓰는데 `min_plugin` 이 없으면 simrut 검사가 실패한다 — 사람이 빠뜨려도 드러나게.
  - 플러그인은 자기 버전의 숫자부(`0.21.0-lite` → `0.21.0`)와 비교한다. 낮으면 그 대시 옆에 "플러그인
    {min_plugin} 이상 필요"와 [플러그인 업데이트]를 보인다. 설치는 막지 않는다 — 대시는 플러그인 값이
    없어도 돌고 그 칸만 `-` 가 된다.
- **목록 형식은 넓히기만 한다.** 필드를 더할 수는 있어도 있던 필드의 이름·뜻을 바꾸거나 빼지 않는다.
  플러그인은 모르는 필드를 무시한다. 그래야 이미 깔린 오래된 플러그인도 새 목록을 읽는다.
  어쩔 수 없이 깨야 하면 새 파일(`catalog-v2.json`)로 내고, 옛 파일은 옛 플러그인을 위해 계속 만든다.

PC 에서 확인할 것:

- `DashTemplates` 경로 — 플러그인은 SimHub 폴더(플러그인 DLL 옆)의 `DashTemplates` 로 본다. 없으면 만들지
  않고 탭에 경로와 함께 알린다
- 파일로 넣은 대시가 더블클릭 임포트와 같게 보이는지 (`.djson.metadata`, 썸네일, 글꼴 `_SHFonts/`)
- 파일을 바꾼 뒤 SimHub 재시작 없이 새 버전이 뜨는지. 지금은 설치 뒤 "안 보이면 SimHub 을 다시 시작" 안내
- 대시를 열기만 해도 SimHub 이 `.djson` 을 다시 쓰는지 — 그러면 "고친 흔적"이 잘못 뜬다
- 업데이트 때 SimHub 이 쥔 파일(글꼴 등)이 바뀌면 실패하고 되돌리는지, 그 안내가 맞는지

### Update

확인 주소만 바꿨다: GitHub 릴리스 대신 simrut 사이트의 `/nightshift/releases` (아래 "배포"). 매니페스트
형식과 교체 방식은 그대로다. 매니페스트에서 DLL 목록을 읽게 바꾸는 일은 DLL 을 늘리거나 이름을 바꿀 일이
생길 때 한다.

## 설정 화면 모양

Nightshift 대시 시리즈(`nightshift-fsr2`·`nightshift-ipad`)와 같은 테마를 플러그인 화면에도 쓴다 — 사이트·대시·플러그인이
한 제품으로 보이게. 색 이름은 대시 생성기와 같다(`Theme.cs`).

- 검정 바탕(SimHub 테마와 상관없이), 섹션마다 오른쪽 위가 잘린 어두운 칸, 칸 위에 작은 회색 제목.
- 강조색은 라임 하나: 고른 탭의 밑줄(대시의 기어 밑줄), 주 버튼, 켜진 스위치, 연결됨, 업데이트 있음.
- 잘린 모서리의 삼각형은 그 칸에 알릴 것이 있을 때만 켠다 — 대시의 경고 모서리와 같은 뜻. 라임 업데이트, 호박색
  주의, 빨강 실패, 민트 재시작. 장식은 뜻이 있을 때만(대시 작업에서 정한 것).
- 상태 탭은 모듈마다 요약 칸 하나. 모듈이 늘면 칸도 는다.
- 콤보·슬라이더·글 칸·툴팁은 SimHub 테마에 맡긴다. 드랍다운 목록과 툴팁은 SimHub 쪽 배경 위에 그려져, 글자색을
  박으면 밝은 테마에서 안 보인다.

PC 에서 확인할 것(simhub/README.md "이번 단계에서 확인할 것" 11): Bahnschrift 가 나오는지, 직접 그린 버튼·스위치·탭
템플릿이 SimHub 안에서 그대로 보이는지, SimHub 컨트롤이 검정 바탕에서 읽히는지, MahApps 강조색 바꾸기가 먹는지.

## 배포 — simrut 이 입구

사람도 플러그인도 simrut 주소만 쓴다. 파일은 이 저장소의 GitHub 릴리스에 그대로 둔다. 릴리스마다 Defender
검사와 빌드 출처 증명이 붙고, 음성 팩(약 190 MB)은 Cloudflare Pages 의 파일당 25 MiB 한도를 넘는다. 사이트
워커(simrut `site/public/_worker.js`)가 GitHub 으로 넘긴다:

| 주소 (`https://simracing-utils.pages.dev`) | 넘기는 곳 |
| --- | --- |
| `/nightshift/download` | 최신 매니페스트의 플러그인 zip (못 읽으면 GitHub 최신 릴리스 화면) |
| `/nightshift/test` | 테스트 빌드(프리릴리스 `nightshift-test`)의 zip. 없으면 404 |
| `/nightshift/releases/…` | GitHub 릴리스의 같은 경로. 업데이터의 확인 주소 (`UpdateService.DefaultReleasesUrl`) |

- **기존 teamradio56 사용자**: 옛 업데이터는 GitHub `releases/latest` 를 본다. 파일이 계속 거기 있으니 첫
  Nightshift 릴리스를 그대로 받고, 그 뒤로는 새 업데이터가 사이트 주소를 본다.
- **순서**: 사이트 주소를 쓰는 버전을 게시하기 전에 simrut 의 워커가 main 에 들어가 배포돼 있어야 한다.
  release preflight 가 사이트에서 GitHub 의 latest 매니페스트가 그대로 나오는지 보고, 아니면 게시를 멈춘다.
- **테스트 빌드**: Actions → release → Run workflow 에서 `test_build` 를 켜거나 (아무 브랜치) `release-test/**`
  브랜치를 push 한다. 같은 관문을 지난 파일이 프리릴리스 `nightshift-test` 를 덮어쓴다. PC 에서는 사이트 메뉴의
  **테스트** 탭(`/test/`)에서 `/nightshift/test` 로 받는다 (git·로그인 불필요).
- **릴리스 때**: simrut 의 팀라디오 안내 페이지를 Nightshift 로 고치고 받기 버튼을 `/nightshift/download` 로.
- 도메인을 바꾸면 업데이터 주소가 바뀌는 것이라, 옛 도메인을 계속 살려 두거나 옛 주소를 쓰는 버전이 다
  사라질 때까지 넘김을 유지해야 한다.

## 이름

- **화면에 보이는 이름은 Nightshift.** 왼쪽 메뉴, 설정 화면, `PluginName`, 설명.
- **플러그인 클래스 이름은 `Nightshift` (정함, 반영함).** SimHub 속성의 앞머리가 클래스 이름이라
  예전 `TeamRadio56Plugin.LastRadio` 같은 속성이 이제 `Nightshift.…` 로 보인다.
  - 지금 속성: `Connected`, `InSession`, `Radio.LastCall` `Radio.LastCallAgeSec` `Radio.LastCallDropped`
    `Radio.HasDamage` `Radio.HasFuelIssue`, `Spotter.Left` `Spotter.Right` `Spotter.NearestAheadM`
    `Spotter.NearestBehindM`, `Race.GapAheadSec` `Race.GapBehindSec` `Race.Position` `Race.ClassPosition`,
    Data 모듈의 `Car.Class` `Fuel.Pct` `PitLimiter`.
    `EngineMode`(늘 `builtin`)는 뺐다. 옛 이름과의 대응은 `simhub/README.md` 의 오버레이 절.
  - 이름 안의 점이 SimHub 에서 그대로 되는지는 PC 에서 확인한다. 안 되면 `Nightshift.RadioLastCall` 처럼 붙인다.
    Data 모듈 속성(`Energy.Pct` …)도 같은 결과를 따른다.
  - 대가: `TeamRadio56Plugin.*` 를 쓰던 오버레이는 한 번 깨진다. SimHub 은 새 플러그인으로 보고 처음에 켤지
    다시 묻는다. README·INSTALL 에 적었고, 릴리스 노트에도 적는다. simrut 의 대시보드는 이 속성을 쓰지 않는다.
  - 사이트의 팀라디오 설치 안내(simrut `site/src/views/TeamRadio.astro`, "teamradio56 에 체크")는 이 버전이
    릴리스될 때 같이 고친다.
- **DLL 파일 이름은 `Nightshift.Core.dll`·`Nightshift.SimHub.dll` (정함, 반영함, 한 번에).** 프로젝트 폴더와
  네임스페이스는 `TeamRadio56.*` 그대로, csproj 의 AssemblyName 만 바꿨다.
  - 대가: 이미 깔린 버전(0.16~0.20.x)의 업데이터는 zip 에서 `TeamRadio56.Core.dll`·`TeamRadio56.SimHub.dll`
    두 이름만 꺼내므로 이 릴리스를 못 깐다 — "릴리스 파일 내용이 올바르지 않습니다"로 멈추고 기존 플러그인은 그대로.
    기존 사용자는 한 번 손으로 설치한다. 다운로드가 아직 수십 건이라 두 단계(먼저 DLL 목록을 매니페스트에서 읽는
    업데이터를 내고 그다음 이름 변경)를 밟지 않았다. README·INSTALL 에 적었고, 릴리스 노트에도 적는다.
  - 안전망: 옛 DLL 을 안 지우고 넣으면 두 플러그인(같은 타입 이름)이 같이 뜬다. Nightshift 가 시작할 때
    옛 이름 둘을 `.old` 로 비키고(`PluginSwap.RetireLegacy`) 재시작 배너를 띄운다. 다음 시작의 정리가 지운다.
  - 매니페스트 이름(`teamradio56-release.txt`)과 zip 이름(`teamradio56-plugin-x.y.z.zip`)은 그대로 —
    옛 업데이터가 이 둘로 새 버전을 알아보고, 위 오류로 손 설치가 필요하다는 것을 사용자가 알게 된다.
- **0.27부터 DLL 하나 — `Nightshift.SimHub.dll` (정함).** Core 소스를 같이 컴파일한다. 0.21~0.26 업데이터는 zip 에
  두 DLL 이 다 있어야 하므로 업데이터용 zip(`teamradio56-plugin-x.y.z.zip`)에는 빈 `Nightshift.Core.dll` 을 남기고,
  사람은 DLL 하나짜리 `Nightshift-plugin-x.y.z.zip`(매니페스트 `setup_asset`)을 받는다. 자세한 것은 `simhub/README.md`.
- **로그, 뮤텍스, 음성 팩 표식은 그대로 둔다** (`teamradio56.log`, `Local\teamradio56-plugin`,
  `teamradio56_audio_pack.txt`). 설정 파일은 0.32 에서 `nightshift.settings.txt` 로 바꿨다 — 플러그인이 처음 뜰 때
  옛 `teamradio56.settings.txt` 를 새 이름으로 옮기므로 기존 설정은 이어진다(Wook 요청, 12-23).
- **저장소 이름**(nightshift 로 바꿀지)은 미정. GitHub 은 옛 주소를 새 주소로 넘겨 주므로 사이트 워커의
  GitHub 주소와 이미 게시된 버전의 업데이터(GitHub 주소를 본다)는 그대로 동작한다. 다만 옛 이름으로 새 저장소를
  만들면 그 넘김이 끊긴다. 바꾸면 워커의 `NS_RELEASES` 와 `UpdateService.GitHubReleasesUrl` 도 고친다.

## 순서

1. **이름과 틀.** `Nightshift` 클래스와 메뉴, 설정 탭 틀, 모듈 스위치. 무전 동작은 그대로.
   — 코드에 들어갔다. 새 설치는 팀라디오 꺼짐, 켤 때 음성 팩을 받을지 묻기까지. 설정 화면은 대시 시리즈 테마로
   다시 그렸다(위 "설정 화면 모양"). 버전은 아직 올리지 않았고, PC 확인(화면 모양, 점 든 속성 이름, 다시 켜기 창,
   스위치, 새 설치 흐름)이 남았다.
2. **Data 모듈.** 위 첫 후보와 리플레이 테스트. 그다음 Nightshift iPad 를 이 속성으로 옮겨 바인딩을 줄인다.
   — 지난 틱을 기억하지 않는 값 셋(`Car.Class` `Fuel.Pct` `PitLimiter`)이 들어갔다. 다음은 SimHub GameData·
   GameRawData 를 Core 로 넘기는 길(가상 에너지, 다른 게임), 그다음 랩마다 재는 값(`Energy.PerLap` …).
3. **Dashboards 모듈.** 사이트의 `catalog.json` 과 대시 탭. SimHub 용 Nightshift 휠 대시가 생기면 같이.
   — 목록·설치·업데이트·고친 대시 묻기가 들어갔다. MOZA 판 받기도 들어갔다: 지금은 Nightshift FSR2 가 Nightshift
   탭에 받기 카드로 나오고, SimHub 휠 판(Nightshift Wheel)이 갤러리에 오르며 짝을 적으면 그 카드로 합쳐진다.
   PC 확인(위)이 남았고, 삭제·해상도별 판은 아직.
4. **저장소 정리.** 파이썬 레퍼런스 앱과 음성 팩 도구를 `radio/` 아래로, `Logic/` 을 `Radio/` 로,
   README 첫 화면을 Nightshift 로. 경로를 쓰는 CI·도구(`verify/`, `tools/gen_*`, 워크플로)를 같이 고친다.
5. (필요할 때) 매니페스트의 DLL 목록을 읽는 업데이터.

## 정할 것

- 저장소 이름을 바꿀지, 바꾼다면 언제
- Data 속성 이름 (위 표는 안)
