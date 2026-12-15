using System;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Data
{
    /// <summary>
    /// Data 모듈 — 대시보드가 쓰는 계산 값. 플러그인이 틱(5 Hz)마다 공유 메모리 스냅샷을 넘기면
    /// 여기서 한 번 계산하고, 플러그인은 그대로 Nightshift.* 속성으로 낸다.
    ///
    /// 지금은 지난 틱을 기억할 필요가 없는 값만 있다: 이번 스냅샷 하나로 정해진다. 값을 모르면
    /// null — 추측해서 채우지 않는다 (대시는 그 칸을 `-` 로 둔다). 무전 모듈(Logic)과 따로
    /// 돈다: 팀라디오를 꺼도 나온다. Telemetry 말고는 Core 의 다른 모듈을 참조하지 않는다.
    /// </summary>
    public sealed class DashData
    {
        /// <summary>
        /// 내 차의 클래스 계열 — "Hypercar" "LMP2" "LMP3" "GTE" "GT3". 게임이 주는 클래스 문자열을
        /// 무전과 같은 규칙(VehicleClass)으로 묶는다. 모르는 클래스, 세션 밖이면 null.
        /// </summary>
        public string CarClass { get; private set; }

        /// <summary>연료 % — 남은 연료 / 연료 탱크 용량 × 100, 0.1 단위. 용량을 모르면 null.</summary>
        public double? FuelPct { get; private set; }

        /// <summary>
        /// 피트 리미터가 켜졌나. LMU·rF2 는 차의 mSpeedLimiter, iRacing 은 엔진 경고 비트.
        /// 내 차 텔레메트리가 없으면 null.
        /// </summary>
        public bool? PitLimiter { get; private set; }

        /// <summary>이번 세션 내 사고 포인트(인시). iRacing 만 — 다른 게임이나 모르면 null.</summary>
        public int? Incidents { get; private set; }

        /// <summary>세션 사고 포인트 한도. iRacing 만, 한도가 없거나("unlimited") 모르면 null.</summary>
        public int? IncidentLimit { get; private set; }

        public void Reset()
        {
            CarClass = null;
            FuelPct = null;
            PitLimiter = null;
            Incidents = null;
            IncidentLimit = null;
        }

        /// <summary>
        /// 이번 스냅샷으로 값을 다시 정한다. 속성은 다른 스레드에서 읽힐 수 있어 지역 변수로 다 계산한
        /// 뒤 한 번에 넣는다 — 지우고 채우는 사이에 읽혀 칸이 잠깐 `-` 로 깜빡이지 않게.
        /// </summary>
        public void Update(Snapshot snap)
        {
            string carClass = null;
            double? fuelPct = null;
            bool? pitLimiter = null;
            int? incidents = null, incidentLimit = null;

            if (snap != null && snap.InSession)
            {
                VehicleInfo me = snap.PlayerScoring();
                if (me != null)
                {
                    string cls = VehicleClass.Display(me.Class);
                    carClass = cls.Length > 0 ? cls : null;
                }
                PlayerInfo p = snap.Player;
                if (p != null)
                {
                    fuelPct = Percent(p.Fuel, p.FuelCapacity);
                    pitLimiter = p.SpeedLimiter;
                    incidents = p.Incidents;
                    incidentLimit = p.IncidentLimit;
                }
            }

            CarClass = carClass;
            FuelPct = fuelPct;
            PitLimiter = pitLimiter;
            Incidents = incidents;
            IncidentLimit = incidentLimit;
        }

        /// <summary>남은 양 / 용량 → 0..100 (0.1 단위). 용량이 없거나 값이 이상하면 null.</summary>
        public static double? Percent(double amount, double capacity)
        {
            if (!(capacity > 0) || double.IsInfinity(capacity) || !(amount >= 0) || double.IsInfinity(amount))
                return null;
            return Math.Round(Math.Min(100.0, amount / capacity * 100.0), 1);
        }
    }
}
