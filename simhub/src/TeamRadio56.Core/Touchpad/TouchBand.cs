using System;
using System.Globalization;

namespace TeamRadio56.Core.Touchpad
{
    /// <summary>
    /// 버튼박스 상태 띠에 보낼 값. 값은 칸 단위로 끊어 담는다(같은 칸이면 같은 JSON → 서버가 안 보냄).
    /// 모르는 값은 -1 (델타는 null) — 페이지는 그 표시를 비워 둔다.
    /// </summary>
    public sealed class TouchBand
    {
        /// <summary>회전수, 최고 회전수 대비 % (0~100)</summary>
        public int Rpm = -1;
        /// <summary>시프트 시점(97% 이상)</summary>
        public bool Shift;
        /// <summary>세션 베스트 대비 델타(초), 0.05초 단위</summary>
        public double? Delta;
        /// <summary>남은 연료 % (0~100)</summary>
        public int Fuel = -1;
        /// <summary>남은 연료로 갈 수 있는 랩 수, 0.1 단위</summary>
        public double FuelLaps = -1;
        /// <summary>스로틀·브레이크 % (5 단위)</summary>
        public int Throttle = -1, Brake = -1;
        /// <summary>TC·ABS 개입 중</summary>
        public bool Tc, Abs;
        /// <summary>지금 깃발: yellow, blue, white, black, red, chequered, orange 또는 ""</summary>
        public string Flag = "";

        public static int Percent(double value, double max, int step = 1)
        {
            if (double.IsNaN(value) || double.IsNaN(max) || max <= 0)
                return -1;
            double pct = Math.Max(0, Math.Min(100, value / max * 100));
            return (int)(Math.Round(pct / step) * step);
        }

        public string ToJson()
        {
            var ci = CultureInfo.InvariantCulture;
            string flag = new string((Flag ?? "").ToLowerInvariant().ToCharArray()).Trim();
            foreach (char ch in flag)
                if (ch < 'a' || ch > 'z')
                    return Bad();
            string delta = Delta.HasValue && !double.IsNaN(Delta.Value)
                ? (Math.Round(Math.Max(-9.95, Math.Min(9.95, Delta.Value)) * 20) / 20).ToString("0.00", ci)
                : "null";
            return "{\"band\":{\"rpm\":" + Clamp(Rpm)
                 + ",\"shift\":" + (Shift ? "true" : "false")
                 + ",\"delta\":" + delta
                 + ",\"fuel\":" + Clamp(Fuel)
                 + ",\"laps\":" + (FuelLaps < 0 || double.IsNaN(FuelLaps) ? "-1" : (Math.Round(Math.Min(FuelLaps, 999) * 10) / 10).ToString("0.0", ci))
                 + ",\"thr\":" + Clamp(Throttle)
                 + ",\"brk\":" + Clamp(Brake)
                 + ",\"tc\":" + (Tc ? "true" : "false")
                 + ",\"abs\":" + (Abs ? "true" : "false")
                 + ",\"flag\":\"" + flag + "\"}}";
        }

        private string Bad()
        {
            Flag = "";
            return ToJson();
        }

        private static int Clamp(int v)
        {
            return v < 0 ? -1 : Math.Min(100, v);
        }
    }
}
