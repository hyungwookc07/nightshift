using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TeamRadio56.Core.Data;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// --data-selftest [리플레이 폴더]: Data 모듈(DashData)이 내는 값.
    /// 1) 만든 스냅샷으로 경우마다 — 모르면 null, 범위, 세션 밖.
    /// 2) 리플레이 전부를 틱마다 넣어 값이 늘 범위 안인지, 아는 리플레이에서 실제로 채워지는지.
    /// </summary>
    internal static class DataSelfTest
    {
        public static int Run(string replayDir)
        {
            var failures = new List<string>();
            int pass = 0;
            Action<bool, string> check = (cond, what) =>
            {
                if (cond)
                    pass++;
                else
                    failures.Add(what);
            };

            Cases(check);
            int files = replayDir != null ? Replays(replayDir, check) : 0;

            if (failures.Count > 0)
            {
                Console.WriteLine($"❌ Data 모듈 셀프테스트 실패 {failures.Count}건 (통과 {pass}건)");
                foreach (string f in failures)
                    Console.WriteLine("   - " + f);
                return 1;
            }
            Console.WriteLine($"✅ Data 모듈 셀프테스트 {pass}건 통과 (리플레이 {files}개)");
            return 0;
        }

        private static Snapshot Snap(string cls, double fuel, double capacity, bool limiter)
        {
            return new Snapshot
            {
                InSession = true,
                Session = new SessionInfo { TrackLength = 5000 },
                Player = new PlayerInfo { Fuel = fuel, FuelCapacity = capacity, SpeedLimiter = limiter },
                Vehicles = new List<VehicleInfo>
                {
                    new VehicleInfo { Id = 1, Class = "LMP2", IsPlayer = false },
                    new VehicleInfo { Id = 2, Class = cls, IsPlayer = true },
                },
            };
        }

        private static void Cases(Action<bool, string> check)
        {
            var d = new DashData();
            check(d.CarClass == null && d.FuelPct == null && d.PitLimiter == null, "처음엔 셋 다 null");

            d.Update(Snap("Hyper", 45, 90, true));
            check(d.CarClass == "Hypercar", "클래스 'Hyper' → Hypercar (" + d.CarClass + ")");
            check(d.FuelPct == 50.0, "연료 45 / 90 → 50 (" + d.FuelPct + ")");
            check(d.PitLimiter == true, "리미터 켬 → true");

            d.Update(Snap("LMGT3", 30, 90, false));
            check(d.CarClass == "GT3", "클래스 'LMGT3' → GT3, 남의 차(LMP2)가 아니라 내 차");
            check(d.FuelPct == 33.3, "연료 30 / 90 → 33.3, 0.1 단위 (" + d.FuelPct + ")");
            check(d.PitLimiter == false, "리미터 끔 → false (null 아님)");

            d.Update(Snap("LMP3", 12.3, 0, false));
            check(d.CarClass == "LMP3", "클래스 'LMP3' → LMP3");
            check(d.FuelPct == null, "탱크 용량 0 → 연료 % null");

            d.Update(Snap("LMP2_ELMS", 95, 90, false));
            check(d.CarClass == "LMP2", "클래스 'LMP2_ELMS' → LMP2 (" + d.CarClass + ")");
            check(d.FuelPct == 100.0, "용량보다 많으면 100으로 자른다");

            d.Update(Snap("LMP2", -1, 90, false));
            check(d.FuelPct == null, "연료가 음수 → null");
            d.Update(Snap("LMP2", double.NaN, 90, false));
            check(d.FuelPct == null, "연료 NaN → null");
            d.Update(Snap("LMP2", 0, 90, false));
            check(d.FuelPct == 0.0, "연료 0 은 0 (빈 탱크, null 아님)");

            d.Update(Snap("Mazda MX-5 Cup", 20, 40, false));
            check(d.CarClass == null, "모르는 클래스 → null (빈 문자열 아님)");
            check(d.FuelPct == 50.0, "클래스를 몰라도 연료는 나온다");
            d.Update(Snap("", 20, 40, false));
            check(d.CarClass == null, "클래스 문자열이 비면 null");

            Snapshot noTel = Snap("Hyper", 45, 90, true);
            noTel.Player = null;
            d.Update(noTel);
            check(d.CarClass == "Hypercar" && d.FuelPct == null && d.PitLimiter == null,
                  "내 차 텔레메트리 없음 → 클래스만, 연료·리미터 null");

            Snapshot noMe = Snap("Hyper", 45, 90, true);
            noMe.Vehicles.RemoveAt(1);
            d.Update(noMe);
            check(d.CarClass == null && d.FuelPct == 50.0, "스코어링에 내 차 없음 → 클래스 null, 연료는 나온다");

            Snapshot outOf = Snap("Hyper", 45, 90, true);
            outOf.InSession = false;
            d.Update(outOf);
            check(d.CarClass == null && d.FuelPct == null && d.PitLimiter == null, "세션 밖 → 셋 다 null");

            d.Update(Snap("Hyper", 45, 90, true));
            d.Update(null);
            check(d.CarClass == null && d.FuelPct == null && d.PitLimiter == null, "스냅샷 없음 → 셋 다 null");

            Snapshot ir = Snap("GT3", 20, 40, false);
            ir.Player.Incidents = 6;
            ir.Player.IncidentLimit = 17;
            d.Update(ir);
            check(d.Incidents == 6 && d.IncidentLimit == 17, "인시 6 / 한도 17 그대로");
            ir.Player.IncidentLimit = null;
            d.Update(ir);
            check(d.Incidents == 6 && d.IncidentLimit == null, "한도 없음 → 인시만");
            d.Update(Snap("GT3", 20, 40, false));
            check(d.Incidents == null && d.IncidentLimit == null, "인시를 안 주는 게임 → 둘 다 null");

            d.Update(Snap("Hyper", 45, 90, true));
            d.Reset();
            check(d.CarClass == null && d.FuelPct == null && d.PitLimiter == null, "Reset → 셋 다 null");
            check(d.Incidents == null && d.IncidentLimit == null, "Reset → 인시도 null");
        }

        private sealed class Seen
        {
            public readonly HashSet<string> Classes = new HashSet<string>();
            public double MinFuel = double.MaxValue;
            public double MaxFuel = double.MinValue;
            public int Ticks;
        }

        private static int Replays(string dir, Action<bool, string> check)
        {
            string[] paths = Directory.GetFiles(dir, "*.jsonl.gz");
            Array.Sort(paths, StringComparer.Ordinal);
            check(paths.Length > 0, "리플레이 폴더에 *.jsonl.gz 가 있다 (" + dir + ")");

            var known = new HashSet<string>(VehicleClass.AllDisplays);
            var seen = new Dictionary<string, Seen>();
            foreach (string path in paths)
            {
                string name = Path.GetFileName(path).Replace(".jsonl.gz", "");
                var s = new Seen();
                var d = new DashData();
                int bad = 0;
                string firstBad = null;
                foreach ((Snapshot snap, bool connected) in ReplayLoader.Read(path))
                {
                    if (connected)
                        d.Update(snap);
                    else
                        d.Reset();
                    s.Ticks++;
                    bool ok = (d.FuelPct == null || (d.FuelPct >= 0 && d.FuelPct <= 100))
                              && (d.CarClass == null || known.Contains(d.CarClass));
                    if (!ok && bad++ == 0)
                        firstBad = string.Format(CultureInfo.InvariantCulture, "틱 {0}: 클래스 {1}, 연료 {2}",
                                                 s.Ticks, d.CarClass ?? "null", d.FuelPct);
                    if (d.CarClass != null)
                        s.Classes.Add(d.CarClass);
                    if (d.FuelPct != null)
                    {
                        s.MinFuel = Math.Min(s.MinFuel, d.FuelPct.Value);
                        s.MaxFuel = Math.Max(s.MaxFuel, d.FuelPct.Value);
                    }
                }
                check(bad == 0, name + ": 값이 범위를 벗어남 " + bad + "틱 (처음 " + firstBad + ")");
                seen[name] = s;
            }

            // 아는 리플레이 — 내 차 클래스와 연료가 실제로 채워지는지 (값이 늘 null 이어도 위 검사는 통과하므로)
            Expect(seen, "traffic_class_hyper", "Hypercar", check);
            Expect(seen, "traffic_class_lmp3", "LMP3", check);
            Expect(seen, "race_full", "GT3", check);
            Seen full;
            if (seen.TryGetValue("race_full", out full))
                check(full.MaxFuel > full.MinFuel && full.MinFuel > 0,
                      string.Format(CultureInfo.InvariantCulture,
                                    "race_full: 연료 % 가 달리며 줄어든다 ({0} → {1})", full.MaxFuel, full.MinFuel));
            return paths.Length;
        }

        private static void Expect(Dictionary<string, Seen> seen, string name, string cls, Action<bool, string> check)
        {
            Seen s;
            if (!seen.TryGetValue(name, out s))
            {
                check(false, name + " 리플레이가 없다");
                return;
            }
            check(s.Classes.Count == 1 && s.Classes.Contains(cls),
                  name + ": 내 차 클래스 " + cls + " (본 값: " + string.Join(",", s.Classes) + ")");
            check(s.MinFuel <= s.MaxFuel, name + ": 연료 % 가 한 번은 나온다");
        }
    }
}
