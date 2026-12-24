using System;
using System.Collections.Generic;
using TeamRadio56.Core.Diagnostics;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>내장 엔진 설정 — 플러그인 설정에서 필요한 값만 추린 것.</summary>
    public sealed class EngineSettings
    {
        public TrafficSettings Traffic = new TrafficSettings();
        public double CooldownScale = 1.0;
        public bool RequireRealtime = true;
    }

    /// <summary>
    /// main.py CrewChiefApp의 판단 루프 포팅 — 스냅샷 하나를 받아 세션
    /// 전이/브리핑/분석기 틱/랩 완료 체인을 돌리고 이벤트 버스를 채운다.
    /// 발화는 VoiceWorker가 버스에서 꺼내 처리한다 (LLM/브리지 멘트는 파이썬 단독
    /// 앱 전용 — 플러그인에서는 해당 이벤트를 렌더러가 침묵 처리).
    /// </summary>
    public sealed class CrewChiefEngine
    {
        public readonly RaceState State = new RaceState();
        public readonly EventBus Bus;

        private readonly EngineSettings _cfg;
        private readonly SessionBriefer _briefer = new SessionBriefer();
        private readonly TrafficAnalyzer _traffic;
        private readonly RaceControlAnalyzer _racecontrol = new RaceControlAnalyzer();
        private readonly RivalAnalyzer _rivals = new RivalAnalyzer();
        private readonly HealthAnalyzer _health = new HealthAnalyzer();
        private readonly FuelAnalyzer _fuel = new FuelAnalyzer();
        private readonly PaceAnalyzer _pace = new PaceAnalyzer();
        private readonly TyreAnalyzer _tyres = new TyreAnalyzer();
        private readonly StrategyEngine _strategy = new StrategyEngine();
        private readonly StatusReporter _reporter;

        private readonly SideSpotter _sides = new SideSpotter();
        private readonly IRacingAnalyzer _iracing = new IRacingAnalyzer();
        private readonly bool _lapTimesOn;
        private bool _sidesAllowed;                  // 5Hz 틱이 정한다 — 그 사이 빠른 틱은 신호만 넣는다
        private volatile bool _cornering;            // 코너·브레이킹 중 (iRacing) — 급하지 않은 말은 직선까지
        private volatile int _ask;                   // 버튼 스레드 → 다음 틱 (RadioAsk)
        private bool _wasInSession;

        /// <summary>설정 화면에 보여줄 한 줄 상태.</summary>
        public string StatusText { get; private set; } = "대기 중";

        /// <param name="clock">버스 시계 (초) — 없으면 실시간. 셀프테스트가 가상 시계를 넣는다.</param>
        public CrewChiefEngine(EngineSettings cfg,
                               bool laptimeEveryLap = false, int statusEveryLaps = 0,
                               Func<double> clock = null)
        {
            _cfg = cfg ?? new EngineSettings();
            Bus = new EventBus(Cooldowns.Default(_cfg.CooldownScale), clock);
            _traffic = new TrafficAnalyzer(_cfg.Traffic);
            _briefer.StartSpotterSec = _cfg.Traffic.StartSpotterSec;
            _reporter = new StatusReporter(laptimeEveryLap, statusEveryLaps);
            _lapTimesOn = laptimeEveryLap;
            Bus.HoldNormal = () => _sides.Busy;
            Bus.HoldBriefly = () => _cornering;
        }

        /// <summary>버튼으로 묻기 — 어느 스레드에서 불러도 되고, 답은 다음 틱에 나간다.</summary>
        public void Ask(RadioAsk what)
        {
            _ask = (int)what;
        }

        /// <summary>
        /// 게임 좌우 신호(iRacing)만 빠르게 (20Hz) — 말해도 되는 상황인지는 마지막 5Hz 틱이 정했다.
        /// OnPoll과 같은 스레드에서 부른다.
        /// </summary>
        public void OnSides(double now, int left, int right)
        {
            if (!_sidesAllowed)
                return;
            bool swap = _cfg.Traffic.SideInvert;
            _sides.Tick(now, swap ? right : left, swap ? left : right, Bus);
        }

        /// <summary>빠른 좌우 읽기가 필요한가 — 주행 중이고 게임이 신호를 준다.</summary>
        public bool WantsSides
        {
            get { return _sidesAllowed; }
        }

        /// <summary>포메이션 랩은 두 줄로 도는 게 정상이라 쉰다. 연습·퀄리도 말한다 — 신호 자체가 진짜 옆 차다.</summary>
        private void UpdateSides(Snapshot snap)
        {
            PlayerInfo p = snap.Player;
            VehicleInfo me = snap.PlayerScoring();
            bool ok = _cfg.Traffic.SpotterEnabled && p != null && p.HasSpotter && me != null
                      && snap.Session.InRealtime && !p.InPitLane && !me.InPits && !me.InGarage
                      && snap.Session.GamePhase >= 4 && p.SpeedKmh >= 30.0;
            if (!ok)
            {
                StopSides();
                return;
            }
            _sidesAllowed = true;
            OnSides(snap.T, p.CarsLeft, p.CarsRight);
        }

        private void AnswerAsk(Snapshot snap)
        {
            var ask = (RadioAsk)_ask;
            if (ask == RadioAsk.None)
                return;
            _ask = (int)RadioAsk.None;
            RadioEvent ev = RadioAnswers.Build(ask, State, snap, _fuel.Status(State, snap));
            if (ev != null)
                Bus.Push(ev);
        }

        /// <summary>달리는 중에 가속 페달을 놓았거나 핸들을 꺾고 있다.</summary>
        private static bool Cornering(Snapshot snap)
        {
            PlayerInfo p = snap.Player;
            return p != null && p.Throttle.HasValue && p.SpeedKmh >= 60.0 && !p.InPitLane
                   && (p.Throttle.Value < 0.8 || Math.Abs(p.SteerRad) > 0.35);
        }

        private void StopSides()
        {
            _cornering = false;
            _sidesAllowed = false;
            _sides.Reset();
        }

        /// <summary>세션 종료/게임 연결 끊김 — 상태·버스·분석기 전부 리셋.</summary>
        public void ResetSession(string reason)
        {
            FileLog.Info("세션 마무리 ({0}) — 상태/버스/분석기 리셋", reason);
            State.Reset();
            Bus.Clear();
            _briefer.Reset();
            _traffic.Reset();
            _racecontrol.Reset();
            _rivals.Reset();
            _health.Reset();
            _pace.Reset();
            _strategy.Reset();
            _reporter.Reset();
            _iracing.Reset();
            StopSides();
        }

        /// <summary>
        /// 5Hz마다 호출. snap이 null이거나 연결이 끊겼으면 대기 처리만 한다.
        /// </summary>
        public void OnPoll(Snapshot snap, bool connected)
        {
            if (!connected || snap == null)
            {
                if (_wasInSession)
                {
                    ResetSession("게임 연결 끊김");
                    _wasInSession = false;
                }
                StopSides();
                _ask = (int)RadioAsk.None;
                StatusText = "게임 대기 중 — LMU 또는 iRacing 세션에 들어가면 연결";
                return;
            }

            // 세션 시작/종료 전이
            if (_wasInSession && !snap.InSession)
            {
                ResetSession("세션 종료");
            }
            else if (!_wasInSession && snap.InSession)
            {
                FileLog.Info("세션 시작 감지 (트랙: {0})",
                    snap.Session != null ? snap.Session.Track : "?");
                _briefer.Reset();
            }
            _wasInSession = snap.InSession;

            if (!snap.InSession)
            {
                StatusText = "세션 대기 중 (게임 연결됨)";
                return;
            }
            AnswerAsk(snap);
            if (_cfg.RequireRealtime && !snap.Session.InRealtime)
            {
                StopSides();
                StatusText = "모니터/메뉴 — 주행 복귀 대기 중";
                return;
            }

            OnSnapshot(snap);

            VehicleInfo me = snap.PlayerScoring();
            if (me != null)
            {
                StatusText = string.Format(
                    "{0} · P{1} (클래스 P{2}) · 랩 {3} · 연료 {4:F1}L · {5:F0}km/h",
                    snap.Session.Track, me.Place,
                    RaceState.ClassPlaceOf(snap, me), me.TotalLaps,
                    snap.Player != null ? snap.Player.Fuel : 0.0,
                    snap.Player != null ? snap.Player.SpeedKmh : 0.0);
            }
        }

        /// <summary>main.py on_snapshot + on_lap_complete 포팅.</summary>
        private void OnSnapshot(Snapshot snap)
        {
            UpdateSides(snap);
            _cornering = Cornering(snap);
            _pace.OnTick(snap);
            _briefer.MaybeBrief(State, snap, Bus);
            _traffic.OnTick(State, snap, Bus);
            _racecontrol.OnTick(State, snap, Bus);
            _rivals.OnTick(State, snap, Bus);
            _health.OnTick(State, snap, Bus);
            if (Sims.IsIRacing(snap))
                _iracing.OnTick(State, snap, Bus, _lapTimesOn);
            LapRecord lap = State.Update(snap);
            if (lap == null)
                return;

            _briefer.OnLap(State, snap);
            Dictionary<string, object> fuelStatus = _fuel.OnLap(State, snap, Bus);
            _pace.OnLap(State, snap, Bus, lap);
            Dictionary<string, object> tyreStatus = _tyres.OnLap(State, snap, Bus);
            // 체커 뒤 피트인은 새 스틴트가 아니다
            if (lap.InPits && State.IsRace && !State.RaceOver)
            {
                Bus.Push(new RadioEvent
                {
                    Type = EventTypes.StintBriefing,
                    Priority = Priority.Normal,
                    DedupKey = "stint_" + lap.LapNumber,
                });
            }
            _strategy.OnLap(State, snap, Bus, fuelStatus, tyreStatus);
            _reporter.OnLap(State, snap, Bus, fuelStatus, tyreStatus);
            _racecontrol.OnLap(State, snap, Bus);
            _rivals.OnLap(State, snap, Bus);
            _health.OnLap(State, snap, Bus);
        }
    }
}
