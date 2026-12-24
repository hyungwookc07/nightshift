using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TeamRadio56.Core.Logic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// iRacing 지원 셀프테스트 — 리눅스에서 iRacing 없이.
    ///
    /// 가짜 SDK 메모리(헤더 · 변수 표 · 세션 정보 YAML · 값 줄 버퍼 3개)를 틱마다 써 넣고
    /// IRacingReader → Snapshot → CrewChiefEngine(가상 시계) → 수락 콜까지 끝에서 끝으로 본다.
    ///  1) 리더: 매핑 없음/세션 밖/형식 오류/멈춤, 찢긴 읽기 재시도, 없는 변수, YAML(페이스카·관전자
    ///     제외, 클래스 키, 단위), 페이즈 표, 앞차 시간 차, 남은 시간 → 종료 시각, 녹화 왕복
    ///  2) 시나리오: 스타트 스포터(좌·양쪽·비었음), 레이스 중 좌우(나란히 → 추월 완료, 신호가 비면
    ///     겹쳐도 침묵, 쓰리 와이드), 좌우 콜 끔, 깃발(코션 → 피트 오픈 → 원 투 그린 → 그린, 로컬
    ///     옐로, 미트볼, 블랙 → 소화, 블루), 멀티클래스(예상 랩으로 모르는 클래스 판정), 체커
    /// 실제 게임 값의 의미(예: CarIdxF2Time)는 문서 기준이다 — 실차 녹화로 다시 확인할 것.
    /// </summary>
    internal static class IRacingSelfTest
    {
        private static int _fail;
        private static int _pass;

        public static int Run()
        {
            _fail = 0;
            _pass = 0;
            ReaderStates();
            TornRead();
            MissingVars();
            YamlParse();
            PhaseTable();
            Gaps();
            RecorderRoundTrip();
            StartSpotter();
            RaceSpotter(true);
            RaceSpotter(false);
            Flags();
            ClassTraffic();
            RaceEnd();
            SideStates();
            FastSides();
            PracticeSides();
            IncidentAhead();
            IncidentPoints();
            BestLapAndAsk();
            OwnTimedLap();
            LiveOrder();
            LiveGapCalls();
            LapBriefs();
            Straights();
            FirstBrief();
            TimedRaceLaps(0, 50, true);
            TimedRaceLaps(300, 50, true);       // 선두가 6초 앞
            TimedRaceLaps(300, 50, false);      // 화이트 플래그가 안 보여도
            TimedRaceLaps(3900, 50, true);      // 거의 한 바퀴 앞
            TimedRaceLaps(200, 56, true);       // 선두가 훨씬 빨라 랩 다운된다
            if (_fail > 0)
            {
                Console.WriteLine($"❌ iRacing 셀프테스트 {_fail}건 실패 ({_pass}건 통과)");
                return 1;
            }
            Console.WriteLine($"✅ iRacing 셀프테스트 {_pass}건 통과 (리더·세션 정보·페이즈·갭·녹화·스포터·깃발·멀티클래스·체커·좌우 콜·앞 사고·사고 포인트·베스트 랩·묻기·순위와 갭 재기·직선)");
            return 0;
        }

        private static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                return;
            }
            _fail++;
            Console.WriteLine("  ❌ " + what);
        }

        // -- 가짜 메모리 ------------------------------------------------------

        internal sealed class FakeMemory : ILmuMemory
        {
            public byte[] Data;
            public bool Present = true;
            /// <summary>Read 직후 호출 (offset, count) — 찢긴 읽기 흉내.</summary>
            public Action<long, int> AfterRead;

            public bool TryOpen()
            {
                return Present && Data != null;
            }

            public long Capacity
            {
                get { return Present && Data != null ? Data.Length : 0; }
            }

            public bool Read(long offset, byte[] buffer, int index, int count)
            {
                if (!Present || Data == null || offset < 0 || offset + count > Data.Length)
                    return false;
                Array.Copy(Data, offset, buffer, index, count);
                AfterRead?.Invoke(offset, count);
                return true;
            }

            public void Close()
            {
            }

            public void Dispose()
            {
            }
        }

        /// <summary>irsdk 매핑을 바이트로 짓는다 — 실제 게임과 같은 오프셋 규약.</summary>
        internal sealed class FakeIRacing
        {
            public const int NumBuf = 3;
            public const int InfoCap = 1 << 16;
            public const int MaxCars = 64;

            private static readonly (string Name, IRVarType Type, int Count)[] Spec =
            {
                ("SessionTime", IRVarType.Double, 1),
                ("SessionNum", IRVarType.Int, 1),
                ("SessionUniqueID", IRVarType.Int, 1),
                ("SessionState", IRVarType.Int, 1),
                ("SessionFlags", IRVarType.BitField, 1),
                ("SessionTimeRemain", IRVarType.Double, 1),
                ("IsOnTrack", IRVarType.Bool, 1),
                ("IsReplayPlaying", IRVarType.Bool, 1),
                ("PlayerCarIdx", IRVarType.Int, 1),
                ("CarIdxLap", IRVarType.Int, MaxCars),
                ("CarIdxLapCompleted", IRVarType.Int, MaxCars),
                ("CarIdxLapDistPct", IRVarType.Float, MaxCars),
                ("CarIdxTrackSurface", IRVarType.Int, MaxCars),
                ("CarIdxOnPitRoad", IRVarType.Bool, MaxCars),
                ("CarIdxPosition", IRVarType.Int, MaxCars),
                ("CarIdxF2Time", IRVarType.Float, MaxCars),
                ("CarIdxEstTime", IRVarType.Float, MaxCars),
                ("CarIdxLastLapTime", IRVarType.Float, MaxCars),
                ("CarIdxBestLapTime", IRVarType.Float, MaxCars),
                ("CarIdxSessionFlags", IRVarType.BitField, MaxCars),
                ("CarLeftRight", IRVarType.Int, 1),
                ("Speed", IRVarType.Float, 1),
                ("RPM", IRVarType.Float, 1),
                ("Gear", IRVarType.Int, 1),
                ("FuelLevel", IRVarType.Float, 1),
                ("WaterTemp", IRVarType.Float, 1),
                ("OilTemp", IRVarType.Float, 1),
                ("EngineWarnings", IRVarType.BitField, 1),
                ("OnPitRoad", IRVarType.Bool, 1),
                ("PitsOpen", IRVarType.Bool, 1),
                ("SteeringWheelAngle", IRVarType.Float, 1),
                ("SteeringWheelAngleMax", IRVarType.Float, 1),
                ("YawRate", IRVarType.Float, 1),
                ("VelocityY", IRVarType.Float, 1),
                ("AirTemp", IRVarType.Float, 1),
                ("TrackTempCrew", IRVarType.Float, 1),
                ("Precipitation", IRVarType.Float, 1),
                ("TrackWetness", IRVarType.Int, 1),
                ("PlayerCarMyIncidentCount", IRVarType.Int, 1),
                ("Throttle", IRVarType.Float, 1),
            };

            public readonly FakeMemory Mem = new FakeMemory();
            private readonly Dictionary<string, (IRVarType Type, int Offset, int Count)> _vars =
                new Dictionary<string, (IRVarType, int, int)>();
            private readonly int _bufLen;
            private readonly int _infoOff;
            private readonly int[] _bufOff = new int[NumBuf];
            private int _tick;
            private int _infoUpdate;

            public FakeIRacing(ICollection<string> omit = null)
            {
                int off = 0;
                var spec = Spec.Where(v => omit == null || !omit.Contains(v.Name)).ToList();
                foreach (var v in spec)
                {
                    _vars[v.Name] = (v.Type, off, v.Count);
                    off += IRacingLayout.TypeSize(v.Type) * v.Count;
                }
                _bufLen = (off + 15) / 16 * 16;
                int varOff = IRacingLayout.HeaderSize;
                _infoOff = varOff + spec.Count * IRacingLayout.VarHeaderSize;
                int bufStart = _infoOff + InfoCap;
                for (int i = 0; i < NumBuf; i++)
                    _bufOff[i] = bufStart + i * _bufLen;
                Mem.Data = new byte[bufStart + NumBuf * _bufLen];
                PutI(IRacingLayout.OffVer, 2);
                PutI(IRacingLayout.OffStatus, IRacingLayout.StatusConnected);
                PutI(IRacingLayout.OffTickRate, 60);
                PutI(IRacingLayout.OffSessionInfoOffset, _infoOff);
                PutI(IRacingLayout.OffNumVars, spec.Count);
                PutI(IRacingLayout.OffVarHeaderOffset, varOff);
                PutI(IRacingLayout.OffNumBuf, NumBuf);
                PutI(IRacingLayout.OffBufLen, _bufLen);
                for (int i = 0; i < NumBuf; i++)
                    PutI(IRacingLayout.OffVarBuf + i * IRacingLayout.VarBufSize + 4, _bufOff[i]);
                for (int i = 0; i < spec.Count; i++)
                {
                    int o = varOff + i * IRacingLayout.VarHeaderSize;
                    var v = _vars[spec[i].Name];
                    PutI(o + IRacingLayout.VarOffType, (int)v.Type);
                    PutI(o + IRacingLayout.VarOffOffset, v.Offset);
                    PutI(o + IRacingLayout.VarOffCount, v.Count);
                    byte[] name = Encoding.ASCII.GetBytes(spec[i].Name);
                    Array.Copy(name, 0, Mem.Data, o + IRacingLayout.VarOffName, name.Length);
                }
            }

            public void PutI(int off, int v)
            {
                Array.Copy(BitConverter.GetBytes(v), 0, Mem.Data, off, 4);
            }

            public void SetStatus(int status)
            {
                PutI(IRacingLayout.OffStatus, status);
            }

            public void SetSessionInfo(string yaml)
            {
                byte[] b = Encoding.GetEncoding("ISO-8859-1").GetBytes(yaml);
                Array.Clear(Mem.Data, _infoOff, InfoCap);
                Array.Copy(b, 0, Mem.Data, _infoOff, Math.Min(b.Length, InfoCap - 1));
                PutI(IRacingLayout.OffSessionInfoLen, Math.Min(b.Length + 1, InfoCap));
                PutI(IRacingLayout.OffSessionInfoUpdate, ++_infoUpdate);
            }

            public int LatestBuf { get; private set; }

            public int InfoOffset
            {
                get { return _infoOff; }
            }

            public int BufOffset(int i)
            {
                return _bufOff[i];
            }

            /// <summary>다음 버퍼에 한 줄을 쓰고 tickCount를 올린다.</summary>
            public void Frame(Action<Row> fill)
            {
                int buf = (_tick + 1) % NumBuf;
                Array.Clear(Mem.Data, _bufOff[buf], _bufLen);
                fill(new Row(this, _bufOff[buf]));
                _tick++;
                PutI(IRacingLayout.OffVarBuf + buf * IRacingLayout.VarBufSize, _tick);
                LatestBuf = buf;
            }

            internal sealed class Row
            {
                private readonly FakeIRacing _ir;
                private readonly int _base;

                public Row(FakeIRacing ir, int b)
                {
                    _ir = ir;
                    _base = b;
                }

                public void Set(string name, double value, int index = 0)
                {
                    if (!_ir._vars.TryGetValue(name, out var v) || index >= v.Count)
                        return;
                    int o = _base + v.Offset + index * IRacingLayout.TypeSize(v.Type);
                    byte[] b;
                    switch (v.Type)
                    {
                        case IRVarType.Bool:
                        case IRVarType.Char:
                            _ir.Mem.Data[o] = (byte)(value != 0 ? 1 : 0);
                            return;
                        case IRVarType.Int:
                        case IRVarType.BitField:
                            b = BitConverter.GetBytes(unchecked((int)(long)value));
                            break;
                        case IRVarType.Float:
                            b = BitConverter.GetBytes((float)value);
                            break;
                        default:
                            b = BitConverter.GetBytes(value);
                            break;
                    }
                    Array.Copy(b, 0, _ir.Mem.Data, o, b.Length);
                }
            }
        }

        // -- 세션 정보 YAML ---------------------------------------------------

        internal sealed class CarDef
        {
            public int Idx;
            public string Name;
            public string Class;
            public int ClassId;
            public double EstLap;
            public bool PaceCar;
            public bool Spectator;
        }

        internal static string Yaml(string sessionType, string laps, string time, IEnumerable<CarDef> cars,
                                    int me = 0, string pitLimit = "72.00 kph", string length = "4.00 km")
        {
            var sb = new StringBuilder();
            sb.Append("---\nWeekendInfo:\n TrackName: testtrack\n TrackID: 1\n");
            sb.Append(" TrackLength: ").Append(length).Append('\n');
            sb.Append(" TrackDisplayName: Test Raceway\n TrackConfigName: Grand Prix\n");
            sb.Append(" TrackPitSpeedLimit: ").Append(pitLimit).Append('\n');
            sb.Append(" WeekendOptions:\n  NumStarters: 0\n  IncidentLimit: unlimited\n\n");
            sb.Append("SessionInfo:\n Sessions:\n - SessionNum: 0\n");
            sb.Append("   SessionLaps: ").Append(laps).Append('\n');
            sb.Append("   SessionTime: ").Append(time).Append('\n');
            sb.Append("   SessionType: ").Append(sessionType).Append('\n');
            sb.Append("   SessionName: ").Append(sessionType.ToUpperInvariant()).Append('\n');
            sb.Append("   ResultsPositions:\n   - Position: 1\n     ClassPosition: 0\n     CarIdx: 0\n");
            sb.Append("   ResultsFastestLap:\n   - CarIdx: 255\n     FastestLap: 0\n\n");
            sb.Append("DriverInfo:\n DriverCarIdx: ").Append(me).Append('\n');
            sb.Append(" DriverCarRedLine: 7500.000\n DriverCarFuelMaxLtr: 100.000\n DriverCarMaxFuelPct: 0.900\n");
            sb.Append(" Drivers:\n");
            foreach (CarDef c in cars)
            {
                sb.Append(" - CarIdx: ").Append(c.Idx).Append('\n');
                sb.Append("   UserName: ").Append(c.Name).Append('\n');
                sb.Append("   CarNumber: \"").Append(c.Idx + 10).Append("\"\n");
                sb.Append("   CarClassID: ").Append(c.ClassId).Append('\n');
                sb.Append("   CarClassShortName: ").Append(c.Class).Append('\n');
                sb.Append("   CarScreenName: Test Car ").Append(c.Class).Append('\n');
                sb.Append("   CarScreenNameShort: Car ").Append(c.Class).Append('\n');
                sb.Append("   CarIsPaceCar: ").Append(c.PaceCar ? 1 : 0).Append('\n');
                sb.Append("   IsSpectator: ").Append(c.Spectator ? 1 : 0).Append('\n');
                sb.Append("   CarClassEstLapTime: ")
                  .Append(c.EstLap.ToString("F4", CultureInfo.InvariantCulture)).Append('\n');
            }
            sb.Append("\nSplitTimeInfo:\n Sectors:\n - SectorNum: 0\n   SectorStartPct: 0.000000\n");
            sb.Append(" - SectorNum: 1\n   SectorStartPct: 0.500000\n...\n");
            return sb.ToString();
        }

        // -- 주행 시뮬레이션 --------------------------------------------------

        internal sealed class SimCar
        {
            public CarDef Def;
            public double SpeedMs = 50.0;
            public double Pct;
            public int Lap;                 // 시작한 랩 (iRacing CarIdxLap)
            public int LapCompleted;
            public double LastLap = -1;
            public double BestLap = -1;
            public double LapStart;
            public bool OnPitRoad;
            public int Surface = IRacingEnums.TrkOnTrack;
            public uint Flags;
            public int Position;
        }

        internal sealed class World
        {
            public readonly FakeIRacing IR;
            public readonly List<SimCar> Cars = new List<SimCar>();
            public double TrackM = 4000.0;
            public double Time;
            public int State = IRacingEnums.StateRacing;
            public uint Flags;
            public int LR = IRacingEnums.LRClear;
            public bool PitsOpen = true;
            public bool OnTrack = true;
            public double? TimeRemain;
            public double Fuel = 60.0;
            public int EngineWarnings;
            public int Incidents;
            public double Throttle = 1.0, Steer;
            /// <summary>실제 게임처럼 순위와 F2Time을 그 차가 라인을 넘고 2초 뒤에만 바꾼다.</summary>
            public bool StalePositions;
            /// <summary>게임이 순위를 아직 안 준다 (출발 전).</summary>
            public bool NoPositions;
            private readonly Dictionary<int, double> _posAt = new Dictionary<int, double>();
            private readonly Dictionary<int, (int Pos, double F2, int Lap)> _shown =
                new Dictionary<int, (int, double, int)>();
            public int PlayerIdx;
            public bool Moving = true;
            /// <summary>리더가 이 랩을 마치면 체커 (0이면 없음).</summary>
            public int ChequerAtLap;
            /// <summary>시간제 — 이 시각 뒤 선두의 첫 통과에 화이트, 그다음 통과에 체커.</summary>
            public double? EndAt;
            private bool _white;

            public World(FakeIRacing ir)
            {
                IR = ir;
            }

            public SimCar Car(int idx)
            {
                return Cars.First(c => c.Def.Idx == idx);
            }

            public SimCar Me
            {
                get { return Car(PlayerIdx); }
            }

            /// <summary>m 단위로 내 차 기준 위치에 둔다 (+ 앞).</summary>
            public void Place(SimCar c, double metersFromMe)
            {
                double p = Me.Pct + metersFromMe / TrackM;
                c.Pct = p - Math.Floor(p);
                c.LapCompleted = Me.LapCompleted + (int)Math.Floor(p);
                c.Lap = c.LapCompleted + 1;
            }

            public void Step(double dt)
            {
                Time += dt;
                if (!Moving)
                    return;
                foreach (SimCar c in Cars)
                {
                    if (c.Surface == IRacingEnums.TrkNotInWorld)
                        continue;
                    c.Pct += c.SpeedMs * dt / TrackM;
                    if (c.Pct >= 1.0)
                    {
                        c.Pct -= 1.0;
                        c.LapCompleted++;
                        c.Lap = c.LapCompleted + 1;
                        double lap = Time - c.LapStart;
                        if (c.LapStart > 0)
                        {
                            c.LastLap = lap;
                            c.BestLap = c.BestLap > 0 ? Math.Min(c.BestLap, lap) : lap;
                        }
                        c.LapStart = Time;
                        if (EndAt.HasValue && Time >= EndAt.Value && c.Position == 1)
                        {
                            if (_white)
                                State = IRacingEnums.StateCheckered;
                            _white = true;
                            Flags |= IRacingEnums.FlagWhite;
                        }
                        if (ChequerAtLap > 0 && State == IRacingEnums.StateRacing
                            && c.LapCompleted >= ChequerAtLap && c.Position == 1)
                            State = IRacingEnums.StateCheckered;
                    }
                }
            }

            public void Write()
            {
                var order = Cars.Where(c => !c.Def.PaceCar && !c.Def.Spectator)
                    .OrderByDescending(c => c.LapCompleted + c.Pct).ToList();
                for (int i = 0; i < order.Count; i++)
                    order[i].Position = i + 1;
                double lead = order.Count > 0 ? order[0].LapCompleted + order[0].Pct : 0;
                IR.Frame(r =>
                {
                    r.Set("SessionTime", Time);
                    r.Set("SessionNum", 0);
                    r.Set("SessionUniqueID", 7);
                    r.Set("SessionState", State);
                    r.Set("SessionFlags", unchecked((int)Flags));
                    r.Set("SessionTimeRemain", EndAt.HasValue ? EndAt.Value - Time : TimeRemain ?? IRacingSessionInfo.UnlimitedSec);
                    r.Set("IsOnTrack", OnTrack ? 1 : 0);
                    r.Set("IsReplayPlaying", 0);
                    r.Set("PlayerCarIdx", PlayerIdx);
                    foreach (SimCar c in Cars)
                    {
                        int i = c.Def.Idx;
                        bool inWorld = c.Surface != IRacingEnums.TrkNotInWorld;
                        r.Set("CarIdxLap", inWorld ? c.Lap : -1, i);
                        r.Set("CarIdxLapCompleted", inWorld ? c.LapCompleted : -1, i);
                        r.Set("CarIdxLapDistPct", inWorld ? c.Pct : -1, i);
                        r.Set("CarIdxTrackSurface", c.Surface, i);
                        r.Set("CarIdxOnPitRoad", c.OnPitRoad ? 1 : 0, i);
                        double prog = c.LapCompleted + c.Pct;
                        double f2 = (lead - prog) * TrackM / Math.Max(c.SpeedMs, 1.0);
                        int pos = c.Position;
                        if (StalePositions)
                        {
                            if (!_shown.TryGetValue(i, out var was))
                                _shown[i] = was = (pos, f2, c.LapCompleted);
                            if (was.Lap != c.LapCompleted)
                            {
                                if (!_posAt.ContainsKey(i))
                                    _posAt[i] = Time;
                                else if (Time - _posAt[i] >= 2.0)
                                {
                                    _shown[i] = was = (pos, f2, c.LapCompleted);
                                    _posAt.Remove(i);
                                }
                            }
                            pos = was.Pos;
                            f2 = was.F2;
                        }
                        r.Set("CarIdxPosition", NoPositions ? 0 : pos, i);
                        r.Set("CarIdxF2Time", f2, i);
                        r.Set("CarIdxEstTime", c.Pct * TrackM / Math.Max(c.SpeedMs, 1.0), i);
                        r.Set("CarIdxLastLapTime", c.LastLap, i);
                        r.Set("CarIdxBestLapTime", c.BestLap, i);
                        r.Set("CarIdxSessionFlags", unchecked((int)c.Flags), i);
                    }
                    r.Set("CarLeftRight", LR);
                    r.Set("Speed", Me.SpeedMs);
                    r.Set("RPM", 6000);
                    r.Set("Gear", 4);
                    r.Set("FuelLevel", Fuel);
                    r.Set("WaterTemp", 90);
                    r.Set("OilTemp", 100);
                    r.Set("EngineWarnings", EngineWarnings);
                    r.Set("OnPitRoad", Me.OnPitRoad ? 1 : 0);
                    r.Set("PitsOpen", PitsOpen ? 1 : 0);
                    r.Set("SteeringWheelAngleMax", 7.0);
                    r.Set("AirTemp", 22);
                    r.Set("TrackTempCrew", 31);
                    r.Set("TrackWetness", 1);
                    r.Set("PlayerCarMyIncidentCount", Incidents);
                    r.Set("Throttle", Throttle);
                    r.Set("SteeringWheelAngle", Steer);
                });
            }
        }

        /// <summary>리더 + 엔진(가상 시계) + 수락 콜 기록 — 틱마다 큐를 비운다(보이스 워커 흉내).</summary>
        internal sealed class Harness
        {
            public readonly World W;
            public readonly IRacingReader Reader;
            public readonly CrewChiefEngine Engine;
            public readonly List<(double T, RadioEvent Ev)> Calls = new List<(double, RadioEvent)>();
            public readonly List<string> Log = new List<string>();
            public Snapshot Last;

            public Harness(World w, EngineSettings cfg = null)
            {
                W = w;
                Reader = new IRacingReader(w.IR.Mem, () => W.Time, Log.Add);
                Engine = new CrewChiefEngine(cfg ?? new EngineSettings(), false, 0, () => W.Time);
                Engine.Bus.Accepted = ev => Calls.Add((W.Time, ev));
            }

            public void Run(double seconds, Action<double> each = null)
            {
                double end = W.Time + seconds;
                while (W.Time < end - 1e-9)
                {
                    W.Step(0.2);
                    each?.Invoke(W.Time);
                    W.Write();
                    Last = Reader.Poll();
                    Engine.OnPoll(Last, Reader.Connected);
                    while (Engine.Bus.Pop(0) != null)
                    {
                    }
                }
            }

            public List<(double T, RadioEvent Ev)> Of(string type, double from = 0)
            {
                return Calls.Where(c => c.Ev.Type == type && c.T >= from).ToList();
            }

            public static string Pool(RadioEvent ev)
            {
                return ev.Data != null && ev.Data.TryGetValue("pool", out object p) && p != null
                    ? p.ToString() : "";
            }

            public string Dump(double from = 0)
            {
                return string.Join(" | ", Calls.Where(c => c.T >= from)
                    .Select(c => c.T.ToString("F1", CultureInfo.InvariantCulture) + " " + c.Ev.Type
                                 + (Pool(c.Ev).Length > 0 ? "/" + Pool(c.Ev) : "")));
            }
        }

        private static readonly CarDef[] Gt3Field =
        {
            new CarDef { Idx = 0, Name = "Me", Class = "GT3 Class", ClassId = 10, EstLap = 100 },
            new CarDef { Idx = 1, Name = "Alice", Class = "GT3 Class", ClassId = 10, EstLap = 100 },
            new CarDef { Idx = 2, Name = "Bob", Class = "GT3 Class", ClassId = 10, EstLap = 100 },
            new CarDef { Idx = 3, Name = "Pace Car", Class = "", ClassId = 11, EstLap = 0, PaceCar = true },
        };

        /// <summary>레이스 세션 하나 — 그리드(GetInCar) → 페이스 랩 → 그린까지 돌려 둔다.</summary>
        private static Harness StartRace(CarDef[] field, string laps = "unlimited", string time = "3600.0000 sec",
                                         EngineSettings cfg = null, Action<World> setup = null)
        {
            var ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Race", laps, time, field));
            var w = new World(ir) { PlayerIdx = 0, TimeRemain = null };
            foreach (CarDef d in field)
            {
                var c = new SimCar { Def = d };
                if (d.PaceCar)
                    c.Surface = IRacingEnums.TrkNotInWorld;
                w.Cars.Add(c);
            }
            w.Me.Pct = 0.5;
            setup?.Invoke(w);
            var h = new Harness(w, cfg);
            w.State = IRacingEnums.StateGetInCar;
            w.Moving = false;
            h.Run(2.0);
            w.State = IRacingEnums.StateParadeLaps;
            w.Moving = true;
            h.Run(4.0);
            w.State = IRacingEnums.StateRacing;
            return h;
        }

        // -- 1) 리더 ----------------------------------------------------------

        private static void ReaderStates()
        {
            var ir = new FakeIRacing();
            double now = 0;
            var reader = new IRacingReader(ir.Mem, () => now);
            ir.Mem.Present = false;
            Check(reader.Poll() == null && reader.State == IRacingState.Absent && !reader.Connected,
                  "매핑 없음 → Absent (실제 " + reader.State + ")");
            ir.Mem.Present = true;
            ir.SetStatus(0);
            Check(reader.Poll() == null && reader.State == IRacingState.Idle && !reader.Connected,
                  "연결 비트 없음 → Idle (실제 " + reader.State + ")");
            ir.SetStatus(1);
            ir.PutI(IRacingLayout.OffNumVars, 0);
            Check(reader.Poll() == null && reader.State == IRacingState.Invalid,
                  "변수 수 0 → Invalid (실제 " + reader.State + ")");

            ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Practice", "unlimited", "unlimited", Gt3Field));
            reader = new IRacingReader(ir.Mem, () => now);
            var w = new World(ir);
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d, Surface = d.PaceCar ? IRacingEnums.TrkNotInWorld : IRacingEnums.TrkOnTrack });
            w.Write();
            Snapshot s = reader.Poll();
            Check(reader.State == IRacingState.Live && reader.Connected && s != null && s.InSession,
                  "값이 들어오면 Live (실제 " + reader.State + ")");
            Check(s != null && s.Session.Sim == Sims.IRacing && s.Session.SessionType == 1,
                  "Practice → mSession 1, Sim=iracing");
            Check(s != null && s.Session.EndEt == 0 && s.Session.MaxLaps == int.MaxValue,
                  "시간·랩 제한 없음 → EndEt 0 · MaxLaps 무한");
            // 5초 넘게 tick이 그대로면 Stale
            now = 5.1;
            Check(reader.Poll() == null && reader.State == IRacingState.Stale && !reader.Connected,
                  "tick 5초 멈춤 → Stale (실제 " + reader.State + ")");
            w.Write();
            Check(reader.Poll() != null && reader.Connected, "다시 tick → Live");
        }

        private static void TornRead()
        {
            var ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Race", "10", "unlimited", Gt3Field));
            double now = 0;
            var reader = new IRacingReader(ir.Mem, () => now);
            var w = new World(ir);
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d });
            w.Me.Pct = 0.25;
            w.Write();
            // 값 줄을 복사한 직후 게임이 같은 버퍼를 다시 쓴다 (한 번) — tickCount가 바뀌어 다시 읽어야 한다
            int torn = 0;
            ir.Mem.AfterRead = (off, count) =>
            {
                if (torn == 0 && off == ir.BufOffset(ir.LatestBuf) && count > 100)
                {
                    torn++;
                    w.Me.Pct = 0.75;
                    w.Write();
                    w.Write();
                    w.Write();      // 버퍼 3개를 돌아 같은 버퍼에 새 tick
                }
            };
            Snapshot s = reader.Poll();
            ir.Mem.AfterRead = null;
            VehicleInfo me = s != null ? s.PlayerScoring() : null;
            Check(torn == 1 && me != null && Math.Abs(me.LapDist - 0.75 * 4000) < 1,
                  "찢긴 읽기 → 다시 읽어 새 줄 (lap_dist " + (me != null ? me.LapDist : -1) + ")");

            // 세션 정보를 읽는 도중 게임이 새로 썼다 — 반쯤 쓰인 글은 버리고 다음 틱에 새 정보
            var ir2 = new FakeIRacing();
            ir2.SetSessionInfo(Yaml("Practice", "unlimited", "unlimited", Gt3Field));
            var reader2 = new IRacingReader(ir2.Mem, () => 0);
            var w2 = new World(ir2);
            foreach (CarDef d in Gt3Field)
                w2.Cars.Add(new SimCar { Def = d });
            w2.Write();
            bool swapped = false;
            ir2.Mem.AfterRead = (off, count) =>
            {
                if (!swapped && off == ir2.InfoOffset)
                {
                    swapped = true;
                    ir2.SetSessionInfo(Yaml("Race", "10", "unlimited", Gt3Field));
                }
            };
            Snapshot first = reader2.Poll();
            ir2.Mem.AfterRead = null;
            Check(swapped && first != null && !first.InSession && reader2.SessionInfo == null,
                  "세션 정보 읽는 중 갱신 → 이번 글은 버림");
            w2.Write();
            Snapshot second = reader2.Poll();
            Check(second != null && second.InSession && second.Session.SessionType == 10,
                  "다음 틱에 새 세션 정보 (레이스)");
        }

        private static void MissingVars()
        {
            var ir = new FakeIRacing(new[] { "CarLeftRight", "PitsOpen", "CarIdxF2Time" });
            ir.SetSessionInfo(Yaml("Race", "10", "unlimited", Gt3Field));
            var reader = new IRacingReader(ir.Mem, () => 0);
            var w = new World(ir) { Flags = IRacingEnums.FlagCaution };
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d });
            w.Write();
            Snapshot s = reader.Poll();
            Check(s != null && s.Player != null && !s.Player.HasSpotter,
                  "CarLeftRight 없음 → HasSpotter false (위치 판정으로)");
            Check(s != null && s.Session.GamePhase == 6 && s.Session.YellowState == 0,
                  "PitsOpen 없음 → 코션 중 YellowState 0 (피트 오픈 콜 없음)");
            Check(s != null && s.Vehicles.All(v => v.TimeBehindNext == 0),
                  "CarIdxF2Time 없음 → 앞차 시간 차 0");
        }

        private static void YamlParse()
        {
            var field = new List<CarDef>(Gt3Field)
            {
                new CarDef { Idx = 5, Name = "Spec", Class = "GT3 Class", ClassId = 10, EstLap = 100, Spectator = true },
                new CarDef { Idx = 6, Name = "O'Neil: \"Jr\"", Class = "", ClassId = 77, EstLap = 99.5 },
            };
            IRacingSessionInfo info = IRacingSessionInfo.FromYaml(
                Yaml("Race", "25", "2700.0000 sec", field, 0, "45.00 mph", "2.24 mi"));
            Check(info.Track == "Test Raceway Grand Prix", "트랙 이름 + 구성 (실제 " + info.Track + ")");
            Check(Math.Abs(info.TrackLengthM - 2.24 * 1609.344) < 0.5, "트랙 길이 mi → m");
            Check(Math.Abs(info.PitSpeedLimitKmh - 72.42) < 0.01, "피트 제한 mph → km/h");
            Check(Math.Abs(info.FuelCapacityL - 90.0) < 1e-9, "연료 용량 = 최대 × 비율");
            Check(info.Drivers.Count == 6 && info.Drivers[3].IsPaceCar && info.Drivers[5].IsSpectator,
                  "드라이버 6대 · 페이스카 · 관전자");
            Check(info.Drivers[6].ClassKey == "Class 77" && info.Drivers[1].ClassKey == "GT3 Class",
                  "짧은 클래스 이름이 없으면 클래스 번호로 묶는다");
            Check(info.Drivers[6].UserName == "O'Neil: \"Jr\"", "이름 속 콜론·따옴표 (실제 " + info.Drivers[6].UserName + ")");
            IRSession ses = info.SessionByNum(0);
            Check(ses != null && ses.Laps == 25 && ses.TimeSec == 2700 && ses.Type == "Race",
                  "세션: 25랩 · 2700초 · Race");
            Check(IRacingSessionInfo.SessionTypeCode("Lone Qualify") == 5
                  && IRacingSessionInfo.SessionTypeCode("Open Qualify") == 5
                  && IRacingSessionInfo.SessionTypeCode("Heat Race") == 10
                  && IRacingSessionInfo.SessionTypeCode("Warmup") == 9
                  && IRacingSessionInfo.SessionTypeCode("Offline Testing") == 0
                  && IRacingSessionInfo.SessionTypeCode("Practice") == 1, "세션 종류 → mSession");
            Check(IRacingSessionInfo.ParseIncidentLimit("17") == 17
                  && IRacingSessionInfo.ParseIncidentLimit("unlimited") == null
                  && IRacingSessionInfo.ParseIncidentLimit("") == null
                  && IRacingSessionInfo.ParseIncidentLimit("0") == null, "인시 한도: 숫자만, unlimited·빈 값·0 → null");

            // 스냅샷: 페이스카·관전자는 차량 목록에 없다
            var ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Race", "25", "2700.0000 sec", field));
            var w = new World(ir) { TimeRemain = 1500 };
            foreach (CarDef d in field)
                w.Cars.Add(new SimCar { Def = d });
            w.Time = 1200;
            w.Write();
            Snapshot s = new IRacingReader(ir.Mem, () => 0).Poll();
            Check(s != null && s.Vehicles.Count == 4 && s.Vehicles.All(v => v.Id != 3 && v.Id != 5),
                  "페이스카·관전자 제외 (차 " + (s != null ? s.Vehicles.Count : -1) + "대)");
            Check(s != null && Math.Abs(s.Session.EndEt - 2700) < 1e-6,
                  "종료 시각 = 세션 시계 + 남은 시간 (실제 " + (s != null ? s.Session.EndEt : -1) + ")");
            Check(s != null && s.Session.MaxLaps == 25 && Math.Abs(s.Session.PitSpeedLimitKmh - 72) < 1e-9,
                  "랩 제한 · 피트 제한 km/h");
            Check(s != null && Math.Abs(s.Player.FuelCapacity - 90) < 1e-9 && s.Player.MaxRpm == 7500,
                  "연료 용량 · 레드라인");
        }

        private static void PhaseTable()
        {
            Check(IRacingReader.GamePhase(IRacingEnums.StateGetInCar, 0, true) == 2, "GetInCar(레이스) → 2");
            Check(IRacingReader.GamePhase(IRacingEnums.StateParadeLaps, 0, true) == 3, "ParadeLaps → 3");
            Check(IRacingReader.GamePhase(IRacingEnums.StateRacing, 0, true) == 5, "Racing → 5");
            Check(IRacingReader.GamePhase(IRacingEnums.StateRacing, IRacingEnums.FlagCaution, true) == 6
                  && IRacingReader.GamePhase(IRacingEnums.StateRacing, IRacingEnums.FlagCautionWaving, true) == 6,
                  "코션 → 6");
            Check(IRacingReader.GamePhase(IRacingEnums.StateRacing, IRacingEnums.FlagRed, true) == 7, "적기 → 7");
            Check(IRacingReader.GamePhase(IRacingEnums.StateRacing, IRacingEnums.FlagStartSet, true) == 4
                  && IRacingReader.GamePhase(IRacingEnums.StateRacing,
                         IRacingEnums.FlagStartSet | IRacingEnums.FlagStartGo, true) == 5,
                  "스탠딩 출발 신호 → 4, Go → 5");
            Check(IRacingReader.GamePhase(IRacingEnums.StateCheckered, 0, true) == 8
                  && IRacingReader.GamePhase(IRacingEnums.StateCoolDown, 0, true) == 8, "체커·쿨다운 → 8");
            Check(IRacingReader.GamePhase(IRacingEnums.StateWarmup, 0, false) == 5, "연습 Warmup 상태 → 5");
            int l, r;
            IRacingEnums.Sides(IRacingEnums.LR2CarsLeft, out l, out r);
            Check(l == 2 && r == 0, "2CarsLeft → 왼쪽 2");
            IRacingEnums.Sides(IRacingEnums.LRCarLeftRight, out l, out r);
            Check(l == 1 && r == 1, "CarLeftRight → 양쪽");
            IRacingEnums.Sides(IRacingEnums.LROff, out l, out r);
            Check(l == 0 && r == 0, "Off → 없음");
        }

        private static void Gaps()
        {
            var ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Race", "10", "unlimited", Gt3Field));
            var w = new World(ir);
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d, Surface = d.PaceCar ? IRacingEnums.TrkNotInWorld : IRacingEnums.TrkOnTrack });
            w.Me.Pct = 0.5;
            w.Place(w.Car(1), 100);      // 앞 2초 (50 m/s)
            w.Place(w.Car(2), -250);     // 뒤 5초
            w.Write();
            Snapshot s = new IRacingReader(ir.Mem, () => 0).Poll();
            VehicleInfo me = s.PlayerScoring();
            VehicleInfo b = s.Vehicles.First(v => v.Id == 2);
            Check(me.Place == 2 && Math.Abs(me.TimeBehindNext - 2.0) < 0.01,
                  "앞차와 2초 (실제 P" + me.Place + " " + me.TimeBehindNext + ")");
            Check(b.Place == 3 && Math.Abs(b.TimeBehindNext - 5.0) < 0.01 && Math.Abs(b.TimeBehindLeader - 7.0) < 0.01,
                  "뒤차 5초 · 리더와 7초");
            double ahead, behind;
            RaceState.SameClassGaps(s, me, out ahead, out behind);
            Check(Math.Abs(ahead - 2.0) < 0.01 && Math.Abs(behind - 5.0) < 0.01, "동클래스 앞뒤 갭");
        }

        private static void RecorderRoundTrip()
        {
            var ir = new FakeIRacing();
            ir.SetSessionInfo(Yaml("Race", "10", "unlimited", Gt3Field));
            var w = new World(ir) { LR = IRacingEnums.LR2CarsRight, Flags = IRacingEnums.FlagYellow | IRacingEnums.FlagRepair };
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d });
            w.Write();
            var reader = new IRacingReader(ir.Mem, () => 3.5);
            Snapshot s = reader.Poll();
            string path = Path.Combine(Path.GetTempPath(), "teamradio56_ir_selftest_" + Guid.NewGuid().ToString("N") + ".jsonl.gz");
            try
            {
                SnapshotRecorder rec = SnapshotRecorder.Open(Path.GetDirectoryName(path), "x");
                Check(rec != null, "녹화 파일 열기");
                if (rec == null)
                    return;
                rec.Write(s, true, reader.LastRaw);
                rec.Write(s, true, null);
                rec.Dispose();
                var back = ReplayLoader.Read(rec.Path).ToList();
                File.Delete(rec.Path);
                Check(back.Count == 2, "녹화 두 줄");
                Snapshot r = back[0].Snap;
                Check(back[0].Connected && r.Session.Sim == Sims.IRacing && r.Session.LocalYellow
                      && r.Player.HasSpotter && r.Player.CarsRight == 2 && r.Player.RepairFlag
                      && !r.Player.HasSteerData && r.Vehicles.Count == s.Vehicles.Count
                      && r.Session.Track == s.Session.Track && Math.Abs(r.T - 3.5) < 1e-9,
                      "녹화 → 리플레이 로더 왕복 (iRacing 필드 포함)");
            }
            catch (Exception ex)
            {
                Check(false, "녹화 왕복 예외: " + ex.Message);
            }
        }

        // -- 2) 시나리오 ------------------------------------------------------

        private static void StartSpotter()
        {
            Harness h = StartRace(Gt3Field, setup: w =>
            {
                w.Place(w.Car(1), 2.0);
                w.Place(w.Car(2), -1.5);
            });
            double t0 = h.W.Time;
            h.Run(3);
            h.W.LR = IRacingEnums.LRCarLeft;
            h.Run(3);
            h.W.LR = IRacingEnums.LRCarLeftRight;
            h.Run(3);
            h.W.LR = IRacingEnums.LRCarRight;
            h.Run(3);
            h.W.LR = IRacingEnums.LRClear;
            h.Run(3);
            var pools = h.Of(EventTypes.SideSpotter, t0).Select(c => Harness.Pool(c.Ev)
                + (c.Ev.Data.TryGetValue("side", out object sd) ? ":" + sd : "")).ToList();
            string got = string.Join(",", pools);
            Check(h.Of(EventTypes.RaceStart).Count == 1, "그린 → 레이스 스타트 콜 (" + h.Dump() + ")");
            Check(got == "spot_left,alongside_both,side_clear:left,side_clear:right",
                  "스타트 스포터: 왼쪽 → 양쪽 → 왼쪽 비었음 → 오른쪽 비었음 (실제 " + got + ")");
            Check(h.Of(EventTypes.TrafficClose, t0).Count == 0 && h.Of(EventTypes.TrafficMulti, t0).Count == 0,
                  "스타트 구간엔 좌우 콜만");
        }

        private static void RaceSpotter(bool enabled)
        {
            var cfg = new EngineSettings();
            cfg.Traffic.SpotterEnabled = enabled;
            string tag = enabled ? "" : " [좌우 콜 끔]";
            Harness h = StartRace(Gt3Field, cfg: cfg, setup: w =>
            {
                w.Place(w.Car(1), -400);    // 뒤에서 빠르게 와서 왼쪽으로 지나간다
                w.Place(w.Car(2), -1200);
            });
            h.Run(50);                      // 스타트 스포터 구간(45초) 밖으로
            double t0 = h.W.Time;
            SimCar a = h.W.Car(1);
            a.SpeedMs = 54;                 // 4 m/s 빠름
            double gapA()
            {
                double d = (a.LapCompleted + a.Pct - h.W.Me.LapCompleted - h.W.Me.Pct) * h.W.TrackM;
                return d;
            }
            h.Run(200, t =>
            {
                double g = gapA();
                h.W.LR = Math.Abs(g) <= 4.0 ? IRacingEnums.LRCarLeft : IRacingEnums.LRClear;
            });
            var close = h.Of(EventTypes.TrafficClose, t0).Select(c => Harness.Pool(c.Ev)).ToList();
            var upd = h.Of(EventTypes.TrafficUpdate, t0).Select(c => Harness.Pool(c.Ev)).ToList();
            if (enabled)
            {
                string side = string.Join(",", h.Of(EventTypes.SideSpotter, t0).Select(c => Harness.Pool(c.Ev)));
                Check(string.Join(",", close) == "nearby_behind" && side == "spot_left,side_clear",
                      "레이스 중: 뒤에 붙음 → 왼쪽 → 비었음 (실제 " + h.Dump(t0) + ")");
                Check(!upd.Contains("pass_complete"), "비었음 콜이 있으면 추월 완료는 겹쳐 말하지 않는다");
            }
            else
            {
                Check(string.Join(",", close) == "nearby_behind",
                      "좌우 콜 끔: 뒤에 붙음만, 나란히는 침묵" + tag + " (실제 " + string.Join(",", close) + ")");
                Check(h.Of(EventTypes.SideSpotter, t0).Count == 0, "좌우 콜 끔: 좌우 콜 없음");
                Check(upd.Contains("pass_complete"), "지나가면 추월 완료" + tag + " (실제 " + string.Join(",", upd) + ")");
            }
            Check(h.Of(EventTypes.Spotter, t0).Count == 0, "레이스 중 한쪽 점유는 스포터 종류 콜이 아니다" + tag);

            // 신호가 비어 있으면 랩 진행률로 겹쳐도 나란히가 아니다 (피트레인 옆·보간 오차)
            double t1 = h.W.Time;
            SimCar b = h.W.Car(2);
            h.W.Place(b, -30);
            b.SpeedMs = 52;
            h.W.LR = IRacingEnums.LRClear;
            h.Run(40);
            Check(!h.Of(EventTypes.TrafficClose, t1).Any(c => Harness.Pool(c.Ev).StartsWith("alongside"))
                  && h.Of(EventTypes.TrafficMulti, t1).Count == 0,
                  "게임 신호가 비면 겹쳐도 나란히 콜 없음" + tag + " (" + h.Dump(t1) + ")");

            // 쓰리 와이드 — 양쪽 점유로 바뀌는 순간 "양쪽" 하나
            double t2 = h.W.Time;
            h.W.Place(a, 1.0);
            h.W.Place(b, -1.0);
            a.SpeedMs = 50;
            b.SpeedMs = 50;
            h.Run(2);
            h.W.LR = IRacingEnums.LRCarLeftRight;
            h.Run(3);
            var spot = h.Of(EventTypes.SideSpotter, t2).Select(c => Harness.Pool(c.Ev)).ToList();
            if (enabled)
                Check(string.Join(",", spot) == "alongside_both",
                      "레이스 중 쓰리 와이드 → 양쪽 콜 하나 (실제 " + string.Join(",", spot) + " | " + h.Dump(t2) + ")");
            else
                Check(spot.Count == 0 && !h.Of(EventTypes.TrafficClose, t2).Any(c => Harness.Pool(c.Ev).StartsWith("alongside")),
                      "좌우 콜 끔: 쓰리 와이드도 침묵 (" + h.Dump(t2) + ")");
        }

        private static void Flags()
        {
            Harness h = StartRace(Gt3Field, setup: w =>
            {
                w.Place(w.Car(1), 600);
                w.Place(w.Car(2), -900);
            });
            h.Run(50);
            double t0 = h.W.Time;
            h.W.Flags = IRacingEnums.FlagCaution;
            h.W.PitsOpen = false;
            h.Run(5);
            h.W.PitsOpen = true;
            h.Run(5);
            h.W.Flags = IRacingEnums.FlagCaution | IRacingEnums.FlagOneLapToGreen;
            h.Run(10);
            h.W.Flags = 0;
            h.Run(10);
            Check(h.Of(EventTypes.Fcy, t0).Select(c => Harness.Pool(c.Ev)).SequenceEqual(new[] { "caution_start" }),
                  "코션 → caution_start 풀 (" + h.Dump(t0) + ")");
            Check(h.Of(EventTypes.FcyPitOpen, t0).Select(c => Harness.Pool(c.Ev)).SequenceEqual(new[] { "caution_pits_open" }),
                  "코션 중 피트 오픈 → caution_pits_open 풀");
            Check(h.Of(EventTypes.OneToGreen, t0).Count == 1, "원 랩 투 그린 콜");
            Check(h.Of(EventTypes.GreenFlag, t0).Select(c => Harness.Pool(c.Ev)).SequenceEqual(new[] { "green_flag" }),
                  "코션 끝 → 리스타트 그린 (원 투 그린 쿨다운에 막히지 않는다)");
            Check(h.Of(EventTypes.SectorYellow, t0).Count == 0 && h.Of(EventTypes.LocalYellow, t0).Count == 0,
                  "코션 중 옐로 비트는 로컬 옐로가 아니다");

            double t1 = h.W.Time;
            h.W.Flags = IRacingEnums.FlagYellow;
            h.Run(3);
            h.W.Flags = 0;
            h.Run(10);
            h.W.Flags = IRacingEnums.FlagYellowWaving;
            h.Run(3);                       // 60초 안 — 다시 부르지 않는다
            h.W.Flags = 0;
            h.Run(5);
            Check(h.Of(EventTypes.LocalYellow, t1).Select(c => Harness.Pool(c.Ev)).SequenceEqual(new[] { "local_yellow" }),
                  "로컬 옐로 한 번 (60초 안 재발은 침묵) (" + h.Dump(t1) + ")");

            double t2 = h.W.Time;
            h.W.Flags = IRacingEnums.FlagRepair;
            h.Run(3);
            Check(h.Of(EventTypes.RepairFlag, t2).Select(c => Harness.Pool(c.Ev)).SequenceEqual(new[] { "repair_flag" })
                  && h.Engine.State.Issues.ContainsKey("damage"),
                  "미트볼 → repair_flag 콜 + 데미지 이슈");
            h.W.Flags = 0;
            h.Run(2);
            Check(!h.Engine.State.Issues.ContainsKey("damage"), "미트볼 해제 → 이슈 지움");

            double t3 = h.W.Time;
            h.W.Flags = IRacingEnums.FlagBlack;
            h.Run(5);
            var pen = h.Of(EventTypes.Penalty, t3);
            Check(pen.Count == 1 && Harness.Pool(pen[0].Ev) == "penalty" && pen[0].Ev.Message == null,
                  "블랙 → 페널티 콜 (일반 풀) (" + h.Dump(t3) + ")");
            h.Run(40);
            h.W.Flags = 0;
            h.Run(3);
            var served = h.Of(EventTypes.Penalty, t3 + 10);
            Check(served.Count == 1 && served[0].Ev.Message == Messages.Get("pen_clear"),
                  "블랙 해제 → 페널티 소화 콜");

            double t4 = h.W.Time;
            h.W.Flags = IRacingEnums.FlagBlue;
            h.Run(3);
            Check(h.Of(EventTypes.BlueFlag, t4).Count == 1, "블루 → 블루 플래그 콜");

            double t5 = h.W.Time;
            h.W.EngineWarnings = IRacingEnums.EngWaterTemp;
            h.Run(170);                    // 랩을 넘겨 랩 완료 체인이 돈다 (80초/랩)
            var eng = h.Of(EventTypes.EngineWarning, t5);
            Check(eng.Count >= 1 && eng[0].Ev.Message == Messages.Get("engine_warn", "what", Messages.Get("engine_what_water")),
                  "수온 경고등 → 수온 콜 (" + h.Dump(t5) + ")");
        }

        private static void ClassTraffic()
        {
            CarDef[] field =
            {
                new CarDef { Idx = 0, Name = "Me", Class = "GT3 Class", ClassId = 10, EstLap = 100 },
                new CarDef { Idx = 1, Name = "Proto", Class = "GTP", ClassId = 20, EstLap = 88 },
                new CarDef { Idx = 2, Name = "Lmp", Class = "LMP2", ClassId = 30, EstLap = 94 },
                new CarDef { Idx = 3, Name = "Gt4", Class = "GT4 Class", ClassId = 40, EstLap = 108 },
            };
            Harness h = StartRace(field, setup: w =>
            {
                w.Place(w.Car(1), -1500);
                w.Place(w.Car(2), -2500);
                w.Place(w.Car(3), 1500);
                w.Car(3).SpeedMs = 45;      // GT4는 처음부터 느리다 (관측 베스트 랩도 느리게)
            });
            h.Run(50);
            double t0 = h.W.Time;
            SimCar p = h.W.Car(1);
            h.W.Place(p, -120);
            p.SpeedMs = 58;                 // 8 m/s 빠름 — 베스트 랩이 아직 없어 예상 랩으로만 빠른 클래스
            h.Run(20);
            var appr = h.Of(EventTypes.TrafficApproach, t0);
            Check(appr.Count == 1 && (string)appr[0].Ev.Data["cls"] == "GTP",
                  "GTP(모르는 계열) 접근 → 예상 랩으로 빠른 차 판정 (" + h.Dump(t0) + ")");
            string pool, line;
            VoiceRenderer.PoolCall(appr.Count > 0 ? appr[0].Ev : new RadioEvent(), out pool, out _);
            Check(pool == "traffic_approach_any", "모르는 클래스 → 클래스 이름 없는 풀 (실제 " + pool + ")");

            double t1 = h.W.Time + 25;
            h.Run(25);
            SimCar l = h.W.Car(2);
            h.W.Place(l, -120);
            l.SpeedMs = 58;
            h.Run(20);
            var appr2 = h.Of(EventTypes.TrafficApproach, t1);
            VoiceRenderer.PoolCall(appr2.Count > 0 ? appr2[0].Ev : new RadioEvent(), out pool, out var slots);
            line = slots != null && slots.TryGetValue("cls", out string c) ? c : "";
            Check(appr2.Count == 1 && pool == "traffic_approach" && line == "LMP2",
                  "LMP2 접근 → \"LMP2\" 호칭 (실제 " + pool + "/" + line + " | " + h.Dump(t1) + ")");

            // GT4(느린 클래스) 앞 → 백마커
            double t2 = h.W.Time;
            SimCar g4 = h.W.Car(3);
            h.W.Place(g4, 160);
            g4.SpeedMs = 45;
            h.Run(30);
            var bm = h.Of(EventTypes.TrafficUpdate, t2).Where(x => Harness.Pool(x.Ev) == "backmarker_ahead").ToList();
            Check(bm.Count == 1, "GT4 앞 → 백마커 (" + h.Dump(t2) + ")");
        }

        private static void RaceEnd()
        {
            CarDef[] field =
            {
                new CarDef { Idx = 0, Name = "Me", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 1, Name = "Leader", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 2, Name = "Third", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
            };
            Harness h = StartRace(field, "3", "unlimited", setup: w =>
            {
                w.Me.Pct = 0.0;
                w.Place(w.Car(1), 300);
                w.Place(w.Car(2), -600);
                w.ChequerAtLap = 3;
                foreach (SimCar c in w.Cars)
                    c.LapStart = 0.001;
            });
            h.Run(300);
            var fin = h.Of(EventTypes.RaceMilestone).Where(c => Harness.Pool(c.Ev).StartsWith("final_lap")).ToList();
            var end = h.Of(EventTypes.RaceEnd);
            Check(fin.Count == 1, "마지막 랩 콜 하나 (" + h.Dump() + ")");
            Check(end.Count == 1 && Harness.Pool(end[0].Ev) == "race_end_podium"
                  && Convert.ToInt32(end[0].Ev.Data["class_place"]) == 2,
                  "리더 체커 뒤 내 라인 통과 → 체커 콜 P2 포디움");
            Check(fin.Count == 1 && end.Count == 1 && fin[0].T < end[0].T, "마지막 랩 → 체커 순서");
            Check(h.Of(EventTypes.CooldownLap).Count == 1 && h.Of(EventTypes.RaceSummary).Count == 1,
                  "체커 뒤 쿨다운 랩 · 요약");
            Check(h.Last != null && h.Last.PlayerScoring().FinishStatus == 1
                  && h.Last.Vehicles.First(v => v.Id == 1).FinishStatus == 1,
                  "리더·나 피니시 상태");
        }

        // -- iRacing 기본 라디오 대신 쓰려고 더한 것 ---------------------------

        /// <summary>SideSpotter 하나만 — 50ms 틱, 말할 때마다 바로 꺼낸다.</summary>
        private static string Sides(params (double Sec, int Left, int Right)[] steps)
        {
            var clock = 0.0;
            var bus = new EventBus(Cooldowns.Default(), () => clock);
            var s = new SideSpotter();
            var said = new List<string>();
            foreach (var st in steps)
            {
                for (double end = clock + st.Sec; clock < end - 1e-9; clock += 0.05)
                {
                    s.Tick(clock, st.Left, st.Right, bus);
                    RadioEvent ev;
                    while ((ev = bus.Pop(0)) != null)
                        said.Add(Harness.Pool(ev).Replace("spot_", "").Replace("alongside_", ""));
                }
            }
            return string.Join(",", said);
        }

        private static void SideStates()
        {
            void Same(string got, string want, string what)
            {
                Check(got == want, what + " (실제 " + got + ")");
            }
            Same(Sides((1, 1, 0), (0.2, 0, 0), (1, 1, 0), (1, 0, 0)), "left,side_clear", "0.4초 안의 깜빡임은 비었음이 아니다");
            Same(Sides((1, 1, 0), (1, 0, 0), (1, 1, 0), (1, 0, 0)), "left,side_clear,left,side_clear",
                 "같은 차가 다시 붙어도 다시 부른다");
            Same(Sides((1, 1, 0), (1, 2, 0), (1, 1, 0), (1, 0, 0)), "left,two_left,side_clear", "한 대 → 두 대 → 비었음");
            Same(Sides((1, 0, 2), (1, 0, 0)), "two_right,side_clear", "처음부터 두 대");
            Same(Sides((1, 1, 1), (1, 0, 0)), "both,clear_all", "양쪽이 같이 비면 한 번에");
            Same(Sides((1, 1, 1), (0.2, 0, 1), (1, 0, 0)), "both,clear_all", "0.2초 차이로 비어도 한 번에");
            Same(Sides((12.5, 1, 0)), "left,still_left,still_left", "계속 옆에 있으면 4초, 그다음 7초 뒤 아직 있음");

            // 말하기 전에 사라진 차 — 붙음도 비었음도 말하지 않는다
            double t = 0;
            var bus = new EventBus(Cooldowns.Default(), () => t);
            var sp = new SideSpotter();
            sp.Tick(t, 1, 0, bus);
            Check(bus.SidePending && sp.Busy, "좌우 콜 대기 표시");
            t += 0.2;
            sp.Tick(t, 0, 0, bus);
            RadioEvent ev = bus.Pop(0);
            for (int i = 0; i < 20; i++)
            {
                t += 0.05;
                sp.Tick(t, 0, 0, bus);
            }
            Check(ev == null && bus.Pop(0) == null && !sp.Busy && !bus.SidePending, "말하기 전에 비면 침묵");

            // 순서와 보류
            bus.HoldNormal = () => true;
            bus.Push(new RadioEvent { Type = EventTypes.BestLap, Priority = Priority.Normal, Message = "n" });
            Check(bus.Pop(0) == null, "옆에 차가 있으면 급하지 않은 말은 기다린다");
            bus.Push(new RadioEvent { Type = EventTypes.Fcy, Priority = Priority.Critical, Message = "c" });
            bus.Push(new RadioEvent { Type = EventTypes.SideSpotter, Priority = Priority.Critical, Message = "s" });
            Check(bus.Pop(0)?.Message == "s" && bus.Pop(0)?.Message == "c" && bus.Pop(0) == null, "좌우 콜 → 급한 콜 순서");
            bus.HoldNormal = null;
            Check(bus.Pop(0)?.Message == "n", "비면 미뤄 둔 말이 나온다");
        }

        private static void FastSides()
        {
            Harness h = StartRace(Gt3Field);
            h.Run(3);
            int l, r;
            Check(h.Engine.WantsSides && h.Reader.ReadSides(out l, out r) && l == 0 && r == 0, "빠른 읽기: 비어 있음");
            double t0 = h.W.Time;
            h.W.LR = IRacingEnums.LRCarLeft;
            h.W.Step(0.05);
            h.W.Write();
            bool ok = h.Reader.ReadSides(out l, out r);
            h.Engine.OnSides(h.W.Time, l, r);
            Check(ok && l == 1 && r == 0 && h.Of(EventTypes.SideSpotter, t0).Count == 1,
                  "5Hz 틱을 기다리지 않고 바로 부른다");
            h.W.Me.OnPitRoad = true;
            h.Run(1);
            Check(!h.Engine.WantsSides, "피트에서는 좌우 콜을 쉰다");

            var bare = new FakeIRacing(new[] { "CarLeftRight" });
            bare.SetSessionInfo(Yaml("Race", "unlimited", "3600.0000 sec", Gt3Field));
            var w = new World(bare) { PlayerIdx = 0 };
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d });
            w.Write();
            var reader = new IRacingReader(bare.Mem, () => 0);
            reader.Poll();
            Check(!reader.ReadSides(out l, out r), "신호가 없는 게임 버전이면 읽지 않는다");
        }

        private static Harness StartPractice(string yaml = null)
        {
            var ir = new FakeIRacing();
            ir.SetSessionInfo(yaml ?? Yaml("Practice", "unlimited", "3600.0000 sec", Gt3Field));
            var w = new World(ir) { PlayerIdx = 0 };
            foreach (CarDef d in Gt3Field)
                w.Cars.Add(new SimCar { Def = d, Surface = d.PaceCar ? IRacingEnums.TrkNotInWorld : IRacingEnums.TrkOnTrack });
            w.Place(w.Car(1), 900);
            w.Place(w.Car(2), -900);
            var h = new Harness(w);
            h.Run(5);
            return h;
        }

        private static void PracticeSides()
        {
            Harness h = StartPractice();
            double t0 = h.W.Time;
            h.W.LR = IRacingEnums.LRCarRight;
            h.Run(2);
            h.W.LR = IRacingEnums.LRClear;
            h.Run(2);
            string got = string.Join(",", h.Of(EventTypes.SideSpotter, t0).Select(c => Harness.Pool(c.Ev)));
            Check(got == "spot_right,side_clear", "연습에서도 좌우 콜 (실제 " + h.Dump(t0) + ")");
        }

        private static void IncidentAhead()
        {
            Harness h = StartRace(Gt3Field, setup: w =>
            {
                w.Place(w.Car(1), 700);
                w.Place(w.Car(2), 900);
            });
            h.Run(30);
            double t0 = h.W.Time;
            h.W.Car(1).SpeedMs = 2;
            h.Run(20);
            var got = h.Of(EventTypes.IncidentAhead, t0);
            Check(got.Count == 1 && Harness.Pool(got[0].Ev) == "incident_ahead", "앞차가 멈추면 한 번 경고 (" + h.Dump(t0) + ")");
            Check(got.Count == 1 && h.W.Time - got[0].T > 5, "지나치기 몇 초 전에 말한다");

            h.W.Place(h.W.Car(1), 500);
            h.W.Place(h.W.Car(2), 520);
            h.W.Car(1).SpeedMs = h.W.Car(2).SpeedMs = 50;
            h.Run(70);
            double t1 = h.W.Time;
            h.W.Car(1).SpeedMs = h.W.Car(2).SpeedMs = 18;
            h.Run(3);
            Check(h.Of(EventTypes.IncidentAhead, t1).Count == 0, "코스 위 저속 코너(65km/h)는 사고가 아니다");
            h.W.Car(1).Surface = h.W.Car(2).Surface = IRacingEnums.TrkOffTrack;
            h.Run(4);
            var multi = h.Of(EventTypes.IncidentAhead, t1);
            Check(multi.Count == 1 && Harness.Pool(multi[0].Ev) == "incident_ahead_multi",
                  "두 대가 코스 밖 → 여러 대 (" + h.Dump(t1) + ")");
        }

        private static void IncidentPoints()
        {
            Harness h = StartRace(Gt3Field);
            h.Run(20);
            double t0 = h.W.Time;
            h.W.Incidents = 1;
            h.Run(1);
            h.W.Incidents = 4;
            h.Run(5);
            h.W.Incidents = 5;
            h.Run(5);
            string got = string.Join("|", h.Of(EventTypes.IncidentPoints, t0).Select(c => c.Ev.Message));
            Check(got == "4 incident points.|1 incident point. 5 total.", "1x→4x는 한 번에, 다음은 합계까지 (실제 " + got + ")");
            Check(IRacingAnalyzer.IncidentText(2, 13, 17) == "2 incident points. 13 total. 4 left before the limit.",
                  "한도에 가까우면 남은 점수");
            Check(IRacingAnalyzer.IncidentText(2, 4, 17) == "2 incident points. 4 total.", "한도가 멀면 말하지 않는다");

            Harness p = StartPractice();
            p.W.Incidents = 3;
            p.Run(6);
            Check(p.Of(EventTypes.IncidentPoints).Count == 0, "연습에서는 사고 포인트를 말하지 않는다");
        }

        private static void BestLapAndAsk()
        {
            Harness h = StartPractice();
            h.W.Me.LapStart = 0.001;
            h.Engine.Ask(RadioAsk.Fuel);
            h.Run(0.4);
            Check(h.Of(EventTypes.Answer).Count == 1
                  && h.Of(EventTypes.Answer)[0].Ev.Message == Messages.Get("ask_no_data"), "데이터가 없으면 없다고 답한다");
            for (int lap = 0; lap < 3; lap++)
            {
                h.W.Me.SpeedMs = 50 + lap;
                h.Run(82, _ => h.W.Fuel -= 0.2 * 2.5 / 80);
            }
            var pb = h.Of(EventTypes.BestLap);
            Check(pb.Count >= 1 && pb[0].Ev.Message.StartsWith("Last lap 1 18.4. Best lap.", StringComparison.Ordinal),
                  "연습 베스트 갱신 → 베스트 랩 콜 (" + string.Join("|", pb.Select(c => c.Ev.Message)) + ")");
            double t0 = h.W.Time;
            h.Engine.Ask(RadioAsk.Fuel);
            h.Run(0.4);
            var a = h.Of(EventTypes.Answer, t0);
            Check(a.Count == 1 && a[0].Ev.Message.StartsWith("Fuel ", StringComparison.Ordinal),
                  "연료 묻기 (실제 " + (a.Count > 0 ? a[0].Ev.Message : "없음") + ")");

            var fuel = new Dictionary<string, object>
            {
                { "fuel_laps", 7.9 }, { "burn_per_lap", 2.5 }, { "fuel_l", 19.75 }, { "race_laps_left", 12 },
            };
            Check(RadioAnswers.FuelText(fuel, true) == "Fuel 7 laps. Add 12 litres to finish.",
                  "연료: 랩은 내림, 반 랩 여유로 채울 양 (실제 " + RadioAnswers.FuelText(fuel, true) + ")");
            fuel["race_laps_left"] = 6;
            Check(RadioAnswers.FuelText(fuel, true) == "Fuel 7 laps. Good to the end.", "연료: 끝까지 간다");
        }

        /// <summary>게임이 LastLapTime을 라인 통과 2초 뒤에 바꿔도 랩 기록은 방금 랩이다.</summary>
        private static void OwnTimedLap()
        {
            Harness h = StartPractice();
            SimCar me = h.W.Me;
            me.LastLap = 80;
            me.LapStart = 0;                  // 게임 기록은 아래에서 손으로 늦게 준다
            var seen = new List<double>();
            for (int lap = 0; lap < 3; lap++)
            {
                me.SpeedMs = 50 - lap;        // 80.0 → 81.6 → 83.3초
                int from = me.LapCompleted;
                while (me.LapCompleted == from)
                {
                    me.LapStart = 0;
                    h.Run(0.2);
                }
                seen.Add(h.Last.PlayerScoring().LastLap);
                me.LapStart = 0;
                h.Run(2);
                me.LastLap = 4000.0 / me.SpeedMs + 0.01;
                h.Run(0.4);
                Check(Math.Abs(h.Last.PlayerScoring().LastLap - me.LastLap) < 1e-3, "공식 기록이 오면 그 값");
            }
            Check(Math.Abs(seen[2] - 4000.0 / 48) < 1.0, "공식 기록 전에는 직접 잰 값 (실제 "
                  + string.Join("/", seen.Select(x => x.ToString("F2", CultureInfo.InvariantCulture))) + ")");
        }

        private static void LiveOrder()
        {
            Harness h = StartRace(Gt3Field, setup: w =>
            {
                w.StalePositions = true;
                w.Me.Pct = 0.9;
                w.Place(w.Car(1), 200);
                w.Place(w.Car(2), -300);
            });
            h.Run(60);
            VehicleInfo me = h.Last.PlayerScoring();
            LiveGaps g = h.Last.Session.LiveGaps;
            Check(g != null && Math.Abs(g.Ahead - 4.0) < 0.05 && Math.Abs(g.Behind - 6.0) < 0.05
                  && g.AheadId == 1 && g.BehindId == 2,
                  "잰 갭: 앞 4초 뒤 6초 (실제 " + (g == null ? "없음" : g.Ahead + "/" + g.Behind) + ")");

            // 앞차가 스핀 — 랩 중간에 추월. 게임 순위는 라인까지 그대로다
            double t0 = h.W.Time;
            h.W.Place(h.W.Car(1), 60);
            h.Run(1);
            h.W.Car(1).SpeedMs = 30;
            h.Run(3.6);
            int early = h.Of(EventTypes.PositionChange, t0).Count;
            h.Run(6);
            var up = h.Of(EventTypes.PositionChange, t0);
            Check(early == 0 && up.Count == 1 && Harness.Pool(up[0].Ev) == "position_up"
                  && Convert.ToInt32(up[0].Ev.Data["class_place"]) == 1 && h.W.Me.Pct < 0.9 && h.W.Me.Pct > 0.05,
                  "추월하면 결승선 전에 순위 콜, 3초 유지된 뒤 (" + h.Dump(t0) + ")");
            Check(h.Last.PlayerScoring().Place == 1, "순위는 트랙 위 순서");

            // 앞뒤가 계속 뒤바뀌면 말하지 않는다
            double t1 = h.W.Time;
            bool front = false;
            double flip = h.W.Time;
            h.W.Car(1).SpeedMs = 50;
            h.Run(12, t =>
            {
                if (t - flip >= 1.5)
                {
                    front = !front;
                    flip = t;
                    h.W.Place(h.W.Car(1), front ? 3 : -3);
                }
            });
            Check(h.Of(EventTypes.PositionChange, t1).Count == 0, "나란히 달리며 뒤바뀌는 동안은 침묵 (" + h.Dump(t1) + ")");

            // 피트에 선 차 — 서 있는 시간이 갭으로 불어나지 않는다
            var o = new IRacingLiveOrder();
            var a = new VehicleInfo { Id = 1 };
            var b = new VehicleInfo { Id = 2 };
            for (double t = 0; t < 40; t += 0.2)
            {
                double pa = Math.Min(0.30 + t * 0.0125, 0.42);
                o.Observe(1, t, 2, pa, false, 4000);
                o.Observe(2, t, 2, Math.Min(0.05 + t * 0.0125, 0.40), false, 4000);
                if (t > 24 && t < 24.3)
                {
                    a.InPits = true;
                    double? gap = o.Gap(a, b, t, 4000);
                    Check(gap.HasValue && gap.Value < 7, "피트에 선 앞차 갭은 거리로 (실제 " + gap + ")");
                }
            }

            // 라인에서 랩 수가 위치보다 늦게 바뀌어도 순위가 튀지 않는다
            o = new IRacingLiveOrder();
            var cars = new List<VehicleInfo>
            {
                new VehicleInfo { Id = 0, Place = 2, TotalLaps = 3, Class = "x", IsPlayer = true },
                new VehicleInfo { Id = 1, Place = 1, TotalLaps = 3, Class = "x" },
            };
            bool stable = true;
            for (double t = 0; t < 12; t += 0.2)
            {
                double p0 = 3.92 + t * 0.0125, p1 = 3.94 + t * 0.0125;
                o.Observe(0, t, (int)(p0 - 0.01) + 1, p0 - Math.Floor(p0), false, 4000);
                o.Observe(1, t, (int)(p1 + 0.01) + 1, p1 - Math.Floor(p1), false, 4000);
                o.Apply(cars, 0, t, 4000);
                stable &= cars[0].Place == 2;
                if (t > 3)
                    stable &= Math.Abs(cars[0].TimeBehindNext - 1.6) < 0.01;
            }
            Check(stable, "결승선에서 순위·갭이 튀지 않는다");
        }

        private static void LiveGapCalls()
        {
            Harness h = StartRace(Gt3Field, setup: w =>
            {
                w.StalePositions = true;
                w.Me.Pct = 0.95;
                w.Me.LapStart = 0.001;
                w.Place(w.Car(1), 400);
                w.Place(w.Car(2), -1500);
            });
            h.W.Car(1).SpeedMs = 49.6;                   // 8초에서 랩당 0.6초 남짓 줄어든다
            foreach (SimCar c in h.W.Cars)
                c.LapStart = 0.001;
            h.Run(80 * 5);
            var gaps = h.Of(EventTypes.GapComment);
            Check(gaps.Count >= 2 && gaps.All(c => (string)c.Ev.Data["who"] == "ahead"), "갭 콜 (" + h.Dump() + ")");
            Check(gaps.All(c =>
                  {
                      double at = (400 - 0.4 * c.T) / 50;      // 그 시각의 실제 갭 (근사)
                      return Math.Abs((double)c.Ev.Data["gap"] - at) < 0.25;
                  }), "갭 값이 그 순간의 실제 갭 (" + string.Join(", ", gaps.Select(c => c.T.ToString("F0") + "초 " + c.Ev.Data["gap"])) + ")");
            var pace = gaps.Where(c => Convert.ToInt32(c.Ev.Data["laps"]) > 0).ToList();
            Check(pace.Count >= 1 && pace.All(c => Math.Abs(Convert.ToInt32(c.Ev.Data["laps"])
                      - Convert.ToDouble(c.Ev.Data["gap"]) / 0.65) <= 1.6
                      && c.Ev.Message.Contains(Messages.LapsText(Convert.ToInt32(c.Ev.Data["laps"])))),
                  "몇 랩 뒤 따라잡는지는 잰 갭의 추세로 ("
                  + string.Join(" / ", gaps.Select(c => c.T.ToString("F0") + "초 " + c.Ev.Message)) + ")");
            Check(gaps.All(c => c.Ev.Message.Contains(Messages.GapCallText((double)c.Ev.Data["gap"]))
                      && !string.IsNullOrEmpty(c.Ev.Fallback)), "한마디 — 지금 갭과 예전 팩용 대체 문장 (" + string.Join(" / ", gaps.Select(c => c.T.ToString("F0") + "초 " + c.Ev.Data["gap"] + " | " + c.Ev.Message + " | " + c.Ev.Fallback)) + ")");
            Check(gaps.Select(c => c.Ev.Message).Distinct().Count() == gaps.Count, "한마디 — 같은 말을 되풀이하지 않는다");
            Check(h.Of(EventTypes.RivalPace).Count == 0 && h.Of(EventTypes.PaceComment).Count == 0, "한마디 — 따로 떼어 말하지 않는다");
            var known = new HashSet<string>(PregenSentences.Enumerate().Select(k => k.Value));
            Check(gaps.All(c => Messages.SplitSentences(c.Ev.Message).All(known.Contains)), "한마디 — 모든 문장이 음성 팩 목록에 있다");

            LapRecord L(int n, double g, int id) => new LapRecord { LapNumber = n, GapAhead = g, GapBehind = -1, AheadId = id, Valid = true };
            Check(GapTrends.Closing(new[] { L(1, 5, 1), L(2, 4.6, 1), L(3, 4.0, 1) }, true) == 0.5, "추세: 세 랩 평균");
            Check(GapTrends.Closing(new[] { L(1, 5, 1), L(2, 5.4, 1), L(3, 4.0, 1) }, true) == null, "추세: 들쭉날쭉하면 계산하지 않는다");
            Check(GapTrends.Closing(new[] { L(1, 5, 1), L(2, 4.6, 2), L(3, 4.0, 2) }, true) == null, "추세: 상대가 바뀌면 계산하지 않는다");

            // 라이벌 피트 — 사실만
            double t0 = h.W.Time;
            h.W.Car(1).OnPitRoad = true;
            h.Run(2);
            var pit = h.Of(EventTypes.RivalPit, t0);
            Check(pit.Count == 1 && pit[0].Ev.Message.ToLowerInvariant().Contains("car ahead") && pit[0].Ev.Message.EndsWith("P1.")
                  && Messages.SplitSentences(pit[0].Ev.Message).All(known.Contains),
                  "라이벌 피트는 사실만 (실제 " + (pit.Count > 0 ? pit[0].Ev.Message : "없음") + ")");
        }

        /// <summary>LapBrief만 — 갭 표를 넣고 랩마다 무슨 말을 하는지.</summary>
        private static List<string> Brief(int maxLaps, int? lapsLeft, params (double Ahead, double Behind)[] laps)
        {
            var brief = new LapBrief();
            var state = new RaceState();
            var said = new List<string>();
            for (int i = 0; i < laps.Length; i++)
            {
                var snap = new Snapshot { Session = new SessionInfo { MaxLaps = maxLaps } };
                snap.Session.LiveGaps = new LiveGaps { AheadId = 1, BehindId = 2, Ahead = laps[i].Ahead, Behind = laps[i].Behind };
                var lap = new LapRecord { LapNumber = i + 1, GapAhead = laps[i].Ahead, GapBehind = laps[i].Behind, AheadId = 1, BehindId = 2, Valid = true };
                state.Laps.Add(lap);
                state.RaceEnd.LapsLeft = lapsLeft - i;
                var fresh = new EventBus(null);                    // 쿨다운 없이 말 내용만
                brief.OnLap(state, snap, fresh, lap, null, 0);
                RadioEvent ev = fresh.Pop(0);
                said.Add(ev == null ? "" : ev.Message);
            }
            return said;
        }

        /// <summary>연습에서 달리다 레이스로 — 브리핑이 다시 나오고, 그리드는 퀄리 결과·연료는 잰 소모량으로.</summary>
        private static void FirstBrief()
        {
            const string none = "";
            // 내 차(0)는 전체 4번째, 같은 클래스에서는 3번째. 2번 차는 기록이 없다
            const string quali = "QualifyResultsInfo:\n Results:\n"
                + " - Position: 3\n   ClassPosition: 2\n   CarIdx: 0\n   FastestLap: 2\n   FastestTime: 81.5\n"
                + " - Position: 0\n   ClassPosition: 0\n   CarIdx: 7\n   FastestLap: 2\n   FastestTime: 70.1\n"
                + " - Position: 1\n   ClassPosition: 0\n   CarIdx: 1\n   FastestLap: 2\n   FastestTime: 80.1\n"
                + " - Position: 2\n   ClassPosition: 1\n   CarIdx: 4\n   FastestLap: 2\n   FastestTime: 80.9\n"
                + " - Position: 4\n   ClassPosition: 3\n   CarIdx: 2\n   FastestLap: 0\n   FastestTime: -1.0000\n\n";
            var field = new[]
            {
                new CarDef { Idx = 0, Name = "Me", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 1, Name = "A", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 2, Name = "B", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 4, Name = "C", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 7, Name = "P", Class = "GTP", ClassId = 20, EstLap = 70 },
            };
            int[] ratings = { 2000, 3000, 1500, 2500, 9000 };
            Func<string, string, string, string, bool, string> yaml = (type, laps, time, q, standing) =>
            {
                string y = Yaml(type, laps, time, field);
                for (int i = 0; i < field.Length; i++)
                    y = y.Replace(" - CarIdx: " + field[i].Idx + "\n   UserName", " - CarIdx: " + field[i].Idx
                                  + "\n   IRating: " + ratings[i] + "\n   UserName");
                if (standing)
                    y = y.Replace("  NumStarters: 0\n", "  NumStarters: 0\n  StandingStart: 1\n");
                return y.Replace("DriverInfo:\n", q + "DriverInfo:\n");
            };

            IRacingSessionInfo info = IRacingSessionInfo.FromYaml(yaml("Race", "unlimited", "1200.0000 sec", quali, true));
            info.Strength(0, out int sof, out int rank);
            Check(info.GridClassPlace(info.SessionByNum(0), 0) == 3 && info.GridClassPlace(info.SessionByNum(0), 2) == 0
                  && info.GridClassPlace(info.SessionByNum(0), 7) == 1, "그리드: 클래스 순위, 기록 없는 차는 모름");
            // 손계산: k=2308.3, 평균 exp(-r/k) = 0.38855 → 2182 → 2200
            Check(sof == 2200 && rank == 3 && info.StandingStart, "SoF 2200 · iRating 3위 · 스탠딩 (실제 " + sof + "/" + rank + ")");

            foreach (bool practiced in new[] { true, false })
            {
                var ir = new FakeIRacing();
                ir.SetSessionInfo(yaml("Practice", "unlimited", "3600.0000 sec", none, false));
                var w = new World(ir) { PlayerIdx = 0, NoPositions = true };
                foreach (CarDef d in field)
                    w.Cars.Add(new SimCar { Def = d });
                var h = new Harness(w);
                h.Run(practiced ? 330 : 5, _ => w.Fuel -= practiced ? 0.2 * 2.5 / 80 : 0);
                var p = h.Of(EventTypes.SessionBriefing);
                Check(p.Count == 1 && p[0].Ev.Message.Contains("adio check"), "연습 브리핑 한 번 (" + h.Dump(0) + ")");

                // 레이스: 20분, 게임 순위는 비어 있다. 필요 연료 (15~16랩+1+1) × 2.5 = 42.5~45
                double t0 = w.Time + 0.01;
                ir.SetSessionInfo(yaml("Race", "unlimited", "1200.0000 sec", practiced ? quali : none, !practiced));
                foreach (SimCar c in w.Cars)
                {
                    c.Lap = c.LapCompleted = 0;
                    c.LapStart = 0;
                }
                w.State = IRacingEnums.StateGetInCar;
                w.Moving = false;
                w.TimeRemain = 90;                       // 그리드 대기 시계
                w.Fuel = practiced ? 50 : 45;
                h.Run(65);
                var r = h.Of(EventTypes.SessionBriefing, t0);
                string m = r.Count > 0 ? r[0].Ev.Message : "";
                Console.WriteLine("   브리핑: " + m);
                Check(r.Count == 1, "세션이 레이스로 바뀌면 브리핑이 다시 한 번 (실제 " + r.Count + ")");
                Check(m.Contains("20 minutes") && m.Contains("4 cars in class.") && m.Contains("2200"), "길이는 그리드 대기 시계가 아니라 레이스 길이, SoF");
                if (practiced)
                    Check(m.Contains("P3") && m.Contains("good") && m.Contains("pace lap") && !m.Contains("litres"),
                          "그리드 P3, 완주 연료는 연습에서 잰 값으로");
                else
                    Check(!m.Contains("P1") && m.Contains("45 litres") && !m.Contains("pace lap") && m.ToLowerInvariant().Contains("standing start")
                          && !r[0].Ev.Fallback.Contains("P1") && !r[0].Ev.Fallback.Contains("ormation"),
                          "순위를 모르면 말하지 않고, 잰 적 없으면 리터만, 스탠딩 스타트 (" + (r.Count > 0 ? r[0].Ev.Fallback : "") + ")");
            }
        }

        private static void LapBriefs()
        {
            var a = Brief(0, null, (20, 2.0), (20, 1.6), (20, 1.2), (20, 1.4), (20, 1.4));
            Check(a[0] == "Gap behind, 2.0." && a[1] == "So, gap behind 1.6. He was four tenths quicker."
                  && a[2] == "Gap behind, now 1.2. He's catching, four tenths that lap. He's with us in 3 laps. Keep your head down."
                  && a[3] == "Okay, he's stopped catching. Good job. Car behind at 1.4." && a[4] == "",
                  "한마디: 뒤차가 줄여 오다 멈춘다 (" + string.Join(" / ", a) + ")");
            var b = Brief(0, null, (2.0, -1), (2.0, -1), (2.1, -1), (2.0, -1), (2.0, -1));
            Check(b[1] == "" && b[2] == "" && b[3] == "Gap ahead, still 2.0. Pace is good." && b[4] == "", "한마디: 그대로면 조용히, 세 랩마다 한 번 (" + string.Join(" / ", b) + ")");
            var c = Brief(20, 6, (-1, -1), (-1, -1), (-1, -1));
            Check(c[0] == "" && c[1] == "Okay, 5 laps to go." && c[2] == "", "한마디: 남은 랩 (" + string.Join(" / ", c) + ")");
            Check(Brief(0, 6, (-1, -1), (-1, -1)).All(x => x == ""), "한마디: 시간제는 남은 랩을 말하지 않는다");
            var d = Brief(0, null, (0.8, 1.2));
            Check(d[0] == "Gap ahead, 0.8. Gap behind, 1.2.", "한마디: 앞뒤로 끼었다 (" + d[0] + ")");
            var e = Brief(0, null, (40, -1), (39.9, -1), (39.8, -1));
            Check(e.All(x => x == ""), "한마디: 먼 차는 조용히");
        }

        private static void Straights()
        {
            Harness h = StartRace(Gt3Field);
            h.Run(5);
            h.W.Throttle = 0;
            h.Run(0.4);
            RadioEvent Say(string msg, Priority p)
            {
                var ev = new RadioEvent { Type = "t_" + msg, Message = msg, Priority = p };
                h.Engine.Bus.Push(ev);
                return ev;
            }
            Say("n", Priority.Normal);
            Check(h.Engine.Bus.Pop(0) == null, "브레이킹 중엔 급하지 않은 말을 미룬다");
            Say("c", Priority.High);
            Check(h.Engine.Bus.Pop(0)?.Message == "c", "중요한 말은 미루지 않는다");
            h.W.Throttle = 1;
            h.W.Step(0.2);
            h.W.Write();
            h.Engine.OnPoll(h.Reader.Poll(), true);
            Check(h.Engine.Bus.Pop(0)?.Message == "n", "직선이면 나온다");
            h.W.Steer = 1.2;
            h.W.Step(0.2);
            h.W.Write();
            h.Engine.OnPoll(h.Reader.Poll(), true);
            Say("o", Priority.Normal);
            Check(h.Engine.Bus.Pop(0) == null, "꺾는 중에도 미룬다");
            h.W.Time += 6.1;
            Check(h.Engine.Bus.Pop(0)?.Message == "o", "6초를 넘기면 그냥 말한다");
        }

        /// <summary>시간제 레이스를 끝까지 — 라인마다 센 남은 랩이 실제와 맞는지.</summary>
        private static void TimedRaceLaps(double leaderM, double leaderSpeed, bool white)
        {
            CarDef[] field =
            {
                new CarDef { Idx = 0, Name = "Me", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
                new CarDef { Idx = 1, Name = "Leader", Class = "GT3 Class", ClassId = 10, EstLap = 80 },
            };
            Harness h = StartRace(field, setup: w =>
            {
                w.Me.Pct = 0.9;
                w.Place(w.Car(1), leaderM > 0 ? leaderM : -200);
                w.Car(1).SpeedMs = leaderSpeed;
                w.EndAt = 700;
                w.Fuel = 28;                        // 랩당 2.4리터 — 11랩 남짓, 마지막 랩엔 한 랩 반 아래
            });
            var seen = new List<(int Lap, int? Left)>();
            int last = -1, end = -1;
            for (int i = 0; i < 1200 * 5 && end < 0; i++)
            {
                h.Run(0.2, _ => { h.W.Fuel -= 0.006; if (!white) h.W.Flags = 0; });
                RaceEndTracker re = h.Engine.State.RaceEnd;
                int lap = h.W.Me.LapCompleted;
                if (lap != last && h.W.Time > 12)
                {
                    h.Run(0.4, _ => { h.W.Fuel -= 0.006; if (!white) h.W.Flags = 0; });
                    seen.Add((lap, re.LapsLeft));
                }
                last = lap;
                if (re.Finished)
                    end = lap;
            }
            Check(!white || h.Of(EventTypes.FuelCritical).Count + h.Of(EventTypes.FuelWarning).Count == 0,
                  "완주할 연료면 경고하지 않는다");
            // 첫 두 랩은 페이스를 아직 모른다
            var wrong = seen.Skip(2).Where(s => s.Left != end - s.Lap).ToList();
            Check(end > 0 && seen.Count > 5 && wrong.Count == 0,
                  "시간제 남은 랩 (선두 " + leaderM + "m 앞, " + leaderSpeed + "m/s" + (white ? "" : ", 깃발 없음") + "): 끝 "
                  + end + "랩, 틀린 곳 " + string.Join(" ", wrong.Select(s => s.Lap + "→" + s.Left)));
            var fin = h.Of(EventTypes.RaceMilestone).Where(c => Harness.Pool(c.Ev).StartsWith("final_lap")).ToList();
            Check(fin.Count == 1, "마지막 랩 콜 한 번 (선두 " + leaderM + "m/" + leaderSpeed + " " + white + ": " + string.Join(" ", fin.Select(c => c.T.ToString("F0") + "초")) + ")");
        }
    }
}
