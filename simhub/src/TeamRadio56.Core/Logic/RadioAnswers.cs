using System;
using System.Collections.Generic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>버튼으로 물을 수 있는 것.</summary>
    public enum RadioAsk { None, Status, Fuel, Gaps }

    /// <summary>버튼 질문의 답 문장 — 순수 조립. Fallback은 옛 음성 팩에도 있는 짧은 답.</summary>
    public static class RadioAnswers
    {
        /// <summary>완주 연료 여유 (랩) — 반 랩은 남긴다.</summary>
        public const double FuelMarginLaps = 0.5;

        public static RadioEvent Build(RadioAsk ask, RaceState state, Snapshot snap,
                                       Dictionary<string, object> fuel)
        {
            VehicleInfo me = snap.PlayerScoring();
            if (me == null)
                return null;
            bool racing = state.IsRace && !state.RaceOverNow(me);
            double ahead = -1, behind = -1;
            if (racing)                               // 연습·퀄리의 갭은 베스트 랩 차이라 뜻이 다르다
                RaceState.SameClassGaps(snap, me, out ahead, out behind);
            int place = me.Place > 0 ? RaceState.ClassPlaceOf(snap, me) : 0;

            string text = null, fallback = null;
            switch (ask)
            {
                case RadioAsk.Fuel:
                    fallback = FuelText(fuel, false);
                    // 남은 랩은 지난 라인 통과 때 센 값 — 이번 랩에 이미 달린 만큼 뺀다
                    double len = snap.Session.TrackLength;
                    text = FuelText(fuel, racing, len > 0 ? Math.Min(Math.Max(me.LapDist / len, 0), 1) : 0);
                    break;
                case RadioAsk.Gaps:
                    text = StatusReporter.StatusText(0, ahead, behind, null, null, false);
                    break;
                case RadioAsk.Status:
                    text = StatusReporter.StatusText(place, ahead, behind, FuelLaps(fuel), null, false);
                    break;
            }
            return new RadioEvent
            {
                Type = EventTypes.Answer,
                Priority = Priority.High,
                Message = text ?? Messages.Get("ask_no_data"),
                Fallback = fallback != text ? fallback : null,
                Ttl = 15.0,
            };
        }

        /// <summary>온전히 달릴 수 있는 랩 수 — 내림 (7.6랩을 "8랩"이라고 하면 못 돌아온다).</summary>
        private static double? FuelLaps(Dictionary<string, object> fuel)
        {
            return fuel != null ? Math.Floor((double)fuel["fuel_laps"]) : (double?)null;
        }

        /// <summary>"Fuel 8 laps. Add 12 litres to finish." — 데이터가 없으면 null.</summary>
        public static string FuelText(Dictionary<string, object> fuel, bool toFinish, double lapDone = 0)
        {
            double? laps = FuelLaps(fuel);
            if (!laps.HasValue || !SpeechDomain.StatusFuelOk(laps.Value))
                return null;
            string text = Messages.Get("status_fuel", "n", Messages.LapsText(laps.Value));
            object left = fuel["race_laps_left"];
            if (!toFinish || left == null || (int)left <= 0)
                return text;
            double need = ((int)left - lapDone + FuelMarginLaps) * (double)fuel["burn_per_lap"] - (double)fuel["fuel_l"];
            if (need <= 0)
                return text + Messages.Get("fuel_to_end");
            int litres = (int)Math.Ceiling(need);
            return litres <= SpeechDomain.FuelAddMax ? text + Messages.Get("fuel_add", "n", litres) : text;
        }
    }
}
