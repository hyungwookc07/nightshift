using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// analyzers/pace.py 포팅 — 랩 완료 시 페이스/갭 분석.
    /// 평소(중앙값) 대비 유의미한 랩타임 편차, 갭 변화율, 배틀 문맥
    /// 갭 리포트만 이벤트로 낸다. 그 외엔 침묵.
    /// </summary>
    public sealed class PaceAnalyzer
    {
        private const int MinLapsForBaseline = 4;
        private const double BattleReportGapSec = 10.0;
        private const double BattleMinChangeSec = 0.3;

        private readonly double _paceDelta;
        private readonly double _gapRate;
        private readonly Dictionary<string, double> _lastReport =
            new Dictionary<string, double>();

        private volatile LiveGaps _live;     // 마지막 틱 (iRacing) — 보이스 스레드가 말하기 직전에 읽는다

        /// <summary>매 틱 — 갭 콜이 큐에서 기다리는 사이 바뀐 값을 말하게.</summary>
        public void OnTick(Snapshot snap)
        {
            _live = snap.Session.LiveGaps;
        }

        /// <summary>말하기 직전 — 상대가 바뀌었으면 버리고, 같으면 지금 갭으로 고친다.</summary>
        private Func<bool> Refresh(Dictionary<string, object> data)
        {
            LiveGaps then = _live;
            if (then == null)
                return null;
            bool ahead = (string)data["who"] == "ahead";
            int id = ahead ? then.AheadId : then.BehindId;
            return () =>
            {
                LiveGaps now = _live;
                double gap = now == null ? -1 : ahead ? now.Ahead : now.Behind;
                if (now == null || (ahead ? now.AheadId : now.BehindId) != id || gap < 0)
                    return false;
                data["gap"] = Math.Round(gap, 1);
                return true;
            };
        }

        public PaceAnalyzer(double paceDeltaSec = 0.7, double gapChangeSecPerLap = 0.4)
        {
            _paceDelta = paceDeltaSec;
            _gapRate = gapChangeSecPerLap;
        }

        public void Reset()
        {
            _lastReport.Clear();
            _live = null;
        }

        /// <summary>pace.comment_direction — 랩타임 편차 콜 방향 ("slower"/"faster").
        /// 임계 미만이거나 10초 이상(피트/스핀/FCY 랩, 무의미한 값)이면 null. 퍼즈가 같은 함수를 부른다.</summary>
        public static string CommentDirection(double delta, double threshold)
        {
            if (Math.Abs(delta) < threshold || !SpeechDomain.PaceOk(Math.Round(delta, 3)))
                return null;
            return delta > 0 ? "slower" : "faster";
        }

        /// <summary>pace.gap_candidate — 갭 콜 후보 (말할 값으로 반올림). 랩당 10초 이상 변화는
        /// 피트/FCY 산물이라 null — 고르기 전에 거른다. 퍼즈가 같은 함수를 부른다.</summary>
        public static Dictionary<string, object> GapCandidate(string who, double gap, double rate)
        {
            var c = new Dictionary<string, object>
            {
                { "who", who },
                { "gap", Math.Round(gap, 1) },
                { "rate", Math.Round(rate, 2) },
            };
            return SpeechDomain.GapRateOk((double)c["rate"]) ? c : null;
        }

        public void OnLap(RaceState state, Snapshot snap, EventBus bus, LapRecord lap)
        {
            if (!lap.Valid || state.RaceOver)
                return;                      // 피니시 랩·쿨다운 랩의 페이스/갭 코멘트는 무의미
            var valid = new List<LapRecord>();
            foreach (LapRecord l in state.Laps)
            {
                if (l.Valid)
                    valid.Add(l);
            }
            bool baselineReady = valid.Count >= MinLapsForBaseline;
            // iRacing 스프린트는 열 랩 남짓이라 갭은 두 번째 랩부터 — 평소 페이스 비교만 기다린다
            if (!baselineReady && !(state.IsRace && Sims.IsIRacing(snap)))
                return;

            // 방금 랩을 제외한 최근 유효 랩들의 중앙값 = 평소 페이스
            var prior = new List<double>();
            if (!baselineReady)
                prior.Add(lap.LapTime);
            int start = Math.Max(valid.Count - 1 - 5, 0);
            for (int i = start; i < valid.Count - 1; i++)
                prior.Add(valid[i].LapTime);
            prior.Sort();
            double baseline = prior[prior.Count / 2];
            double delta = lap.LapTime - baseline;

            string direction = baselineReady ? CommentDirection(delta, _paceDelta) : null;
            if (direction != null)
            {
                var ev = new RadioEvent
                {
                    Type = EventTypes.PaceComment,
                    Priority = Priority.Normal,
                    DedupKey = "pace_" + lap.LapNumber,
                };
                ev.Data["lap"] = lap.LapNumber;
                ev.Data["lap_time"] = lap.LapTime;
                ev.Data["baseline"] = Math.Round(baseline, 3);
                ev.Data["delta"] = Math.Round(delta, 3);
                ev.Data["place"] = lap.Place;
                ev.Data["direction"] = direction;
                bus.Push(ev);
            }

            Dictionary<string, object> gapEv = GapTrend(valid) ?? BattleReport(valid);
            if (gapEv != null)
            {
                _lastReport[(string)gapEv["who"]] = (double)gapEv["gap"];
                bus.Push(new RadioEvent
                {
                    Type = EventTypes.GapComment,
                    Priority = Priority.Normal,
                    Data = gapEv,
                    ValidFn = Refresh(gapEv),
                    DedupKey = "gap_" + lap.LapNumber,
                });
            }
        }

        /// <summary>최근 3랩 갭 변화율 (초/랩). 큰 쪽 하나만.</summary>
        private Dictionary<string, object> GapTrend(List<LapRecord> valid)
        {
            if (valid.Count < 3)
                return null;
            LapRecord a = valid[valid.Count - 3];
            LapRecord c = valid[valid.Count - 1];

            var candidates = new List<Dictionary<string, object>>();
            foreach (string who in new[] { "ahead", "behind" })
            {
                double g0 = who == "ahead" ? a.GapAhead : a.GapBehind;
                double g1 = who == "ahead"
                    ? valid[valid.Count - 2].GapAhead : valid[valid.Count - 2].GapBehind;
                double g2 = who == "ahead" ? c.GapAhead : c.GapBehind;
                bool isAhead = who == "ahead";
                if (!GapTrends.Same(a, c, isAhead) || !GapTrends.Same(valid[valid.Count - 2], c, isAhead))
                    continue;                       // 상대가 바뀌었다
                if (g0 < 0 || g1 < 0 || g2 < 0)     // 갭 정보 없음
                    continue;
                double rate = (g2 - g0) / 2.0;
                if (Math.Abs(rate) >= _gapRate)
                {
                    Dictionary<string, object> cand = GapCandidate(who, g2, rate);
                    if (cand != null)
                        candidates.Add(cand);
                }
            }
            if (candidates.Count == 0)
                return null;
            Dictionary<string, object> best = candidates[0];
            for (int i = 1; i < candidates.Count; i++)
            {
                if (Math.Abs((double)candidates[i]["rate"]) > Math.Abs((double)best["rate"]))
                    best = candidates[i];
            }
            return best;
        }

        /// <summary>배틀 문맥 갭 리포트 — 10초 이내 앞/뒤차, 변화 있을 때만.</summary>
        private Dictionary<string, object> BattleReport(List<LapRecord> valid)
        {
            if (valid.Count < 2)
                return null;
            LapRecord prev = valid[valid.Count - 2];
            LapRecord cur = valid[valid.Count - 1];

            var candidates = new List<Dictionary<string, object>>();
            foreach (string who in new[] { "ahead", "behind" })
            {
                double g = who == "ahead" ? cur.GapAhead : cur.GapBehind;
                double p = who == "ahead" ? prev.GapAhead : prev.GapBehind;
                if (!(0 <= g && g <= BattleReportGapSec) || p < 0
                    || !GapTrends.Same(prev, cur, who == "ahead"))
                    continue;
                double last;
                if (_lastReport.TryGetValue(who, out last)
                    && Math.Abs(g - last) < BattleMinChangeSec)
                {
                    continue;    // 지난 리포트와 비슷하면 침묵
                }
                Dictionary<string, object> cand = GapCandidate(who, g, g - p);   // 최근 1랩 변화
                if (cand != null)
                    candidates.Add(cand);
            }
            if (candidates.Count == 0)
            {
                // 배틀에서 벗어난 쪽은 기억을 지워 다음 배틀 진입 때 다시 리포트
                foreach (string who in new[] { "ahead", "behind" })
                {
                    double g = who == "ahead" ? cur.GapAhead : cur.GapBehind;
                    if (!(0 <= g && g <= BattleReportGapSec))
                        _lastReport.Remove(who);
                }
                return null;
            }
            Dictionary<string, object> best = candidates[0];
            for (int i = 1; i < candidates.Count; i++)
            {
                if ((double)candidates[i]["gap"] < (double)best["gap"])
                    best = candidates[i];
            }
            return best;
        }
    }
}
