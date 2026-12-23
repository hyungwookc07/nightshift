using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// iRacing 레이스 — 랩마다 갭·페이스·따라잡기를 따로 말하지 않고 엔지니어처럼 한마디로 묶는다.
    /// "Gap ahead, 1.9. You're three tenths quicker. You'll have him in 6 laps, no rush." — 결론·숫자·할 일 순서.
    /// 숫자는 모두 잰 값이고, 지난번과 달라진 게 없으면 조용히 있는다. (C#만 — iRacing은 플러그인 전용)
    /// </summary>
    public sealed class LapBrief
    {
        private const double NearSec = 10.0;            // 이 안쪽의 앞뒤차는 늘 관심사
        private const double SandwichSec = 1.5;         // 반대쪽 차도 이만큼 붙었으면 같이
        private const double NewsSec = 0.3;             // 지난번 말한 갭에서 이만큼 바뀌어야 새 소식
        private const double StillMaxSec = 3.0;         // "그대로"는 가까운 상대만
        private const int StillEveryLaps = 3;
        private const int CatchEveryLaps = 3;
        private const double FarTrendMin = 0.4;         // 먼 차는 랩당 이만큼 움직일 때만
        private const double CatchTrendMin = 0.3;

        private sealed class Told
        {
            public int Id;
            public double Gap;
            public int Lap;
            public int CatchLap = -100;
            public bool Closing;           // 좁혀진다고 말해 둔 상태
        }

        private sealed class Side
        {
            public bool Ahead;
            public int Id;
            public double Gap;
            public double? Trend;          // 이번 랩에 좁혀진 초 (+면 좁혀짐)
            public int CatchLaps;          // 0 = 말하지 않음
            public bool Still;
            public bool Stopped;           // 좁혀진다고 했는데 멈췄다 — 앞말을 이어받는다
            public double Score;
        }

        /// <summary>문장 하나 — 갭이 든 문장은 말하기 직전 값으로 다시 쓴다.</summary>
        private sealed class Part
        {
            public string Text;            // 갭 자리({eg})가 있으면 템플릿
            public bool HasGap, Ahead;
            public int Id;
        }

        private readonly Dictionary<bool, Told> _told = new Dictionary<bool, Told>();
        private readonly Dictionary<string, int> _turn = new Dictionary<string, int>();
        private volatile LiveGaps _live;

        public void OnTick(Snapshot snap)
        {
            _live = snap.Session.LiveGaps;
        }

        public void Reset()
        {
            _told.Clear();
            _turn.Clear();
            _live = null;
        }

        /// <param name="paceDirection">평소와 다른 랩이면 "faster"/"slower", 아니면 null.</param>
        public void OnLap(RaceState state, Snapshot snap, EventBus bus, LapRecord lap,
                          string paceDirection, double paceDelta)
        {
            _live = snap.Session.LiveGaps;
            int? left = state.RaceEnd.LapsLeft;
            Side main = Pick(state, lap, left);
            var parts = new List<Part>();

            // 남은 랩은 랩 수가 정해진 레이스에서만 — 시간제는 추정이라 말하지 않는다
            if (snap.Session.MaxLaps > 0 && snap.Session.MaxLaps < RaceEnd.LapLimitMax && left.HasValue
                && (left == 10 || left == 5 || left == 3 || left == 2))
                parts.Add(Fixed("eng_to_go", "er", Messages.LapsText(left.Value)));

            if (paceDirection == "faster" && (main == null || main.CatchLaps == 0))
                parts.Add(Fixed("eng_good_lap"));
            else if (paceDirection == "slower" && main == null && SpeechDomain.EngTenthsOk(paceDelta))
                parts.Add(Fixed("eng_slow_lap", "et", Messages.TenthsText(paceDelta)));

            if (main != null)
                AddSide(parts, lap, main);
            string text = Join(parts);
            if (text.Length == 0)
                return;

            var data = new Dictionary<string, object>();
            if (main != null)
            {
                data["who"] = main.Ahead ? "ahead" : "behind";
                data["gap"] = Math.Round(main.Gap, 1);
                data["rate"] = Math.Round(-(main.Trend ?? 0.0), 2);
                data["laps"] = main.CatchLaps;
            }
            var ev = new RadioEvent
            {
                Type = EventTypes.GapComment,
                Priority = Priority.Normal,
                Data = data,
                Message = text,
                DedupKey = "gap_" + lap.LapNumber,
                Ttl = 20.0,
            };
            ev.Fallback = OldWording(data);
            ev.ValidFn = () => Refresh(ev, parts, main);
            if (bus.Push(ev) && main != null)
            {
                Told t;
                if (!_told.TryGetValue(main.Ahead, out t) || t.Id != main.Id)
                    _told[main.Ahead] = t = new Told { Id = main.Id };
                t.Gap = main.Gap;
                t.Lap = lap.LapNumber;
                t.Closing = main.Trend.HasValue && main.Trend.Value >= 0.15;
                if (main.CatchLaps > 0)
                    t.CatchLap = lap.LapNumber;
            }
        }

        /// <summary>말할 상대 하나 — 곧 닿는 쪽, 그다음 가까운 쪽. 새 소식이 없으면 null.</summary>
        private Side Pick(RaceState state, LapRecord lap, int? lapsLeft)
        {
            Side best = null;
            foreach (bool ahead in new[] { true, false })
            {
                double gap = ahead ? lap.GapAhead : lap.GapBehind;
                if (gap < 0 || gap > SpeechDomain.EngGapMax)
                    continue;
                var s = new Side { Ahead = ahead, Id = ahead ? lap.AheadId : lap.BehindId, Gap = gap };
                int n = state.Laps.Count;
                if (n >= 2)
                {
                    LapRecord p = state.Laps[n - 2];
                    double g0 = ahead ? p.GapAhead : p.GapBehind;
                    if (p.Valid && g0 >= 0 && GapTrends.Same(p, lap, ahead))
                        s.Trend = g0 - gap;
                }
                double? closing = GapTrends.Closing(state.Laps, ahead);
                Told t;
                if (!_told.TryGetValue(ahead, out t) || t.Id != s.Id)
                    t = null;

                if (closing.HasValue && closing.Value >= CatchTrendMin && gap >= 1.0)
                {
                    Dictionary<string, object> c =
                        RivalAnalyzer.PaceData(ahead ? closing.Value : -closing.Value, gap, ahead);
                    int laps = c == null ? 0 : (int)c["laps"];
                    if (laps > 0 && !(lapsLeft.HasValue && laps > lapsLeft.Value)
                        && (t == null || lap.LapNumber - t.CatchLap >= CatchEveryLaps))
                        s.CatchLaps = laps;
                }
                s.Stopped = t != null && t.Closing && s.CatchLaps == 0 && s.Trend.HasValue && s.Trend.Value <= 0.05;
                bool far = gap > NearSec;
                if (far && s.CatchLaps == 0 && !(closing.HasValue && Math.Abs(closing.Value) >= FarTrendMin))
                    continue;
                if (t != null && s.CatchLaps == 0 && !s.Stopped && Math.Abs(gap - t.Gap) < NewsSec)
                {
                    if (gap > StillMaxSec || lap.LapNumber - t.Lap < StillEveryLaps)
                        continue;
                    s.Still = true;
                }
                s.Score = s.CatchLaps > 0 ? 100 - s.CatchLaps : s.Still ? -gap : 60 - gap;
                if (best == null || s.Score > best.Score)
                    best = s;
            }
            return best;
        }

        private void AddSide(List<Part> parts, LapRecord lap, Side s)
        {
            string who = s.Ahead ? "ahead" : "behind";
            Told t;
            bool again = _told.TryGetValue(s.Ahead, out t) && t.Id == s.Id
                         && lap.LapNumber - t.Lap <= CatchEveryLaps + 1;
            if (s.Stopped)
                parts.Add(Fixed("eng_stopped_" + who));
            parts.Add(GapPart((s.Still ? "eng_still_" : again ? "eng_now_" : "eng_") + who, s.Ahead, s.Id));

            double moved = Math.Abs(s.Trend ?? 0.0);
            if (!s.Still && !s.Stopped && moved >= 0.15 && SpeechDomain.EngTenthsOk(moved))
                parts.Add(Fixed((s.Trend > 0 ? "eng_closer_" : "eng_further_") + who,
                                "et", Messages.TenthsText(moved)));
            if (s.CatchLaps > 0)
                parts.Add(Fixed("eng_catch_" + who, "el", Messages.LapsText(s.CatchLaps)));

            double other = s.Ahead ? lap.GapBehind : lap.GapAhead;
            if (parts.Count <= 3 && other >= 0 && other <= SandwichSec)
                parts.Add(GapPart(s.Ahead ? "eng_behind" : "eng_ahead", !s.Ahead,
                                  s.Ahead ? lap.BehindId : lap.AheadId));
        }

        private Part GapPart(string key, bool ahead, int id)
        {
            return new Part { Text = Next(key), HasGap = true, Ahead = ahead, Id = id };
        }

        private Part Fixed(string key, params object[] slots)
        {
            return new Part { Text = Messages.Format(Next(key), slots) };
        }

        /// <summary>같은 말을 연달아 하지 않게 변형을 차례로 돌린다.</summary>
        private string Next(string key)
        {
            string[] v = Messages.VariantTemplates(key);
            int i;
            _turn.TryGetValue(key, out i);
            _turn[key] = i + 1;
            return v[i % v.Length];
        }

        /// <summary>문장들을 지금 갭으로 잇는다. 상대가 바뀐 문장은 뺀다.</summary>
        private string Join(List<Part> parts)
        {
            LiveGaps now = _live;
            var said = new List<string>();
            foreach (Part p in parts)
            {
                if (!p.HasGap)
                {
                    said.Add(p.Text);
                    continue;
                }
                double gap = GapOf(now, p.Ahead, p.Id);
                if (gap >= 0)
                    said.Add(Messages.Format(p.Text, new object[] { "eg", Messages.GapCallText(gap) }));
            }
            return string.Join(" ", said.ToArray());
        }

        /// <summary>말하기 직전 — 말하려던 상대가 바뀌었으면 버리고, 같으면 지금 갭으로 고친다.</summary>
        private bool Refresh(RadioEvent ev, List<Part> parts, Side main)
        {
            if (main != null)
            {
                double gap = GapOf(_live, main.Ahead, main.Id);
                if (gap < 0)
                    return false;
                ev.Data["gap"] = gap;
                ev.Fallback = OldWording(ev.Data);
            }
            ev.Message = Join(parts);
            return ev.Message.Length > 0;
        }

        private static double GapOf(LiveGaps g, bool ahead, int id)
        {
            if (g == null || (ahead ? g.AheadId : g.BehindId) != id)
                return -1;
            double v = ahead ? g.Ahead : g.Behind;
            return v < 0 || v > SpeechDomain.EngGapMax ? -1 : Math.Max(Math.Round(v, 1), 0.1);
        }

        /// <summary>새 문장이 아직 음성 팩에 없을 때 대신 말할 예전 갭 콜.</summary>
        private static string OldWording(Dictionary<string, object> data)
        {
            return data.ContainsKey("who") && SpeechDomain.GapRateOk((double)data["rate"])
                ? new VoiceRenderer().RenderDeterministic(new RadioEvent { Type = EventTypes.GapComment, Data = data })
                : null;
        }
    }
}
