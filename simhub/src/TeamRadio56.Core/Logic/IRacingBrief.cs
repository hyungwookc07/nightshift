using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// iRacing 첫 브리핑 — 세션마다 한 번, 엔지니어가 이어서 말하듯. 출발 전에는 시간이 있으니 순위·길이·
    /// 참가자 수준·노면·연료·출발 방식을 다 말하되, 모르는 값은 그 문장을 뺀다 (그리드 순위, 소모량).
    /// </summary>
    public sealed class IRacingBrief
    {
        /// <summary>연료가 끝까지 간다/못 간다고 말할 여유 — 그 사이면 리터만 말한다.</summary>
        public const double FuelGood = 1.03, FuelShort = 0.95;

        private string _car = "";
        private double _burn, _lapSec;

        private int? _type;
        private string _track = "";
        private double _et;

        /// <summary>앞 스냅샷과 다른 세션인가 (종류·트랙이 바뀌었거나 시계가 뒤로 갔다).</summary>
        public bool NewSession(Snapshot snap)
        {
            SessionInfo s = snap.Session;
            bool changed = _type.HasValue
                && (s.SessionType != _type.Value || s.Track != _track || s.CurrentEt < _et - 30);
            _type = s.SessionType;
            _track = s.Track;
            _et = s.CurrentEt;
            return changed;
        }

        private static string CarKey(Snapshot snap)
        {
            VehicleInfo me = snap.PlayerScoring();
            return me == null ? "" : snap.Session.Track + "|" + me.VehicleName;
        }

        /// <summary>최근 유효 랩의 소모량과 페이스 — 두 랩은 있어야 믿는다.</summary>
        public void Learn(RaceState state, Snapshot snap)
        {
            double burn = 0;
            int n = 0;
            foreach (LapRecord l in state.RecentLaps(3))
            {
                if (l.FuelUsed < 0.05)
                    continue;
                burn += l.FuelUsed;
                n++;
            }
            double? lap = state.BaselineLapTime();
            if (n < 2 || !lap.HasValue)
                return;
            _car = CarKey(snap);
            _burn = burn / n;
            _lapSec = lap.Value;
        }

        /// <summary>완주에 드는 연료(리터) — 출발 전 페이스 랩과 시계가 끝난 뒤의 마지막 랩까지. 모르면 null.</summary>
        private double? FuelNeed(Snapshot snap)
        {
            if (_burn <= 0 || _car != CarKey(snap))
                return null;
            SessionInfo s = snap.Session;
            double laps = double.MaxValue;
            if (s.MaxLaps > 0 && s.MaxLaps < IRacingSessionInfo.UnlimitedLaps)
                laps = s.MaxLaps;
            if (s.LengthSec > 0)
                laps = Math.Min(laps, Math.Ceiling(s.LengthSec / _lapSec) + 1);
            if (laps == double.MaxValue)
                return null;
            return (laps + (s.StandingStart ? 0 : 1)) * _burn;
        }

        public string Compose(SessionBriefer.BriefingInputs b, Snapshot snap)
        {
            string seed = SessionBriefer.Seed(b);
            var parts = new List<string>();
            Action<string, object[]> v = (key, kv) => parts.Add(Messages.Variant(key, seed, kv));
            var none = new object[0];
            SessionInfo s = snap.Session;
            string kind = SessionBriefer.SessionKind(b.SessionType);
            if (kind != "race")
            {
                // 연습·퀄리·웜업은 여는 말만 바꾸고 나머지는 그대로 (런 계획·트랙 리미트)
                if (!b.MidJoin)
                    v("eng_open_" + kind, none);
                foreach (KeyValuePair<string, string> p in SessionBriefer.ComposeParts(b))
                {
                    if (b.MidJoin || !p.Key.StartsWith("brief_open_", StringComparison.Ordinal))
                        parts.Add(p.Value);
                }
                return string.Join(" ", parts);
            }

            bool mid = b.MidJoin;
            v(mid ? "eng_open_race_mid" : "eng_open_race", none);
            VehicleInfo me = snap.PlayerScoring();
            int place = !mid ? s.GridClassPlace : me != null && me.Place > 0 ? b.ClassPlace : 0;
            if (place > 0 && place <= SpeechDomain.BriefPosMax)
                v(mid ? "brief_grid_mid" : "eng_grid", new object[] { "cp", place });
            Length(b, s, v, parts);
            if (!mid)
            {
                if (b.ClsCount >= SpeechDomain.BriefCarsMin && b.ClsCount <= SpeechDomain.BriefCarsMax)
                    parts.Add(Messages.Get("brief_cars", "n", b.ClsCount));
                if (s.FieldStrength >= SpeechDomain.EngSofMin && s.FieldStrength <= SpeechDomain.EngSofMax)
                {
                    v("eng_sof", new object[] { "sf", s.FieldStrength });
                    if (s.RatingRank > 0 && s.RatingRank <= SpeechDomain.BriefPosMax)
                        v("eng_rated", new object[] { "cp", s.RatingRank });
                }
            }
            if (b.TrackTemp > 0 && SpeechDomain.BriefTempOk(b.TrackTemp))
                v("brief_temp", new object[] { "t", b.TrackTemp });
            if (b.Raining >= 0.05)
                v("brief_rain", none);

            double? need = mid ? null : FuelNeed(snap);
            if (need.HasValue && b.Fuel >= need.Value * FuelGood)
                v("eng_fuel_good", none);
            else if (need.HasValue && b.Fuel > 0 && b.Fuel < need.Value * FuelShort)
                v("eng_fuel_stop", none);
            else if (b.Fuel > 0 && SpeechDomain.BriefFuelOk(b.Fuel))
                v("brief_fuel", new object[] { "f", b.Fuel });

            if (mid)
            {
                v("brief_close_mid", none);
                return string.Join(" ", parts);
            }
            v(s.StandingStart ? "eng_standing" : "eng_rolling", none);
            if (b.StartSpotterSec > 0)
                v("brief_start_spotter", none);
            v("eng_close_race", none);
            return string.Join(" ", parts);
        }

        /// <summary>
        /// 레이스 길이. 출발 전 남은 시간은 그리드 대기 시계일 수 있어서 세션 정보의 전체 길이를 쓰고,
        /// 중간 합류만 남은 시간을 쓴다.
        /// </summary>
        private static void Length(SessionBriefer.BriefingInputs b, SessionInfo s,
                                   Action<string, object[]> v, List<string> parts)
        {
            double sec = b.MidJoin ? b.EndEt - b.CurEt : s.LengthSec;
            bool laps = b.MaxLaps > 0 && b.MaxLaps <= SpeechDomain.BriefLapsMax;
            // 랩제 레이스에도 시간 상한이 붙어 온다 — 랩이 정해져 있으면 랩으로
            if (laps && !b.MidJoin)
            {
                parts.Add(b.MaxLaps == 1 ? Messages.Get("brief_lap") : Messages.Get("brief_laps", "n", b.MaxLaps));
                return;
            }
            if (laps || b.EndEt <= 0 && b.MidJoin || sec <= 0)
                return;
            int minutes = Math.Max((int)Math.Round(sec / 60, MidpointRounding.ToEven), 1);
            if (minutes <= SpeechDomain.BriefMinutesMax)
                v(b.MidJoin ? "brief_len_remaining" : "eng_race_len",
                  new object[] { "length", Messages.BriefLengthText(minutes) });
        }

        /// <summary>새 문장이 팩에 없을 때 대신 말할 예전 브리핑 — 모르는 순위와 틀린 포메이션 안내는 뺀다.</summary>
        public string OldText(SessionBriefer.BriefingInputs b, Snapshot snap)
        {
            bool race = SessionBriefer.SessionKind(b.SessionType) == "race";
            VehicleInfo me = snap.PlayerScoring();
            if (race && !b.MidJoin)
            {
                b.ClassPlace = snap.Session.GridClassPlace;
                b.CurEt = 0;
                b.EndEt = snap.Session.LengthSec;
            }
            else if (race && (me == null || me.Place <= 0))
                b.ClassPlace = 0;
            var parts = new List<string>();
            foreach (KeyValuePair<string, string> p in SessionBriefer.ComposeParts(b))
            {
                if (p.Key != "brief_formation" || !snap.Session.StandingStart)
                    parts.Add(p.Value);
            }
            return string.Join(" ", parts);
        }
    }
}
