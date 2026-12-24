using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// iRacing에서만 도는 판단 — 앞차 사고, 내 사고 포인트, 베스트 랩.
    /// LMU 경로와 파이썬 대조에는 들어가지 않는다 (엔진이 iRacing 스냅샷일 때만 부른다).
    /// </summary>
    public sealed class IRacingAnalyzer
    {
        // 앞쪽 사고
        private const double MyRacingMs = 25.0;       // 내가 이만큼은 달릴 때만
        private const double CrawlMs = 8.5;           // 코스 위인데 30km/h 아래 — 가장 느린 헤어핀보다도 느리다
        private const double OffTrackMs = 22.0;       // 코스를 벗어난 채 80km/h 아래
        private const double TroubleHoldSec = 0.6;
        private const double LookAheadSec = 6.0, LookAheadMinM = 150.0, LookAheadMaxM = 500.0;
        private const double PileUpM = 150.0;         // 경고 거리 너머 이만큼까지는 같은 사고로 센다
        private const double GreenQuietSec = 15.0;    // 출발 직후 뒤섞임
        private const double CarRepeatSec = 60.0;
        private const double SampleSec = 0.35;        // 속도를 재는 간격
        // 사고 포인트 — 한 사고가 1x → 2x → 4x로 올라가므로 잠잠해진 뒤 한 번에
        private const double IncidentSettleSec = 2.5;

        private sealed class Car
        {
            public double T, Dist;
            public double? Speed;
            public bool Raced;                        // 달리는 걸 본 적 있다 (세워 둔 차 제외)
            public double? Since;
            public double? Said;
        }

        private readonly Dictionary<int, Car> _cars = new Dictionary<int, Car>();
        private double _greenT = double.MinValue;
        private int? _phase;
        private int? _inc, _incBase;
        private double _incT;
        private double _best = -1;
        // 순위 — 바뀐 채로 잠시 유지되면 그 자리에서
        private const double PlaceHoldSec = 3.0;
        private volatile int _place;                  // 말한(기준) 클래스 순위, 0 = 모름
        private volatile int _placeNow;
        private int _placeNew;
        private double _placeT;

        public void Reset()
        {
            _cars.Clear();
            _greenT = double.MinValue;
            _phase = null;
            _inc = _incBase = null;
            _best = -1;
            _place = _placeNow = _placeNew = 0;
        }

        public void OnTick(RaceState state, Snapshot snap, EventBus bus, bool lapTimesOn)
        {
            VehicleInfo me = snap.PlayerScoring();
            if (me == null || snap.Player == null)
                return;
            int phase = snap.Session.GamePhase;
            if (_phase.HasValue && _phase.Value != 5 && phase == 5)
                _greenT = snap.T;
            _phase = phase;
            bool race = snap.Session.SessionType >= 10;
            CheckAhead(snap, me, bus, phase);
            CheckPlace(state, snap, me, bus, phase);
            CheckIncidents(snap, bus, race, state.RaceOverNow(me));
            CheckBest(snap, me, bus, race, lapTimesOn);
        }

        private void CheckAhead(Snapshot snap, VehicleInfo me, EventBus bus, int phase)
        {
            double len = snap.Session.TrackLength;
            if (len <= 0)
                return;
            double now = snap.T;
            double my = snap.Player.SpeedKmh / 3.6;
            bool armed = phase == 5 && my >= MyRacingMs && !me.InPits && now - _greenT >= GreenQuietSec;
            double reach = Math.Min(Math.Max(my * LookAheadSec, LookAheadMinM), LookAheadMaxM);
            int trouble = 0;
            bool fresh = false;
            var said = new List<Car>();
            foreach (VehicleInfo v in snap.Vehicles)
            {
                if (v.IsPlayer)
                    continue;
                if (v.InPits || v.InGarage || v.FinishStatus != 0)
                {
                    _cars.Remove(v.Id);
                    continue;
                }
                Car c;
                if (!_cars.TryGetValue(v.Id, out c))
                {
                    _cars[v.Id] = new Car { T = now, Dist = v.LapDist };
                    continue;
                }
                double dt = now - c.T;
                if (dt >= SampleSec)
                {
                    double sp = Math.Abs(TrafficAnalyzer.WrapGap(v.LapDist - c.Dist, len)) / dt;
                    // 순간이동(견인·재접속)·끊긴 틱은 속도가 아니다
                    c.Speed = dt > 2.0 || sp > 130 ? (double?)null : sp;
                    c.T = now;
                    c.Dist = v.LapDist;
                    if (c.Speed.HasValue && c.Speed.Value >= MyRacingMs)
                        c.Raced = true;
                }
                bool bad = c.Raced && c.Speed.HasValue
                           && (c.Speed.Value < CrawlMs || (v.OffTrack && c.Speed.Value < OffTrackMs));
                if (!bad)
                {
                    c.Since = null;
                    continue;
                }
                if (!c.Since.HasValue)
                    c.Since = now;
                double gap = TrafficAnalyzer.WrapGap(v.LapDist - me.LapDist, len);
                if (now - c.Since.Value < TroubleHoldSec || gap <= 0 || gap > reach + PileUpM)
                    continue;
                trouble++;                           // 바로 뒤에 더 있으면 "여러 대"
                said.Add(c);
                if (gap <= reach && (!c.Said.HasValue || now - c.Said.Value >= CarRepeatSec))
                    fresh = true;
            }
            if (!armed || !fresh)
                return;
            var ev = new RadioEvent
            {
                Type = EventTypes.IncidentAhead,
                Priority = Priority.Critical,
                Tone = "urgent",
                Ttl = 3.0,
                Fallback = Messages.Get("stopped_hazard"),
            };
            ev.Data["pool"] = trouble >= 2 ? "incident_ahead_multi" : "incident_ahead";
            if (!bus.Push(ev))
                return;
            foreach (Car c in said)
                c.Said = now;
        }

        /// <summary>
        /// 클래스 순위 변동 — 결승선까지 기다리지 않는다. 나란히 달리며 뒤바뀌는 동안은 말하지 않고,
        /// 3초 유지되면 한 번. 내 피트 사이클과 코션은 기준만 새로 잡는다.
        /// </summary>
        private void CheckPlace(RaceState state, Snapshot snap, VehicleInfo me, EventBus bus, int phase)
        {
            LiveGaps live = snap.Session.LiveGaps;
            int now = live != null ? live.ClassPlace : 0;
            _placeNow = now;
            if (now == 0 || phase != 5 || me.InPits || me.InGarage || state.RaceOverNow(me))
            {
                _place = _placeNew = 0;
                return;
            }
            if (_place == 0)
                _place = now;
            if (now == _place)
            {
                _placeNew = 0;
                return;
            }
            if (now != _placeNew)
            {
                _placeNew = now;
                _placeT = snap.T;
                return;
            }
            if (snap.T - _placeT < PlaceHoldSec)
                return;
            string pool = now < _place ? "position_up" : "position_down";
            _place = now;
            _placeNew = 0;
            if (now > SpeechDomain.ClassPosMax)
                return;
            var ev = new RadioEvent
            {
                Type = EventTypes.PositionChange,
                Priority = Priority.Normal,
                DedupKey = "pos_" + now,
                Ttl = 15.0,
                Tone = "casual",
                ValidFn = () => _placeNow == now,     // 기다리는 사이 또 바뀌었으면 틀린 말
            };
            ev.Data["pool"] = pool;
            ev.Data["class_place"] = now;
            bus.Push(ev);
        }

        private void CheckIncidents(Snapshot snap, EventBus bus, bool race, bool over)
        {
            int? cur = snap.Player.Incidents;
            if (!cur.HasValue)
                return;
            if (!_inc.HasValue || cur.Value < _inc.Value)
            {
                _inc = _incBase = cur;               // 첫 값·세션 바뀜
                return;
            }
            if (cur.Value != _inc.Value)
            {
                _inc = cur;
                _incT = snap.T;
                return;
            }
            int delta = cur.Value - _incBase.Value;
            if (delta <= 0 || snap.T - _incT < IncidentSettleSec)
                return;
            _incBase = cur;
            if (!race || over)
                return;                              // 연습의 트랙 이탈마다 말하면 소음
            string text = IncidentText(delta, cur.Value, snap.Player.IncidentLimit);
            if (text == null)
                return;
            bus.Push(new RadioEvent
            {
                Type = EventTypes.IncidentPoints,
                Priority = Priority.Normal,
                Message = text,
                Ttl = 20.0,
            });
        }

        /// <summary>"4 incident points. 9 total. 8 left before the limit." — 한도는 가까울 때만.</summary>
        public static string IncidentText(int delta, int total, int? limit)
        {
            if (delta < 1 || delta > SpeechDomain.IncDeltaMax)
                return null;
            string text = delta == 1 ? Messages.Get("inc_point") : Messages.Get("inc_points", "n", delta);
            if (total > delta && total <= SpeechDomain.IncTotalMax)
                text += Messages.Get("inc_total", "n", total);
            int left = limit.HasValue ? limit.Value - total : 0;
            if (left >= 1 && left <= SpeechDomain.IncLeftMax)
                text += Messages.Get("inc_left", "n", left);
            return text;
        }

        private void CheckBest(Snapshot snap, VehicleInfo me, EventBus bus, bool race, bool lapTimesOn)
        {
            double best = me.BestLap, prev = _best;
            if (best <= 0)
                return;
            _best = best;
            // 첫 기록은 기준값. 레이스 초반은 매 랩이 베스트라 뺀다. 매 랩 랩타임을 켰으면 그쪽이 말한다
            if (prev <= 0 || best >= prev - 0.0005 || lapTimesOn || (race && me.TotalLaps < 4))
                return;
            string text = SpeechDomain.LaptimeInPack(best)
                ? StatusReporter.LaptimeText(best, true) : Messages.Get("pb_plain");
            int timed;
            bool fastest = RaceEnd.BestLapRank(snap, me, out timed) == 1 && timed >= 2;
            bus.Push(new RadioEvent
            {
                Type = EventTypes.BestLap,
                Priority = Priority.Normal,
                Message = fastest ? text + Messages.Get("fastest_class") : text,
                Fallback = fastest ? text : null,
                Ttl = 20.0,
            });
        }
    }
}
