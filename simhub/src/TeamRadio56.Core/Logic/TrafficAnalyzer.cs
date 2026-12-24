using System;
using System.Collections.Generic;
using System.Globalization;
using TeamRadio56.Core.Diagnostics;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>트래픽 분석기 설정 (config.py DEFAULTS.thresholds의 해당 항목).</summary>
    public sealed class TrafficSettings
    {
        public double ProximityM = 50.0;
        public double AlongsideM = 4.6;
        public double EtaWarnSec = 10.0;
        public bool RaceOnly = true;
        public bool SideInvert = false;
        public double StartSpotterSec = 45.0;
        /// <summary>좌우 콜(옆 차·쓰리 와이드·비었음)을 낸다 — 끄면 게임 자체 스포터와 겹치지 않는다.</summary>
        public bool SpotterEnabled = true;
    }

    /// <summary>
    /// analyzers/traffic.py 포팅 — 차량별 상태 머신 (5Hz 매 틱 호출).
    ///
    /// 각 상대 차량을 ID로 추적하고, 상태가 "전이될 때만" 발화한다.
    /// 동시에 여러 대가 관련되면 한 문장으로 종합. 스타트 직후에는
    /// 스포터 모드(좌우 점유 콜만). 의미 동작은 파이썬과 1:1이어야 하며,
    /// tests/TeamRadio56.Replay가 리플레이로 파이썬과 대조 검증한다.
    /// </summary>
    public sealed class TrafficAnalyzer
    {
        // 상태 상수
        private const string Far = "far";
        private const string Approaching = "approaching";
        private const string NearbyBehind = "nearby_behind";
        private const string NearbyAhead = "nearby_ahead";
        private const string Alongside = "alongside";

        private static int ThreatRank(string state)
        {
            switch (state)
            {
                case Alongside: return 3;
                case NearbyBehind: return 2;
                case Approaching: return 1;
                default: return 0;   // NearbyAhead, Far
            }
        }

        private const double MinClosingMs = 2.0;      // m/s — 이 이상 좁혀질 때만 '접근'
        private const double CallLatencySec = 0.5;    // 판정~재생 지연의 리드 보정
        private const double AlongsideLeadMaxM = 5.0; // 리드 보정 상한
        private const double SideLatMin = 1.2;        // 좌우 판정 최소 횡간격 (m)
        private const double StateReannounceSec = 45.0;
        private const double StoppedSpeedMs = 12.0;   // 정지/서행 후보 (43km/h)
        private const double StoppedPersistSec = 4.0;
        private const double MyRacingSpeedMs = 25.0;
        private const double HazardAheadM = 250.0;
        // 이동 필터 — 미스폰/관전 슬롯(좌표 고정)을 걸러낸다.
        // 주의(실차 확인): LMU는 프라이빗 세션에서도 좌표를 스트리밍하므로
        // 프라이빗 유령은 RaceOnly(기본 켜짐)가 담당한다.
        private const double MovedMinM = 15.0;
        private const double SpotClearHoldSec = 1.2;  // 깜빡임 방지
        // 게임 좌우 신호(iRacing CarLeftRight)가 옆에 있다고 할 때 그 차로 볼 트랙 거리 상한 — 랩 진행률
        // 보간 오차와 차 길이를 넉넉히 덮는다. 이 안의 가장 가까운 차들을 신호의 대수만큼 나란히로 본다
        private const double GameSpotterWindowM = 12.0;

        /// <summary>lapDist 차이를 [-L/2, L/2) 부호 있는 거리로 보정. +면 내 앞.</summary>
        public static double WrapGap(double deltaM, double trackLen)
        {
            double half = trackLen / 2.0;
            double m = (deltaM + half) % trackLen;
            if (m < 0)
                m += trackLen;    // 파이썬 %는 항상 양수 — C#은 부호 보정 필요
            return m - half;
        }

        // 클래스 서열 — LMU는 mEstimatedLapTime이 전 차량 동일값이라 클래스 문자열을 계열로
        // 정규화해 서열로 랩핑 트래픽을 판정하고, 계열을 모르면 실제 베스트 랩 중앙값으로만
        // 가른다 — VehicleClass 단일 출처 (파이썬 vehicle_class).

        /// <summary>
        /// 클래스 진단 로그 한 줄 (traffic.class_diag_line과 같은 문장) — teamradio56.log로 실제 LMU
        /// 클래스 문자열을 확인한다. myCls가 null이면 내 클래스 줄.
        /// </summary>
        public static string ClassDiagLine(string raw, string myCls)
        {
            string desc = "\"" + raw + "\" → 계열 " + VehicleClass.Family(raw) + " · 서열 "
                          + VehicleClass.Rank(raw).ToString(CultureInfo.InvariantCulture) + " · 호칭 "
                          + (VehicleClass.Display(raw).Length > 0
                              ? VehicleClass.Display(raw) : "(없음 — 클래스 이름 없이 말함)");
            if (myCls == null)
                return "클래스 진단: 내 클래스 " + desc;
            return "클래스 진단: 상대 클래스 " + desc + " · 내 클래스 \"" + myCls + "\" 대비 "
                   + (VehicleClass.SameClass(myCls, raw) ? "같은 클래스" : "다른 클래스");
        }

        private sealed class CarTrack
        {
            public int Cid;
            public string Cls;            // 게임 클래스 문자열 그대로 (진단·브리지 문맥)
            public string Driver;
            public bool SameCls;          // 내 클래스와 같은 클래스 (문자열이 같거나 같은 계열)
            public string SayCls = "";    // 무전에서 부르는 클래스 — 같은 클래스면 "" (이름 없이)
            public string State = Far;
            public double GapM;
            public double? Rate;          // dgap/dt EMA (m/s)
            public double? SpeedEst;      // 상대 절대속도 추정 (m/s)
            public string Side;           // left | right | null
            public bool Faster;
            public double LapDelta;
            public bool Lapping;
            public bool Backmarker;
            public double? SlowSince;
            public double[] FirstPos;      // 첫 관측 월드 좌표 (실존 필터 기준)
            public double? FirstLapDist;   // pos 없는 데이터용 폴백 기준
            public int FirstTotalLaps;
            public bool Moved;             // 관측 이후 물리적으로 움직인 적이 있는가
            public bool Seen;
            public double LastSampleT;
            public readonly Dictionary<string, double> Announced =
                new Dictionary<string, double>();
            public bool Engaged;
            public long Seq;              // 삽입 순서 — 파이썬 dict 순회 순서 재현
            public bool GameAlong;        // 게임 좌우 신호가 이 차를 옆 차로 가리킴 (iRacing)
        }

        private readonly TrafficSettings _cfg;
        private readonly Dictionary<int, CarTrack> _tracks = new Dictionary<int, CarTrack>();
        private readonly Dictionary<int, double> _hazardAnnounced = new Dictionary<int, double>();
        private double? _greenT;
        private int? _prevPhase;
        private long _nextSeq;
        private Dictionary<string, bool> _spot;    // 스포터: 발화된 좌우 점유 상태
        private readonly Dictionary<string, double?> _spotClearSince =
            new Dictionary<string, double?> { { "left", null }, { "right", null } };
        private readonly HashSet<string> _classLogged = new HashSet<string>();   // 진단 로그를 남긴 클래스
        private string _myClassLogged;
        private bool _gameSpot;                    // 게임이 좌우를 직접 준다 (iRacing) — 좌우 콜은 SideSpotter 몫
        private bool _gameBusy;                    // 그 신호로 지금 옆에 차가 있다

        public TrafficAnalyzer(TrafficSettings cfg)
        {
            _cfg = cfg ?? new TrafficSettings();
        }

        public void Reset()
        {
            _tracks.Clear();
            _hazardAnnounced.Clear();
            _greenT = null;
            _prevPhase = null;
            _spot = null;
            _spotClearSince["left"] = null;
            _spotClearSince["right"] = null;
            _classLogged.Clear();
            _myClassLogged = null;
        }

        // -- 외부 조회 (브리지 유효성 검사 등에 사용) -------------------------

        public string CarState(int cid)
        {
            CarTrack t;
            return _tracks.TryGetValue(cid, out t) ? t.State : Far;
        }

        /// <summary>동클래스 같은 랩 차량과 근접 경쟁 중인가.</summary>
        public bool InBattle()
        {
            foreach (CarTrack t in OrderedTracks())
            {
                if ((t.State == NearbyBehind || t.State == NearbyAhead || t.State == Alongside)
                    && !t.Faster && !t.Backmarker)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>파이썬 dict 순회 순서(삽입 순) 재현.</summary>
        private List<CarTrack> OrderedTracks()
        {
            var list = new List<CarTrack>(_tracks.Values);
            list.Sort((a, b) => a.Seq.CompareTo(b.Seq));
            return list;
        }

        // -- 메인 틱 -----------------------------------------------------------

        public void OnTick(RaceState state, Snapshot snap, EventBus bus)
        {
            VehicleInfo me = snap.PlayerScoring();
            if (me == null || me.InPits || me.InGarage)
            {
                _tracks.Clear();
                return;
            }
            LogClasses(me, snap.Vehicles);
            int phase = snap.Session.GamePhase;
            // 레이스 스타트(그린 전이) 감지 → 혼전 정숙 구간 시작
            if ((_prevPhase == 3 || _prevPhase == 4) && phase == 5 && state.IsRace)
                _greenT = snap.T;
            _prevPhase = phase;
            // 레이스의 페이즈 8은 리더만 끝난 것 — 내 마지막 랩과 쿨다운 랩에도 아직 달리는 차가 있다
            if (phase != 5 && phase != 6 && !(state.IsRace && phase == 8))
                return;
            if (_cfg.RaceOnly && !state.IsRace)
                return;
            double trackLen = snap.Session.TrackLength;
            if (trackLen <= 0)
                return;
            double now = snap.T;
            bool over = state.RaceOverNow(me);
            bool spotterMode = _greenT.HasValue && now - _greenT.Value < _cfg.StartSpotterSec;
            double mySpeed = (snap.Player != null ? snap.Player.SpeedKmh : 0.0) / 3.6;

            var transitions = new List<KeyValuePair<CarTrack, string>>();
            var seen = new HashSet<int>();
            // 계열 모르는 클래스용 — iRacing은 아직 베스트 랩이 없는 클래스를 세션 정보의 예상 랩으로 채운다
            Dictionary<string, double> pace = Sims.IsIRacing(snap)
                ? VehicleClass.PaceWithEstimates(snap.Vehicles)
                : VehicleClass.Pace(snap.Vehicles);
            PlayerInfo pl = snap.Player;
            bool gameSpot = pl != null && pl.HasSpotter;
            var live = new List<CarTrack>();
            _gameSpot = gameSpot;
            _gameBusy = gameSpot && pl.CarsLeft + pl.CarsRight > 0;

            foreach (VehicleInfo v in snap.Vehicles)
            {
                if (v.IsPlayer || v.InPits || v.InGarage || v.FinishStatus != 0)
                    continue;
                seen.Add(v.Id);
                CarTrack t = UpdateTrack(v, me, trackLen, now, mySpeed, pace);
                // 한 번도 움직인 적 없는 엔트리 = 미스폰/관전 슬롯 — 무시
                // (프라이빗 연습/퀄리 유령 콜의 주범)
                if (!t.Moved)
                    continue;
                if (IsStopped(t, mySpeed, now))
                {
                    // 정지 차량 위험 안내는 레이스에서만 (연습/퀄리는 게임이
                    // 고스트 처리하므로 소음)
                    // iRacing은 IRacingAnalyzer가 코스 이탈까지 보고 더 빨리 부른다
                    if (state.IsRace && !Sims.IsIRacing(snap))
                        CheckStoppedHazard(t, now, bus);
                    if (t.State != Far)
                        t.State = Far;    // 조용히 리셋 (후속 멘트 없이)
                    continue;
                }
                live.Add(t);
            }
            // 나란히 판정에 다른 차 거리가 필요한 경우(게임 좌우 신호)가 있어 분류는 따로 돈다 — 차 하나의
            // 분류는 그 차 값만 보므로 순서·결과는 한 번에 돌 때와 같다
            if (gameSpot)
                AssignGameSpotter(live, pl);
            foreach (CarTrack t in live)
            {
                string newState = Classify(t, gameSpot);
                if (!t.Seen)
                {
                    // 첫 관측: 현재 상태로 조용히 진입
                    t.Seen = true;
                    t.State = newState;
                    continue;
                }
                if (newState != t.State)
                {
                    string old = t.State;
                    t.State = newState;
                    transitions.Add(new KeyValuePair<CarTrack, string>(t, old));
                }
            }
            // 사라진 차량(피트인 등) 정리
            var gone = new List<int>();
            foreach (int cid in _tracks.Keys)
            {
                if (!seen.Contains(cid))
                    gone.Add(cid);
            }
            foreach (int cid in gone)
                _tracks.Remove(cid);

            if (spotterMode)
            {
                // 게임이 좌우를 주면 SideSpotter가 스타트 구간까지 맡는다
                if (!gameSpot)
                    SpotterTick(now, bus);
            }
            else
            {
                if (transitions.Count > 0)
                {
                    _spot = null;    // 스포터 모드 종료 → 기준 리셋
                    Emit(transitions, now, bus, over);
                }
            }

            // 동클래스 배틀 여부 (LLM 문맥 연속성용) — 피니시 뒤엔 배틀이 없다
            CarTrack battler = null;
            foreach (CarTrack t in OrderedTracks())
            {
                if (over)
                    break;
                if ((t.State == NearbyBehind || t.State == Alongside)
                    && !t.Faster && !t.Backmarker)
                {
                    battler = t;
                    break;
                }
            }
            if (battler != null)
                state.SetIssue("battle", battler.Cls + " (" + battler.Driver + ")와 포지션 배틀 중");
            else
                state.ClearIssue("battle");
        }

        /// <summary>세션마다 내 클래스(바뀌면 다시)와 새로 본 클래스 문자열을 한 번씩 진단 로그로.</summary>
        private void LogClasses(VehicleInfo me, IList<VehicleInfo> vehicles)
        {
            string mine = me.Class ?? "";
            if (_myClassLogged == null || mine != _myClassLogged)
            {
                _myClassLogged = mine;
                FileLog.Info(ClassDiagLine(mine, null));
            }
            foreach (VehicleInfo v in vehicles)
            {
                string cls = v.Class ?? "";
                if (v.IsPlayer || _classLogged.Contains(cls))
                    continue;
                _classLogged.Add(cls);
                FileLog.Info(ClassDiagLine(cls, mine));
            }
        }

        // -- 스포터 모드 (스타트 혼전) ------------------------------------------

        /// <summary>
        /// 게임 좌우 신호(iRacing CarLeftRight) → 나란한 차와 그 쪽. 신호의 대수(왼쪽+오른쪽)만큼 트랙 거리
        /// 12m 안의 가장 가까운 차를 나란히로 본다. 한쪽만 점유면 그 차들의 측면이 그쪽이고, 양쪽이면
        /// 차마다 어느 쪽인지 알 수 없어 측면을 비운다 (좌우 콜은 SideSpotter가 신호를 직접 보고 낸다).
        /// 신호가 비었다고 하면 아무 차도 나란히가 아니다 — 겹쳐 보여도 앞뒤다.
        /// </summary>
        private void AssignGameSpotter(List<CarTrack> live, PlayerInfo p)
        {
            foreach (CarTrack t in live)
            {
                t.GameAlong = false;
                t.Side = null;
            }
            int k = p.CarsLeft + p.CarsRight;
            if (k <= 0)
                return;
            var near = new List<CarTrack>();
            foreach (CarTrack t in live)
            {
                if (Math.Abs(t.GapM) <= GameSpotterWindowM)
                    near.Add(t);
            }
            near.Sort((a, b) =>
            {
                int c = Math.Abs(a.GapM).CompareTo(Math.Abs(b.GapM));
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });
            string side = p.CarsRight == 0 ? "left" : (p.CarsLeft == 0 ? "right" : null);
            if (side != null && _cfg.SideInvert)
                side = side == "left" ? "right" : "left";
            for (int i = 0; i < near.Count && i < k; i++)
            {
                near[i].GameAlong = true;
                near[i].Side = side;
            }
        }

        private void SpotterTick(double now, EventBus bus)
        {
            if (!_cfg.SpotterEnabled)
                return;
            var occ = new Dictionary<string, bool> { { "left", false }, { "right", false } };
            foreach (CarTrack t in OrderedTracks())
            {
                if (t.State == Alongside && t.Side != null && occ.ContainsKey(t.Side))
                    occ[t.Side] = true;
            }

            if (_spot == null)
            {
                _spot = new Dictionary<string, bool>(occ);
                return;
            }

            // 양쪽 동시 점유로 전이 → 한 번에 "양쪽" 콜
            if (occ["left"] && occ["right"] && !(_spot["left"] && _spot["right"]))
            {
                var both = new RadioEvent
                {
                    Type = EventTypes.Spotter,
                    Priority = Priority.Critical,
                    DedupKey = "spot_both",
                    Tone = "urgent",
                    Ttl = 2.5,
                };
                both.Data["pool"] = "alongside_both";
                if (bus.Push(both))
                {
                    _spot["left"] = true;
                    _spot["right"] = true;
                    _spotClearSince["left"] = null;
                    _spotClearSince["right"] = null;
                }
                return;
            }

            foreach (string side in new[] { "left", "right" })
            {
                if (occ[side])
                {
                    _spotClearSince[side] = null;
                    if (!_spot[side])
                    {
                        var ev = new RadioEvent
                        {
                            Type = EventTypes.Spotter,
                            Priority = Priority.Critical,
                            DedupKey = "spot_" + side,
                            Tone = "urgent",
                            Ttl = 2.5,
                        };
                        ev.Data["pool"] = "alongside_" + side;
                        if (bus.Push(ev))
                            _spot[side] = true;
                    }
                }
                else if (_spot[side])
                {
                    double? since = _spotClearSince[side];
                    if (!since.HasValue)
                    {
                        _spotClearSince[side] = now;
                    }
                    else if (now - since.Value >= SpotClearHoldSec)
                    {
                        var ev = new RadioEvent
                        {
                            Type = EventTypes.Spotter,
                            Priority = Priority.High,
                            DedupKey = "spotclr_" + side,
                            Tone = "casual",
                            Ttl = 3.0,
                        };
                        ev.Data["pool"] = "side_clear";
                        ev.Data["side"] = side;
                        if (bus.Push(ev))
                        {
                            _spot[side] = false;
                            _spotClearSince[side] = null;
                        }
                    }
                }
            }
        }

        private static bool IsStopped(CarTrack t, double mySpeed, double now)
        {
            return t.SlowSince.HasValue && mySpeed >= MyRacingSpeedMs
                && now - t.SlowSince.Value >= StoppedPersistSec;
        }

        private void CheckStoppedHazard(CarTrack t, double now, EventBus bus)
        {
            if (!(t.GapM > 0 && t.GapM <= HazardAheadM))
            {
                if (t.GapM < 0)
                    _hazardAnnounced.Remove(t.Cid);   // 지나가면 재안내 허용
                return;
            }
            double last;
            if (_hazardAnnounced.TryGetValue(t.Cid, out last) && now - last < 90.0)
                return;
            _hazardAnnounced[t.Cid] = now;
            bus.Push(new RadioEvent
            {
                Type = EventTypes.TrafficUpdate,
                Priority = Priority.High,
                Message = Messages.Get("stopped_hazard"),
                DedupKey = "hazard_" + t.Cid,
                Ttl = 8.0,
                Tone = "urgent",
            });
        }

        private CarTrack UpdateTrack(VehicleInfo v, VehicleInfo me, double trackLen, double now,
                                     double mySpeed, Dictionary<string, double> pace)
        {
            CarTrack t;
            if (!_tracks.TryGetValue(v.Id, out t))
            {
                t = new CarTrack { Cid = v.Id, Cls = v.Class, Driver = v.Driver, Seq = _nextSeq++ };
                _tracks[v.Id] = t;
            }
            // 실존 필터: 월드 좌표가 실제로 움직인 적이 있는가. lap_dist는
            // 타이밍 전용 엔트리도 갱신되므로 기준이 못 된다.
            double[] pos = v.Pos != null && v.Pos.Length >= 3 ? v.Pos : null;
            if (!t.FirstLapDist.HasValue)
            {
                t.FirstLapDist = v.LapDist;
                t.FirstTotalLaps = v.TotalLaps;
                t.FirstPos = pos != null ? (double[])pos.Clone() : null;
            }
            else if (!t.Moved)
            {
                if (t.FirstPos != null && pos != null)
                {
                    double dx = pos[0] - t.FirstPos[0];
                    double dy = pos[1] - t.FirstPos[1];
                    double dz = pos[2] - t.FirstPos[2];
                    if (dx * dx + dy * dy + dz * dz > MovedMinM * MovedMinM)
                        t.Moved = true;
                }
                else if (Math.Abs(v.LapDist - t.FirstLapDist.Value) > MovedMinM
                         || v.TotalLaps != t.FirstTotalLaps)
                {
                    t.Moved = true;    // pos 없는 데이터(구버전 녹화) 폴백
                }
            }

            double gapM = WrapGap(v.LapDist - me.LapDist, trackLen);
            double dt = now - t.LastSampleT;
            if (t.LastSampleT > 0 && dt > 0.01 && dt <= 3.0)
            {
                double inst = WrapGap(gapM - t.GapM, trackLen) / dt;
                t.Rate = t.Rate.HasValue ? 0.6 * t.Rate.Value + 0.4 * inst : inst;
            }
            else if (dt > 3.0)
            {
                t.Rate = null;    // 오래된 샘플로 미분하지 않는다
            }
            t.SpeedEst = t.Rate.HasValue ? mySpeed + t.Rate.Value : (double?)null;
            if (t.SpeedEst.HasValue && t.SpeedEst.Value < StoppedSpeedMs)
            {
                if (!t.SlowSince.HasValue)
                    t.SlowSince = now;
            }
            else
            {
                t.SlowSince = null;
            }
            t.GapM = gapM;
            t.LastSampleT = now;
            // 랩 진행도 차이 — 랩핑/백마커 판정 기준
            double myProg = me.TotalLaps + me.LapDist / trackLen;
            double theirProg = v.TotalLaps + v.LapDist / trackLen;
            t.LapDelta = theirProg - myProg;

            // 같은 클래스(같은 문자열·같은 계열)는 랩핑할 때만 빠른 차, 다른 클래스는 계열 서열 →
            // 계열을 모르면 관측 페이스 → 그것도 없으면 빠른 차가 아니다 (예전: 무조건 빠른 차)
            int rel = VehicleClass.Relation(me.Class, v.Class, pace);
            t.SameCls = VehicleClass.SameClass(me.Class, v.Class);
            // 무전 호칭: 내 클래스와 같은 클래스의 차는 클래스 이름 없이 부른다 — LMP3 단일 클래스
            // 경기에서 "LMP3 right behind"가 아니라 "Car behind" (모르는 클래스와 같은 경로)
            t.SayCls = VehicleClass.Spoken(me.Class, v.Class);
            if (t.SameCls)
            {
                t.Lapping = t.LapDelta >= 0.9;
                t.Faster = t.Lapping;
            }
            else
            {
                t.Lapping = false;
                t.Faster = rel > 0;
            }
            t.Backmarker = t.LapDelta <= -0.9 || rel < 0;

            // 좌우 판정: 나란할 때만 의미 있음
            double lat = v.PathLateral;
            double myLat = me.PathLateral;
            if (Math.Abs(lat - myLat) >= SideLatMin)
            {
                string side = lat < myLat ? "left" : "right";
                if (_cfg.SideInvert)
                    side = side == "left" ? "right" : "left";
                t.Side = side;
            }
            else
            {
                t.Side = null;
            }
            return t;
        }

        private string Classify(CarTrack t, bool gameSpot)
        {
            double g = t.GapM;
            // 나란히: 실제 차체 오버랩 기준 + 접근 속도만큼 리드 보정
            double lead = Math.Min(Math.Abs(t.Rate ?? 0.0) * CallLatencySec, AlongsideLeadMaxM);
            if (gameSpot)
            {
                // 게임 좌우 신호가 정한다 (AssignGameSpotter) — 신호가 비었으면 겹쳐 보여도 앞뒤
                if (t.GameAlong)
                    return Alongside;
                if (Math.Abs(g) <= _cfg.AlongsideM + lead)
                    return g < 0 ? NearbyBehind : NearbyAhead;
            }
            else if (Math.Abs(g) <= _cfg.AlongsideM + lead)
                return Alongside;
            if (-_cfg.ProximityM <= g && g < 0)
                return NearbyBehind;
            if (0 < g && g <= _cfg.ProximityM)
                return NearbyAhead;
            if (g < 0 && t.Rate.HasValue && t.Rate.Value >= MinClosingMs)
            {
                double eta = -g / t.Rate.Value;
                if (eta <= _cfg.EtaWarnSec && t.Faster)
                    return Approaching;
            }
            return Far;
        }

        // -- 발화 -------------------------------------------------------------

        /// <summary>나란히 콜을 이 분석기가 낸다 — 껐거나 게임 신호로 SideSpotter가 내면 false.</summary>
        private bool OwnSides
        {
            get { return _cfg.SpotterEnabled && !_gameSpot; }
        }

        private void Emit(List<KeyValuePair<CarTrack, string>> transitions,
                          double now, EventBus bus, bool over)
        {
            var speak = new List<KeyValuePair<CarTrack, string>>();
            foreach (KeyValuePair<CarTrack, string> pair in transitions)
            {
                // 피니시 뒤(쿨다운 랩): 나란히/빠른 차 접근만 — 배틀·추월 서사는 의미가 없다
                if (over && pair.Key.State != Alongside && pair.Key.State != Approaching)
                    continue;
                // 좌우 콜을 끈 경우 (게임 스포터를 쓴다) — 나란히는 말하지 않는다
                if (!OwnSides && pair.Key.State == Alongside)
                {
                    Mark(pair.Key, now);
                    continue;
                }
                // 좌우 콜을 SideSpotter가 하는 중 — "비었어"가 추월 완료를 대신하고, 옆에 차가 있는데
                // 뒤차 이야기를 얹지 않는다
                if (_gameSpot && _cfg.SpotterEnabled
                    && ((pair.Key.State == NearbyAhead && pair.Value == Alongside)
                        || (_gameBusy && pair.Key.State == NearbyBehind)))
                    continue;
                if (WorthAnnouncing(pair.Key, pair.Value, now))
                    speak.Add(pair);
            }
            if (speak.Count == 0)
                return;

            var active = new List<CarTrack>();
            foreach (CarTrack t in OrderedTracks())
            {
                if (ThreatRank(t.State) >= 1 && (OwnSides || t.State != Alongside))
                    active.Add(t);
            }

            if (active.Count >= 2)
            {
                EmitMulti(active, now, bus);
                return;
            }
            // 파이썬 max(): 첫 최대값 선택
            KeyValuePair<CarTrack, string> best = speak[0];
            for (int i = 1; i < speak.Count; i++)
            {
                if (ThreatRank(speak[i].Key.State) > ThreatRank(best.Key.State))
                    best = speak[i];
            }
            EmitSingle(best.Key, best.Value, now, bus);
        }

        private static bool WorthAnnouncing(CarTrack t, string old, double now)
        {
            double last;
            if (t.Announced.TryGetValue(t.State, out last)
                && now - last < StateReannounceSec)
            {
                return false;
            }
            if (t.State == Alongside)
                return true;
            if (t.State == NearbyBehind)
                return old == Far || old == Approaching;    // 뒤에서 붙은 경우만
            if (t.State == Approaching)
                return old == Far;
            if (t.State == NearbyAhead)
            {
                if (old == Alongside && t.Engaged)          // 추월 완료 서사 마무리
                    return true;
                return t.Backmarker && old == Far;          // 전방 백마커 예고
            }
            if (t.State == Far)
            {
                // 배틀하던 차가 떨어짐 → 서사가 있던 경우만 마무리 멘트
                return (old == NearbyBehind || old == Alongside) && t.Engaged && !t.Faster;
            }
            return false;
        }

        private static void Mark(CarTrack t, double now)
        {
            t.Announced[t.State] = now;
            t.Engaged = true;
        }

        /// <summary>브리지(LLM 후속)용 관계 설명.</summary>
        private static string RelContext(CarTrack t)
        {
            if (t.Lapping)
                return "랩을 앞선 동클래스 리더가 랩 돌리러 온 상황 (블루 플래그, 양보 대상)";
            if (t.Faster)
                return "랩핑하러 온 상위 클래스 (무리해서 막을 필요 없음)";
            if (t.Backmarker)
                return "내가 랩 돌리는 백마커 (배틀 아님, 안전하게 추월)";
            return "동클래스 같은 랩 포지션 배틀 상황";
        }

        /// <summary>브리지 문맥의 차 이름 — 같은 클래스는 "같은 클래스", 다른 클래스는 게임 문자열.</summary>
        private static string BridgeCar(CarTrack t)
        {
            return t.SameCls ? "같은 클래스" : t.Cls;
        }

        private void EmitSingle(CarTrack t, string old, double now, EventBus bus)
        {
            Mark(t, now);
            string tone = (t.State == Alongside || InBattle()) ? "urgent" : "casual";
            int cid = t.Cid;

            if (t.State == Alongside)
            {
                string pool = t.Side == "left" ? "alongside_left"
                    : t.Side == "right" ? "alongside_right" : "alongside";
                var ev = new RadioEvent
                {
                    Type = EventTypes.TrafficClose,
                    Priority = Priority.Critical,
                    DedupKey = "along_" + cid,
                    Ttl = 3.0,
                    Tone = "urgent",
                    BridgeTopic = BridgeCar(t) + " 차량(" + t.Driver + ")이 지금 옆에 나란히 있다. "
                                  + RelContext(t),
                    ValidFn = () =>
                    {
                        string s = CarState(cid);
                        return s == Alongside || s == NearbyBehind;
                    },
                };
                ev.Data["pool"] = pool;
                ev.Data["cls"] = t.SayCls;
                ev.Data["driver"] = t.Driver;
                bus.Push(ev);
            }
            else if (t.State == NearbyBehind)
            {
                var ev = new RadioEvent
                {
                    Type = EventTypes.TrafficClose,
                    Priority = _gameSpot ? Priority.High : Priority.Critical,
                    DedupKey = "near_" + cid,
                    Ttl = 4.0,
                    Tone = tone,
                    BridgeTopic = BridgeCar(t) + " 차량이 뒤 50m 안에 붙었다. " + RelContext(t),
                    ValidFn = () =>
                    {
                        string s = CarState(cid);
                        return s == NearbyBehind || s == Alongside;
                    },
                };
                ev.Data["pool"] = "nearby_behind";
                ev.Data["cls"] = t.SayCls;
                ev.Data["driver"] = t.Driver;
                bus.Push(ev);
            }
            else if (t.State == Approaching)
            {
                int eta = t.Rate.HasValue && t.Rate.Value != 0
                    ? Math.Max((int)Math.Round(-t.GapM / t.Rate.Value,
                                               MidpointRounding.ToEven), 1)
                    : 4;
                var ev = new RadioEvent
                {
                    Type = EventTypes.TrafficApproach,
                    Priority = Priority.Critical,
                    DedupKey = "appr_" + cid,
                    Ttl = 5.0,
                    Tone = tone,
                };
                ev.Data["cls"] = t.SayCls;
                ev.Data["gap_sec"] = Math.Min(eta, 6);
                bus.Push(ev);
            }
            else if (t.State == NearbyAhead)
            {
                if (old == Alongside)
                {
                    var ev = new RadioEvent
                    {
                        Type = EventTypes.TrafficUpdate,
                        Priority = Priority.High,
                        DedupKey = "passed_" + cid,
                        Ttl = 6.0,
                        Tone = "casual",
                        ValidFn = () => CarState(cid) == NearbyAhead,
                    };
                    ev.Data["pool"] = "pass_complete";
                    ev.Data["cls"] = t.SayCls;
                    bus.Push(ev);
                }
                else
                {
                    var ev = new RadioEvent
                    {
                        Type = EventTypes.TrafficUpdate,
                        Priority = Priority.High,
                        DedupKey = "bm_" + cid,
                        Ttl = 8.0,
                        Tone = tone,
                        BridgeTopic = "전방에 백마커(" + BridgeCar(t) + ", 랩 차이 "
                                      + Math.Abs(t.LapDelta).ToString("F0")
                                      + "랩)를 잡았다. 무리 없는 추월 조언을 짧게.",
                        ValidFn = () =>
                        {
                            string s = CarState(cid);
                            return s == NearbyAhead || s == Alongside;
                        },
                    };
                    ev.Data["pool"] = "backmarker_ahead";
                    ev.Data["cls"] = t.SayCls;
                    bus.Push(ev);
                }
            }
            else if (t.State == Far)
            {
                var ev = new RadioEvent
                {
                    Type = EventTypes.TrafficUpdate,
                    Priority = Priority.Normal,
                    DedupKey = "drop_" + cid,
                    Ttl = 10.0,
                    Tone = "casual",
                    ValidFn = () => CarState(cid) == Far,
                };
                ev.Data["pool"] = "dropped";
                ev.Data["cls"] = t.SayCls;
                bus.Push(ev);
            }
        }

        // -- 다중 차량 종합 ------------------------------------------------------

        private void EmitMulti(List<CarTrack> active, double now, EventBus bus)
        {
            foreach (CarTrack t in active)
                Mark(t, now);
            string message = ComposeMulti(active);
            if (message == null)
                return;
            var ev = new RadioEvent
            {
                Type = EventTypes.TrafficMulti,
                Priority = Priority.Critical,
                Message = message,
                DedupKey = "multi",
                Ttl = 4.0,
                Tone = "urgent",
                BridgeTopic = "여러 대가 동시에 얽힌 트래픽 상황: " + message,
                ValidFn = () =>
                {
                    int n = 0;
                    foreach (CarTrack t in _tracks.Values)
                    {
                        if (ThreatRank(t.State) >= 1)
                            n++;
                    }
                    return n >= 2;
                },
            };
            bus.Push(ev);
        }

        private static string ComposeMulti(List<CarTrack> active)
        {
            // 종합 문장의 재료는 무전 호칭 — 같은 클래스 차는 "" → 중립어 "car"
            var cars = new List<MultiCar>(active.Count);
            foreach (CarTrack t in active)
                cars.Add(new MultiCar { State = t.State, Cls = t.SayCls, Side = t.Side });
            return ComposeMulti(cars);
        }

        /// <summary>다중 차량 문장의 재료 — 상태·무전 호칭(같은 클래스면 "")·측면 (traffic.MultiCar).</summary>
        public sealed class MultiCar
        {
            public string State;
            public string Cls;
            public string Side;
        }

        /// <summary>
        /// 같은 상태의 차량들을 한 절로 합치고(클래스별 카운트), 위협도 순 상위 2개 절만
        /// 한 문장으로 — 순수 조립 (traffic.compose_multi 미러, 커버리지 퍼즈가 부른다).
        /// </summary>
        public static string ComposeMulti(IList<MultiCar> active)
        {
            var byState = new Dictionary<string, List<MultiCar>>();
            foreach (MultiCar t in active)
            {
                List<MultiCar> list;
                if (!byState.TryGetValue(t.State, out list))
                {
                    list = new List<MultiCar>();
                    byState[t.State] = list;
                }
                list.Add(t);
            }

            var clauses = new List<string>();
            foreach (string st in new[] { Alongside, NearbyBehind, Approaching })
            {
                List<MultiCar> cars;
                if (!byState.TryGetValue(st, out cars) || clauses.Count >= 2)
                    continue;
                if (st == Alongside)
                {
                    string key = cars[0].Side == "left" ? "multi_alongside_left"
                        : cars[0].Side == "right" ? "multi_alongside_right"
                        : "multi_alongside";
                    clauses.Add(Messages.Get(key,
                        "cls", Messages.MultiClassName(cars[0].Cls)));
                }
                else if (cars.Count > SpeechDomain.MultiMaxCars)
                {
                    // 4대 이상은 대수 조합 대신 "여러 대" (음성 팩은 3대까지 조합)
                    clauses.Add(Messages.Get(st == NearbyBehind
                        ? "multi_behind_many" : "multi_closing_many"));
                }
                else if (st == NearbyBehind)
                {
                    clauses.Add(Messages.Get("multi_behind", "names", NamesOf(cars)));
                }
                else
                {
                    clauses.Add(Messages.Get("multi_closing", "names", NamesOf(cars)));
                }
            }
            if (clauses.Count == 0)
                return null;
            bool aheadFree = true;
            foreach (MultiCar t in active)
            {
                if (t.State == NearbyAhead)
                {
                    aheadFree = false;
                    break;
                }
            }
            string tail = (aheadFree && clauses.Count >= 2)
                ? Messages.Get("multi_ahead_clear") : "";
            return string.Join(". ", clauses) + "." + tail;
        }

        private static string NamesOf(List<MultiCar> cars)
        {
            // 파이썬 dict 삽입 순서 재현: 키 순서 리스트 + 카운트
            var order = new List<string>();
            var counts = new Dictionary<string, int>();
            foreach (MultiCar c in cars)
            {
                string key = Messages.MultiClassName(c.Cls);
                if (!counts.ContainsKey(key))
                {
                    counts[key] = 0;
                    order.Add(key);
                }
                counts[key]++;
            }
            var pairs = new List<KeyValuePair<string, int>>(order.Count);
            foreach (string name in order)
                pairs.Add(new KeyValuePair<string, int>(name, counts[name]));
            return Messages.MultiNames(pairs);
        }
    }
}
