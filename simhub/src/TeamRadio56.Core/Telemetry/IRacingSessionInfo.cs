using System;
using System.Collections.Generic;
using System.Globalization;

namespace TeamRadio56.Core.Telemetry
{
    /// <summary>
    /// iRacing 세션 정보(YAML) 최소 파서 — 게임이 내는 형태만 읽는다: 들여쓰기 맵, 부모 키와 같은
    /// 들여쓰기의 "- " 목록, 한 줄 값. 값은 따옴표만 벗기고 문자열 그대로 둔다 (단위는 쓰는 쪽에서).
    /// 이름에 콜론·특수문자가 들어가도 첫 ": "에서만 자르므로 깨지지 않는다. 형식이 어긋난 줄은
    /// 건너뛰고 예외를 내지 않는다.
    /// 결과: 맵 = Dictionary&lt;string, object&gt;, 목록 = List&lt;object&gt;, 값 = string.
    /// </summary>
    public static class IRYaml
    {
        private sealed class Line
        {
            public int Indent;
            public string Text;
        }

        public static Dictionary<string, object> Parse(string text)
        {
            var lines = new List<Line>();
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string s = raw.TrimEnd('\r', ' ', '\t');
                if (s.Length == 0)
                    continue;
                int indent = 0;
                while (indent < s.Length && s[indent] == ' ')
                    indent++;
                string body = s.Substring(indent);
                if (body == "---" || body == "..." || body.StartsWith("#", StringComparison.Ordinal))
                    continue;
                lines.Add(new Line { Indent = indent, Text = body });
            }
            int pos = 0;
            var root = new Dictionary<string, object>(StringComparer.Ordinal);
            while (pos < lines.Count)
            {
                int before = pos;
                ParseMapInto(lines, ref pos, lines[pos].Indent, root, 0);
                if (pos == before)
                    pos++;               // 해석 못 한 줄 — 건너뛴다
            }
            return root;
        }

        private static bool IsItem(Line l)
        {
            return l.Text == "-" || l.Text.StartsWith("- ", StringComparison.Ordinal);
        }

        private static void SplitKey(string text, out string key, out string value)
        {
            int i = text.IndexOf(": ", StringComparison.Ordinal);
            if (i < 0)
            {
                if (text.EndsWith(":", StringComparison.Ordinal))
                {
                    key = text.Substring(0, text.Length - 1).Trim();
                    value = "";
                }
                else
                {
                    key = null;
                    value = text;
                }
                return;
            }
            key = text.Substring(0, i).Trim();
            value = Unquote(text.Substring(i + 2).Trim());
        }

        private static string Unquote(string v)
        {
            if (v.Length >= 2 && ((v[0] == '"' && v[v.Length - 1] == '"')
                                  || (v[0] == '\'' && v[v.Length - 1] == '\'')))
                return v.Substring(1, v.Length - 2);
            return v;
        }

        private static void ParseMapInto(List<Line> lines, ref int pos, int indent,
                                         Dictionary<string, object> map, int depth)
        {
            while (pos < lines.Count && lines[pos].Indent == indent && !IsItem(lines[pos]))
            {
                string key, value;
                SplitKey(lines[pos].Text, out key, out value);
                pos++;
                if (key == null)
                    continue;
                if (value.Length == 0 && depth < 16 && pos < lines.Count)
                {
                    Line next = lines[pos];
                    if (next.Indent > indent)
                    {
                        map[key] = ParseBlock(lines, ref pos, next.Indent, depth + 1);
                        continue;
                    }
                    if (next.Indent == indent && IsItem(next))
                    {
                        map[key] = ParseList(lines, ref pos, indent, depth + 1);
                        continue;
                    }
                }
                map[key] = value;
                // 값이 있는 키 밑에 더 깊은 줄이 있으면 (여러 줄 문자열 등) 건너뛴다
                while (pos < lines.Count && lines[pos].Indent > indent)
                    pos++;
            }
        }

        private static object ParseBlock(List<Line> lines, ref int pos, int indent, int depth)
        {
            if (IsItem(lines[pos]))
                return ParseList(lines, ref pos, indent, depth);
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            ParseMapInto(lines, ref pos, indent, map, depth);
            return map;
        }

        private static List<object> ParseList(List<Line> lines, ref int pos, int indent, int depth)
        {
            var list = new List<object>();
            while (pos < lines.Count && lines[pos].Indent == indent && IsItem(lines[pos]))
            {
                string first = lines[pos].Text.Length > 2 ? lines[pos].Text.Substring(2) : "";
                string key, value;
                SplitKey(first, out key, out value);
                if (key == null)
                {
                    list.Add(Unquote(first.Trim()));          // "- 값" 단순 목록
                    pos++;
                    while (pos < lines.Count && lines[pos].Indent > indent)
                        pos++;
                    continue;
                }
                // "- 키: 값" → 그 항목의 맵. 이어지는 키는 indent + 2에 있다
                lines[pos] = new Line { Indent = indent + 2, Text = first };
                var item = new Dictionary<string, object>(StringComparer.Ordinal);
                ParseMapInto(lines, ref pos, indent + 2, item, depth);
                list.Add(item);
            }
            return list;
        }

        // -- 읽기 도우미 ----------------------------------------------------

        public static object Path(Dictionary<string, object> root, params string[] keys)
        {
            object cur = root;
            foreach (string k in keys)
            {
                var m = cur as Dictionary<string, object>;
                if (m == null || !m.TryGetValue(k, out cur))
                    return null;
            }
            return cur;
        }

        public static string Str(Dictionary<string, object> m, string key)
        {
            object v;
            return m != null && m.TryGetValue(key, out v) ? v as string ?? "" : "";
        }

        /// <summary>"3.60 km" · "72.42 kph" · "1800.0000 sec" · "97.1658" → 앞의 수. 수가 아니면 null.</summary>
        public static double? Number(string s)
        {
            if (string.IsNullOrEmpty(s))
                return null;
            string t = s.Trim();
            int sp = t.IndexOf(' ');
            string num = sp > 0 ? t.Substring(0, sp) : t;
            double d;
            if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                && !double.IsNaN(d) && !double.IsInfinity(d))
                return d;
            return null;
        }

        /// <summary>숫자 뒤 단위 (소문자), 없으면 "".</summary>
        public static string Unit(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            string t = s.Trim();
            int sp = t.IndexOf(' ');
            return sp > 0 ? t.Substring(sp + 1).Trim().ToLowerInvariant() : "";
        }

        public static int? Int(Dictionary<string, object> m, string key)
        {
            double? d = Number(Str(m, key));
            return d.HasValue ? (int)d.Value : (int?)null;
        }
    }

    /// <summary>세션 정보의 차 한 대 (DriverInfo.Drivers 항목).</summary>
    public sealed class IRDriver
    {
        public int CarIdx;
        public string UserName = "";
        public string CarNumber = "";
        public int ClassId;
        public string ClassShortName = "";
        public string CarName = "";
        public bool IsPaceCar;
        public bool IsSpectator;
        public double ClassEstLapTime;
        public int IRating;              // 0 = 모름
        public bool IsAI;

        /// <summary>
        /// 엔진이 쓰는 클래스 문자열 — CarClassShortName이 있으면 그것 ("GT3 Class", "LMP2", "GTP"),
        /// 없으면 클래스 번호. 단일 클래스 세션은 짧은 이름이 비어 있기도 한데, 그때 차 이름을 쓰면
        /// 같은 클래스의 다른 차가 다른 클래스로 보여서 번호로 묶는다.
        /// </summary>
        public string ClassKey
        {
            get
            {
                return ClassShortName.Length > 0
                    ? ClassShortName
                    : "Class " + ClassId.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>세션 정보의 세션 하나 (SessionInfo.Sessions 항목).</summary>
    public sealed class IRSession
    {
        public int Num;
        public string Type = "";
        public string Name = "";
        public int? Laps;                // null = unlimited
        public double? TimeSec;          // null = unlimited
        /// <summary>이 세션의 출발 순서 (CarIdx, 앞에서부터) — 히트 레이스만, 없으면 빈 목록.</summary>
        public List<int> Grid = new List<int>();
    }

    /// <summary>엔진이 쓰는 세션 정보만 뽑은 것.</summary>
    public sealed class IRacingSessionInfo
    {
        /// <summary>"unlimited" 시간 대신 오는 값(1주) 이상은 시간 제한 없음.</summary>
        public const double UnlimitedSec = 604800.0;
        public const int UnlimitedLaps = 32767;

        public string Track = "";
        public double TrackLengthM;
        public double PitSpeedLimitKmh;
        public int DriverCarIdx = -1;
        public double RedLineRpm;
        public double FuelCapacityL;
        /// <summary>세션 사고 포인트 한도. "unlimited" 이거나 없으면 null.</summary>
        public int? IncidentLimit;
        public readonly Dictionary<int, IRDriver> Drivers = new Dictionary<int, IRDriver>();
        public readonly List<IRSession> Sessions = new List<IRSession>();
        /// <summary>퀄리 결과 (CarIdx, 앞에서부터) — 기록이 있는 차만.</summary>
        public List<int> QualifyOrder = new List<int>();
        public bool StandingStart;

        public IRSession SessionByNum(int num)
        {
            foreach (IRSession s in Sessions)
            {
                if (s.Num == num)
                    return s;
            }
            return null;
        }

        /// <summary>
        /// 결과 목록을 순위대로 — Position이 0부터인지 1부터인지는 자리마다 달라서 값이 아니라 순서만 쓴다.
        /// 기록이 없는 차(FastestTime 0 이하)는 뺀다: 그 차의 그리드는 이 목록으로 알 수 없다.
        /// </summary>
        private static List<int> Order(List<object> results)
        {
            var rows = new List<KeyValuePair<int, int>>();
            foreach (object o in results ?? new List<object>())
            {
                var r = o as Dictionary<string, object>;
                int? idx = IRYaml.Int(r, "CarIdx"), pos = IRYaml.Int(r, "Position");
                double? best = IRYaml.Number(IRYaml.Str(r, "FastestTime"));
                if (idx.HasValue && pos.HasValue && !(best <= 0))
                    rows.Add(new KeyValuePair<int, int>(pos.Value, idx.Value));
            }
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));
            return rows.ConvertAll(r => r.Value);
        }

        /// <summary>출발 전 클래스 그리드 순위 (1부터). 퀄리 결과에 없으면 0.</summary>
        public int GridClassPlace(IRSession ses, int carIdx)
        {
            List<int> order = ses != null && ses.Grid.Count > 0 ? ses.Grid : QualifyOrder;
            IRDriver me;
            if (!Drivers.TryGetValue(carIdx, out me) || !order.Contains(carIdx))
                return 0;
            int place = 1;
            foreach (int idx in order)
            {
                IRDriver d;
                if (idx == carIdx)
                    break;
                if (Drivers.TryGetValue(idx, out d) && d.ClassKey == me.ClassKey)
                    place++;
            }
            return place;
        }

        /// <summary>
        /// 내 클래스의 참가자 수준(SoF, 100 단위)과 그 안에서 내 iRating 순위 — 커뮤니티 계산기들이 쓰는 식
        /// (1600/ln2 지수 평균의 로그). AI·iRating 없는 차는 빼고, 세 대가 안 되거나 내 값이 없으면 0.
        /// </summary>
        public void Strength(int carIdx, out int sof, out int rank)
        {
            sof = 0;
            rank = 0;
            IRDriver me;
            if (!Drivers.TryGetValue(carIdx, out me) || me.IRating <= 0)
                return;
            const double k = 1600.0 / 0.69314718055994531;
            double sum = 0;
            int n = 0, above = 0;
            foreach (IRDriver d in Drivers.Values)
            {
                if (d.IsPaceCar || d.IsSpectator || d.IsAI || d.IRating <= 0 || d.ClassKey != me.ClassKey)
                    continue;
                n++;
                sum += Math.Exp(-d.IRating / k);
                if (d.IRating > me.IRating)
                    above++;
            }
            if (n < 3)
                return;
            sof = (int)Math.Round(k * Math.Log(n / sum) / 100.0) * 100;
            rank = above + 1;
        }

        public static IRacingSessionInfo FromYaml(string yaml)
        {
            Dictionary<string, object> root = IRYaml.Parse(yaml);
            var info = new IRacingSessionInfo();

            var weekend = IRYaml.Path(root, "WeekendInfo") as Dictionary<string, object>;
            if (weekend != null)
            {
                string name = IRYaml.Str(weekend, "TrackDisplayName");
                if (name.Length == 0)
                    name = IRYaml.Str(weekend, "TrackName");
                string config = IRYaml.Str(weekend, "TrackConfigName");
                info.Track = config.Length > 0 ? name + " " + config : name;
                info.TrackLengthM = Length(IRYaml.Str(weekend, "TrackLength"));
                info.PitSpeedLimitKmh = Speed(IRYaml.Str(weekend, "TrackPitSpeedLimit"));
                var options = IRYaml.Path(weekend, "WeekendOptions") as Dictionary<string, object>;
                if (options != null)
                {
                    info.IncidentLimit = ParseIncidentLimit(IRYaml.Str(options, "IncidentLimit"));
                    info.StandingStart = (IRYaml.Int(options, "StandingStart") ?? 0) != 0;
                }
            }
            info.QualifyOrder = Order(IRYaml.Path(root, "QualifyResultsInfo", "Results") as List<object>);

            var driverInfo = IRYaml.Path(root, "DriverInfo") as Dictionary<string, object>;
            if (driverInfo != null)
            {
                info.DriverCarIdx = IRYaml.Int(driverInfo, "DriverCarIdx") ?? -1;
                info.RedLineRpm = IRYaml.Number(IRYaml.Str(driverInfo, "DriverCarRedLine")) ?? 0.0;
                double maxL = IRYaml.Number(IRYaml.Str(driverInfo, "DriverCarFuelMaxLtr")) ?? 0.0;
                double pct = IRYaml.Number(IRYaml.Str(driverInfo, "DriverCarMaxFuelPct")) ?? 1.0;
                if (pct <= 0 || pct > 1.0)
                    pct = 1.0;
                info.FuelCapacityL = maxL * pct;
                var drivers = IRYaml.Path(driverInfo, "Drivers") as List<object>;
                if (drivers != null)
                {
                    foreach (object o in drivers)
                    {
                        var d = o as Dictionary<string, object>;
                        int? idx = IRYaml.Int(d, "CarIdx");
                        if (d == null || !idx.HasValue || idx.Value < 0)
                            continue;
                        string shortCar = IRYaml.Str(d, "CarScreenNameShort");
                        info.Drivers[idx.Value] = new IRDriver
                        {
                            CarIdx = idx.Value,
                            UserName = IRYaml.Str(d, "UserName"),
                            CarNumber = IRYaml.Str(d, "CarNumber"),
                            ClassId = IRYaml.Int(d, "CarClassID") ?? 0,
                            ClassShortName = IRYaml.Str(d, "CarClassShortName").Trim(),
                            CarName = shortCar.Length > 0 ? shortCar : IRYaml.Str(d, "CarScreenName"),
                            IsPaceCar = (IRYaml.Int(d, "CarIsPaceCar") ?? 0) != 0,
                            IsSpectator = (IRYaml.Int(d, "IsSpectator") ?? 0) != 0,
                            ClassEstLapTime = IRYaml.Number(IRYaml.Str(d, "CarClassEstLapTime")) ?? 0.0,
                            IRating = IRYaml.Int(d, "IRating") ?? 0,
                            IsAI = (IRYaml.Int(d, "CarIsAI") ?? 0) != 0,
                        };
                    }
                }
            }

            var sessions = IRYaml.Path(root, "SessionInfo", "Sessions") as List<object>;
            if (sessions != null)
            {
                foreach (object o in sessions)
                {
                    var s = o as Dictionary<string, object>;
                    int? num = IRYaml.Int(s, "SessionNum");
                    if (s == null || !num.HasValue)
                        continue;
                    double? laps = IRYaml.Number(IRYaml.Str(s, "SessionLaps"));
                    double? time = IRYaml.Number(IRYaml.Str(s, "SessionTime"));
                    info.Sessions.Add(new IRSession
                    {
                        Num = num.Value,
                        Type = IRYaml.Str(s, "SessionType"),
                        Name = IRYaml.Str(s, "SessionName"),
                        Laps = laps.HasValue && laps.Value > 0 && laps.Value < UnlimitedLaps
                            ? (int)laps.Value : (int?)null,
                        TimeSec = time.HasValue && time.Value > 0 && time.Value < UnlimitedSec
                            ? time : null,
                        Grid = Order(IRYaml.Path(s, "QualifyPositions") as List<object>),
                    });
                }
            }
            return info;
        }

        /// <summary>"3.60 km" → 3600, "2.24 mi" → 3605 (m). 모르면 0.</summary>
        public static double Length(string s)
        {
            double? n = IRYaml.Number(s);
            if (!n.HasValue || n.Value <= 0)
                return 0.0;
            string unit = IRYaml.Unit(s);
            if (unit == "mi")
                return n.Value * 1609.344;
            if (unit == "m")
                return n.Value;
            return n.Value * 1000.0;               // km (iRacing 기본)
        }

        /// <summary>"17" → 17. "unlimited"·빈 값·0 이하는 한도 없음(null).</summary>
        public static int? ParseIncidentLimit(string s)
        {
            double? n = IRYaml.Number(s);
            if (!n.HasValue || n.Value <= 0 || n.Value >= UnlimitedLaps)
                return null;
            return (int)Math.Round(n.Value);
        }

        /// <summary>"72.42 kph" → 72.42, "45.00 mph" → 72.42 (km/h). 모르면 0.</summary>
        public static double Speed(string s)
        {
            double? n = IRYaml.Number(s);
            if (!n.HasValue || n.Value <= 0)
                return 0.0;
            return IRYaml.Unit(s) == "mph" ? n.Value * 1.609344 : n.Value;
        }

        /// <summary>
        /// iRacing 세션 종류 → rF2 mSession 번호 (엔진이 쓰는 규약: 1~4 연습, 5~8 퀄리,
        /// 9 웜업, 10~13 레이스, 0 테스트).
        /// </summary>
        public static int SessionTypeCode(string type)
        {
            string t = (type ?? "").ToLowerInvariant();
            if (t.Contains("race"))
                return 10;
            if (t.Contains("qualif"))
                return 5;
            if (t.Contains("warmup"))
                return 9;
            if (t.Contains("testing"))
                return 0;
            return 1;                              // Practice 등
        }
    }
}
