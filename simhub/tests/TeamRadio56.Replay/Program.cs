using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using TeamRadio56.Core.Logic;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// 리플레이 회귀 러너 — 파이썬 tools/replay_calls.py와 짝.
    ///
    /// 녹화 JSONL을 C# 파이프라인(현재: 트래픽 분석기)에 먹이고, 이벤트
    /// 버스가 "수락한" 이벤트를 JSONL로 출력한다. 두 출력이 같으면 포팅이
    /// 파이썬과 같은 판단을 한다는 뜻 (변형 풀 랜덤 멘트는 비교 대상 아님 —
    /// 판단·타이밍·데이터, 그리고 결정적 템플릿 문장 "say"가 비교 대상).
    ///
    /// 사용법: dotnet run -- --replay race.jsonl[.gz] [--out calls.jsonl]
    /// </summary>
    public static class Program
    {
        /// <summary>--voice로 정한 클립 키 목소리 (파일명 덤프·실캐시 확인) — 기본 kokoro bm_george.</summary>
        private static string _keyVoice = VoiceCache.DefaultVoice;

        public static int Main(string[] args)
        {
            string replayPath = null;
            string outPath = null;
            string raceEndTracePath = null;
            bool dumpPregen = false;
            bool dumpCacheNames = false;
            string checkCacheDir = null;
            bool coverage = false;
            bool dumpSentences = false;
            bool dumpSegNames = false;
            int maxTier = PregenSentences.PackMaxTier;
            string assembleDir = null;
            double minPct = 0;
            string fuzzCases = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--replay" && i + 1 < args.Length)
                    replayPath = args[++i];
                else if (args[i] == "--out" && i + 1 < args.Length)
                    outPath = args[++i];
                else if (args[i] == "--race-end-trace" && i + 1 < args.Length)
                    raceEndTracePath = args[++i];
                else if (args[i] == "--lang" && i + 1 < args.Length)
                {
                    // 무전 언어 (en | ko) — 엔진·멘트 풀을 만들기 전에 정한다 (파이썬 --lang)
                    string lang = args[++i];
                    if (lang != "en" && lang != "ko")
                    {
                        Console.Error.WriteLine("--lang " + lang + ": en 또는 ko");
                        return 2;
                    }
                    Messages.SetLanguage(lang);
                }
                else if (args[i] == "--voice" && i + 1 < args.Length)
                {
                    // 무전 목소리 (en-george | ko-m1 | ko-f4) — 언어와 팩 파일명 키 (dump_pregen.py --voice)
                    RadioVoiceInfo v = RadioVoices.Find(args[++i]);
                    if (v == null)
                    {
                        Console.Error.WriteLine("--voice " + args[i] + ": 모르는 목소리");
                        return 2;
                    }
                    Messages.SetLanguage(v.Lang);
                    _keyVoice = v.KeyVoice;
                }
                else if (args[i] == "--dump-pregen")
                    dumpPregen = true;
                else if (args[i] == "--dump-cache-names")
                    dumpCacheNames = true;
                else if (args[i] == "--check-cache" && i + 1 < args.Length)
                    checkCacheDir = args[++i];
                else if (args[i] == "--fixed-check" && i + 1 < args.Length)
                    return FixedCheck(args[++i], outPath ?? FindOut(args));
                else if (args[i] == "--class-check" && i + 1 < args.Length)
                    return ClassCheck(args[++i], outPath ?? FindOut(args));
                else if (args[i] == "--update-selftest")
                    return UpdateSelfTest.Run();
                else if (args[i] == "--voice-selftest")
                    return VoiceSelfTest.Run();
                else if (args[i] == "--dump-voice-table")
                    return VoiceSelfTest.DumpTable(FindOut(args));
                else if (args[i] == "--pack-state-check" && i + 1 < args.Length)
                    return VoiceSelfTest.PackStateCheck(args[++i]);
                else if (args[i] == "--iracing-selftest")
                    return IRacingSelfTest.Run();
                else if (args[i] == "--settings-selftest")
                    return SettingsSelfTest.Run();
                else if (args[i] == "--touch-selftest")
                    return TouchSelfTest.Run();
                else if (args[i] == "--touch-serve")
                    return TouchSelfTest.Serve(i + 1 < args.Length ? int.Parse(args[i + 1]) : TeamRadio56.Core.Touchpad.TouchServer.DefaultPort);
                else if (args[i] == "--dash-selftest")
                    return DashSelfTest.Run(i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null);
                else if (args[i] == "--data-selftest")
                    return DataSelfTest.Run(i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null);
                else if (args[i] == "--lmu-native-dump" && i + 1 < args.Length)
                    return LmuNativeSelfTest.DumpNative(args[i + 1], ArgValue(args, "--extended"), FindOut(args));
                else if (args[i] == "--rf2-dump" && i + 2 < args.Length)
                    return LmuNativeSelfTest.DumpRf2(args[i + 1], args[i + 2], ArgValue(args, "--extended"),
                                                     FindOut(args));
                else if (args[i] == "--lmu-native-selftest" && i + 1 < args.Length)
                    return LmuNativeSelfTest.Run(args[i + 1], ArgValue(args, "--extended"));
                else if (args[i] == "--release-check" && i + 1 < args.Length)
                    return ReleaseCheck.Run(args[++i],
                        ArgValue(args, "--plugin-source")
                            ?? "simhub/src/TeamRadio56.SimHub/Nightshift.cs",
                        ArgValue(args, "--manifest"),
                        ArgValue(args, "--audio-dir"),
                        ArgValue(args, "--voice-dir"));
                else if (args[i] == "--coverage")
                    coverage = true;
                else if (args[i] == "--dump-sentences")
                    dumpSentences = true;
                else if (args[i] == "--dump-seg-names")
                    dumpSegNames = true;
                else if (args[i] == "--tier" && i + 1 < args.Length)
                    maxTier = int.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (args[i] == "--assemble-check" && i + 1 < args.Length)
                    assembleDir = args[++i];
                else if (args[i] == "--fuzz-eval" && i + 1 < args.Length)
                    fuzzCases = args[++i];
                else if (args[i] == "--min" && i + 1 < args.Length)
                    minPct = double.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            if (dumpPregen)
                return DumpPregen(outPath);
            if (dumpCacheNames)
                return DumpCacheNames(outPath);
            if (fuzzCases != null)
                return Fuzz.Eval(fuzzCases, outPath ?? "fuzz_cs.tsv");
            if (dumpSentences || dumpSegNames)
                return DumpSentences(outPath, maxTier, dumpSegNames);
            if (checkCacheDir != null)
                return CheckCache(checkCacheDir, maxTier);
            if (assembleDir != null)
                return AssembleCheck(assembleDir);
            if (replayPath == null)
            {
                Console.Error.WriteLine(
                    "사용법: --replay <file.jsonl[.gz]> [--out calls.jsonl]"
                    + " [--race-end-trace trace.jsonl]"
                    + " | --dump-pregen [--out f] | --dump-cache-names [--out f]"
                    + " | --dump-sentences|--dump-seg-names [--tier N] [--out f]"
                    + " | --replay <f> --coverage [--tier N] [--min 퍼센트]"
                    + " | --check-cache <오디오캐시폴더> [--tier N]"
                    + " | --assemble-check <폴더>"
                    + " | --fuzz-eval <cases.jsonl> [--out f]"
                    + " | --class-check <classes_in.tsv> [--out f]"
                    + " | --update-selftest | --voice-selftest | --settings-selftest | --touch-selftest | --iracing-selftest"
                    + " | --data-selftest [리플레이 폴더] | --dash-selftest [목록 사본]"
                    + " | --dump-voice-table [--out f] | --pack-state-check <폴더>"
                    + " | --lmu-native-dump <native.bin> [--extended ext.bin] [--out f]"
                    + " | --rf2-dump <scoring.bin> <telemetry.bin> [--extended ext.bin] [--out f]"
                    + " | --lmu-native-selftest <native.bin> [--extended ext.bin]"
                    + " | --release-check <audio_pack.txt> [--plugin-source f] [--manifest f [--audio-dir d] [--voice-dir d]]"
                    + "  [--lang en|ko] [--voice en-george|ko-m1|ko-f4] — 언어·목소리는 다른 인자보다 앞에");
                return 2;
            }

            double clock = 0.0;
            var bus = new EventBus(Cooldowns.Default(), () => clock);
            var state = new RaceState();
            var traffic = new TrafficAnalyzer(new TrafficSettings());
            var racecontrol = new RaceControlAnalyzer();
            var health = new HealthAnalyzer();
            var rivals = new RivalAnalyzer();
            var fuel = new FuelAnalyzer();
            var pace = new PaceAnalyzer();
            var tyres = new TyreAnalyzer();
            var strategy = new StrategyEngine();
            bool laptimeEveryLap;
            int statusEveryLaps;
            if (!ReplayConfig(replayPath, out laptimeEveryLap, out statusEveryLaps))
                return 2;
            var reporter = new StatusReporter(laptimeEveryLap, statusEveryLaps);
            var briefer = new SessionBriefer();   // StartSpotterSec 기본 45 = 파이썬 DEFAULTS

            var lines = new List<string>();
            var accepted = new List<RadioEvent>();
            // 'say'는 수락 시점 data로 렌더 — 파이썬 recording_push의 깊은 복사와 같은 시점
            var sayRenderer = new VoiceRenderer(new PhrasePool(new Random(7)));
            bus.Accepted = ev =>
            {
                lines.Add(Format(clock, ev, sayRenderer.RenderDeterministic(ev)));
                accepted.Add(ev);
            };

            var trace = new List<string>();
            int ticks = 0;
            foreach ((Snapshot snap, bool connected) in ReplayLoader.Read(replayPath))
            {
                if (!connected)
                    continue;
                clock = snap.T;
                // main.py on_snapshot 순서: 세션 브리핑 → 분석기 틱 → 상태 갱신(랩 완료 감지)
                briefer.MaybeBrief(state, snap, bus);
                traffic.OnTick(state, snap, bus);
                racecontrol.OnTick(state, snap, bus);
                rivals.OnTick(state, snap, bus);
                health.OnTick(state, snap, bus);
                bool cheqBefore = state.RaceEnd.ChequeredEt.HasValue;
                bool finBefore = state.RaceEnd.Finished;
                int genBefore = state.RaceEnd.Generation;
                LapRecord lap = state.Update(snap);
                RaceEndTracker re = state.RaceEnd;
                if (re.Generation != genBefore)
                {
                    // 세션 재시작(ET 되감기) — 라이브 워커는 이전 레이스 콜을 진작 다 꺼냈다.
                    // 대기 키가 남아 있으면 새 레이스의 같은 키 콜이 항상 거절된다
                    while (bus.Pop(0) != null)
                    {
                    }
                }
                if (state.IsRace && (lap != null || re.ChequeredEt.HasValue != cheqBefore
                                     || re.Finished != finBefore))
                {
                    trace.Add(DataJson(new Dictionary<string, object>
                    {
                        { "t", Math.Round(snap.T, 2) },
                        { "lap", snap.PlayerScoring().TotalLaps },
                        { "laps_left", re.LapsLeft.HasValue ? (object)re.LapsLeft.Value : null },
                        { "finished", re.Finished },
                        { "chequered", re.ChequeredEt.HasValue },
                    }));
                }
                if (lap != null)
                {
                    // main.py on_lap_complete 순서 그대로
                    Dictionary<string, object> fuelStatus = fuel.OnLap(state, snap, bus);
                    pace.OnLap(state, snap, bus, lap);
                    Dictionary<string, object> tyreStatus = tyres.OnLap(state, snap, bus);
                    if (lap.InPits && state.IsRace && !state.RaceOver)
                    {
                        bus.Push(new RadioEvent
                        {
                            Type = EventTypes.StintBriefing,
                            Priority = Priority.Normal,
                            DedupKey = "stint_" + lap.LapNumber,
                        });
                    }
                    strategy.OnLap(state, snap, bus, fuelStatus, tyreStatus);
                    reporter.OnLap(state, snap, bus, fuelStatus, tyreStatus);
                    racecontrol.OnLap(state, snap, bus);
                    rivals.OnLap(state, snap, bus);
                    health.OnLap(state, snap, bus);
                }
                ticks++;
            }

            if (raceEndTracePath != null)
            {
                using var tw = new StreamWriter(raceEndTracePath, false, new UTF8Encoding(false));
                foreach (string line in trace)
                    tw.WriteLine(line);
            }
            if (coverage)
                return Coverage(accepted, maxTier, minPct);

            TextWriter writer = outPath != null
                ? new StreamWriter(outPath, false, new UTF8Encoding(false))
                : Console.Out;
            foreach (string line in lines)
                writer.WriteLine(line);
            if (outPath != null)
            {
                writer.Dispose();
                Console.Error.WriteLine(
                    $"틱 {ticks}개 처리, 수락 이벤트 {lines.Count}개 → {outPath}");
            }
            return 0;
        }

        /// <summary>
        /// 리플레이에서 실제로 나갈 발화 문장을 렌더링해 코코로로 나갈 수 있는
        /// 비율을 잰다 — 통문장 클립(KOKORO), 문장이 전부 세그먼트 목록에 있음
        /// (KOKORO-SEG), 아니면 miss(빠진 문장 출력). --min 미만이면 1.
        /// </summary>
        private static int Coverage(List<RadioEvent> accepted, int maxTier, double minPct)
        {
            var pregen = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> item
                     in PregenTexts.Enumerate(new PhrasePool()))
                pregen.Add(item.Key + "\t" + item.Value);
            var sentences = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> item
                     in PregenSentences.Enumerate(maxTier))
                sentences.Add(item.Key + "\t" + item.Value);

            var renderer = new VoiceRenderer(new PhrasePool(new Random(7)));
            int spoken = 0, whole = 0, seg = 0;
            var byType = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
            foreach (RadioEvent ev in accepted)
            {
                string text = renderer.TextFor(ev).Key;
                if (string.IsNullOrEmpty(text))
                    continue;
                string tone = ev.Tone ?? "casual";
                string kind;
                var missing = new List<string>();
                if (pregen.Contains(tone + "\t" + text))
                {
                    kind = "KOKORO";
                }
                else
                {
                    foreach (string sent in Messages.SplitSentences(text))
                    {
                        if (!sentences.Contains(tone + "\t" + sent))
                            missing.Add(sent);
                    }
                    kind = missing.Count > 0 ? "miss" : "KOKORO-SEG";
                }
                Console.WriteLine("  " + kind.PadRight(11) + " " + ev.Type + " | " + text);
                foreach (string m in missing)
                    Console.WriteLine("      빠진 문장 [" + tone + "] " + m);
                spoken++;
                bool ok = kind != "miss";
                if (kind == "KOKORO") whole++;
                else if (ok) seg++;
                int[] c;
                if (!byType.TryGetValue(ev.Type, out c)) { c = new int[2]; byType[ev.Type] = c; }
                c[0]++; if (ok) c[1]++;
            }
            int hit = whole + seg;
            double pct = spoken > 0 ? 100.0 * hit / spoken : 100.0;
            Console.WriteLine($"발화 {spoken}건 중 코코로 {hit}건 ({pct:F0}%) — "
                + $"통문장 {whole}, 문장 조립 {seg}, 미스(무음) {spoken - hit}");
            foreach (var kv in byType)
                Console.WriteLine($"  {kv.Key}: {kv.Value[1]}/{kv.Value[0]}");
            // 나눗셈 없이 비교 — 100% 기준이 부동소수 오차로 떨어지지 않게
            if (hit * 100.0 < minPct * spoken)
            {
                Console.WriteLine($"❌ 커버리지 {pct:F1}% < 기준 {minPct}%");
                return 1;
            }
            return 0;
        }

        /// <summary>
        /// 사전 캐시 대상 (톤, 텍스트) 전체를 "톤\t텍스트" 정렬·중복 제거로
        /// 출력 — 파이썬 tools/dump_pregen.py와 diff해 멘트 데이터와 슬롯
        /// 포매팅 포팅을 검증한다.
        /// </summary>
        private static int DumpPregen(string outPath)
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            var pool = new TeamRadio56.Core.Logic.PhrasePool();
            foreach (KeyValuePair<string, string> item
                     in TeamRadio56.Core.Logic.PregenTexts.Enumerate(pool))
            {
                set.Add(item.Key + "\t" + item.Value);
            }
            TextWriter writer = outPath != null
                ? new StreamWriter(outPath, false, new UTF8Encoding(false))
                : Console.Out;
            foreach (string line in set)
                writer.WriteLine(line);
            if (outPath != null)
            {
                writer.Dispose();
                Console.Error.WriteLine($"사전 캐시 텍스트 {set.Count}개 → {outPath}");
            }
            return 0;
        }

        /// <summary>
        /// 사전 캐시 전 항목의 kokoro 통문장 파일명을 "톤\t파일명\t텍스트"로 덤프 —
        /// 파이썬 dump_pregen.py --cache-names 출력(kokoro 열)과 diff해 파일명 규약
        /// (md5 앞 20자 등)이 어긋나지 않았는지 검증한다. 보이스는 bm_george 고정.
        /// </summary>
        private static int DumpCacheNames(string outPath)
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            var pool = new TeamRadio56.Core.Logic.PhrasePool();
            foreach (KeyValuePair<string, string> item
                     in TeamRadio56.Core.Logic.PregenTexts.Enumerate(pool))
            {
                set.Add(item.Key + "\t" + VoiceCache.WholeFileName(item.Value, item.Key, _keyVoice)
                        + "\t" + item.Value);
            }
            TextWriter writer = outPath != null
                ? new StreamWriter(outPath, false, new UTF8Encoding(false))
                : Console.Out;
            foreach (string line in set)
                writer.WriteLine(line);
            if (outPath != null)
            {
                writer.Dispose();
                Console.Error.WriteLine($"캐시 파일명 {set.Count}줄 → {outPath}");
            }
            return 0;
        }

        /// <summary>
        /// 문장 단위 사전 생성 대상을 "톤\t문장"(또는 --dump-seg-names면
        /// "톤\t세그먼트파일명\t문장") 정렬·중복 제거로 출력 — 파이썬
        /// dump_pregen.py --sentences / --seg-names와 diff한다.
        /// </summary>
        private static int DumpSentences(string outPath, int maxTier, bool segNames)
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> item
                     in PregenSentences.Enumerate(maxTier))
            {
                set.Add(segNames
                    ? item.Key + "\t" + VoiceCache.SegmentFileName(item.Value, item.Key, _keyVoice)
                      + "\t" + item.Value
                    : item.Key + "\t" + item.Value);
            }
            TextWriter writer = outPath != null
                ? new StreamWriter(outPath, false, new UTF8Encoding(false))
                : Console.Out;
            foreach (string line in set)
                writer.WriteLine(line);
            if (outPath != null)
            {
                writer.Dispose();
                Console.Error.WriteLine($"사전 생성 문장 {set.Count}개 → {outPath}");
            }
            return 0;
        }

        /// <summary>
        /// 세그먼트 조립 바이트 대조 — tools/assemble_check.py가 만든 합성 팩과
        /// messages.tsv("하위폴더\t톤\t멘트")를 읽어 줄 i마다 dir/cs/{i}.wav를 쓴다
        /// (미스면 쓰지 않음). replay-check.sh가 dir/py/{i}.wav와 cmp한다.
        /// </summary>
        private static int AssembleCheck(string dir)
        {
            string outDir = Path.Combine(dir, "cs");
            Directory.CreateDirectory(outDir);
            string[] rows = File.ReadAllLines(Path.Combine(dir, "messages.tsv"), Encoding.UTF8);
            int hits = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                string[] f = rows[i].Split('\t');
                // 런타임(AudioSink.TryAssemble)과 같은 경로 — 자산 확인 + 문장 조회 + 조립
                var cache = new VoiceCache(Path.Combine(dir, f[0]));
                string firstMissing;
                string[] paths = cache.ResolveSegments(f[2], f[1], out firstMissing);
                byte[] wav = paths != null ? RadioAssembler.Build(cache.CacheDir, f[1], paths) : null;
                if (wav == null)
                    continue;
                File.WriteAllBytes(Path.Combine(outDir, i + ".wav"), wav);
                hits++;
            }
            Console.Error.WriteLine($"C# 조립 {hits}/{rows.Length}건 → {outDir}");
            return 0;
        }

        /// <summary>
        /// 실제 오디오 캐시 폴더에 대해 사전 캐시 전 항목을 Resolve하고,
        /// maxTier 이하 문장 세그먼트(_seg1.wav)와 조립 자산 4개도 요구한다 —
        /// 플러그인이 배포 캐시를 몇 개나 찾는지 확인하는 진단 도구.
        /// </summary>
        private static int CheckCache(string cacheDir, int maxTier)
        {
            var cache = new VoiceCache(cacheDir, _keyVoice);
            if (!cache.Available)
            {
                Console.Error.WriteLine("캐시 폴더가 없습니다: " + cacheDir);
                return 2;
            }
            int total = 0, hit = 0, rfx = 0;
            var misses = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pool = new TeamRadio56.Core.Logic.PhrasePool();
            foreach (KeyValuePair<string, string> item
                     in TeamRadio56.Core.Logic.PregenTexts.Enumerate(pool))
            {
                if (!seen.Add(item.Key + "\t" + item.Value))
                    continue;   // 파이썬 pregen과 같은 기준: (톤, 텍스트) 유일
                total++;
                // kokoro 통문장 (효과본 우선, 개발 캐시의 원본도 인정)
                string path = cache.ResolveWholeFx(item.Value, item.Key)
                              ?? cache.ResolveWhole(item.Value, item.Key);
                if (path == null)
                {
                    if (misses.Count < 5)
                        misses.Add("  [" + item.Key + "] " + item.Value);
                    continue;
                }
                hit++;
                if (path.EndsWith("_rfx3.wav", StringComparison.OrdinalIgnoreCase))
                    rfx++;
            }
            Console.WriteLine($"캐시 히트 {hit}/{total} (무전 효과본 {rfx}) — {cacheDir}");
            if (hit < total)
            {
                Console.WriteLine("미스 예시:");
                foreach (string m in misses)
                    Console.WriteLine(m);
            }
            bool ok = hit == total;

            // 문장 세그먼트
            int segTotal = 0, segHit = 0;
            var segMisses = new List<string>();
            foreach (KeyValuePair<string, string> item
                     in PregenSentences.Enumerate(maxTier))
            {
                segTotal++;
                if (File.Exists(Path.Combine(cacheDir,
                        VoiceCache.SegmentFileName(item.Value, item.Key, _keyVoice))))
                {
                    segHit++;
                }
                else if (segMisses.Count < 5)
                {
                    segMisses.Add("  [" + item.Key + "] " + item.Value);
                }
            }
            if (segTotal > 0)
            {
                Console.WriteLine($"문장 세그먼트 {segHit}/{segTotal} (단계 ≤{maxTier})");
                if (segHit < segTotal)
                {
                    Console.WriteLine("세그먼트 미스 예시:");
                    foreach (string m in segMisses)
                        Console.WriteLine(m);
                    ok = false;
                }
                var missingAssets = new List<string>();
                foreach (string name in RadioAssembler.AssetNames)
                {
                    if (!File.Exists(Path.Combine(cacheDir, name)))
                        missingAssets.Add(name);
                }
                if (missingAssets.Count > 0)
                {
                    Console.WriteLine("조립 자산 없음: " + string.Join(", ", missingAssets));
                    ok = false;
                }
                else
                {
                    Console.WriteLine($"조립 자산 {RadioAssembler.AssetNames.Length}개 있음");
                }
            }
            return ok ? 0 : 1;
        }

        /// <summary>
        /// 리플레이 설정 사이드카 (&lt;이름&gt;.config.json) — tools/replay_calls.py replay_sidecar와
        /// 같은 키만 받는다 (리포터). 없으면 기본값(꺼짐). 모르는 키·타입은 실패.
        /// </summary>
        private static bool ReplayConfig(string replay, out bool laptimeEveryLap, out int statusEveryLaps)
        {
            laptimeEveryLap = false;
            statusEveryLaps = 0;
            string baseName = replay.EndsWith(".jsonl.gz", StringComparison.Ordinal)
                ? replay.Substring(0, replay.Length - ".jsonl.gz".Length)
                : Path.Combine(Path.GetDirectoryName(replay) ?? "",
                               Path.GetFileNameWithoutExtension(replay));
            string path = baseName + ".config.json";
            if (!File.Exists(path))
                return true;
            using System.Text.Json.JsonDocument doc =
                System.Text.Json.JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            foreach (System.Text.Json.JsonProperty p in doc.RootElement.EnumerateObject())
            {
                System.Text.Json.JsonValueKind k = p.Value.ValueKind;
                if (p.Name == "reports.laptime_every_lap"
                    && (k == System.Text.Json.JsonValueKind.True || k == System.Text.Json.JsonValueKind.False))
                {
                    laptimeEveryLap = p.Value.GetBoolean();
                }
                else if (p.Name == "reports.status_every_laps" && k == System.Text.Json.JsonValueKind.Number
                         && p.Value.GetRawText().IndexOf('.') < 0)
                {
                    statusEveryLaps = p.Value.GetInt32();
                }
                else
                {
                    Console.Error.WriteLine(path + ": 허용되지 않는 키/타입 " + p.Name + "=" + p.Value.GetRawText());
                    return false;
                }
            }
            return true;
        }

        private static string FindOut(string[] args) => ArgValue(args, "--out");

        private static string ArgValue(string[] args, string name)
        {
            for (int j = 0; j + 1 < args.Length; j++)
                if (args[j] == name)
                    return args[j + 1];
            return null;
        }

        /// <summary>
        /// tools/fixed_check.py가 쓴 "자릿수\t값" 줄을 Messages.PyFixed로
        /// 표기 — 파이썬 f"{v:.Nf}" 기대 출력과 diff한다.
        /// </summary>
        private static int FixedCheck(string inPath, string outPath)
        {
            TextWriter writer = outPath != null
                ? new StreamWriter(outPath, false, new UTF8Encoding(false))
                : Console.Out;
            foreach (string line in File.ReadAllLines(inPath))
            {
                int tab = line.IndexOf('\t');
                if (tab < 0)
                    continue;
                int digits = int.Parse(line.Substring(0, tab), CultureInfo.InvariantCulture);
                double v = double.Parse(line.Substring(tab + 1), NumberStyles.Float,
                                        CultureInfo.InvariantCulture);
                writer.WriteLine(Messages.PyFixed(v, digits));
            }
            if (outPath != null)
                writer.Dispose();
            return 0;
        }

        /// <summary>
        /// tools/class_check.py가 쓴 입력 줄을 VehicleClass로 판정 — 파이썬 기대 출력과 바이트
        /// 단위로 diff한다 (계열·서열·호칭·같은 클래스·빠른 클래스·진단 로그·페이스 중앙값).
        /// </summary>
        private static int ClassCheck(string inPath, string outPath)
        {
            var sb = new StringBuilder();
            foreach (string line in File.ReadAllLines(inPath, new UTF8Encoding(false)))
            {
                if (line.Length == 0)
                    continue;
                sb.Append(ClassCheckLine(line)).Append('\n');
            }
            if (outPath != null)
                File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            else
                Console.Out.Write(sb.ToString());
            return 0;
        }

        private static string ClassCheckLine(string line)
        {
            string[] f = line.Split('\t');
            switch (f[0])
            {
                case "F":
                    return string.Join("\t", line, VehicleClass.Family(f[1]),
                        VehicleClass.Rank(f[1]).ToString(CultureInfo.InvariantCulture),
                        VehicleClass.Display(f[1]), Messages.MultiClassName(f[1]));
                case "R":
                {
                    double pa = double.Parse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture);
                    double pb = double.Parse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture);
                    var pace = new Dictionary<string, double>();
                    if (pa > 0)
                        pace[f[1]] = pa;
                    if (pb > 0 && !pace.ContainsKey(f[2]))
                        pace[f[2]] = pb;
                    return string.Join("\t", line, VehicleClass.SameClass(f[1], f[2]) ? "1" : "0",
                        VehicleClass.Relation(f[1], f[2], pace).ToString(CultureInfo.InvariantCulture),
                        VehicleClass.Spoken(f[1], f[2]),
                        Messages.MultiClassName(VehicleClass.Spoken(f[1], f[2])));
                }
                case "D":
                    return string.Join("\t", line, TrafficAnalyzer.ClassDiagLine(f[1], f[2]),
                        TrafficAnalyzer.ClassDiagLine(f[1], null));
                case "M":
                {
                    var cars = new List<VehicleInfo>();
                    foreach (string item in f[1].Split(';'))
                    {
                        int eq = item.LastIndexOf('=');
                        cars.Add(new VehicleInfo
                        {
                            Class = item.Substring(0, eq),
                            BestLap = double.Parse(item.Substring(eq + 1), NumberStyles.Float,
                                                   CultureInfo.InvariantCulture),
                        });
                    }
                    Dictionary<string, double> med = VehicleClass.Pace(cars);
                    var keys = new List<string>(med.Keys);
                    keys.Sort(StringComparer.Ordinal);
                    var parts = new List<string>();
                    foreach (string k in keys)
                        parts.Add(k + "=" + Messages.PyFixed(med[k], 6));
                    return line + "\t" + string.Join(";", parts);
                }
                default:
                    throw new FormatException("class-check 입력 줄: " + line);
            }
        }

        private static string Format(double t, RadioEvent ev, string say)
        {
            // 파이썬 쪽과 같은 형식: 키 정렬된 JSON 한 줄
            var sb = new StringBuilder();
            sb.Append('{');
            AppendKv(sb, "data", DataJson(ev.Data), raw: true);
            sb.Append(',');
            AppendKv(sb, "key", ev.Key);
            sb.Append(',');
            AppendKv(sb, "message", ev.Message);
            sb.Append(',');
            AppendKv(sb, "prio", ((int)ev.Priority).ToString(CultureInfo.InvariantCulture), raw: true);
            sb.Append(',');
            AppendKv(sb, "say", say);
            sb.Append(',');
            AppendKv(sb, "t", Num(Math.Round(t, 2)), raw: true);
            sb.Append(',');
            AppendKv(sb, "tone", ev.Tone);
            sb.Append(',');
            AppendKv(sb, "type", ev.Type);
            sb.Append(',');
            // 변형 풀 콜이 고른 풀과 슬롯 (replay_calls "voice") — 랜덤 문장 대신 결정적인 부분
            string poolKey;
            Dictionary<string, string> slots;
            if (string.IsNullOrEmpty(ev.Message) && VoiceRenderer.PoolCall(ev, out poolKey, out slots))
            {
                var slotObj = new Dictionary<string, object>();
                foreach (KeyValuePair<string, string> kv in slots)
                    slotObj[kv.Key] = kv.Value;
                AppendKv(sb, "voice", DataJson(new Dictionary<string, object>
                {
                    { "pool", poolKey }, { "slots", slotObj },
                }), raw: true);
            }
            else
            {
                AppendKv(sb, "voice", "null", raw: true);
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string DataJson(Dictionary<string, object> data)
        {
            var sb = new StringBuilder();
            WriteValue(sb, data);
            return sb.ToString();
        }

        /// <summary>파이썬 json.dumps(sort_keys=True, 구분자 컴팩트)와 동일 표기.</summary>
        private static void WriteValue(StringBuilder sb, object v)
        {
            if (v == null)
            {
                sb.Append("null");
            }
            else if (v is string s)
            {
                sb.Append(Quote(s));
            }
            else if (v is int n)
            {
                sb.Append(n.ToString(CultureInfo.InvariantCulture));
            }
            else if (v is double d)
            {
                sb.Append(Num(d));
            }
            else if (v is bool b)
            {
                sb.Append(b ? "true" : "false");
            }
            else if (v is Dictionary<string, object> dict)
            {
                var keys = new List<string>(dict.Keys);
                keys.Sort(StringComparer.Ordinal);
                sb.Append('{');
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    sb.Append(Quote(keys[i])).Append(':');
                    WriteValue(sb, dict[keys[i]]);
                }
                sb.Append('}');
            }
            else if (v is System.Collections.IEnumerable seq)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in seq)
                {
                    if (!first)
                        sb.Append(',');
                    first = false;
                    WriteValue(sb, item);
                }
                sb.Append(']');
            }
            else
            {
                sb.Append(Quote(v.ToString()));
            }
        }

        private static void AppendKv(StringBuilder sb, string key, string value, bool raw = false)
        {
            sb.Append(Quote(key)).Append(':');
            if (value == null)
                sb.Append("null");
            else if (raw)
                sb.Append(value);
            else
                sb.Append(Quote(value));
        }

        private static string Num(double d)
        {
            if (d == Math.Floor(d) && Math.Abs(d) < 1e15)
                return ((long)d).ToString(CultureInfo.InvariantCulture) + ".0";
            return d.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string Quote(string s)
        {
            var sb = new StringBuilder();
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
