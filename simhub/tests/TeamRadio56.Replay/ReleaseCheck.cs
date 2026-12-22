using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// --release-check: 릴리스 도구(release.ps1)가 만드는 것을 Core 업데이터 기준으로 검증.
    ///
    ///   --release-check voice_lines/audio_pack.txt [--plugin-source Nightshift.cs]
    ///                   [--manifest dist/release/x.y.z/teamradio56-release.txt] [--audio-dir 팩zip폴더]
    ///
    /// 기술자만 주면 release.ps1과 같은 모양의 매니페스트를 만들어 ReleaseManifest.Parse로 읽는다.
    /// --manifest를 주면 스크립트가 실제로 만든 폴더를 릴리스 서버처럼 내놓고, 사용자 PC의
    /// 업데이트 흐름(확인 → 플러그인 교체 → 음성 팩 설치, zip이 폴더에 있을 때)을 그대로 돌린다.
    /// --audio-dir은 audio_tag 릴리스(audio-&lt;pack&gt;)의 자산 폴더 — 팩 설치를 그 폴더에서 받는다.
    /// --voice-dir(기본 voice_lines)의 다른 목소리 기술자(audio_pack_ko_m1.txt …)와 매니페스트의
    /// audio_ko_m1_* 줄이 같은지도 본다 — 기술자에 줄이 없으면 매니페스트에도 그 목소리 줄이 없어야 한다.
    /// </summary>
    internal static class ReleaseCheck
    {
        private const string Base = "https://release.invalid/releases";
        private static int _pass;
        private static readonly List<string> Failures = new List<string>();

        private sealed class PackDescriptor
        {
            public string Pack = "";
            public string Tag = "";
            public readonly List<AudioAsset> Assets = new List<AudioAsset>();
            /// <summary>변경분 zip (delta=이전팩,이름,sha256,크기) — 없으면 null.</summary>
            public AudioDelta Delta;
        }

        public static int Run(string packPath, string pluginSource, string manifestPath, string audioDir = null,
                              string voiceDir = null)
        {
            _voiceDir = voiceDir ?? "voice_lines";
            string fullVersion = null;
            PackDescriptor pack = null;
            try
            {
                pack = ParseDescriptor(File.ReadAllText(packPath, Encoding.UTF8));
                _pass++;
                fullVersion = ReadPluginVersion(pluginSource);
                _pass++;
            }
            catch (Exception ex)
            {
                Failures.Add(ex.Message);
            }

            if (pack != null && fullVersion != null)
            {
                Console.WriteLine($"  플러그인 {fullVersion} · 음성 팩 {pack.Pack} (zip {pack.Assets.Count}개, "
                                  + $"{pack.Assets.Sum(a => a.Size) / 1048576.0:F1} MB, 자산 위치 {pack.Tag})");
                Section("기술자 → 매니페스트 형식", () => Synthesized(pack, fullVersion));
                Section("기술자 규칙 위반 거부", RejectsBadDescriptors);
                if (manifestPath != null)
                    Section("release.ps1 출력 → 사용자 업데이트 흐름",
                            () => Produced(pack, fullVersion, manifestPath, audioDir));
            }

            if (Failures.Count > 0)
            {
                Console.WriteLine($"❌ 릴리스 도구 검증 실패 {Failures.Count}건 (통과 {_pass}건)");
                foreach (string f in Failures)
                    Console.WriteLine("   - " + f);
                return 1;
            }
            Console.WriteLine($"✅ 릴리스 도구 검증 {_pass}건 통과");
            return 0;
        }

        // release.ps1의 기술자 해석과 같은 규칙 — 어긋나면 스크립트가 먼저 거부하므로
        // 여기서는 커밋된 기술자가 그 규칙과 Core 파서를 둘 다 통과하는지 본다.
        private static string _voiceDir = "voice_lines";

        /// <summary>
        /// 다른 목소리 기술자 — 파일이 없거나 줄이 없으면 null (그 목소리 팩을 아직 낸 적 없다).
        /// </summary>
        private static PackDescriptor VoiceDescriptor(TeamRadio56.Core.Logic.RadioVoiceInfo v)
        {
            string path = Path.Combine(_voiceDir, "audio_pack" + v.FolderSuffix + ".txt");
            if (!File.Exists(path))
                return null;
            string text = File.ReadAllText(path, Encoding.UTF8);
            bool any = text.TrimStart('\uFEFF').Split('\n')
                .Any(l => l.Trim().Length > 0 && !l.Trim().StartsWith("#", StringComparison.Ordinal));
            return any ? ParseDescriptor(text) : null;
        }

        /// <summary>매니페스트의 목소리별 줄 = voice_lines의 그 목소리 기술자 (없으면 줄도 없음).</summary>
        private static void CheckVoicePacks(ReleaseManifest m)
        {
            foreach (TeamRadio56.Core.Logic.RadioVoiceInfo v in TeamRadio56.Core.Logic.RadioVoices.All)
            {
                if (v.FolderSuffix.Length == 0)
                    continue;
                PackDescriptor d;
                try
                {
                    d = VoiceDescriptor(v);
                }
                catch (FormatException ex)
                {
                    Failures.Add(v.Id + " 기술자: " + ex.Message);
                    continue;
                }
                ReleaseManifest view = m.ForVoice(v.Id);
                if (d == null)
                {
                    Check(!view.HasAudioPack, v.Id + ": 기술자에 팩이 없으면 매니페스트에도 없음");
                    continue;
                }
                Check(d.Tag == "audio-" + d.Pack, v.Id + ": tag는 audio-<pack> (" + d.Tag + ")");
                Check(view.HasAudioPack, v.Id + ": 매니페스트에 " + ReleaseManifest.KeyPrefix(v) + "* 줄이 있음");
                if (view.HasAudioPack)
                    CheckPack(view, d);
            }
        }

        private static PackDescriptor ParseDescriptor(string text)
        {
            var d = new PackDescriptor();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in text.TrimStart('\uFEFF').Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    throw new FormatException("audio_pack.txt 줄 형식이 잘못됨: " + line);
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "pack":
                        d.Pack = val;
                        break;
                    case "tag":
                        d.Tag = val;
                        break;
                    case "asset":
                        string[] parts = val.Split(',');
                        if (parts.Length != 3)
                            throw new FormatException("asset 줄은 이름,sha256,크기: " + line);
                        string name = parts[0].Trim();
                        string sha = parts[1].Trim().ToLowerInvariant();
                        if (!ReleaseManifest.IsSafeName(name)
                            || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            throw new FormatException("asset 이름이 잘못됨: " + name);
                        if (!Regex.IsMatch(sha, "^[0-9a-f]{64}$"))
                            throw new FormatException("asset sha256이 잘못됨: " + name);
                        if (!long.TryParse(parts[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                                           out long size) || size <= 0)
                            throw new FormatException("asset 크기가 잘못됨: " + name);
                        if (!seen.Add(name))
                            throw new FormatException("asset 이름 중복: " + name);
                        d.Assets.Add(new AudioAsset(name, sha, size));
                        break;
                    case "delta":
                        string[] dp = val.Split(',');
                        if (dp.Length != 4)
                            throw new FormatException("delta 줄은 이전팩,이름,sha256,크기: " + line);
                        if (d.Delta != null)
                            throw new FormatException("delta 줄이 두 개");
                        string dBase = dp[0].Trim(), dName = dp[1].Trim(), dSha = dp[2].Trim().ToLowerInvariant();
                        if (!ReleaseManifest.IsSafeName(dBase))
                            throw new FormatException("delta 이전 팩 이름이 잘못됨: " + dBase);
                        if (!ReleaseManifest.IsSafeName(dName)
                            || !dName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            throw new FormatException("delta 이름이 잘못됨: " + dName);
                        if (!Regex.IsMatch(dSha, "^[0-9a-f]{64}$"))
                            throw new FormatException("delta sha256이 잘못됨: " + dName);
                        if (!long.TryParse(dp[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                                           out long dSize) || dSize <= 0)
                            throw new FormatException("delta 크기가 잘못됨: " + dName);
                        d.Delta = new AudioDelta(dBase, new AudioAsset(dName, dSha, dSize));
                        break;
                    default:
                        throw new FormatException("audio_pack.txt에 모르는 키: " + key);
                }
            }
            if (!ReleaseManifest.IsSafeName(d.Pack))
                throw new FormatException("pack이 비었거나 잘못됨: '" + d.Pack + "'");
            if (!ReleaseManifest.IsSafeName(d.Tag))
                throw new FormatException("tag가 비었거나 잘못됨: '" + d.Tag + "'");
            if (d.Assets.Count == 0)
                throw new FormatException("asset 줄이 없음");
            if (d.Delta != null && seen.Contains(d.Delta.Asset.Name))
                throw new FormatException("delta 이름이 asset과 같음: " + d.Delta.Asset.Name);
            if (d.Delta != null && d.Delta.From == d.Pack)
                throw new FormatException("delta 이전 팩이 이 팩과 같음");
            return d;
        }

        private static string ReadPluginVersion(string path)
        {
            Match m = Regex.Match(File.ReadAllText(path, Encoding.UTF8),
                                  "public\\s+const\\s+string\\s+Version\\s*=\\s*\"([^\"]+)\"");
            if (!m.Success)
                throw new FormatException("Version 상수를 찾지 못함: " + path);
            if (PluginVersion.ParseNumeric(m.Groups[1].Value) == null)
                throw new FormatException("Version이 x.y.z로 시작하지 않음: " + m.Groups[1].Value);
            return m.Groups[1].Value;
        }

        /// <summary>사람이 받는 zip — 플러그인 DLL 하나만, 업데이터용 zip의 것과 같은 바이트.</summary>
        private static void CheckSetupZip(string manifestPath, string dir, string v, string pluginZip)
        {
            string[] lines = File.ReadAllLines(manifestPath, Encoding.UTF8);
            string Value(string key) =>
                lines.Where(l => l.StartsWith(key + "=", StringComparison.Ordinal))
                     .Select(l => l.Substring(key.Length + 1)).SingleOrDefault() ?? "";
            Check(Value("setup_asset") == "Nightshift-plugin-" + v + ".zip", "setup_asset 이름");
            string setup = Path.Combine(dir, "Nightshift-plugin-" + v + ".zip");
            Check(File.Exists(setup), "받는 용 zip이 매니페스트 옆에 있음");
            if (!File.Exists(setup))
                return;
            Check(Sha256Util.FileMatches(setup, Value("setup_sha256")), "setup_sha256 = zip 실제 해시");
            string dll = PluginSwap.DllNames[0];
            using (ZipArchive za = ZipFile.OpenRead(setup))
            {
                Check(za.Entries.Select(e => e.FullName).SequenceEqual(new[] { dll }), "받는 용 zip에는 DLL 하나만");
                Check(EntryBytes(setup, dll).SequenceEqual(EntryBytes(pluginZip, dll)), "두 zip의 플러그인 DLL이 같음");
            }
        }

        private static byte[] EntryBytes(string zip, string name)
        {
            using (ZipArchive za = ZipFile.OpenRead(zip))
            using (Stream s = za.GetEntry(name).Open())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        /// <summary>
        /// 0.21~0.26 사용자의 업데이트 — 그 버전은 zip에서 두 DLL을 꺼내 둘 다 바꾼다(하나라도 없으면 거부).
        /// 새 플러그인이 시작하면서 빈 Core를 치워 DLL 하나만 남아야 한다.
        /// </summary>
        private static void OldUpdaterFlow(string zip, string root)
        {
            string[] two = { PluginSwap.MergedDllName, PluginSwap.DllNames[0] };
            string dir = Path.Combine(root, "SimHub-old");
            string staging = Path.Combine(root, "staging-old");
            Directory.CreateDirectory(dir);
            foreach (string n in two)
                File.WriteAllBytes(Path.Combine(dir, n), Encoding.ASCII.GetBytes("MZold-" + n));
            SafeZip.ExtractRequired(zip, staging, two);
            foreach (string n in two)
            {
                byte[] b = File.ReadAllBytes(Path.Combine(staging, n));
                Check(b.Length > 2 && b[0] == 'M' && b[1] == 'Z', "0.26 업데이터: " + n + " 이(가) DLL 형식");
            }
            PluginSwap.Install(dir, staging, two, RealFileOps.Instance);
            UpdateService.CleanupOnStartup(dir);
            UpdateService.RetireMergedDll(dir);
            Check(Directory.GetFiles(dir).Select(Path.GetFileName).SequenceEqual(PluginSwap.DllNames),
                  "0.26에서 업데이트 → 다음 시작 뒤 DLL 하나만 남음");
            Check(File.ReadAllBytes(Path.Combine(dir, PluginSwap.DllNames[0]))
                      .SequenceEqual(EntryBytes(zip, PluginSwap.DllNames[0])), "0.26에서 업데이트 → 새 플러그인 DLL");
        }

        private static string NumericVersion(string full) =>
            Regex.Match(full, @"^\d+\.\d+\.\d+").Value;

        /// <summary>release.ps1 8단계와 같은 줄 구성.</summary>
        private static string ManifestText(PackDescriptor p, string fullVersion, string pluginSha, string notes)
        {
            string v = NumericVersion(fullVersion);
            var sb = new StringBuilder();
            sb.Append("# teamradio56 릴리스 매니페스트 — release.ps1이 생성 (" + fullVersion + ")\n");
            sb.Append("format=1\n");
            sb.Append("version=" + v + "\n");
            sb.Append("tag=v" + v + "\n");
            sb.Append("plugin_asset=teamradio56-plugin-" + v + ".zip\n");
            sb.Append("plugin_sha256=" + pluginSha + "\n");
            sb.Append("audio_pack=" + p.Pack + "\n");
            sb.Append("audio_tag=" + p.Tag + "\n");
            sb.Append("audio_assets=" + string.Join(",", p.Assets.Select(a => a.Name)) + "\n");
            sb.Append("audio_sha256=" + string.Join(",", p.Assets.Select(a => a.Sha256)) + "\n");
            sb.Append("audio_size=" + string.Join(",", p.Assets.Select(a => a.Size.ToString(CultureInfo.InvariantCulture))) + "\n");
            if (p.Delta != null)
            {
                sb.Append("audio_delta_from=" + p.Delta.From + "\n");
                sb.Append("audio_delta_asset=" + p.Delta.Asset.Name + "\n");
                sb.Append("audio_delta_sha256=" + p.Delta.Asset.Sha256 + "\n");
                sb.Append("audio_delta_size=" + p.Delta.Asset.Size.ToString(CultureInfo.InvariantCulture) + "\n");
            }
            if (notes != null)
                sb.Append("notes=" + notes + "\n");
            return sb.ToString();
        }

        private static void Synthesized(PackDescriptor p, string fullVersion)
        {
            string v = NumericVersion(fullVersion);
            ReleaseManifest m = ReleaseManifest.Parse(
                ManifestText(p, fullVersion, new string('a', 64), "요약 한 줄"));
            Check(m.Version == v && m.Tag == "v" + v, "version/tag = " + m.Version + "/" + m.Tag);
            Check(PluginVersion.Compare(m.Version, fullVersion) == 0,
                  "매니페스트 버전이 플러그인 버전 숫자부와 같음");
            Check(m.PluginAsset == "teamradio56-plugin-" + v + ".zip", "plugin_asset 이름");
            CheckPack(m, p);
            Check(m.Notes == "요약 한 줄", "notes");
            Check(ReleaseManifest.Parse(ManifestText(p, fullVersion, new string('a', 64), null)).Notes == "",
                  "notes 생략 가능");

            // 팩 자산은 전용 릴리스(audio-<pack>)에 둔다. 예전 방식(플러그인 릴리스에 함께)은
            // 아직 없는 미래 태그를 가리키면 사용자 음성 팩 업데이트가 404가 된다
            bool own = p.Tag == "audio-" + p.Pack;
            bool legacy = p.Tag.StartsWith("v", StringComparison.Ordinal)
                          && PluginVersion.ParseNumeric(p.Tag) != null && PluginVersion.Compare(p.Tag, v) <= 0;
            Check(own || legacy,
                  "audio_pack.txt의 tag(" + p.Tag + ")는 audio-" + p.Pack + " 또는 이번 버전(" + v + ") 이하 v태그");
            Check(p.Assets.Sum(a => a.Size) < 512L * 1024 * 1024, "음성 팩 전체 크기가 상식적 (< 512 MB)");
        }

        private static void CheckPack(ReleaseManifest m, PackDescriptor p)
        {
            Check(m.AudioPack == p.Pack && m.AudioTag == p.Tag, "audio_pack/audio_tag가 기술자와 같음");
            Check(m.AudioAssets.Count == p.Assets.Count, "audio_assets 개수");
            for (int i = 0; i < Math.Min(m.AudioAssets.Count, p.Assets.Count); i++)
            {
                AudioAsset a = m.AudioAssets[i], b = p.Assets[i];
                Check(a.Name == b.Name && a.Sha256 == b.Sha256 && a.Size == b.Size,
                      "audio 자산 #" + (i + 1) + " (" + b.Name + ") 이름·sha·크기 일치");
            }
            Check(m.AudioTotalSize == p.Assets.Sum(a => a.Size), "AudioTotalSize = 기술자 합계");
            Check(m.AudioDeltaError == null, "audio_delta_* 형식 (" + m.AudioDeltaError + ")");
            if (p.Delta == null)
            {
                Check(m.AudioDelta == null, "기술자에 변경분이 없으면 매니페스트에도 없음");
                return;
            }
            Check(m.AudioDelta != null && m.AudioDelta.From == p.Delta.From
                  && m.AudioDelta.Asset.Name == p.Delta.Asset.Name && m.AudioDelta.Asset.Sha256 == p.Delta.Asset.Sha256
                  && m.AudioDelta.Asset.Size == p.Delta.Asset.Size, "변경분 이전 팩·이름·sha·크기가 기술자와 같음");
        }

        private static void RejectsBadDescriptors()
        {
            const string sha = "bf9ab0afd1c2875444ba73bb369fc4b02a5a6fec79a7f1c921f525b340f771ad";
            string ok = "pack=p1\ntag=v1.0.0\nasset=a.zip," + sha + ",10\n";
            Check(ParseDescriptor("\uFEFF# c\r\n" + ok.Replace("\n", "\r\n")).Assets.Count == 1, "BOM·CRLF·주석 허용");
            Rejects(ok + "asset=a.zip," + sha + ",10\n", "중복 asset");
            Rejects("pack=p1\ntag=v1.0.0\n", "asset 없음");
            Rejects("tag=v1.0.0\nasset=a.zip," + sha + ",10\n", "pack 없음");
            Rejects("pack=p1\nasset=a.zip," + sha + ",10\n", "tag 없음");
            Rejects("pack=p1\ntag=v1.0.0\nasset=../a.zip," + sha + ",10\n", "경로 문자 asset");
            Rejects("pack=p1\ntag=v1.0.0\nasset=a.wav," + sha + ",10\n", "zip 아닌 asset");
            Rejects("pack=p1\ntag=v1.0.0\nasset=a.zip,abc,10\n", "짧은 sha");
            Rejects("pack=p1\ntag=v1.0.0\nasset=a.zip," + sha + ",0\n", "크기 0");
            Rejects("pack=p1\ntag=v1.0.0\nasset=a.zip," + sha + "\n", "크기 빠짐");
            Rejects(ok + "audio_tag=v1\n", "모르는 키 (오타)");
            Check(ParseDescriptor(ok + "delta=p0,d.zip," + sha + ",5\n").Delta.From == "p0", "delta 줄 허용");
            Rejects(ok + "delta=p0,d.zip," + sha + ",5\ndelta=p0,e.zip," + sha + ",5\n", "delta 두 줄");
            Rejects(ok + "delta=p0,a.zip," + sha + ",5\n", "delta 이름 = asset");
            Rejects(ok + "delta=p1,d.zip," + sha + ",5\n", "delta 이전 팩 = 이 팩");
            Rejects(ok + "delta=d.zip," + sha + ",5\n", "delta 칸 수");
            Rejects(ok + "delta=p0,d.zip,abc,5\n", "delta 짧은 sha");
            Rejects("pack=p 1\ntag=v1.0.0\nasset=a.zip," + sha + ",10\n", "공백 든 pack");
        }

        private static void Rejects(string text, string what)
        {
            try
            {
                ParseDescriptor(text);
                Failures.Add("기술자 거부 기대: " + what);
            }
            catch (FormatException)
            {
                _pass++;
            }
        }

        private static void Produced(PackDescriptor p, string fullVersion, string manifestPath, string audioDir)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
            audioDir = audioDir != null ? Path.GetFullPath(audioDir) : null;
            string v = NumericVersion(fullVersion);
            ReleaseManifest m = ReleaseManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            Check(Path.GetFileName(manifestPath) == ReleaseManifest.FileName, "매니페스트 파일 이름");
            Check(m.Version == v && m.Tag == "v" + v, "version/tag = 플러그인 버전");
            Check(m.PluginAsset == "teamradio56-plugin-" + v + ".zip", "plugin_asset 이름");
            CheckPack(m, p);
            CheckVoicePacks(m);
            byte[] head = File.ReadAllBytes(manifestPath).Take(3).ToArray();
            Check(!(head.Length == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF),
                  "매니페스트는 BOM 없는 UTF-8");

            string zip = Path.Combine(dir, m.PluginAsset);
            Check(File.Exists(zip), "플러그인 zip이 매니페스트 옆에 있음");
            if (!File.Exists(zip))
                return;
            Check(Sha256Util.FileMatches(zip, m.PluginSha256), "plugin_sha256 = zip 실제 해시");
            using (ZipArchive za = ZipFile.OpenRead(zip))
            {
                var names = za.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Check(names.SequenceEqual(new[] { PluginSwap.MergedDllName, PluginSwap.DllNames[0] }),
                      "업데이터용 zip = 빈 Core + 플러그인 DLL: " + string.Join(", ", names));
            }
            CheckSetupZip(manifestPath, dir, v, zip);

            // 릴리스 폴더를 서버처럼 내놓고 사용자 PC 흐름을 돌린다
            string root = Path.Combine(Path.GetTempPath(), "teamradio56-releasecheck-" + Guid.NewGuid().ToString("N"));
            try
            {
                string pluginDir = Path.Combine(root, "SimHub");
                string cacheDir = Path.Combine(root, "audio_cache");
                Directory.CreateDirectory(pluginDir);
                Directory.CreateDirectory(cacheDir);
                foreach (string n in PluginSwap.DllNames)
                    File.WriteAllBytes(Path.Combine(pluginDir, n), Encoding.ASCII.GetBytes("MZold-" + n));

                var dl = new FolderDownloader(dir, m.Tag, audioDir, m.AudioTag);
                var svc = new UpdateService(dl, Base);
                UpdateCheck oldUser = svc.Check("0.15.0-kokoro", cacheDir, CancellationToken.None);
                Check(oldUser.PluginUpdateAvailable, "0.15 사용자에게 플러그인 업데이트가 뜸");
                Check(oldUser.AudioUpdateAvailable, "팩 없는 사용자에게 음성 팩 업데이트가 뜸");
                Check(!svc.Check(fullVersion, cacheDir, CancellationToken.None).PluginUpdateAvailable,
                      "같은 버전 사용자에게는 플러그인 업데이트가 안 뜸");

                svc.InstallPlugin(oldUser.Latest, pluginDir, Path.Combine(root, "work"), null, CancellationToken.None);
                using (ZipArchive za = ZipFile.OpenRead(zip))
                {
                    foreach (string n in PluginSwap.DllNames)
                    {
                        byte[] want;
                        using (var ms = new MemoryStream())
                        {
                            using (Stream s = za.GetEntry(n).Open())
                                s.CopyTo(ms);
                            want = ms.ToArray();
                        }
                        Check(File.ReadAllBytes(Path.Combine(pluginDir, n)).SequenceEqual(want),
                              n + " 이(가) 릴리스 zip 내용으로 교체됨");
                        Check(File.Exists(Path.Combine(pluginDir, n + ".old")), n + ".old 백업 남음");
                    }
                }
                Check(UpdateService.CleanupOnStartup(pluginDir) == PluginSwap.DllNames.Length,
                      "다음 시작 때 .old 정리");
                OldUpdaterFlow(zip, root);

                string packDir = audioDir
                                 ?? (m.AudioTag == m.Tag ? dir : null);
                if (audioDir != null)
                    Check(m.AudioAssets.All(a => File.Exists(Path.Combine(audioDir, a.Name))),
                          "--audio-dir에 매니페스트의 음성 팩 zip이 전부 있음");
                if (packDir != null && m.AudioAssets.All(a => File.Exists(Path.Combine(packDir, a.Name))))
                {
                    long entries = 0;
                    foreach (AudioAsset a in m.AudioAssets)
                        using (ZipArchive za = ZipFile.OpenRead(Path.Combine(packDir, a.Name)))
                            entries += za.Entries.Count;
                    svc.InstallAudioPack(oldUser.Latest, cacheDir, Path.Combine(root, "work"), null,
                                         CancellationToken.None);
                    Check(AudioPack.Installed(cacheDir) == m.AudioPack, "음성 팩 설치 후 표식 = " + m.AudioPack);
                    int wav = Directory.GetFiles(cacheDir, "*.wav").Length;
                    Check(wav > 0 && wav == entries, $"음성 팩 wav {wav}개 = zip 항목 {entries}개");
                    Check(!AudioPack.NeedsUpdate(oldUser.Latest, cacheDir), "설치 후 음성 팩 업데이트가 더 안 뜸");
                    Console.WriteLine($"  음성 팩 {m.AudioPack} 설치 흐름 확인 ({m.AudioTag}) — wav {wav}개");
                    if (m.AudioDelta != null)
                        DeltaFlow(m, packDir, cacheDir, root, dl);
                }
                else
                {
                    Console.WriteLine("  (음성 팩 zip이 릴리스 폴더에 없어 팩 설치 흐름은 건너뜀)");
                }
            }
            catch (UpdateException ex)
            {
                Failures.Add("업데이트 흐름 실패 [" + ex.Kind + "] " + ex.Message);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 이전 팩 사용자의 변경분 경로 — 방금 설치한 새 팩 캐시에서 변경분 클립을 지우고 표식을 이전 팩으로
        /// 돌린 뒤(= 이전 팩만 있는 PC) 업데이트하면 변경분 zip 하나만 받고 새 팩과 같은 캐시가 되어야 한다.
        /// 변경분 항목이 팩 zip 항목의 부분집합인지도 본다 (pack_audio.py verify와 같은 규칙).
        /// </summary>
        private static void DeltaFlow(ReleaseManifest m, string packDir, string fullCache, string root,
                                      FolderDownloader dl)
        {
            string deltaZip = Path.Combine(packDir, m.AudioDelta.Asset.Name);
            Check(File.Exists(deltaZip), "변경분 zip이 팩 폴더에 있음: " + m.AudioDelta.Asset.Name);
            if (!File.Exists(deltaZip))
                return;
            Check(Sha256Util.FileMatches(deltaZip, m.AudioDelta.Asset.Sha256)
                  && new FileInfo(deltaZip).Length == m.AudioDelta.Asset.Size, "변경분 zip sha·크기 = 매니페스트");
            var packEntries = new HashSet<string>(StringComparer.Ordinal);
            foreach (AudioAsset a in m.AudioAssets)
                using (ZipArchive za = ZipFile.OpenRead(Path.Combine(packDir, a.Name)))
                    foreach (ZipArchiveEntry e in za.Entries)
                        packEntries.Add(e.FullName);
            string[] deltaEntries;
            using (ZipArchive za = ZipFile.OpenRead(deltaZip))
                deltaEntries = za.Entries.Select(e => e.FullName).ToArray();
            Check(deltaEntries.All(packEntries.Contains), "변경분 항목은 팩 zip 항목의 부분집합");

            string cache = Path.Combine(root, "audio_cache_prev");
            Directory.CreateDirectory(cache);
            foreach (string f in Directory.GetFiles(fullCache, "*.wav"))
            {
                string name = Path.GetFileName(f);
                if (Array.IndexOf(deltaEntries, name) < 0)
                    File.Copy(f, Path.Combine(cache, name));
            }
            AudioPack.WriteMarker(cache, m.AudioDelta.From);
            var svc = new UpdateService(dl, Base);
            UpdateCheck prevUser = svc.Check("0.15.0-kokoro", cache, CancellationToken.None);
            Check(prevUser.AudioUpdateAvailable && prevUser.AudioDownloadSize == m.AudioDelta.Asset.Size,
                  "이전 팩 사용자: 받을 크기 = 변경분");
            svc.InstallAudioPack(prevUser.Latest, cache, Path.Combine(root, "work_prev"), null, CancellationToken.None);
            Check(svc.LastAudioInstallWasDelta, "이전 팩 사용자는 변경분으로 설치 (" + svc.LastAudioDeltaFailure + ")");
            Check(AudioPack.Installed(cache) == m.AudioPack, "변경분 설치 후 표식 = " + m.AudioPack);
            int full = Directory.GetFiles(fullCache, "*.wav").Length, got = Directory.GetFiles(cache, "*.wav").Length;
            Check(got == full, $"변경분 설치 후 wav {got}개 = 전체 설치 {full}개");
            Console.WriteLine($"  변경분 {m.AudioDelta.From} → {m.AudioPack} 설치 흐름 확인 — 클립 {deltaEntries.Length}개");
        }

        /// <summary>릴리스 폴더를 GitHub releases/{latest/download, download/tag} 처럼 내놓는다.
        /// 음성 팩 폴더를 주면 download/{audioTag}/ 를 그 폴더로 잇는다.</summary>
        private sealed class FolderDownloader : IDownloader
        {
            private readonly string _dir;
            private readonly string _tag;
            private readonly string _audioDir;
            private readonly string _audioTag;

            public FolderDownloader(string dir, string tag, string audioDir, string audioTag)
            {
                _dir = dir;
                _tag = tag;
                _audioDir = audioDir;
                _audioTag = audioTag;
            }

            private string Map(string url)
            {
                string latest = Base + "/latest/download/";
                string tagged = Base + "/download/" + Uri.EscapeDataString(_tag) + "/";
                string audio = _audioDir != null && _audioTag != _tag
                    ? Base + "/download/" + Uri.EscapeDataString(_audioTag) + "/" : null;
                string name = null;
                string folder = _dir;
                if (url.StartsWith(latest, StringComparison.Ordinal))
                    name = url.Substring(latest.Length);
                else if (url.StartsWith(tagged, StringComparison.Ordinal))
                    name = url.Substring(tagged.Length);
                else if (audio != null && url.StartsWith(audio, StringComparison.Ordinal))
                {
                    name = url.Substring(audio.Length);
                    folder = _audioDir;
                }
                string path = name != null ? Path.Combine(folder, Uri.UnescapeDataString(name)) : null;
                if (path == null || !File.Exists(path))
                    throw new UpdateException(UpdateErrorKind.NotFound, "404 (릴리스 폴더): " + url);
                return path;
            }

            public string DownloadText(string url, CancellationToken ct) =>
                File.ReadAllText(Map(url), Encoding.UTF8);

            public void DownloadFile(string url, string destPath, Action<long, long> progress,
                                     CancellationToken ct)
            {
                File.Copy(Map(url), destPath, true);
            }
        }

        private static void Section(string name, Action body)
        {
            int before = Failures.Count;
            try
            {
                body();
            }
            catch (Exception ex)
            {
                Failures.Add(name + ": 예외 " + ex.GetType().Name + " — " + ex.Message);
            }
            Console.WriteLine((Failures.Count == before ? "  ✓ " : "  ✗ ") + name);
        }

        private static void Check(bool cond, string what)
        {
            if (cond)
                _pass++;
            else
                Failures.Add(what);
        }
    }
}
