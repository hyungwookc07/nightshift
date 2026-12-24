using System;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Media;
using GameReaderCommon;
using SimHub.Plugins;
// SimHub의 GameReaderCommon에 동명 타입이 있어 이름이 충돌한다
// (예: SharedMemoryReader). 네임스페이스를 통째로 여는 대신 쓰는 타입만
// 별칭으로 고정해 충돌 가능성을 원천 차단한다.
using PluginSettings = TeamRadio56.Core.Config.PluginSettings;
using SettingsStore = TeamRadio56.Core.Config.SettingsStore;
using FileLog = TeamRadio56.Core.Diagnostics.FileLog;
using Rf2SharedMemoryReader = TeamRadio56.Core.Telemetry.Rf2SharedMemoryReader;
using LmuNativeLayout = TeamRadio56.Core.Telemetry.LmuNativeLayout;
using TelemetrySource = TeamRadio56.Core.Telemetry.TelemetrySource;
using TelemetrySourceKind = TeamRadio56.Core.Telemetry.TelemetrySourceKind;
using Snapshot = TeamRadio56.Core.Telemetry.Snapshot;
using SnapshotRecorder = TeamRadio56.Core.Telemetry.SnapshotRecorder;
using RF2Sizes = TeamRadio56.Core.Telemetry.RF2Sizes;
using CrewChiefEngine = TeamRadio56.Core.Logic.CrewChiefEngine;
using RadioAsk = TeamRadio56.Core.Logic.RadioAsk;
using SnapshotBuilder = TeamRadio56.Core.Telemetry.SnapshotBuilder;
using EngineSettings = TeamRadio56.Core.Logic.EngineSettings;
using VoiceWorker = TeamRadio56.Core.Logic.VoiceWorker;
using VoiceCache = TeamRadio56.Core.Logic.VoiceCache;
using VoicePolicy = TeamRadio56.Core.Logic.VoicePolicy;
using VoiceRoute = TeamRadio56.Core.Logic.VoiceRoute;
using PregenSentences = TeamRadio56.Core.Logic.PregenSentences;
using PhraseLines = TeamRadio56.Core.Logic.PhraseLines;
using RadioVoice = TeamRadio56.Core.Logic.RadioVoice;
using RadioVoiceInfo = TeamRadio56.Core.Logic.RadioVoiceInfo;
using RadioVoices = TeamRadio56.Core.Logic.RadioVoices;
using Messages = TeamRadio56.Core.Logic.Messages;
using RecentCall = TeamRadio56.Core.Logic.RecentCall;
using SpeakResult = TeamRadio56.Core.Logic.SpeakResult;
using DashData = TeamRadio56.Core.Data.DashData;
using OverlayState = TeamRadio56.Core.Logic.OverlayState;
using AudioPack = TeamRadio56.Core.Update.AudioPack;
using HttpDownloader = TeamRadio56.Core.Update.HttpDownloader;
using UpdateController = TeamRadio56.Core.Update.UpdateController;
using UpdateService = TeamRadio56.Core.Update.UpdateService;
using UpdateState = TeamRadio56.Core.Update.UpdateState;
using DashCatalog = TeamRadio56.Core.Dashboards.DashCatalog;
using DashController = TeamRadio56.Core.Dashboards.DashController;
using DashRecords = TeamRadio56.Core.Dashboards.DashRecords;
using TouchServer = TeamRadio56.Core.Touchpad.TouchServer;
using TouchBand = TeamRadio56.Core.Touchpad.TouchBand;

namespace TeamRadio56.SimHub
{
    /// <summary>
    /// Nightshift SimHub 플러그인 — Nightshift 대시보드 시리즈의 플러그인. 지금은 팀라디오
    /// (예전 teamradio56 플러그인) 모듈이 들어 있고, 대시보드용 데이터·대시 설치는 다음 단계
    /// (docs/NIGHTSHIFT.md). 클래스 이름이 SimHub 속성의 앞머리라 속성은 "Nightshift.이름"으로 보인다.
    /// DLL·설정 파일·로그·뮤텍스 이름은 예전 그대로 둔다 — 깔린 업데이터가 DLL 파일만 바꾼다.
    ///
    /// SimHub은 호스팅(자동 실행 / 설정 UI / 배포)을 맡고, 텔레메트리는
    /// 공유 메모리에서 직접 읽는다 — LMU 전용 필드(덴트 존/충격 크기/
    /// pathLateral/횡속도/블루플래그/섹터 플래그)가 SimHub 정규화 계층에
    /// 없기 때문. 그래서 포팅해도 기능 손실이 없다.
    ///
    /// 공유 메모리 원천은 TelemetrySource가 고른다: iRacing SDK 메모리가 값을 내면 그것, 아니면
    /// LMU 1.2+ 내장 메모리(LMU_Data, DLL 불필요), 그것도 없으면 rF2 Shared Memory Map Plugin(DLL)
    /// 버퍼 — LMU 쪽은 예전 그대로.
    ///
    /// 무전은 항상 C# 내장 엔진(Core) + 영어 + kokoro 음성 팩 한 목소리로 나간다.
    /// 음성 팩이 없으면 소리 없이 자막·최근 무전에만 — 다른 목소리로 대신 읽지 않는다.
    /// (파이썬 엔진·온라인 TTS·Windows 음성·한국어 무전은 파이썬 단독 앱에만 있다.)
    /// </summary>
    [PluginDescription("Nightshift 대시보드 시리즈의 SimHub 플러그인 — LMU·iRacing 레이스 엔지니어 무전(팀라디오)")]
    [PluginAuthor("Nightshift")]
    [PluginName("Nightshift")]
    public class Nightshift : IPlugin, IDataPlugin, IWPFSettingsV2
    {
        public const string Version = "0.38.0-lite";

        /// <summary>
        /// 플러그인이 무전 엔진을 실제로 돌리는 동안만 쥐는 이름 있는 뮤텍스.
        /// 독립 실행 파이썬 앱(launch_with_lmu.bat 등)이 이걸 보고 물러나 무전이
        /// 두 번 나가지 않는다 — procguard.py의 PLUGIN_MUTEX와 반드시 같은 이름.
        /// 엔진이 안 돌 때도 쥐면 독립 앱까지 물러나 아무도 말하지 않는다.
        /// </summary>
        public const string PluginMutexName = "Local\\teamradio56-plugin";

        private System.Threading.Mutex _pluginMutex;
        private bool _ending;

        private const double PollHz = 5.0;

        // 텔레메트리 원천 — iRacing, LMU 내장 메모리, rF2 DLL 버퍼 순 (원천이 바뀔 때마다 로그)
        private readonly TelemetrySource _reader = TelemetrySource.CreateDefault(FileLog.Info, FileLog.Warn);

        private CrewChiefEngine _chief;
        private VoiceWorker _voice;
        private RadioVoice _radio;
        private AudioSink _player;
        // 지금 엔진이 쓰는 음성 팩 — InitBuiltin에서만 바뀐다 (설정 화면 표시용)
        private volatile string _packState = VoicePolicy.PackNone;
        private volatile string _installedPack;
        private volatile int _voiceMissing = -1;
        // [테스트 발화] 결과 — 설정 화면 표시용
        private volatile string _testResult;
        // 설치 직후 엔진을 다시 띄워 반영한 음성 팩 (같은 설치로 두 번 재시작하지 않게)
        private string _appliedAudioPack;
        private readonly object _appliedGate = new object();
        // 오버레이 프로퍼티용 실시간 상태 — 공유 메모리에서 직접
        private readonly OverlayState _overlay = new OverlayState();
        // Data 모듈 — 대시용 계산 값, 공유 메모리에서 직접 (팀라디오와 무관)
        private readonly DashData _data = new DashData();
        private DateTime _nextPoll = DateTime.MinValue;
        private bool _wasConnected;
        private bool _layoutOk;
        private string _loggedGameName;

        public PluginManager PluginManager { get; set; }

        // 시작 직후엔 SimHub·엔진 기동과 겹치지 않게 잠깐 미뤘다가 확인
        private static readonly TimeSpan StartupCheckDelay = TimeSpan.FromSeconds(15);
        private UpdateController _updater;

        /// <summary>업데이트 확인·설치 (설정 화면이 쓴다). 초기화 실패 시 null.</summary>
        public UpdateController Updater { get { return _updater; } }

        private DashController _dashboards;
        /// <summary>Dashboards 모듈 — 대시보드 탭이 쓴다. 플러그인 폴더를 모르면 null.</summary>
        public DashController Dashboards { get { return _dashboards; } }

        /// <summary>설정 — SimHub 좌측 메뉴에서 편집, DLL 옆 파일에 저장.</summary>
        public PluginSettings Settings { get; private set; }

        public bool IsConnected
        {
            get { return _reader.Connected; }
        }

        /// <summary>지금 쓰는 텔레메트리 원천 (설정 화면 상태 표시용).</summary>
        public TelemetrySourceKind TelemetrySourceActive
        {
            get { return _reader.Active; }
        }

        /// <summary>내장 메모리 + rF2 Extended 보충(피트 제한속도·페널티 메시지) 중인가.</summary>
        public bool TelemetryGapFill
        {
            get { return _reader.GapFill; }
        }

        /// <summary>LMU_Data는 있는데 아직 쓸 수 없음 (메뉴·로딩·일시정지).</summary>
        public bool NativeIdle
        {
            get { return _reader.NativeIdle; }
        }

        /// <summary>내장 메모리를 형식 문제(값 검증 실패·크기·구조)로 쓰지 않는 중인가.</summary>
        public bool NativeRejected
        {
            get { return _reader.NativeRejected; }
        }

        /// <summary>설정 화면 데이터 원천 줄의 Loc 키들 (TelemetrySource.StatusLineKeys).</summary>
        public string[] TelemetryStatusKeys(out bool warn)
        {
            return _reader.StatusLineKeys(out warn);
        }

        /// <summary>독립 실행 앱이 물러나도록 '플러그인 무전 중' 뮤텍스를 쥐거나 놓는다.</summary>
        private void ClaimVoice(bool active)
        {
            try
            {
                if (active && _pluginMutex == null)
                {
                    _pluginMutex = new System.Threading.Mutex(false, PluginMutexName);
                }
                else if (!active && _pluginMutex != null)
                {
                    _pluginMutex.Dispose();
                    _pluginMutex = null;
                }
            }
            catch (Exception ex)
            {
                FileLog.Error("플러그인 무전 뮤텍스 처리 실패 (독립 앱 감지 불가)", ex);
            }
        }

        /// <summary>
        /// 설정을 바꾼 뒤 엔진에 반영 (재시작) — [엔진 재시작] 버튼, 음성 팩 설치 직후.
        /// 이전 엔진을 내리고 같은 설정으로 다시 올린다 (음성 팩 상태도 다시 확인).
        /// </summary>
        private readonly object _restartGate = new object();

        public void RestartEngine()
        {
            // 설정 화면·업데이터가 백그라운드 스레드에서 부른다 — 겹쳐 부르면 순서대로
            lock (_restartGate)
            {
                if (_ending)
                    return;              // SimHub 종료 중 — 새 엔진을 띄우지 않는다
                SaveSettings();
                ShutdownBuiltin();
                ClaimVoice(false);
                if (RadioOn)
                    InitBuiltin();
                // 재시작을 "새 연결"로 오인하지 않게
                _wasConnected = _reader.Connected;
            }
            RecheckForVoice();
        }

        /// <summary>
        /// 무전 목소리를 바꿔 엔진을 다시 띄웠으면 그 목소리의 음성 팩으로 업데이트를 다시 확인한다 —
        /// [음성 팩 업데이트]가 새 목소리 팩을 가리키게 (자동 확인을 끈 사용자는 [업데이트 확인]으로).
        /// </summary>
        private void RecheckForVoice()
        {
            UpdateController u = _updater;
            PluginSettings s = Settings;
            if (u == null || s == null || !s.CheckUpdates)
                return;
            UpdateState st = u.State;
            string voice = CurrentVoice().Id;
            if (st.Busy || (st.Check != null && st.Check.Latest.Voice == voice))
                return;
            FileLog.Info("무전 목소리 {0} — 그 목소리의 음성 팩으로 업데이트를 다시 확인합니다", voice);
            u.StartCheck();
        }

        /// <summary>설정의 무전 목소리 (모르는 값이면 영어 기본).</summary>
        public RadioVoiceInfo CurrentVoice()
        {
            PluginSettings s = Settings;
            return RadioVoices.Get(s != null ? s.RadioVoice : null);
        }

        /// <summary>팀라디오 모듈이 켜져 있나 (설정 RadioEnabled).</summary>
        private bool RadioOn
        {
            get { PluginSettings s = Settings; return s == null || s.RadioEnabled; }
        }

        /// <summary>
        /// 팀라디오 모듈 켜기/끄기 — 설정 화면이 백그라운드 스레드에서 부른다 (엔진을 내릴 때
        /// 보이스 워커 정지를 기다린다). 끄면 엔진·음성 워커·뮤텍스를 모두 내려 CPU도 소리도 쓰지 않는다.
        /// 오버레이의 스포터·순위 속성은 엔진과 따로 공유 메모리에서 계산하므로 그대로 나온다.
        /// </summary>
        public void SetRadioEnabled(bool on)
        {
            lock (_restartGate)
            {
                PluginSettings settings = Settings;
                if (_ending || settings == null)
                    return;
                settings.RadioEnabled = on;
                SaveSettings();
                if (on)
                {
                    if (_chief != null)
                        return;
                    InitBuiltin();
                    _wasConnected = _reader.Connected;
                    FileLog.Info("팀라디오 켜짐");
                }
                else
                {
                    ShutdownBuiltin();
                    ClaimVoice(false);
                    FileLog.Info("팀라디오 꺼짐 — 무전 엔진을 내렸습니다");
                }
            }
        }

        /// <summary>
        /// 내장 엔진 정리 — 순서가 중요하다: 새 이벤트 차단 → 재생 중인 소리
        /// 끊기 → 워커가 실제로 멈출 때까지 대기 → 싱크 해제. 순서가 어긋나면
        /// 이전 엔진의 마지막 문장이 새 엔진의 브리핑과 겹친다.
        /// </summary>
        private void ShutdownBuiltin()
        {
            VoiceWorker voice = _voice;
            RadioVoice radio = _radio;
            AudioSink player = _player;
            _chief = null;
            _voice = null;
            _radio = null;
            _player = null;
            _engineInputs = null;
            if (radio != null)
                radio.Stop();
            if (voice != null)
                voice.Dispose();
            if (player != null)
                player.Dispose();
        }

        /// <summary>설정 화면에 보여줄 한 줄 상태.</summary>
        public string StatusText { get; private set; }

        /// <summary>음성 팩(오디오 캐시) 진단 — 설정 화면 엔진 섹션에 표시.</summary>
        public string BuiltinCacheDir { get; private set; }

        /// <summary>지금 엔진의 무전 목소리 (RadioVoices ID) — 엔진을 만들 때 정해진다.</summary>
        public string EngineVoiceId { get; private set; }
        public int BuiltinCacheCount { get; private set; }

        // 지금 엔진이 시작할 때 읽은 설정의 지문 (InitBuiltin) — 엔진이 없으면 null
        private volatile string _engineInputs;

        /// <summary>
        /// 엔진이 시작할 때 읽은 뒤로 바뀐 설정이 있나 — [엔진 재시작]을 눌러야 반영된다
        /// (설정 화면이 버튼 옆에 안내한다). 매 틱 다시 읽는 음성 출력만 바꿨으면 false.
        /// 바꿨다가 원래 값으로 되돌려도 false.
        /// </summary>
        public bool EngineSettingsPending
        {
            get
            {
                string applied = _engineInputs;
                PluginSettings settings = Settings;
                return applied != null && settings != null
                    && !string.Equals(applied, EngineInputs(settings), StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// InitBuiltin이 엔진을 만들 때 한 번만 읽는 설정의 지문 (음성 팩 폴더는 그 안의 CreateRadio →
        /// ResolveCacheDir가 읽는다). 음성 출력(VoiceEnabled)은 매 틱 다시 읽어 넣지 않는다.
        /// InitBuiltin이 읽는 설정을 늘리면 여기에도 넣는다 — 빠지면 그 설정을 바꿔도 안내가 안 뜬다
        /// (build-check가 검사). 슬라이더가 같은 칸으로 돌아오면(0.2 간격의 4.6000000000000005 등)
        /// 같은 값으로 보게 소수는 셋째 자리까지.
        /// </summary>
        private static string EngineInputs(PluginSettings s)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.###}|{1}|{2:0.###}|{3:0.###}|{4}|{5}|{6}|{7}|{8}|{9}|{10}",
                s.CooldownScale, s.RequireRealtime, s.AlongsideMeters, s.StartSpotterSeconds,
                s.SideInvert, s.TrafficRaceOnly, s.LapTimeEveryLap, s.StatusEveryLaps,
                s.AudioCacheDir ?? "", s.SpotterCalls, RadioVoices.Get(s.RadioVoice).Id);
        }

        // -- IWPFSettingsV2 --------------------------------------------------

        public string LeftMenuTitle { get { return "Nightshift"; } }

        public ImageSource PictureIcon { get { return PluginIcon.Get(); } }

        public Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            return new SettingsControl(this);
        }

        // -- IPlugin ---------------------------------------------------------

        public void Init(PluginManager pluginManager)
        {
            FileLog.Banner(Version);
            // 예전 버전의 키(EngineMode=python, EdgeVoice …)는 무시된다 — 항상 내장 엔진
            Settings = SettingsStore.Load();
            CleanupUpdateLeftovers();
            // 엔진 초기화보다 먼저 — 이후 단계가 실패해도 설정 화면에서 업데이트는 할 수 있게
            InitUpdater();
            InitDashboards();

            string layoutError = Rf2SharedMemoryReader.VerifyLayout();
            _layoutOk = layoutError == null;
            if (_layoutOk)
            {
                FileLog.Info("구조체 레이아웃 검증 통과 (Telemetry {0}B / Scoring {1}B / Extended {2}B)",
                    RF2Sizes.rF2Telemetry, RF2Sizes.rF2Scoring, RF2Sizes.rF2Extended);
            }
            else
            {
                FileLog.Warn("구조체 레이아웃 불일치! 텔레메트리 읽기를 중단한다 — " + layoutError);
            }
            // LMU 내장 메모리(LMU_Data) 상수 자체 검사 — 어긋나면 내장 경로만 끄고 rF2 DLL 경로는 그대로
            string nativeError = LmuNativeLayout.Verify();
            if (nativeError == null)
            {
                FileLog.Info("LMU 내장 공유 메모리 레이아웃 검증 통과 ({0} {1}B, 최대 {2}대)",
                    LmuNativeLayout.MappingName, LmuNativeLayout.TotalSize, LmuNativeLayout.MaxVehicles);
            }
            else
            {
                _reader.NativeEnabled = false;
                FileLog.Warn("LMU 내장 공유 메모리 레이아웃 불일치 — 내장 경로를 끄고 rF2 DLL만 씁니다: "
                             + nativeError);
            }

            StatusText = "대기 중";
            AttachOverlayProperties();
            AddRadioActions();
            _touch.Config = Settings != null ? Settings.TouchpadConfig : null;
            _touch.ConfigChanged += json => { _touchConfig = json; _touchConfigDirty = true; };
            _touch.Pairing.Devices = Settings != null ? Settings.TouchpadDevices : null;
            _touch.Pairing.DevicesChanged += list => { _touchDevices = list; _touchDevicesDirty = true; };
            _touch.DashList = InstalledDashes;
            _touch.DashProxyPort = 8888;   // SimHub 웹 대시 — 같은 출처로 중계해 페이지가 위 메뉴를 숨긴다
            _touch.DashSize = InstalledDashSize;
            _touch.Volume = new WinVolume();
            ApplyTouchpad();

            lock (_restartGate)
            {
                if (RadioOn)
                    InitBuiltin();
                else
                    FileLog.Info("팀라디오 꺼짐 — 무전 엔진을 띄우지 않습니다");
            }
            FileLog.Info("초기화 완료. 로그: {0} / 설정: {1}", FileLog.Path, SettingsStore.Path);
        }

        /// <summary>
        /// 이번 시작에 .old로 비켜 둔 예전 이름의 DLL(TeamRadio56.*.dll) 개수. 0보다 크면 이번 SimHub
        /// 실행에는 옛 플러그인도 떠 있다 — 설정 화면 맨 위에 다시 시작하라는 안내를 띄운다.
        /// </summary>
        public static int LegacyDllsRetired { get; private set; }

        /// <summary>플러그인 DLL이 있는 폴더 (SimHub 설치 폴더). 알 수 없으면 null.</summary>
        public static string PluginDirectory()
        {
            try
            {
                string location = typeof(Nightshift).Assembly.Location;
                return string.IsNullOrEmpty(location)
                    ? null : System.IO.Path.GetDirectoryName(location);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>지난 업데이트가 남긴 .old DLL·작업 폴더 정리 — 실패는 무시 (다음 시작에 다시).</summary>
        private static void CleanupUpdateLeftovers()
        {
            try
            {
                string dir = PluginDirectory();
                if (dir != null)
                {
                    int removed = UpdateService.CleanupOnStartup(dir);
                    if (removed > 0)
                        FileLog.Info("이전 업데이트의 .old DLL {0}개 정리", removed);
                    if (UpdateService.RetireMergedDll(dir))
                        FileLog.Info("이제 쓰지 않는 Nightshift.Core.dll 정리 (Nightshift.SimHub.dll 하나로 합침)");
                    // teamradio56 시절 이름(TeamRadio56.*.dll)이 남아 있으면 옛 플러그인이 같이 뜬다 — 비켜 둔다
                    int retired = UpdateService.RetireLegacyDlls(dir, typeof(Nightshift).Assembly.Location);
                    if (retired > 0)
                    {
                        LegacyDllsRetired = retired;
                        FileLog.Warn("예전 이름의 DLL(TeamRadio56.*.dll) " + retired + "개를 .old로 비켰습니다 — "
                                     + "SimHub을 다시 시작하면 Nightshift만 뜹니다");
                    }
                }
                string temp = UpdateController.TempWorkDir();
                if (System.IO.Directory.Exists(temp))
                    System.IO.Directory.Delete(temp, true);
            }
            catch (Exception ex)
            {
                FileLog.Warn("업데이트 잔여 파일 정리 실패 (무시): " + ex.Message);
            }
        }

        /// <summary>
        /// 대시보드 모듈 — SimHub 폴더의 DashTemplates 에 사이트의 SimHub 대시를 설치·업데이트한다. 시작할 때는
        /// 아무것도 받지 않는다: 대시보드 탭을 처음 열 때 목록을 받는다.
        /// </summary>
        private void InitDashboards()
        {
            try
            {
                string dir = PluginDirectory();
                if (dir == null)
                {
                    FileLog.Warn("플러그인 폴더를 알 수 없어 대시보드 기능을 끕니다");
                    return;
                }
                _dashboards = new DashController(
                    System.IO.Path.Combine(dir, "DashTemplates"),
                    System.IO.Path.Combine(dir, DashRecords.FileName),
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nightshift-dashboards"),
                    new HttpDownloader { UserAgent = "nightshift/" + Version },
                    new Uri(DashCatalog.DefaultUrl),
                    Version);
            }
            catch (Exception ex)
            {
                _dashboards = null;
                FileLog.Error("대시보드 기능 초기화 실패 (플러그인은 그대로 동작)", ex);
            }
        }

        private void InitUpdater()
        {
            try
            {
                string dir = PluginDirectory();
                if (dir == null)
                {
                    FileLog.Warn("플러그인 폴더를 알 수 없어 업데이트 기능을 끕니다");
                    return;
                }
                var service = new UpdateService(new HttpDownloader { UserAgent = "nightshift/" + Version });
                _updater = new UpdateController(service, Version, dir, UpdateCacheDir,
                                                () => CurrentVoice().Id);
                _updater.CheckAttempted += at =>
                {
                    PluginSettings s = Settings;
                    if (s == null)
                        return;
                    s.LastUpdateCheck = UpdateService.FormatCheckTime(at);
                    SaveSettings();
                };
                _updater.Changed += OnUpdaterChanged;
                // 음성 팩이 없으면 [음성 팩 업데이트]가 확인 결과를 기다리지 않게 하루 주기와 무관하게 확인
                // — 팀라디오가 꺼져 있으면 음성 팩은 필요 없다 (켤 때 설정 화면이 확인부터 한다)
                string cacheDir = UpdateCacheDir();
                bool packMissing = RadioOn && !VoicePolicy.PackUsable(
                    VoicePolicy.KokoroPackState(cacheDir, new VoiceCache(cacheDir, CurrentVoice().KeyVoice)));
                bool due = UpdateService.IsCheckDue(Settings.LastUpdateCheck, DateTime.UtcNow);
                if (Settings.CheckUpdates && (due || packMissing))
                {
                    if (packMissing && !due)
                        FileLog.Info("음성 팩이 없어 시작 시 업데이트를 확인합니다 ([음성 팩 업데이트] 준비)");
                    _updater.StartCheck(StartupCheckDelay);
                }
            }
            catch (Exception ex)
            {
                _updater = null;
                FileLog.Error("업데이트 기능 초기화 실패 (플러그인은 그대로 동작)", ex);
            }
        }

        /// <summary>
        /// 음성 팩 설치가 끝나면 엔진을 다시 띄워 바로 반영한다 — 새 팩 상태를 다시 확인해
        /// 무음 세션이 말하기 시작하고, 설정 화면의 '음성 팩 없음' 안내도 사라진다.
        /// 업데이트 작업 스레드에서 불리므로 재시작은 스레드 풀로 넘긴다.
        /// </summary>
        private void OnUpdaterChanged()
        {
            UpdateController u = _updater;
            UpdateState st = u != null ? u.State : null;
            if (st == null || st.Busy || st.AudioInstalledPack == null)
                return;
            lock (_appliedGate)
            {
                if (st.AudioInstalledPack == _appliedAudioPack)
                    return;
                _appliedAudioPack = st.AudioInstalledPack;
            }
            FileLog.Info("음성 팩 {0} 설치 완료 — 엔진을 다시 시작해 바로 적용", st.AudioInstalledPack);
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    RestartEngine();
                }
                catch (Exception ex)
                {
                    FileLog.Error("음성 팩 적용(엔진 재시작) 실패 — [엔진 재시작]을 눌러 주세요", ex);
                }
            });
        }

        /// <summary>음성 팩 설치 대상 — 엔진이 다음 시작 때 쓸 캐시 폴더와 같은 규칙.</summary>
        public string UpdateCacheDir()
        {
            return ResolveCacheDir(false);
        }

        /// <summary>
        /// 음성 팩(오디오 캐시) 폴더 결정 — 엔진과 업데이터가 같은 함수를 써야 업데이터가
        /// 엔진이 찾는 곳에 설치한다. 영어 팩: 명시 설정이 최우선, 비어 있거나 없으면 자동 탐색,
        /// 그래도 없으면 DLL 옆 audio_cache ([음성 팩 업데이트]가 만든다). 한국어 목소리 팩은
        /// 영어 팩 자리 옆에 목소리 꼬리를 붙인 폴더 (명시 설정 + "_ko_m1", 아니면 DLL 옆
        /// audio_cache_ko_m1) — 목소리를 바꿔도 받아 둔 다른 목소리 팩은 그대로 남는다.
        /// </summary>
        private string ResolveCacheDir(bool forEngine)
        {
            RadioVoiceInfo voice = CurrentVoice();
            if (voice.FolderSuffix.Length > 0)
                return VoiceCacheDir(voice);
            PluginSettings settings = Settings;
            if (settings != null && !string.IsNullOrEmpty(settings.AudioCacheDir))
            {
                if (System.IO.Directory.Exists(settings.AudioCacheDir))
                    return settings.AudioCacheDir;
                if (forEngine)
                    FileLog.Warn("설정된 오디오 캐시 폴더가 없습니다: "
                                 + settings.AudioCacheDir + " — 자동 탐색으로 폴백");
            }
            string found = AudioSink.FindCacheDir();
            if (found != null)
                return found;
            string dllDir = PluginDirectory();
            return dllDir != null ? System.IO.Path.Combine(dllDir, "audio_cache") : null;
        }

        /// <summary>영어가 아닌 목소리의 팩 폴더 — 명시 설정 폴더 옆, 아니면 DLL 옆 audio_cache + 꼬리.</summary>
        private string VoiceCacheDir(RadioVoiceInfo voice)
        {
            PluginSettings settings = Settings;
            string baseDir = settings != null && !string.IsNullOrEmpty(settings.AudioCacheDir)
                ? settings.AudioCacheDir.TrimEnd('\\', '/')
                : null;
            if (string.IsNullOrEmpty(baseDir))
            {
                string dllDir = PluginDirectory();
                if (dllDir == null)
                    return null;
                baseDir = System.IO.Path.Combine(dllDir, "audio_cache");
            }
            return baseDir + voice.FolderSuffix;
        }

        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            _pm = pluginManager;
            if (!_layoutOk)
                return;

            // SimHub이 이 게임을 뭐라고 부르는지 한 번만 기록 (다음 단계 참고용)
            if (_loggedGameName == null)
            {
                try
                {
                    string name = data != null ? data.GameName : null;
                    if (!string.IsNullOrEmpty(name))
                    {
                        _loggedGameName = name;
                        FileLog.Info("SimHub 게임 이름: '" + name + "'");
                    }
                }
                catch (Exception)
                {
                    _loggedGameName = "(확인 불가)";
                }
            }

            // SimHub은 60Hz+로 호출한다 — 우리 로직은 5Hz면 충분
            DateTime now = DateTime.UtcNow;
            // 버튼박스 상태 띠(회전수 등)는 20Hz — 보는 기기가 있을 때만 읽는다
            if (now >= _nextBand && _touch.Running && _touch.ClientCount > 0)
            {
                _nextBand = now.AddMilliseconds(50);
                try
                {
                    _touch.SetBand(TouchBandNow());
                }
                catch (Exception)
                {
                    // 띠는 장식 — 못 읽어도 다른 일은 계속
                }
            }
            if (now < _nextPoll)
            {
                // 좌우 신호만 20Hz — 옆에 붙은 차를 최대 0.2초 먼저 부른다
                if (now >= _nextSides)
                {
                    _nextSides = now.AddMilliseconds(50);
                    TickSides();
                }
                return;
            }
            _nextPoll = now.AddSeconds(1.0 / PollHz);

            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                FileLog.Error("틱 처리 실패", ex);
            }
        }

        /// <summary>내장(C#) 엔진 초기화 — 분석기 9종 + 보이스 워커 + kokoro 음성 팩.</summary>
        private void InitBuiltin()
        {
            // 이 엔진이 읽는 설정 — 설정 화면의 "설정이 바뀌었습니다" 안내 기준 (EngineSettingsPending)
            _engineInputs = EngineInputs(Settings);
            // 무전 언어는 목소리가 정한다 — 분석기·멘트 풀(PhrasePool)을 만들기 전에
            RadioVoiceInfo voice = CurrentVoice();
            Messages.SetLanguage(voice.Lang);
            EngineVoiceId = voice.Id;
            var cfg = new EngineSettings
            {
                CooldownScale = Settings.CooldownScale,
                RequireRealtime = Settings.RequireRealtime,
            };
            cfg.Traffic.AlongsideM = Settings.AlongsideMeters;
            cfg.Traffic.StartSpotterSec = Settings.StartSpotterSeconds;
            cfg.Traffic.SideInvert = Settings.SideInvert;
            cfg.Traffic.RaceOnly = Settings.TrafficRaceOnly;
            cfg.Traffic.SpotterEnabled = Settings.SpotterCalls;

            var chief = new CrewChiefEngine(cfg,
                Settings.LapTimeEveryLap, Settings.StatusEveryLaps);

            string packState;
            AudioSink player;
            _radio = CreateRadio(out player, out packState);
            _player = player;
            _packState = packState;
            _voiceMissing = -1;
            _voice = new VoiceWorker(chief.Bus, _radio);
            _voice.Enabled = Settings.VoiceEnabled;
            _voice.Chirp = Settings.RadioChirp;
            _voice.Start();
            ClaimVoice(true);
            _chief = chief;

            VoiceCache cache = _radio.Route.Cache;
            string cacheDir = cache.CacheDir;
            int cacheFiles = 0, segFiles = 0;
            bool exists = cacheDir != null && System.IO.Directory.Exists(cacheDir);
            string installed = null;
            if (exists)
            {
                try
                {
                    cacheFiles = System.IO.Directory
                        .GetFiles(cacheDir, "*_rfx*.wav").Length;
                    segFiles = System.IO.Directory
                        .GetFiles(cacheDir, "*" + VoiceCache.SegSuffix).Length;
                    installed = AudioPack.Installed(cacheDir);
                }
                catch (Exception) { }
            }
            _installedPack = installed;
            BuiltinCacheDir = cacheDir;
            BuiltinCacheCount = cacheFiles;
            FileLog.Info("내장(C#) 엔진 — 분석기 9종, 무전 목소리 " + voice.Id + " (" + voice.Lang + "). 음성 팩 폴더: {0}",
                !exists ? (cacheDir ?? "?") + " (없음)"
                        : cacheDir + " (팩 " + (installed ?? "표식 없음") + ", 무전 효과본 " + cacheFiles
                          + "개, 문장 세그먼트 " + segFiles + "개, 조립 자산 "
                          + (cache.SegmentAssetsPresent ? "있음" : "없음") + ")");
            if (VoicePolicy.PackUsable(packState))
                CountMissingLater(_radio);
            else
                FileLog.Warn("음성 팩이 없어 무전을 소리 없이 자막·최근 무전에만 냅니다 — "
                             + "설정 화면 [업데이트] → [음성 팩 업데이트]");
        }

        /// <summary>팩에 없는 멘트 수 — 파일 확인 6천여 번이라 시작을 막지 않게 백그라운드로.</summary>
        private void CountMissingLater(RadioVoice radio)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    int whole, seg;
                    VoicePolicy.CountMissing(radio.Route.Cache, PregenSentences.PackMaxTier,
                        out whole, out seg);
                    if (!ReferenceEquals(radio, _radio))
                        return;          // 그새 엔진이 바뀌었다
                    _voiceMissing = whole + seg;
                    if (whole + seg > 0)
                        FileLog.Warn("음성 팩에 없는 멘트 " + (whole + seg) + "개 (통문장 " + whole
                                     + ", 문장 " + seg + ") — 해당 콜은 자막만");
                }
                catch (Exception ex)
                {
                    FileLog.Error("음성 팩 누락 멘트 확인 실패", ex);
                }
            });
        }

        /// <summary>
        /// 고른 목소리의 음성 팩으로 말하는 발화기를 만든다 — 팩 상태는 엔진 시작 때 한 번 정한다.
        /// 팩이 없어도 만든다: 모든 콜이 무음(자막·최근 무전만)으로 기록된다. 쓸 수 없는
        /// 팩(none/incomplete)이면 폴더에 남은 클립도 재생하지 않는다 (VoicePolicy.CreateRoute).
        /// </summary>
        private RadioVoice CreateRadio(out AudioSink player, out string packState)
        {
            string cacheDir = ResolveCacheDir(true);
            RadioVoiceInfo voice = CurrentVoice();
            VoiceRoute route = VoicePolicy.CreateRoute(cacheDir, voice.KeyVoice, out packState);
            string note = VoicePolicy.PackNote(packState);
            FileLog.Info("목소리: " + voice.Id + " 음성 팩 (" + voice.Engine + " " + voice.Name + ", 상태 " + packState
                         + (note != null ? " — " + note : "")
                         + (route.PackUsable ? "" : ", 이번 세션 무음") + ")");
            player = new AudioSink();
            return new RadioVoice(route, player);
        }

        public void End(PluginManager pluginManager)
        {
            FileLog.Info("종료 — 정리 중");
            // 진행 중인 다운로드는 취소 — DLL 교체 단계는 짧아 끝날 때까지 잠깐 기다린다
            UpdateController updater = _updater;
            if (updater != null)
                updater.Shutdown(TimeSpan.FromSeconds(3));
            // 백그라운드 재시작과 겹치면 End 뒤에 엔진이 새로 뜬다
            lock (_restartGate)
            {
                _ending = true;
                SaveSettings();
                ShutdownBuiltin();
                ClaimVoice(false);
            }
            StopRecording("SimHub 종료");
            _touch.Stop();
            _reader.Dispose();
        }

        // -- 터치패드 ------------------------------------------------------

        private readonly TouchServer _touch = new TouchServer(new WinInput());

        /// <summary>아이패드 터치패드 웹 서버 (설정 화면 터치패드 탭).</summary>
        public TouchServer Touchpad { get { return _touch; } }
        private volatile bool _touchConfigDirty;
        private volatile string _touchConfig;
        private volatile bool _touchDevicesDirty;
        private volatile string _touchDevices;

        /// <summary>설정(켜기·포트)대로 서버를 켜거나 끈다. 설정 화면이 바꾼 뒤 부른다.</summary>
        public void ApplyTouchpad()
        {
            PluginSettings s = Settings;
            bool want = s != null && s.TouchpadEnabled;
            int port = s != null && s.TouchpadPort > 0 && s.TouchpadPort < 65536 ? s.TouchpadPort : TouchServer.DefaultPort;
            if (!want)
            {
                _touch.Stop();
                return;
            }
            if (_touch.Running && _touch.Port == port)
                return;
            _touch.Start(port);
        }

        /// <summary>대시 폴더의 djson.metadata 에서 "가로x세로". 못 읽으면 null.</summary>
        private string InstalledDashSize(string name)
        {
            string dir = PluginDirectory();
            if (dir == null || string.IsNullOrEmpty(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                return null;
            string folder = System.IO.Path.Combine(dir, "DashTemplates", name);
            if (!System.IO.Directory.Exists(folder))
                return null;
            foreach (string meta in System.IO.Directory.GetFiles(folder, "*.djson.metadata"))
            {
                string text = System.IO.File.ReadAllText(meta);
                var w = System.Text.RegularExpressions.Regex.Match(text, "\"Width\"\\s*:\\s*(\\d+)");
                var h = System.Text.RegularExpressions.Regex.Match(text, "\"Height\"\\s*:\\s*(\\d+)");
                if (w.Success && h.Success && w.Groups[1].Value != "0" && h.Groups[1].Value != "0")
                    return w.Groups[1].Value + "x" + h.Groups[1].Value;
            }
            return null;
        }

        /// <summary>SimHub DashTemplates 안의 대시 폴더 이름 (djson 이 있는 것만, 이름순). 버튼박스 페이지의 대시 고르기용.</summary>
        private IList<string> InstalledDashes()
        {
            var list = new List<string>();
            string dir = PluginDirectory();
            if (dir == null)
                return list;
            string templates = System.IO.Path.Combine(dir, "DashTemplates");
            if (!System.IO.Directory.Exists(templates))
                return list;
            foreach (string d in System.IO.Directory.GetDirectories(templates))
            {
                string name = System.IO.Path.GetFileName(d);
                if (System.IO.Directory.GetFiles(d, "*.djson").Length > 0)
                    list.Add(name);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        // -- 오버레이 프로퍼티 --------------------------------------------------

        private void UpdateOverlay(Snapshot snap)
        {
            if (!_reader.Connected || snap == null)
            {
                _overlay.Reset();
                return;
            }
            double alongside = Settings != null ? Settings.AlongsideMeters : 4.6;
            bool invert = Settings != null && Settings.SideInvert;
            _overlay.Update(snap, alongside, invert);
        }

        private void UpdateData(Snapshot snap)
        {
            if (!_reader.Connected || snap == null)
                _data.Reset();
            else
                _data.Update(snap);
        }

        /// <summary>SimHub에 낸 속성 하나 — 설정 화면의 데이터 탭이 같은 목록으로 지금 값을 보여 준다.</summary>
        public sealed class ExposedProperty
        {
            public ExposedProperty(PropertyGroup group, string name, Func<object> read)
            {
                Group = group;
                Name = name;
                Read = read;
            }

            public PropertyGroup Group { get; }

            /// <summary>"Car.Class" — SimHub·대시에서는 "Nightshift.Car.Class".</summary>
            public string Name { get; }

            public Func<object> Read { get; }
        }

        public enum PropertyGroup { Connection, Data, Overlay, Radio }

        private readonly List<ExposedProperty> _exposed = new List<ExposedProperty>();

        /// <summary>낸 속성 전부, 낸 순서대로 (데이터 탭용).</summary>
        public IReadOnlyList<ExposedProperty> ExposedProperties => _exposed;

        /// <summary>속성을 SimHub에 내고 데이터 탭 목록에도 올린다 — 둘이 어긋나지 않게 한 곳에서.</summary>
        private void Expose<T>(PropertyGroup group, string name, Func<T> read)
        {
            this.AttachDelegate(name, read);
            _exposed.Add(new ExposedProperty(group, name, () => read()));
        }

        /// <summary>
        /// Dash Studio/LED 등에서 쓸 프로퍼티 노출. 이름은 "Nightshift.이름"으로 보인다 (클래스 이름이 앞머리).
        /// Radio.* 는 무전 엔진이 낸 것이라 팀라디오가 꺼져 있으면 비거나 false. Spotter.*·Race.* 는 엔진과
        /// 따로 공유 메모리에서 계산해 팀라디오를 꺼도 나온다 (모르면 -1·0). Data 모듈 속성(Car.Class …)은
        /// 모르면 null — 목록은 docs/NIGHTSHIFT.md 의 Data 절. 예전 TeamRadio56Plugin.* 이름은 없다.
        /// 데이터 탭의 설명은 Loc 의 "prop_" + 이름(점은 _, 소문자) 키 — 속성을 더하면 그 키도 더한다
        /// (build-check 가 본다).
        /// </summary>
        private void AttachOverlayProperties()
        {
            _exposed.Clear();
            Expose(PropertyGroup.Connection, "Connected", () => IsConnected);
            Expose(PropertyGroup.Connection, "InSession", () => _overlay.InSession);
            Expose(PropertyGroup.Data, "Car.Class", () => _data.CarClass);
            Expose(PropertyGroup.Data, "Fuel.Pct", () => _data.FuelPct);
            Expose(PropertyGroup.Data, "PitLimiter", () => _data.PitLimiter);
            Expose(PropertyGroup.Data, "Incidents", () => _data.Incidents);
            Expose(PropertyGroup.Data, "IncidentLimit", () => _data.IncidentLimit);
            Expose(PropertyGroup.Data, "Slots", () => Settings != null ? Settings.Slots ?? "" : "");
            Expose(PropertyGroup.Overlay, "Spotter.Left", () => _overlay.SpotterLeft);
            Expose(PropertyGroup.Overlay, "Spotter.Right", () => _overlay.SpotterRight);
            Expose(PropertyGroup.Overlay, "Spotter.NearestAheadM", () => _overlay.NearestAheadM);
            Expose(PropertyGroup.Overlay, "Spotter.NearestBehindM", () => _overlay.NearestBehindM);
            Expose(PropertyGroup.Overlay, "Race.GapAheadSec", () => _overlay.GapAheadSec);
            Expose(PropertyGroup.Overlay, "Race.GapBehindSec", () => _overlay.GapBehindSec);
            Expose(PropertyGroup.Overlay, "Race.Position", () => _overlay.Position);
            Expose(PropertyGroup.Overlay, "Race.ClassPosition", () => _overlay.ClassPosition);
            Expose(PropertyGroup.Radio, "Radio.LastCall", () => LastRadioText());
            Expose(PropertyGroup.Radio, "Radio.LastCallAgeSec", () => LastRadioAgeSec());
            Expose(PropertyGroup.Radio, "Radio.LastCallDropped", () => LastRadioDropped());
            Expose(PropertyGroup.Radio, "Radio.HasDamage", () => HasIssue("damage"));
            Expose(PropertyGroup.Radio, "Radio.HasFuelIssue", () => HasIssue("fuel"));
        }

        private RecentCall LastCall()
        {
            RecentCall[] calls = RecentCallItems();
            return calls != null && calls.Length > 0 ? calls[calls.Length - 1] : null;
        }

        /// <summary>최근 무전 텍스트 (시각 제외).</summary>
        private string LastRadioText()
        {
            RecentCall call = LastCall();
            return call != null ? call.Text : "";
        }

        /// <summary>최근 무전을 소리 없이 자막으로만 냈는가 (음성 팩에 없는 멘트·팩 없음).</summary>
        private bool LastRadioDropped()
        {
            RecentCall call = LastCall();
            return call != null && call.Dropped;
        }

        /// <summary>최근 무전이 나간 뒤 경과 초 (자막 페이드아웃용). 없으면 -1.</summary>
        private double LastRadioAgeSec()
        {
            RecentCall call = LastCall();
            if (call == null || call.Time.Length < 8)
                return -1;
            TimeSpan t;
            if (!TimeSpan.TryParse(call.Time.Substring(0, 8), out t))
                return -1;
            double age = (DateTime.Now.TimeOfDay - t).TotalSeconds;
            if (age < 0)
                age += 86400;      // 자정 넘김
            return Math.Round(age, 1);
        }

        private bool HasIssue(string key)
        {
            CrewChiefEngine chief = _chief;
            return chief != null && chief.State.Issues.ContainsKey(key);
        }

        // -- 설정 화면에서 호출 ------------------------------------------------

        public void SaveSettings()
        {
            if (Settings != null)
                SettingsStore.Save(Settings);
        }

        /// <summary>마지막 [테스트 발화] 결과 한 줄 (설정 화면). 아직 없으면 null.</summary>
        public string TestSpeakResult { get { return _testResult; } }

        public void TestSpeak()
        {
            // 이 줄이 로그에 없으면 버튼/UI 문제, 있는데 결과 줄이
            // 없으면 재생 문제 — 무음 진단의 분기점
            FileLog.Info("[테스트 발화] 버튼 눌림");
            if (Settings == null)
                return;
            RadioVoice radio = _radio;
            string packState = _packState;
            AudioSink transient = null;
            if (radio == null)
            {
                // 엔진 재시작 중 — 엔진과 같은 규칙으로 한 번만 만든다
                try
                {
                    radio = CreateRadio(out transient, out packState);
                }
                catch (Exception ex)
                {
                    FileLog.Error("[테스트 발화] 준비 실패", ex);
                    return;
                }
            }
            // 모든 팩(v015 포함)에 통문장으로 들어 있는 멘트 풀 문구 (그 목소리 언어의 pit_call 첫 줄)
            string chosen = VoicePolicy.ProbeText(radio.Route.Cache.Voice) ?? "Box box, box box.";
            bool usable = VoicePolicy.PackUsable(packState);
            RadioVoice r = radio;
            AudioSink owned = transient;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // 명시적 사용자 동작이라 음성 출력 끔과 무관하게 말한다
                    SpeakResult result = r.Speak(chosen, "casual", false, null, Settings != null && Settings.RadioChirp);
                    string detail = result == SpeakResult.Played ? r.LastSource : r.LastReason;
                    _testResult = result == SpeakResult.Played
                        ? Loc.L("test_speak_played")
                        : result == SpeakResult.Dropped
                            ? (usable ? string.Format(Loc.L("test_speak_dropped"), detail ?? "?")
                                      : Loc.L("test_speak_no_pack"))
                            : null;
                    FileLog.Info("[테스트 발화] " + result + " (" + (detail ?? "?") + "): " + chosen);
                }
                catch (Exception ex)
                {
                    FileLog.Error("[테스트 발화] 실패", ex);
                }
                finally
                {
                    if (owned != null)
                        owned.Dispose();
                }
            });
        }

        /// <summary>최근 무전 (음성 팩에 없어 자막으로만 낸 콜 표시 포함).</summary>
        public RecentCall[] RecentCallItems()
        {
            VoiceWorker voice = _voice;
            return voice != null ? voice.RecentCallItems() : new RecentCall[0];
        }

        /// <summary>설정 화면 상태 블록용 — 음성 팩 상태와 무음 건수.</summary>
        public sealed class VoiceInfo
        {
            /// <summary>ok | partial | incomplete | none (VoicePolicy.Pack*).</summary>
            public string PackState;
            /// <summary>no-kokoro | pack-incomplete | pack-partial, ok면 null.</summary>
            public string Note;
            /// <summary>설치된 팩 ID (표식/옛 v015 휴리스틱, 없으면 null).</summary>
            public string InstalledPack;
            public bool PackUsable;
            public int Dropped;
            public int Missing = -1;
        }

        /// <summary>지금 엔진의 음성 팩 정보. 엔진이 없으면(재시작 중) null.</summary>
        public VoiceInfo CurrentVoiceInfo()
        {
            RadioVoice radio = _radio;
            if (radio == null)
                return null;
            string state = _packState;
            return new VoiceInfo
            {
                PackState = state,
                Note = VoicePolicy.PackNote(state),
                InstalledPack = _installedPack,
                PackUsable = VoicePolicy.PackUsable(state),
                Dropped = radio.Drops.Count,
                Missing = _voiceMissing,
            };
        }

        // -- 세션 녹화 (설정 RecordSessions) ----------------------------------

        private SnapshotRecorder _recorder;
        private int _recordedInfoUpdate = int.MinValue;
        private DateTime _recordedInfoAt = DateTime.MinValue;
        private static readonly TimeSpan SessionInfoWriteEvery = TimeSpan.FromSeconds(30);

        /// <summary>녹화 폴더 — DLL 옆 (로그와 같은 곳).</summary>
        public static string RecordingDir()
        {
            string dir = PluginDirectory();
            return System.IO.Path.Combine(dir ?? ".", "teamradio56_recordings");
        }

        /// <summary>
        /// 켜져 있고 세션에 붙어 있는 동안 한 틱에 한 줄 — 끄거나 연결이 끊기면 파일을 닫는다.
        /// iRacing이면 세션 정보(YAML)도 옆 파일에 남긴다 (클래스 이름·세션 종류를 그대로 보려고).
        /// </summary>
        private void Record(Snapshot snap)
        {
            PluginSettings settings = Settings;
            bool want = settings != null && settings.RecordSessions && _reader.Connected
                        && snap != null && snap.InSession;
            if (!want)
            {
                StopRecording(settings != null && settings.RecordSessions ? "세션 밖" : "녹화 끔");
                return;
            }
            if (_recorder == null)
            {
                _recorder = SnapshotRecorder.Open(RecordingDir(),
                    (snap.Session != null ? snap.Session.Sim : "") + "_" + (snap.Session != null ? snap.Session.Track : ""));
                _recordedInfoUpdate = int.MinValue;
                if (_recorder == null)
                {
                    FileLog.Warn("세션 녹화 파일을 만들 수 없습니다 — 녹화를 끕니다: " + RecordingDir());
                    settings.RecordSessions = false;
                    return;
                }
                FileLog.Info("세션 녹화 시작: " + _recorder.Path);
            }
            var iracing = _reader.Active == TelemetrySourceKind.IRacing ? _reader.IRacing : null;
            if (!_recorder.Write(snap, true, iracing != null ? iracing.LastRaw : null))
            {
                FileLog.Warn("세션 녹화 쓰기 실패 — 파일을 닫습니다");
                StopRecording("쓰기 실패");
                return;
            }
            if (iracing != null && iracing.SessionInfoUpdate != _recordedInfoUpdate
                && DateTime.UtcNow - _recordedInfoAt >= SessionInfoWriteEvery)
            {
                WriteSessionInfo(iracing);
            }
        }

        private void WriteSessionInfo(TeamRadio56.Core.Telemetry.IRacingReader iracing)
        {
            if (_recorder == null || iracing.SessionInfoYaml == null)
                return;
            try
            {
                System.IO.File.WriteAllText(_recorder.Path + ".session.yaml", iracing.SessionInfoYaml,
                    new System.Text.UTF8Encoding(false));
                _recordedInfoUpdate = iracing.SessionInfoUpdate;
                _recordedInfoAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                FileLog.Warn("세션 정보 저장 실패 (녹화는 계속): " + ex.Message);
                _recordedInfoAt = DateTime.UtcNow;
            }
        }

        private void StopRecording(string why)
        {
            SnapshotRecorder rec = _recorder;
            if (rec == null)
                return;
            var iracing = _reader.IRacing;
            if (iracing != null && iracing.SessionInfoUpdate != _recordedInfoUpdate)
                WriteSessionInfo(iracing);
            _recorder = null;
            rec.Dispose();
            FileLog.Info("세션 녹화 끝 (" + why + "): " + rec.Path + " · " + rec.Lines + "줄");
        }

        // -- 내부 ------------------------------------------------------------

        // 터치패드 버튼박스 불빛 — 불빛 이름과 SimHub 값 (게임과 상관없이 SimHub 이 채우는 GameData)
        private static readonly string[][] TouchLampProps =
        {
            new[] { "tc", "DataCorePlugin.GameData.TCActive" },
            new[] { "abs", "DataCorePlugin.GameData.ABSActive" },
            new[] { "pit", "DataCorePlugin.GameData.PitLimiterOn" },
            new[] { "ign", "DataCorePlugin.GameData.EngineIgnitionOn" },
            new[] { "eng", "DataCorePlugin.GameData.EngineStarted" },
            new[] { "lights", "DataCorePlugin.GameData.LowBeamActive" },
            new[] { "flash", "DataCorePlugin.GameData.HeadlightFlashActive" },
            new[] { "wiper", "DataCorePlugin.GameData.WipersActive" },
        };
        private PluginManager _pm;
        private DateTime _nextBand = DateTime.MinValue;

        private static readonly string[][] TouchFlags =
        {
            new[] { "red", "DataCorePlugin.GameData.Flag_Red" },
            new[] { "black", "DataCorePlugin.GameData.Flag_Black" },
            new[] { "chequered", "DataCorePlugin.GameData.Flag_Checkered" },
            new[] { "yellow", "DataCorePlugin.GameData.Flag_Yellow" },
            new[] { "blue", "DataCorePlugin.GameData.Flag_Blue" },
            new[] { "orange", "DataCorePlugin.GameData.Flag_Orange" },
            new[] { "white", "DataCorePlugin.GameData.Flag_White" },
        };

        /// <summary>상태 띠 값 (SimHub GameData). 게임이 안 돌면 비운 값.</summary>
        private TouchBand TouchBandNow()
        {
            PluginManager pm = _pm;
            var band = new TouchBand();
            if (pm == null || !IsOn(Prop(pm, "DataCorePlugin.GameRunning")))
                return band;
            double rpm = Num(pm, "DataCorePlugin.GameData.Rpms"), max = Num(pm, "DataCorePlugin.GameData.MaxRpm");
            band.Rpm = TouchBand.Percent(rpm, max);
            band.Shift = band.Rpm >= 97;
            double delta = Num(pm, "PersistantTrackerPlugin.SessionBestLiveDeltaSeconds");
            if (!double.IsNaN(delta))
                band.Delta = delta;
            double fuel = Num(pm, "DataCorePlugin.Computed.Fuel_Percent");
            band.Fuel = double.IsNaN(fuel) ? -1 : TouchBand.Percent(fuel, 100);
            double laps = Num(pm, "DataCorePlugin.Computed.Fuel_RemainingLaps");
            band.FuelLaps = double.IsNaN(laps) ? -1 : laps;
            band.Throttle = TouchBand.Percent(Num(pm, "DataCorePlugin.GameData.Throttle"), 100, 5);
            band.Brake = TouchBand.Percent(Num(pm, "DataCorePlugin.GameData.Brake"), 100, 5);
            band.Tc = IsOn(Prop(pm, "DataCorePlugin.GameData.TCActive"));
            band.Abs = IsOn(Prop(pm, "DataCorePlugin.GameData.ABSActive"));
            foreach (string[] f in TouchFlags)
                if (IsOn(Prop(pm, f[1])))
                {
                    band.Flag = f[0];
                    break;
                }
            return band;
        }

        private static object Prop(PluginManager pm, string name)
        {
            try
            {
                return pm.GetPropertyValue(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static double Num(PluginManager pm, string name)
        {
            object v = Prop(pm, name);
            if (v == null)
                return double.NaN;
            try
            {
                return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return double.NaN;
            }
        }

        /// <summary>지금 켜진 불빛 이름들 ("tc,pit"). 값이 없거나 못 읽으면 꺼짐으로 본다.</summary>
        private string TouchLamps()
        {
            PluginManager pm = _pm;
            if (pm == null)
                return "";
            var on = new List<string>();
            foreach (string[] lp in TouchLampProps)
            {
                try
                {
                    if (IsOn(pm.GetPropertyValue(lp[1])))
                        on.Add(lp[0]);
                }
                catch (Exception)
                {
                    // 못 읽는 값은 꺼짐
                }
            }
            return string.Join(",", on);
        }

        private static bool IsOn(object v)
        {
            if (v == null)
                return false;
            if (v is bool b)
                return b;
            if (v is string str)
                return str == "1" || string.Equals(str, "true", StringComparison.OrdinalIgnoreCase);
            try
            {
                return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) > 0.5;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private DateTime _nextSides = DateTime.MinValue;

        private void TickSides()
        {
            CrewChiefEngine chief = _chief;
            if (chief == null || !chief.WantsSides || _reader.Active != TelemetrySourceKind.IRacing)
                return;
            try
            {
                int left, right;
                if (_reader.IRacing != null && _reader.IRacing.ReadSides(out left, out right))
                    chief.OnSides(SnapshotBuilder.Now(), left, right);
            }
            catch (Exception)
            {
                // 못 읽으면 다음 5Hz 틱이 같은 신호를 본다
            }
        }

        /// <summary>
        /// SimHub 동작(Controls and events)으로 휠 버튼에 거는 것 — 이름은 Nightshift.RadioStatus 처럼 보인다.
        /// 팀라디오가 꺼져 있으면 아무 일도 하지 않는다.
        /// </summary>
        private void AddRadioActions()
        {
            this.AddAction("RadioStatus", (a, b) => Ask(RadioAsk.Status));
            this.AddAction("RadioFuel", (a, b) => Ask(RadioAsk.Fuel));
            this.AddAction("RadioGaps", (a, b) => Ask(RadioAsk.Gaps));
            this.AddAction("RadioRepeat", (a, b) => _voice?.RepeatLast());
            this.AddAction("RadioHush", (a, b) => _voice?.ToggleHush());
        }

        private void Ask(RadioAsk what)
        {
            _chief?.Ask(what);
        }

        private void Tick()
        {
            Snapshot snap = _reader.Poll();
            UpdateOverlay(snap);
            UpdateData(snap);
            Record(snap);
            // 터치패드 페이지: 차에 타고 달리는 동안은 대시, 아니면 패드
            _touch.SetState(_reader.Connected,
                _reader.Connected && snap != null && snap.Session != null && snap.Session.InRealtime,
                _touch.Running ? TouchLamps() : "");
            if (_touchConfigDirty && Settings != null)
            {
                // 페이지가 바꾼 설정은 네트워크 스레드에서 오므로 여기(갱신 루프)에서 저장한다
                _touchConfigDirty = false;
                Settings.TouchpadConfig = _touchConfig;
                SaveSettings();
            }
            if (_touchDevicesDirty && Settings != null)
            {
                _touchDevicesDirty = false;
                Settings.TouchpadDevices = _touchDevices;
                SaveSettings();
            }

            if (_reader.Connected != _wasConnected)
            {
                _wasConnected = _reader.Connected;
                string game = _reader.Active == TelemetrySourceKind.IRacing ? "iRacing" : "LMU";
                FileLog.Info(_reader.Connected
                    ? game + " 공유 메모리 연결됨"
                    : "공유 메모리 끊김 (게임 종료/일시정지)");
                // 연결 확인음은 브리핑이 대신한다 — 여기서 따로 말하면 워커
                // 밖 재생이라 브리핑/스포터 콜과 겹쳤다
            }

            // RestartEngine(백그라운드 스레드)이 도중에 갈아끼울 수 있어 로컬로 잡는다
            CrewChiefEngine chief = _chief;
            VoiceWorker voice = _voice;
            if (chief == null)
                return;
            if (voice != null && Settings != null)
            {
                voice.Enabled = Settings.VoiceEnabled;
                voice.Chirp = Settings.RadioChirp;
            }
            chief.OnPoll(snap, _reader.Connected);
            StatusText = chief.StatusText;
        }
    }
}
