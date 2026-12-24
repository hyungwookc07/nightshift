using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// race_end.py 포팅 — 레이스 종료(체커) 판단: 마지막 랩/남은 랩/내 피니시, 그리고
    /// 체커 뒤 무전의 순수 규칙 (체커 콜 등급·쿨다운 랩·레이스 요약).
    /// rF2/LMU: 시간제는 시계 0 이후 전체 1위(클래스 무관)가 라인을 넘을 때 체커, 나머지는 그 뒤
    /// 각자 첫 라인 통과에서 피니시. 랩제는 1위가 max_laps를 채울 때. 그래서 랩 다운·느린 클래스는
    /// 자기 페이스로 센 것보다 한 랩 더(또는 덜) 돈다. 페이즈 8은 '리더' 피니시다.
    /// </summary>
    public static class RaceEnd
    {
        public const int LapLimitMax = 100000;          // 시간제에선 max_laps에 INT_MAX가 들어온다
        public const double LeaderPaceMaxRatio = 1.2;   // 직전 랩이 베스트의 1.2배 초과(피트·FCY)면 베스트로
        public const double JustCrossedSec = 5.0;       // 랩 카운트는 넘어갔는데 lap_dist가 아직 안 감긴 순간
        public const double LateMinToLineSec = 10.0;    // 라인까지 이보다 가까우면 늦은 '마지막 랩'은 피니시와 겹친다
        public const int PhaseOver = 8;

        // 체커 뒤 무전 — 체커 콜 수락 시각(EndT)으로부터의 간격 (race_end.py POST_*)
        public const double PostCooldownSec = 7.0;
        public const double PostSummarySec = 20.0;
        public const double PostEps = 1e-6;
        public const int FinishHeldBand = 1;         // 스타트 대비 ±1계단은 '비슷'
        public const int FinishPlaceMax = SpeechDomain.ClassPosMax;

        /// <summary>
        /// 체커 콜 등급 (race_end.finish_call) — pool, startPlace(모르면 0), gained(올라온 계단).
        /// P1 → 클래스 우승/우승, P2~3 → 포디움, 스타트 모름 → result, ±1 → held, 그 밖 gained/lost,
        /// 범위 밖 순위 → plain.
        /// </summary>
        public static string FinishCall(int place, int start, bool multiclass,
                                        out int startPlace, out int gained)
        {
            startPlace = 0;
            gained = 0;
            if (place < 1 || place > FinishPlaceMax)
                return "race_end_plain";
            startPlace = start >= 1 && start <= FinishPlaceMax ? start : 0;
            gained = startPlace != 0 ? startPlace - place : 0;
            if (place == 1)
                return multiclass ? "race_end_class_win" : "race_end_win";
            if (place <= 3)
                return "race_end_podium";
            if (startPlace == 0)
            {
                gained = 0;
                return "race_end_result";
            }
            if (gained > FinishHeldBand)
                return "race_end_gained";
            if (gained < -FinishHeldBand)
                return "race_end_lost";
            return "race_end_held";
        }

        public static bool IsMulticlass(Snapshot snap)
        {
            var classes = new HashSet<string>(StringComparer.Ordinal);
            foreach (VehicleInfo v in snap.Vehicles)
                classes.Add(v.Class ?? "");
            return classes.Count > 1;
        }

        /// <summary>쿨다운 랩 콜 풀 (race_end.cooldown_pool).</summary>
        public static string CooldownPool(int stillRacing, bool faster)
        {
            if (faster)
                return "cooldown_lap_faster";
            return stillRacing > 0 ? "cooldown_lap_traffic" : "cooldown_lap";
        }

        /// <summary>(내 베스트 랩 클래스 순위 — 없으면 0, 베스트 랩 있는 동클래스 수(나 포함)) (race_end.best_lap_rank).</summary>
        public static int BestLapRank(Snapshot snap, VehicleInfo me, out int timed)
        {
            double mine = me.BestLap;
            timed = 0;
            int faster = 0;
            foreach (VehicleInfo v in snap.Vehicles)
            {
                if (v.Class != me.Class)
                    continue;
                if (v.BestLap > 0)
                    timed++;
                if (v.Id != me.Id && v.BestLap > 0 && v.BestLap < mine)
                    faster++;
            }
            return mine <= 0 ? 0 : 1 + faster;
        }

        /// <summary>레이스 요약 풀 (race_end.summary_pool).</summary>
        public static string SummaryPool(int rank, int timed, bool multiclass)
        {
            string sfx = multiclass ? "_class" : "";
            if (rank == 1 && timed >= 2)
                return "race_summary_fastest" + sfx;
            if (rank == 2 || rank == 3)
                return "race_summary_pace" + sfx;
            return "race_summary_debrief";
        }

        /// <summary>그린/FCY/체커 이후(리더만 끝남).</summary>
        public static bool IsRacingPhase(int p)
        {
            return p == 5 || p == 6 || p == 8;
        }

        public static double? LapPace(VehicleInfo v)
        {
            double last = v.LastLap, best = v.BestLap;
            if (last > 0 && (best <= 0 || last <= best * LeaderPaceMaxRatio))
                return last;
            if (best > 0)
                return best;
            return null;
        }

        public static double LapFrac(VehicleInfo v, double now, double trackLen, double pace)
        {
            double lse = v.LapStartEt;
            double f;
            if (trackLen > 0)
            {
                double d = v.LapDist;
                if (d < 0)
                    d += trackLen;
                f = d / trackLen;
                if (f > 0.5 && lse > 0 && 0 <= now - lse && now - lse < JustCrossedSec)
                    f = 0.0;
            }
            else if (lse > 0)
            {
                f = (now - lse) / pace;
            }
            else
            {
                f = 0.0;
            }
            return Math.Min(Math.Max(f, 0.0), 1.0);
        }

        public static bool FlagOut(Snapshot snap)
        {
            if (snap.Session.GamePhase == PhaseOver)
                return true;
            foreach (VehicleInfo v in snap.Vehicles)
            {
                if (v.FinishStatus == 1)
                    return true;
            }
            return false;
        }

        public static VehicleInfo RaceLeader(Snapshot snap)
        {
            VehicleInfo best = null;
            foreach (VehicleInfo v in snap.Vehicles)
            {
                if (v.Place <= 0 || v.FinishStatus != 0 || v.InGarage)
                    continue;      // DNF/DQ·차고 차는 체커를 받을 수 없다
                if (best == null || v.Place < best.Place
                    || (v.Place == best.Place && v.Id < best.Id))
                {
                    best = v;
                }
            }
            return best;
        }
    }

    /// <summary>race_end.py RaceEndTracker 포팅 — RaceState.Update 끝에서 매 틱 관측.</summary>
    public sealed class RaceEndTracker
    {
        public int? Lap;              // 마지막 Observe 때 내 total_laps (null=아직 관측 전)
        public int? LapsLeft;         // 마지막 라인 통과 기준 남은 랩(지금 랩 포함), 0=피니시
        public double? ChequeredEt;   // 리더 체커 시각 (처음 관측된 값)
        public bool Finished;
        public bool Out;              // 내 DNF/DQ
        public bool SeenUnfinished;
        // 콜 래치 — 트래커와 수명을 같이 해야 재시작(ET 되감기) 뒤 새 레이스에서 다시 부른다
        public int? FinalCalledFor;   // '마지막 랩'이 수락된 시점의 내 total_laps
        public bool EndCalled;
        public int Generation;        // Reset마다 증가 — 큐에 남은 콜이 이전 레이스 것인지 가린다
        // 스타트 클래스 순위 — 그린 전(그리드·포메이션) 마지막 관측값, 중간 합류면 null
        public int? StartClassPlace;
        public bool SeenGreen;
        // 체커 뒤 무전 — 체커 콜 수락 시각(snap.T)과 래치
        public double? EndT;
        public bool CooldownCalled;
        public bool SummaryCalled;
        public bool PitInCalled;

        private double? _crossT;
        private const double WhiteAfterCrossSec = 5.0;

        public bool FinalLap
        {
            get { return LapsLeft == 1 && !Finished; }
        }

        public void Reset()
        {
            Lap = null;
            LapsLeft = null;
            ChequeredEt = null;
            Finished = false;
            Out = false;
            SeenUnfinished = false;
            _crossT = null;
            FinalCalledFor = null;
            EndCalled = false;
            StartClassPlace = null;
            SeenGreen = false;
            EndT = null;
            CooldownCalled = false;
            SummaryCalled = false;
            PitInCalled = false;
            Generation++;
        }

        public void Observe(RaceState state, Snapshot snap, bool crossed)
        {
            VehicleInfo me = snap.PlayerScoring();
            if (me == null || !state.IsRace)
                return;
            SessionInfo ses = snap.Session;
            double now = ses.CurrentEt;
            int phase = ses.GamePhase;
            if (RaceEnd.IsRacingPhase(phase))
                SeenGreen = true;
            else if (!SeenGreen && phase < 5 && ses.GridClassPlace > 0)
                StartClassPlace = ses.GridClassPlace;
            else if (!SeenGreen && phase < 5 && me.Place > 0)
                StartClassPlace = RaceState.ClassPlaceOf(snap, me);
            if (!ChequeredEt.HasValue && RaceEnd.FlagOut(snap))
            {
                // 체커 차의 lap_start_et가 실제 통과 시각 — 같은 틱에 넘은 차들의 선후를 가른다
                double? first = null;
                foreach (VehicleInfo v in snap.Vehicles)
                {
                    if (v.FinishStatus == 1 && v.LapStartEt > 0
                        && (!first.HasValue || v.LapStartEt < first.Value))
                    {
                        first = v.LapStartEt;
                    }
                }
                ChequeredEt = first ?? now;
            }
            Lap = me.TotalLaps;
            int fs = me.FinishStatus;
            if (fs >= 2)
            {
                Out = true;
                LapsLeft = null;
            }
            if (Finished || Out)
                return;
            if (fs == 0 && RaceEnd.IsRacingPhase(phase))
                SeenUnfinished = true;
            if (fs == 1)
            {
                Finished = true;
                LapsLeft = 0;
                return;
            }
            // iRacing 화이트 플래그 — 라인을 넘은 직후 뜨면 지금 랩이 마지막이다 (추정보다 확실)
            if (crossed)
                _crossT = now;
            else if (ses.WhiteFlag && LapsLeft > 1 && _crossT.HasValue && now - _crossT.Value < WhiteAfterCrossSec)
            {
                // 깃발은 선두가 넘을 때 모두에게 보일 수 있다 — 선두가 내 뒤에 넘었으면 나는 한 랩이 더 있다
                VehicleInfo first = RaceEnd.RaceLeader(snap);
                if (first == null || first.Id == me.Id || first.LapStartEt <= _crossT.Value)
                    LapsLeft = 1;
            }
            if (!crossed || !RaceEnd.IsRacingPhase(phase))
                return;
            double lse = me.LapStartEt;
            double tCross = lse > 0 && 0 <= now - lse && now - lse < RaceEnd.JustCrossedSec
                ? lse : now;
            LapsLeft = Estimate(state, snap, me, tCross);
            if (ses.WhiteFlag && LapsLeft != 0)
                LapsLeft = 1;
            if (LapsLeft == 0)
                Finished = true;
        }

        /// <summary>
        /// iRacing 시간제 — 시계가 끝난 뒤 선두가 처음 라인을 넘을 때 화이트 플래그, 체커는 그다음 통과다
        /// (rF2·LMU보다 한 랩 길다). 남은 랩 = 지금 랩 포함.
        /// </summary>
        private static int? EstimateWhite(RaceState state, Snapshot snap, VehicleInfo me, VehicleInfo leader,
                                          double tCross)
        {
            double now = snap.Session.CurrentEt, endEt = snap.Session.EndEt;
            double? mine = state.BaselineLapTime() ?? RaceEnd.LapPace(me);
            if (leader.Id == me.Id)
            {
                if (tCross >= endEt)
                    return 1;
                return mine > 0 ? (int)Math.Ceiling((endEt - tCross) / mine.Value) + 1 : (int?)null;
            }
            double? lp = RaceEnd.LapPace(leader) ?? mine;
            if (!(lp > 0))
                return null;
            double pace = mine > 0 ? mine.Value : lp.Value;
            double next = now + (1.0 - RaceEnd.LapFrac(leader, now, snap.Session.TrackLength, lp.Value)) * lp.Value;
            int more;                                 // 다음 통과 뒤에 선두가 더 도는 랩
            if (leader.LapStartEt >= endEt)
                more = 0;                             // 선두는 이미 마지막 랩
            else if (next >= endEt)
                more = 1;
            else
                more = (int)Math.Ceiling((endEt - next) / lp.Value) + 1;
            double finish = next + more * lp.Value;
            double can = (finish - tCross) / pace;    // 선두가 체커를 받을 때까지 내가 도는 랩
            int sameLap = leader.TotalLaps + 1 + more - me.TotalLaps;
            // 선두와 같은 랩으로 끝나면 랩 수를 센다 — 페이스 추정의 소수점으로 한 랩 틀리지 않게
            return Math.Max(can > sameLap - 1 ? sameLap : (int)Math.Ceiling(can), 1);
        }

        private int? Estimate(RaceState state, Snapshot snap, VehicleInfo me, double tCross)
        {
            SessionInfo ses = snap.Session;
            double now = ses.CurrentEt, endEt = ses.EndEt, trackLen = ses.TrackLength;
            int maxLaps = ses.MaxLaps;
            bool timed = endEt > 0;
            bool lapLimited = 0 < maxLaps && maxLaps < RaceEnd.LapLimitMax;
            if (!(timed || lapLimited))
                return null;
            if (ChequeredEt.HasValue)     // 체커 뒤 통과면 피니시, 같은 틱에 리더보다 먼저면 마지막 랩
                return tCross >= ChequeredEt.Value ? 0 : 1;
            VehicleInfo leader = RaceEnd.RaceLeader(snap);
            bool leadMe = leader == null || leader.Id == me.Id;
            if (timed && !lapLimited && Sims.IsIRacing(snap))
                return EstimateWhite(state, snap, me, leadMe ? me : leader, tCross);
            if (leadMe)
            {
                if ((timed && tCross >= endEt) || (lapLimited && me.TotalLaps >= maxLaps))
                    return 0;
            }
            else if (timed && tCross >= endEt)
            {
                return 1;                 // 시계는 끝났고 리더는 아직 — 다음 통과가 피니시
            }
            double? p = state.BaselineLapTime();
            if (!p.HasValue || p.Value <= 0)
                p = RaceEnd.LapPace(me);
            if (!p.HasValue || p.Value <= 0)
                return lapLimited ? Math.Max(maxLaps - me.TotalLaps, 1) : (int?)null;
            double pace = p.Value;
            if (leadMe)
            {
                int c = int.MaxValue;
                if (timed)
                    c = Math.Min(c, (int)Math.Ceiling((endEt - tCross) / pace));
                if (lapLimited)
                    c = Math.Min(c, maxLaps - me.TotalLaps);
                return Math.Max(c, 1);
            }
            double lpace = RaceEnd.LapPace(leader) ?? pace;
            double nLead = now + (1.0 - RaceEnd.LapFrac(leader, now, trackLen, lpace)) * lpace;
            double fLead = double.MaxValue;
            if (timed)
            {
                fLead = Math.Min(fLead, nLead >= endEt
                    ? nLead
                    : nLead + Math.Ceiling((endEt - nLead) / lpace) * lpace);
            }
            if (lapLimited)
                fLead = Math.Min(fLead, nLead + Math.Max(maxLaps - leader.TotalLaps - 1, 0) * lpace);
            int laps = Math.Max((int)Math.Ceiling((fLead - tCross) / pace), 1);
            if (lapLimited)
                laps = Math.Min(laps, Math.Max(maxLaps - me.TotalLaps, 1));
            return laps;
        }
    }
}
