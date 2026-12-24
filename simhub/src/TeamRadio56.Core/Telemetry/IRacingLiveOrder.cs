using System;
using System.Collections.Generic;

namespace TeamRadio56.Core.Telemetry
{
    /// <summary>
    /// iRacing의 순위와 갭을 트랙 위치로 직접 잰다.
    ///
    /// 게임이 주는 CarIdxPosition은 그 차가 결승선을 넘을 때만, 그것도 몇 초 뒤에 바뀐다 — 라인에서
    /// 그 값을 말하면 한 랩 전 이야기다. 여기서는 차마다 진행 거리(랩)를 끊김 없이 이어 순위를 정하고,
    /// 갭은 "앞차가 지금 내가 있는 자리를 지나간 것이 몇 초 전인가"로 잰다 (타이밍 루프와 같은 뜻).
    ///
    /// 시간은 모두 세션 시계(SessionTime)다.
    /// </summary>
    public sealed class IRacingLiveOrder
    {
        /// <summary>갭을 잴 수 있는 가장 긴 시간 (초).</summary>
        public const double HistorySec = 120.0;
        private const double ReanchorSec = 2.0;      // 게임 랩 수와 어긋난 채 이만큼이면 게임을 따른다
        private const double MaxSpeedMs = 130.0;     // 이보다 빨리 움직였으면 견인·순간이동
        private const double SlowPitMs = 5.0;

        private sealed class Track
        {
            public double Pct;
            public double Prog;                      // 랩 단위 누적 진행 (라인마다 정수)
            public double T;
            public double? OffSince;
            public double? Finish;                   // 체커 뒤 라인 통과 — 순위용 고정 값
            public readonly List<KeyValuePair<double, double>> Hist = new List<KeyValuePair<double, double>>();
        }

        private readonly Dictionary<int, Track> _cars = new Dictionary<int, Track>();
        private int _finishSeq;

        public void Reset()
        {
            _cars.Clear();
            _finishSeq = 0;
        }

        /// <param name="lap">CarIdxLap — 시작한 랩 (그리드 0, 첫 랩 1)</param>
        /// <param name="pct">CarIdxLapDistPct</param>
        public void Observe(int id, double t, int lap, double pct, bool finished, double trackM)
        {
            if (pct < 0 || trackM <= 0)
                return;                              // 트랙에 없다 — 마지막 자리를 지킨다
            double expected = Math.Max(lap, 0) - 1 + pct;
            Track c;
            if (!_cars.TryGetValue(id, out c))
            {
                _cars[id] = c = new Track { Prog = expected };
            }
            else
            {
                double step = pct - c.Pct;
                step -= Math.Round(step);            // 라인을 넘으면 0.99 → 0.01
                double dt = t - c.T;
                if (dt <= 0)
                    return;
                if (Math.Abs(step) * trackM > MaxSpeedMs * dt + 20.0)
                {
                    c.Prog = expected;               // 견인·재접속
                    c.Hist.Clear();
                    c.OffSince = null;
                }
                else
                {
                    c.Prog += step;
                    // 랩 수는 라인을 넘는 순간 위치보다 먼저 또는 늦게 바뀐다 — 잠깐의 어긋남은 무시
                    double off = Math.Round(expected - c.Prog);
                    if (off == 0)
                        c.OffSince = null;
                    else if (!c.OffSince.HasValue)
                        c.OffSince = t;
                    else if (t - c.OffSince.Value >= ReanchorSec)
                    {
                        c.Prog += off;
                        for (int i = 0; i < c.Hist.Count; i++)
                            c.Hist[i] = new KeyValuePair<double, double>(c.Hist[i].Key, c.Hist[i].Value + off);
                        c.OffSince = null;
                    }
                }
            }
            c.Pct = pct;
            c.T = t;
            c.Hist.Add(new KeyValuePair<double, double>(t, c.Prog));
            int old = 0;
            while (old < c.Hist.Count && t - c.Hist[old].Key > HistorySec)
                old++;
            if (old > 50)
                c.Hist.RemoveRange(0, old);          // 틱마다 앞을 지우지 않게 모아서
            if (finished && !c.Finish.HasValue)
                c.Finish = Math.Round(c.Prog) + 1e-3 - 1e-6 * _finishSeq++;
        }

        /// <summary>
        /// 순위를 트랙 위 순서로 바꾼다. 내가 첫 랩을 마친 뒤부터 — 그 전에는 그리드 순위가 맞다.
        /// </summary>
        public bool Apply(List<VehicleInfo> vehicles, int playerId, double t, double trackM)
        {
            VehicleInfo me = vehicles.Find(v => v.Id == playerId);
            Track mine;
            if (me == null || me.TotalLaps < 1 || !_cars.TryGetValue(playerId, out mine) || mine.Prog < 1.0)
                return false;
            var order = vehicles.FindAll(v => v.Place > 0 || _cars.ContainsKey(v.Id));
            var key = new Dictionary<int, double>();
            foreach (VehicleInfo v in order)
            {
                Track c;
                key[v.Id] = _cars.TryGetValue(v.Id, out c) ? c.Finish ?? c.Prog : v.TotalLaps;
            }
            order.Sort((a, b) =>
            {
                int byKey = key[b.Id].CompareTo(key[a.Id]);
                return byKey != 0 ? byKey : (a.Place != b.Place ? a.Place.CompareTo(b.Place) : a.Id.CompareTo(b.Id));
            });
            for (int i = 0; i < order.Count; i++)
                order[i].Place = i + 1;
            for (int i = 0; i < order.Count; i++)
            {
                VehicleInfo v = order[i];
                v.TimeBehindNext = i > 0 ? Gap(order[i - 1], v, t, trackM) ?? 0.0 : 0.0;
                v.LapsBehindNext = i > 0 ? Math.Max((int)(key[order[i - 1].Id] - key[v.Id]), 0) : 0;
                v.TimeBehindLeader = i > 0 ? Gap(order[0], v, t, trackM) ?? v.TimeBehindLeader : 0.0;
            }
            return true;
        }

        /// <summary>앞차가 뒤차의 지금 자리를 지나간 지 몇 초인가. 잴 수 없으면 null.</summary>
        public double? Gap(VehicleInfo ahead, VehicleInfo behind, double t, double trackM)
        {
            Track a, b;
            if (!_cars.TryGetValue(ahead.Id, out a) || !_cars.TryGetValue(behind.Id, out b) || a.Hist.Count == 0)
                return null;
            double at = b.Prog;
            if (a.Prog < at)
                return 0.0;
            if (ahead.InPits)
            {
                // 피트에 선 시간까지 갭으로 세지 않는다 — 거리와 뒤차의 속도로
                double speed = Speed(b);
                return speed * trackM > SlowPitMs ? (a.Prog - at) / speed : (double?)null;
            }
            int lo = 0, hi = a.Hist.Count - 1;
            if (a.Hist[0].Value > at)
                return null;                         // 기록보다 멀다
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (a.Hist[mid].Value <= at)
                    lo = mid;
                else
                    hi = mid;
            }
            KeyValuePair<double, double> p = a.Hist[lo], q = a.Hist[hi];
            double span = q.Value - p.Value;
            double when = span > 1e-9 ? p.Key + (at - p.Value) / span * (q.Key - p.Key) : q.Key;
            return Math.Max(t - when, 0.0);
        }

        /// <summary>최근 10초 평균 속도 (랩/초).</summary>
        private static double Speed(Track c)
        {
            KeyValuePair<double, double> last = c.Hist[c.Hist.Count - 1];
            for (int i = c.Hist.Count - 1; i >= 0; i--)
            {
                if (last.Key - c.Hist[i].Key >= 10.0 || i == 0)
                    return last.Key > c.Hist[i].Key ? (last.Value - c.Hist[i].Value) / (last.Key - c.Hist[i].Key) : 0;
            }
            return 0;
        }

        /// <summary>같은 클래스의 바로 앞/뒤 차 (순위 기준, 아직 달리는 차)와의 갭. 없으면 null.</summary>
        public void ClassGaps(List<VehicleInfo> vehicles, VehicleInfo me, double t, double trackM, SessionInfo ses)
        {
            VehicleInfo ahead = null, behind = null;
            foreach (VehicleInfo v in vehicles)
            {
                if (v.Id == me.Id || v.Class != me.Class || v.Place <= 0 || v.FinishStatus != 0)
                    continue;
                if (v.Place < me.Place && (ahead == null || v.Place > ahead.Place))
                    ahead = v;
                if (v.Place > me.Place && (behind == null || v.Place < behind.Place))
                    behind = v;
            }
            ses.LiveGaps = new LiveGaps
            {
                AheadId = ahead != null ? ahead.Id : -1,
                BehindId = behind != null ? behind.Id : -1,
                Ahead = ahead != null ? Gap(ahead, me, t, trackM) ?? -1.0 : -1.0,
                Behind = behind != null ? Gap(me, behind, t, trackM) ?? -1.0 : -1.0,
                ClassPlace = 0,
            };
            int place = 1;
            foreach (VehicleInfo v in vehicles)
            {
                if (v.Class == me.Class && v.Place > 0 && v.Place < me.Place)
                    place++;
            }
            ses.LiveGaps.ClassPlace = place;
        }
    }
}
