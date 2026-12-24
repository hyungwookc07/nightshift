using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TeamRadio56.Core.Telemetry
{
    /// <summary>iRacing 공유 메모리 상태 (설정 화면·로그).</summary>
    public enum IRacingState
    {
        /// <summary>매핑 없음 — iRacing이 안 떠 있다.</summary>
        Absent,
        /// <summary>매핑은 있는데 게임이 연결 상태가 아님 (메뉴·세션 밖·종료 중).</summary>
        Idle,
        /// <summary>헤더·변수 표가 말이 안 됨 — 형식이 다르다.</summary>
        Invalid,
        /// <summary>5초 넘게 값이 안 바뀜.</summary>
        Stale,
        /// <summary>값이 들어오는 중.</summary>
        Live,
    }

    /// <summary>
    /// iRacing SDK 공유 메모리 → Snapshot.
    ///
    /// iRacing이 직접 주지 않는 rF2식 값은 여기서 만든다:
    ///  - 세션 상태·깃발 → mGamePhase 번호 (3 포메이션 → 5 그린이 레이스 스타트, 6 코션, 8 체커),
    ///    코션 중 PitsOpen → mYellowFlagState 2(닫힘)/4(열림)
    ///  - 차별 랩 시작 시각(라인 통과를 본 틱에서 LapDistPct × 직전 랩으로 보정), 피트 횟수(피트로드
    ///    진입 엣지), 피니시(체커 게시 뒤 각자 첫 라인 통과 — 체커를 본 틱의 1위와 그 틱에 넘은 차는 바로)
    ///  - 앞차와의 시간 차 = CarIdxF2Time(리더와의 시간 차) 차이
    /// 주지 않는 값(덴트·충격·휠·공기압·브레이크 온도·월드 좌표·횡위치)은 비워 둔다 — 그 값으로
    /// 판단하는 콜은 조용히 쉰다. 좌우 판정은 CarLeftRight(PlayerInfo.HasSpotter)로 한다.
    /// </summary>
    public sealed class IRacingReader : ISnapshotSource
    {
        public const double StaleSec = 5.0;
        /// <summary>연결 안 된 매핑을 이만큼 쥐고 있었으면 닫는다 (게임 재시작 때 새로 연다).</summary>
        public const double IdleCloseSec = 10.0;
        private const int TearRetries = 4;

        private readonly ILmuMemory _mem;
        private readonly Func<double> _clock;
        private readonly Action<string> _info;

        private readonly byte[] _head = new byte[IRacingLayout.HeaderSize];
        private byte[] _row = new byte[0];
        private Dictionary<string, IRVar> _vars;
        private string _varKey;
        private int _sessionInfoUpdate = int.MinValue;
        private int _lastTick = int.MinValue;
        private double _lastTickChange;
        private double _idleSince = -1;
        private bool _loggedMissing;

        // 차별 추적 — 세션이 바뀌면 지운다
        private sealed class CarTrack
        {
            public int LapCompleted;
            public double LapStartEt;
            public bool OnPitRoad;
            public int Pitstops;
            public int? FinishAt;
            public bool Finished;
            public double CrossEt = -1.0;       // 라인을 넘은 시각 (내 차만)
            public double TimedLap = -1.0;      // 직접 잰 랩 — 공식 기록이 올 때까지만
            public double StaleLastLap = -1.0;  // 라인을 넘을 때 보이던 (지난 랩) 기록
        }

        /// <summary>라인을 넘은 뒤 공식 랩타임을 기다리는 시간.</summary>
        private const double LastLapWaitSec = 6.0;

        private readonly Dictionary<int, CarTrack> _cars = new Dictionary<int, CarTrack>();
        private int _trackedSessionNum = int.MinValue;
        private int _trackedUniqueId = int.MinValue;
        private double _lastSessionTime = -1;
        private bool _chequeredSeen;
        private double? _endEt;
        private readonly IRacingLiveOrder _live = new IRacingLiveOrder();

        public IRacingReader(ILmuMemory mem, Func<double> clock = null, Action<string> info = null)
        {
            _mem = mem;
            _clock = clock ?? (() => SnapshotBuilder.Now());
            _info = info ?? (_ => { });
        }

        /// <summary>실제 게임용 — 이름 있는 매핑을 읽기 전용으로 (만들지 않는다).</summary>
        public static IRacingReader CreateDefault(Action<string> info)
        {
            return new IRacingReader(new MappedLmuMemory(IRacingLayout.MappingName), null, info);
        }

        public bool Connected { get; private set; }

        public IRacingState State { get; private set; } = IRacingState.Absent;

        /// <summary>Invalid일 때 사유.</summary>
        public string InvalidReason { get; private set; }

        /// <summary>마지막으로 해석한 세션 정보 (없으면 null).</summary>
        public IRacingSessionInfo SessionInfo { get; private set; }

        /// <summary>마지막 세션 정보 원문 (진단·녹화용).</summary>
        public string SessionInfoYaml { get; private set; }

        public int SessionInfoUpdate { get { return _sessionInfoUpdate; } }

        /// <summary>마지막 틱의 원시 값 몇 개 — 녹화·진단용 (세션 상태, 깃발, 좌우, 피트 오픈).</summary>
        public Dictionary<string, object> LastRaw { get; private set; }

        /// <summary>마지막으로 읽은 값 줄 (진단용, 없으면 null).</summary>
        public IRacingFrame LastFrame { get; private set; }

        public Snapshot Poll()
        {
            double now = _clock();
            IRacingFrame frame = ReadFrame(now);
            // 연결된 채 이번 틱만 못 읽었으면(찢긴 읽기가 계속됨) 직전 스냅샷 — null을 내면 엔진이
            // "게임 연결 끊김"으로 보고 세션을 리셋한다
            if (frame == null)
                return Connected ? _lastSnap : null;
            LastFrame = frame;
            try
            {
                Snapshot snap = Build(frame, now);
                _lastSnap = snap;
                return snap;
            }
            catch (Exception ex)
            {
                if (!_buildFailLogged)
                {
                    _buildFailLogged = true;
                    _info("iRacing 스냅샷 변환 실패 (직전 값 유지): " + ex);
                }
                return _lastSnap;
            }
        }

        /// <summary>
        /// 좌우 신호(CarLeftRight)만 읽는다 — 스냅샷을 만들지 않아 20Hz로 불러도 가볍다. 마지막 Poll이
        /// 연결 상태가 아니었거나, 변수가 없거나, 복사 중에 버퍼가 바뀌었으면 false (다음 차례에).
        /// </summary>
        public bool ReadSides(out int left, out int right)
        {
            left = right = 0;
            IRVar v;
            if (!Connected || _vars == null || !_vars.TryGetValue("CarLeftRight", out v))
                return false;
            if (!_mem.Read(0, _sideHead, 0, _sideHead.Length))
                return false;
            IRHeader h = IRHeader.Parse(_sideHead);
            if (!h.Connected || h.Invalid(_mem.Capacity) != null
                || _varKey != h.NumVars + "/" + h.VarHeaderOffset + "/" + h.BufLen)
                return false;
            int buf = h.Latest();
            if (!_mem.Read(h.BufOffset[buf] + v.Offset, _sideVal, 0, 4))
                return false;
            int lr = BitConverter.ToInt32(_sideVal, 0);
            if (!_mem.Read(IRacingLayout.OffVarBuf + buf * IRacingLayout.VarBufSize, _sideVal, 0, 4)
                || BitConverter.ToInt32(_sideVal, 0) != h.TickCount[buf])
                return false;
            IRacingEnums.Sides(lr, out left, out right);
            return true;
        }

        private readonly byte[] _sideHead = new byte[IRacingLayout.HeaderSize];
        private readonly byte[] _sideVal = new byte[4];

        private Snapshot _lastSnap;
        private bool _buildFailLogged;

        // -- 메모리 읽기 --------------------------------------------------------

        private IRacingFrame ReadFrame(double now)
        {
            if (!_mem.TryOpen())
            {
                SetState(IRacingState.Absent, null);
                return null;
            }
            IRHeader h = null;
            for (int attempt = 0; attempt < TearRetries; attempt++)
            {
                if (!_mem.Read(0, _head, 0, _head.Length))
                {
                    SetState(IRacingState.Absent, null);
                    return null;
                }
                h = IRHeader.Parse(_head);
                if (!h.Connected)
                {
                    if (_idleSince < 0)
                        _idleSince = now;
                    else if (now - _idleSince >= IdleCloseSec)
                    {
                        _mem.Close();               // 게임이 다시 뜨면 새로 연다
                        _idleSince = -1;
                    }
                    SetState(IRacingState.Idle, null);
                    return null;
                }
                _idleSince = -1;
                string bad = h.Invalid(_mem.Capacity);
                if (bad != null)
                {
                    SetState(IRacingState.Invalid, bad);
                    return null;
                }
                if (!LoadVars(h))
                {
                    SetState(IRacingState.Invalid, InvalidReason ?? "변수 표");
                    return null;
                }
                int buf = h.Latest();
                int tick = h.TickCount[buf];
                if (_row.Length != h.BufLen)
                    _row = new byte[h.BufLen];
                if (!_mem.Read(h.BufOffset[buf], _row, 0, h.BufLen))
                {
                    SetState(IRacingState.Absent, null);
                    return null;
                }
                // 복사하는 동안 게임이 이 버퍼를 다시 썼으면 tickCount가 바뀐다 — 다시
                var tickNow = new byte[4];
                if (!_mem.Read(IRacingLayout.OffVarBuf + buf * IRacingLayout.VarBufSize, tickNow, 0, 4))
                {
                    SetState(IRacingState.Absent, null);
                    return null;
                }
                if (BitConverter.ToInt32(tickNow, 0) != tick)
                    continue;

                LoadSessionInfo(h);
                if (tick != _lastTick)
                {
                    _lastTick = tick;
                    _lastTickChange = now;
                }
                if (now - _lastTickChange >= StaleSec)
                {
                    SetState(IRacingState.Stale, null);
                    return null;
                }
                SetState(IRacingState.Live, null);
                return new IRacingFrame(_vars, (byte[])_row.Clone()) { TickCount = tick };
            }
            // 계속 찢김 — 이번 틱은 건너뛴다 (연결 상태는 그대로)
            return null;
        }

        private void SetState(IRacingState state, string reason)
        {
            if (state != State)
            {
                _info("iRacing 공유 메모리: " + Describe(state, reason));
                if (state == IRacingState.Live)
                    LogMissingVars();
            }
            State = state;
            InvalidReason = reason;
            Connected = state == IRacingState.Live;
        }

        public static string Describe(IRacingState state, string reason)
        {
            switch (state)
            {
                case IRacingState.Absent: return "없음 (iRacing 실행 안 됨)";
                case IRacingState.Idle: return "게임 대기 (세션 밖)";
                case IRacingState.Invalid: return "형식이 다름 — " + reason;
                case IRacingState.Stale: return StaleSec.ToString("F0", CultureInfo.InvariantCulture)
                                                + "초 넘게 갱신 없음";
                default: return "연결됨";
            }
        }

        private bool LoadVars(IRHeader h)
        {
            string key = h.NumVars + "/" + h.VarHeaderOffset + "/" + h.BufLen;
            if (_vars != null && key == _varKey)
                return true;
            var raw = new byte[h.NumVars * IRacingLayout.VarHeaderSize];
            if (!_mem.Read(h.VarHeaderOffset, raw, 0, raw.Length))
                return false;
            Dictionary<string, IRVar> vars = IRVarTable.Parse(raw, h.NumVars, h.BufLen);
            if (vars.Count == 0)
            {
                InvalidReason = "변수 표가 비었음";
                return false;
            }
            _vars = vars;
            _varKey = key;
            _loggedMissing = false;
            _info(string.Format(CultureInfo.InvariantCulture,
                "iRacing 변수 표 {0}개 (SDK 버전 {1}, {2}Hz, 줄 {3}B)", vars.Count, h.Ver, h.TickRate, h.BufLen));
            return true;
        }

        /// <summary>엔진이 쓰는 변수 중 이 게임 버전에 없는 것 — 연결될 때 한 번 기록.</summary>
        private void LogMissingVars()
        {
            if (_loggedMissing || _vars == null)
                return;
            _loggedMissing = true;
            var missing = new List<string>();
            foreach (string name in UsedVars)
            {
                if (!_vars.ContainsKey(name))
                    missing.Add(name);
            }
            if (missing.Count > 0)
                _info("iRacing 변수 중 없는 것 (그 값은 모름으로 처리): " + string.Join(", ", missing.ToArray()));
        }

        /// <summary>이 리더가 읽는 변수 — 없으면 그 값만 모름이 된다.</summary>
        public static readonly string[] UsedVars =
        {
            "SessionTime", "SessionNum", "SessionUniqueID", "SessionState", "SessionFlags",
            "SessionTimeRemain", "IsOnTrack", "IsReplayPlaying", "PlayerCarIdx",
            "CarIdxLap", "CarIdxLapCompleted", "CarIdxLapDistPct", "CarIdxTrackSurface", "CarIdxOnPitRoad",
            "CarIdxPosition", "CarIdxF2Time", "CarIdxEstTime", "CarIdxLastLapTime", "CarIdxBestLapTime",
            "CarIdxSessionFlags", "CarLeftRight", "Speed", "RPM", "Gear", "FuelLevel", "WaterTemp",
            "OilTemp", "EngineWarnings", "OnPitRoad", "PitsOpen", "SteeringWheelAngle",
            "SteeringWheelAngleMax", "YawRate", "VelocityY", "AirTemp", "TrackTempCrew", "Precipitation",
            "TrackWetness", "PlayerCarMyIncidentCount", "Throttle",
        };

        private void LoadSessionInfo(IRHeader h)
        {
            if (h.SessionInfoUpdate == _sessionInfoUpdate && SessionInfo != null)
                return;
            if (h.SessionInfoLen <= 0)
                return;
            var raw = new byte[h.SessionInfoLen];
            if (!_mem.Read(h.SessionInfoOffset, raw, 0, raw.Length))
                return;
            // 읽는 동안 게임이 세션 정보를 다시 썼으면(갱신 번호가 바뀜) 반쯤 쓰인 글일 수 있다 — 다음 틱에
            var update = new byte[4];
            if (!_mem.Read(IRacingLayout.OffSessionInfoUpdate, update, 0, 4)
                || BitConverter.ToInt32(update, 0) != h.SessionInfoUpdate)
                return;
            string yaml = IRacingLayout.CStr(raw, 0, raw.Length);
            try
            {
                IRacingSessionInfo info = IRacingSessionInfo.FromYaml(yaml);
                bool first = SessionInfo == null || SessionInfo.Track != info.Track
                             || SessionInfo.Drivers.Count != info.Drivers.Count;
                SessionInfo = info;
                SessionInfoYaml = yaml;
                _sessionInfoUpdate = h.SessionInfoUpdate;
                if (first)
                    _info(DescribeSession(info));
            }
            catch (Exception ex)
            {
                // 다음 틱에 다시 (update 번호를 넘기지 않는다)
                _info("iRacing 세션 정보 해석 실패: " + ex.Message);
            }
        }

        private static string DescribeSession(IRacingSessionInfo info)
        {
            var classes = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int pace = 0;
            foreach (IRDriver d in info.Drivers.Values)
            {
                if (d.IsPaceCar)
                {
                    pace++;
                    continue;
                }
                if (d.IsSpectator)
                    continue;
                int n;
                classes.TryGetValue(d.ClassKey, out n);
                classes[d.ClassKey] = n + 1;
            }
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, int> kv in classes)
                sb.Append(sb.Length > 0 ? ", " : "").Append('"').Append(kv.Key).Append("\" ").Append(kv.Value);
            return string.Format(CultureInfo.InvariantCulture,
                "iRacing 세션 정보: {0} ({1:F0} m, 피트 제한 {2:F1} km/h) · 차 {3}대 [{4}]{5} · 내 차 #{6}",
                info.Track, info.TrackLengthM, info.PitSpeedLimitKmh, info.Drivers.Count - pace,
                sb.ToString(), pace > 0 ? " · 페이스카 제외" : "", info.DriverCarIdx);
        }

        // -- 스냅샷 변환 ------------------------------------------------------

        private Snapshot Build(IRacingFrame f, double now)
        {
            IRacingSessionInfo info = SessionInfo;
            if (info == null)
                return new Snapshot
                {
                    T = now,
                    InSession = false,
                    Session = new SessionInfo { Sim = Sims.IRacing },
                    Vehicles = new List<VehicleInfo>(),
                };

            double sessionTime = f.Double("SessionTime") ?? 0.0;
            int sessionNum = f.Int("SessionNum") ?? 0;
            int uniqueId = f.Int("SessionUniqueID") ?? 0;
            int state = f.Int("SessionState") ?? 0;
            uint flags = unchecked((uint)(f.Int("SessionFlags") ?? 0));
            int playerIdx = f.Int("PlayerCarIdx") ?? info.DriverCarIdx;
            IRSession ses = info.SessionByNum(sessionNum);
            int sessionType = IRacingSessionInfo.SessionTypeCode(ses != null ? ses.Type : "");
            bool isRace = sessionType >= 10;
            int lr = f.Int("CarLeftRight") ?? IRacingEnums.LROff;
            bool? pitsOpen = f.Bool("PitsOpen");

            // 세션이 바뀌었거나 시계가 뒤로 갔다 — 차별 추적 새로
            if (sessionNum != _trackedSessionNum || uniqueId != _trackedUniqueId
                || sessionTime < _lastSessionTime - 30)
            {
                _cars.Clear();
                _live.Reset();
                _chequeredSeen = false;
                _endEt = null;
                _trackedSessionNum = sessionNum;
                _trackedUniqueId = uniqueId;
            }
            _lastSessionTime = sessionTime;

            bool caution = (flags & (IRacingEnums.FlagCaution | IRacingEnums.FlagCautionWaving)) != 0;
            int phase = GamePhase(state, flags, isRace);
            double trackLen = info.TrackLengthM;

            // 종료 시각: 세션 시계 + 남은 시간 (제한 없으면 0)
            double endEt = 0.0;
            double? remain = f.Double("SessionTimeRemain");
            if (ses != null && ses.TimeSec.HasValue)
            {
                // 시계가 끝나면 남은 시간은 0이나 음수 — 끝난 시각은 그 전에 본 값 그대로다
                if (remain.HasValue && remain.Value > 0 && remain.Value < IRacingSessionInfo.UnlimitedSec)
                    _endEt = sessionTime + remain.Value;
                endEt = _endEt ?? ses.TimeSec.Value;
            }

            var snap = new Snapshot
            {
                T = now,
                Vehicles = new List<VehicleInfo>(),
                Session = new SessionInfo
                {
                    Sim = Sims.IRacing,
                    Track = info.Track,
                    SessionType = sessionType,
                    CurrentEt = sessionTime,
                    EndEt = endEt,
                    MaxLaps = ses != null && ses.Laps.HasValue ? ses.Laps.Value : int.MaxValue,
                    TrackLength = trackLen,
                    GamePhase = phase,
                    YellowState = caution && pitsOpen.HasValue ? (pitsOpen.Value ? 4 : 2) : 0,
                    SectorFlags = new byte[0],
                    PitSpeedLimitKmh = info.PitSpeedLimitKmh,
                    InRealtime = (f.Bool("IsOnTrack") ?? false) && !(f.Bool("IsReplayPlaying") ?? false),
                    Raining = Clamp01(f.Double("Precipitation") ?? 0.0),
                    AmbientTemp = f.Double("AirTemp") ?? 0.0,
                    TrackTemp = f.Double("TrackTempCrew") ?? f.Double("TrackTemp") ?? 0.0,
                    AvgWetness = Wetness(f.Int("TrackWetness") ?? 0),
                    StatusMessage = "",
                    HistoryMessage = "",
                    LocalYellow = !caution
                        && (flags & (IRacingEnums.FlagYellow | IRacingEnums.FlagYellowWaving)) != 0,
                    WhiteFlag = isRace && (flags & IRacingEnums.FlagWhite) != 0,
                    OneLapToGreen = (flags & IRacingEnums.FlagOneLapToGreen) != 0,
                },
            };

            bool chequered = isRace && (state == IRacingEnums.StateCheckered
                                        || state == IRacingEnums.StateCoolDown);
            bool firstChequered = chequered && !_chequeredSeen;
            if (chequered)
                _chequeredSeen = true;

            int carCount = f.Count("CarIdxLapDistPct");
            var f2 = new Dictionary<int, double>();
            foreach (IRDriver d in info.Drivers.Values)
            {
                int i = d.CarIdx;
                if (d.IsPaceCar || d.IsSpectator || i >= carCount)
                    continue;
                double pct = f.Double("CarIdxLapDistPct", i) ?? -1.0;
                int surface = f.Int("CarIdxTrackSurface", i) ?? IRacingEnums.TrkNotInWorld;
                bool inWorld = surface != IRacingEnums.TrkNotInWorld && pct >= 0;
                int lapCompleted = Math.Max(f.Int("CarIdxLapCompleted", i) ?? 0, 0);
                bool onPitRoad = f.Bool("CarIdxOnPitRoad", i) ?? false;
                double lastLap = f.Double("CarIdxLastLapTime", i) ?? -1.0;
                double estTime = f.Double("CarIdxEstTime", i) ?? 0.0;
                int position = f.Int("CarIdxPosition", i) ?? 0;

                CarTrack t;
                bool crossed = false;
                if (!_cars.TryGetValue(i, out t))
                {
                    t = new CarTrack
                    {
                        LapCompleted = lapCompleted,
                        LapStartEt = estTime > 0 ? Math.Max(sessionTime - estTime, 0.0) : 0.0,
                        OnPitRoad = onPitRoad,
                    };
                    _cars[i] = t;
                }
                else
                {
                    if (lapCompleted > t.LapCompleted)
                    {
                        crossed = true;
                        // 게임은 라인을 넘고 몇 초 뒤에야 LastLapTime을 바꾼다 — 그때까지는 직접 잰 값
                        double speed = i == playerIdx ? f.Double("Speed") ?? 0.0 : 0.0;
                        double cross = speed > 5 && trackLen > 0 && pct >= 0 && pct < 0.1
                            ? sessionTime - pct * trackLen / speed : -1.0;
                        t.TimedLap = cross > 0 && t.CrossEt > 0 && lapCompleted == t.LapCompleted + 1
                            ? cross - t.CrossEt : -1.0;
                        t.StaleLastLap = lastLap;
                        t.CrossEt = cross;
                        double since = pct >= 0 && pct < 0.5 && lastLap > 0 ? pct * lastLap : 0.0;
                        t.LapStartEt = sessionTime - since;
                    }
                    if (onPitRoad && !t.OnPitRoad)
                        t.Pitstops++;
                    t.LapCompleted = lapCompleted;
                    t.OnPitRoad = onPitRoad;
                }
                if (t.TimedLap > 0)
                {
                    if (lastLap != t.StaleLastLap || sessionTime - t.CrossEt > LastLapWaitSec)
                        t.TimedLap = -1.0;             // 공식 기록이 왔다 (또는 안 온다)
                    else
                        lastLap = t.TimedLap;
                }
                if (firstChequered)
                {
                    // 체커를 받은 리더(1위)와 이번 틱에 라인을 넘은 차는 지금 피니시, 나머지는 다음 통과
                    if (crossed || position == 1)
                        t.Finished = true;
                    else
                        t.FinishAt = lapCompleted + 1;
                }
                else if (chequered && !t.Finished)
                {
                    if (t.FinishAt.HasValue ? lapCompleted >= t.FinishAt.Value : crossed)
                        t.Finished = true;
                }

                bool isPlayer = i == playerIdx;
                uint carFlags = unchecked((uint)(f.Int("CarIdxSessionFlags", i) ?? 0));
                int finish = t.Finished ? 1 : 0;
                if (isPlayer && (flags & IRacingEnums.FlagDisqualify) != 0)
                    finish = 3;
                var v = new VehicleInfo
                {
                    Id = i,
                    Driver = d.UserName,
                    VehicleName = d.CarName,
                    Class = d.ClassKey,
                    IsPlayer = isPlayer,
                    Place = Math.Max(position, 0),
                    TotalLaps = lapCompleted,
                    LapDist = inWorld && trackLen > 0 ? pct * trackLen : 0.0,
                    LastLap = lastLap,
                    BestLap = f.Double("CarIdxBestLapTime", i) ?? -1.0,
                    InPits = onPitRoad || surface == IRacingEnums.TrkInPitStall,
                    PitState = surface == IRacingEnums.TrkInPitStall ? 3 : (onPitRoad ? 2 : 0),
                    NumPitstops = t.Pitstops,
                    NumPenalties = isPlayer && (flags & IRacingEnums.FlagBlack) != 0 ? 1 : 0,
                    FinishStatus = finish,
                    FlagBlue = isPlayer
                        ? ((flags | carFlags) & IRacingEnums.FlagBlue) != 0
                        : (carFlags & IRacingEnums.FlagBlue) != 0,
                    EstimatedLap = d.ClassEstLapTime,
                    TimeIntoLap = estTime,
                    LapStartEt = t.LapStartEt,
                    InGarage = !inWorld,
                    OffTrack = surface == IRacingEnums.TrkOffTrack,
                    Pos = new double[0],
                };
                double? gap = f.Double("CarIdxF2Time", i);
                if (gap.HasValue && gap.Value >= 0)
                    f2[i] = gap.Value;
                snap.Vehicles.Add(v);
                if (isRace)
                    _live.Observe(i, sessionTime, f.Int("CarIdxLap", i) ?? lapCompleted + 1, inWorld ? pct : -1.0,
                                  t.Finished, trackLen);
            }
            FillGaps(snap.Vehicles, f2);
            // 출발 전과 첫 랩은 게임이 준 순위, 그 뒤는 트랙 위 순서
            if (isRace && phase >= 5 && _live.Apply(snap.Vehicles, playerIdx, sessionTime, trackLen))
                _live.ClassGaps(snap.Vehicles, snap.PlayerScoring(), sessionTime, trackLen, snap.Session);
            VehicleInfo mine = snap.PlayerScoring();
            if (mine != null)
            {
                info.Strength(playerIdx, out snap.Session.FieldStrength, out snap.Session.RatingRank);
                snap.Session.StandingStart = info.StandingStart;
                snap.Session.LengthSec = ses != null ? ses.TimeSec ?? 0.0 : 0.0;
                // 출발 전엔 게임 순위가 비어 있을 수 있다 — 퀄리 결과가 먼저, 둘 다 없으면 모른다(0)
                if (isRace && phase < 5)
                {
                    int grid = info.GridClassPlace(ses, playerIdx);
                    snap.Session.GridClassPlace = grid > 0 ? grid
                        : mine.Place > 0 ? Logic.RaceState.ClassPlaceOf(snap, mine) : 0;
                }
            }
            snap.Session.NumVehicles = snap.Vehicles.Count;
            snap.InSession = snap.Vehicles.Count > 0;
            snap.Player = BuildPlayer(f, info, playerIdx, lr, flags, snap.Vehicles);
            LastRaw = new Dictionary<string, object>
            {
                { "session_state", state },
                { "session_flags", (long)flags },
                { "car_left_right", lr },
                { "pits_open", pitsOpen.HasValue ? (object)pitsOpen.Value : null },
                { "session_num", sessionNum },
                { "session_info_update", _sessionInfoUpdate },
            };
            return snap;
        }

        private static PlayerInfo BuildPlayer(IRacingFrame f, IRacingSessionInfo info, int playerIdx,
                                              int lr, uint flags, List<VehicleInfo> vehicles)
        {
            bool known = false;
            foreach (VehicleInfo v in vehicles)
            {
                if (v.Id == playerIdx)
                {
                    known = true;
                    break;
                }
            }
            if (!known)
                return null;
            int warnings = f.Int("EngineWarnings") ?? 0;
            double steerMax = f.Double("SteeringWheelAngleMax") ?? 0.0;
            double steer = f.Double("SteeringWheelAngle") ?? 0.0;
            int left, right;
            IRacingEnums.Sides(lr, out left, out right);
            bool waterWarn = (warnings & IRacingEnums.EngWaterTemp) != 0;
            bool oilWarn = (warnings & IRacingEnums.EngOilTemp) != 0;
            return new PlayerInfo
            {
                Id = playerIdx,
                LapNumber = f.Int("CarIdxLap", playerIdx) ?? 0,
                SpeedKmh = (f.Double("Speed") ?? 0.0) * 3.6,
                Rpm = f.Double("RPM") ?? 0.0,
                MaxRpm = info.RedLineRpm,
                Gear = f.Int("Gear") ?? 0,
                Fuel = f.Double("FuelLevel") ?? 0.0,
                FuelCapacity = info.FuelCapacityL,
                WaterTemp = f.Double("WaterTemp") ?? 0.0,
                OilTemp = f.Double("OilTemp") ?? 0.0,
                Overheating = waterWarn || oilWarn,
                WaterWarning = waterWarn,
                OilWarning = oilWarn,
                Detached = false,
                FrontWingHeight = 0.0,
                DentSeverity = new byte[0],
                LastImpactEt = 0.0,
                LastImpactMag = 0.0,
                InPitLane = f.Bool("OnPitRoad") ?? false,
                SpeedLimiter = (warnings & IRacingEnums.EngPitSpeedLimiter) != 0,
                // 조향·요·횡속도는 진단용으로만 — 충격 데이터가 없어 얼라인·불안정 판정은 쉰다
                Throttle = f.Double("Throttle"),
                SteerRad = steer,
                Steering = steerMax > 0 ? steer / steerMax : 0.0,
                YawRate = f.Double("YawRate") ?? 0.0,
                LatVel = f.Double("VelocityY") ?? 0.0,
                HasSteerData = false,
                Wheels = new WheelInfo[0],
                HasSpotter = f.Has("CarLeftRight"),
                CarsLeft = left,
                CarsRight = right,
                RepairFlag = (flags & IRacingEnums.FlagRepair) != 0,
                Incidents = f.Int("PlayerCarMyIncidentCount"),
                IncidentLimit = info.IncidentLimit,
            };
        }

        /// <summary>앞 순위 차와의 시간 차 = 리더와의 시간 차(F2Time)의 차이.</summary>
        private static void FillGaps(List<VehicleInfo> vehicles, Dictionary<int, double> f2)
        {
            var byPlace = new List<VehicleInfo>();
            foreach (VehicleInfo v in vehicles)
            {
                if (v.Place > 0)
                    byPlace.Add(v);
            }
            byPlace.Sort((a, b) => a.Place.CompareTo(b.Place));
            for (int k = 0; k < byPlace.Count; k++)
            {
                VehicleInfo v = byPlace[k];
                double mine;
                if (!f2.TryGetValue(v.Id, out mine))
                    continue;
                v.TimeBehindLeader = mine;
                if (k == 0)
                    continue;
                double ahead;
                if (f2.TryGetValue(byPlace[k - 1].Id, out ahead))
                    v.TimeBehindNext = Math.Max(mine - ahead, 0.0);
                v.LapsBehindNext = Math.Max(byPlace[k - 1].TotalLaps - v.TotalLaps, 0);
            }
        }

        /// <summary>
        /// 세션 상태 + 깃발 → rF2 mGamePhase (0 세션 전, 2 그리드, 3 포메이션, 4 출발 신호,
        /// 5 그린, 6 풀코스 옐로, 7 중단, 8 체커).
        /// </summary>
        public static int GamePhase(int state, uint flags, bool isRace)
        {
            switch (state)
            {
                case IRacingEnums.StateGetInCar:
                case IRacingEnums.StateWarmup:
                    return isRace ? 2 : 5;
                case IRacingEnums.StateParadeLaps:
                    return 3;
                case IRacingEnums.StateRacing:
                    if ((flags & IRacingEnums.FlagRed) != 0)
                        return 7;
                    if ((flags & (IRacingEnums.FlagCaution | IRacingEnums.FlagCautionWaving)) != 0)
                        return 6;
                    if (isRace && (flags & IRacingEnums.FlagStartGo) == 0
                        && (flags & (IRacingEnums.FlagStartReady | IRacingEnums.FlagStartSet)) != 0)
                        return 4;
                    return 5;
                case IRacingEnums.StateCheckered:
                case IRacingEnums.StateCoolDown:
                    return 8;
                default:
                    return 0;
            }
        }

        /// <summary>TrackWetness 열거(1 마름 … 7 아주 젖음) → 0..1.</summary>
        public static double Wetness(int w)
        {
            switch (w)
            {
                case 2: return 0.1;
                case 3: return 0.25;
                case 4: return 0.4;
                case 5: return 0.6;
                case 6: return 0.8;
                case 7: return 1.0;
                default: return 0.0;     // 0 모름, 1 마름
            }
        }

        private static double Clamp01(double x)
        {
            return x < 0 ? 0 : (x > 1 ? 1 : x);
        }

        public void Dispose()
        {
            _mem.Dispose();
        }
    }
}
