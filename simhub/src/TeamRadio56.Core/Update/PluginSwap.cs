using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TeamRadio56.Core.Update
{
    /// <summary>파일 조작 추상화 — 셀프테스트가 잠긴 파일·이동 실패를 흉내 낸다.</summary>
    public interface IFileOps
    {
        bool Exists(string path);
        void Move(string src, string dst);
        void Delete(string path);
        string[] List(string dir);
    }

    public sealed class RealFileOps : IFileOps
    {
        public static readonly RealFileOps Instance = new RealFileOps();

        public bool Exists(string path) => File.Exists(path);
        public void Move(string src, string dst) => File.Move(src, dst);
        public void Delete(string path)
        {
            // 읽기 전용 속성(수동 설치 때 딸려 온 것)이면 File.Delete가 거부해 .old가 쌓인다
            try
            {
                FileAttributes a = File.GetAttributes(path);
                if ((a & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
            }
            catch (Exception) { }
            File.Delete(path);
        }

        public string[] List(string dir) => Directory.GetFiles(dir);
    }

    public sealed class SwapStep
    {
        public string Name { get; }
        public string LivePath { get; }
        /// <summary>현재 DLL을 옮겨 둘 이름 — 현재 DLL이 없으면 null.</summary>
        public string BackupPath { get; }
        public string StagedPath { get; }

        public SwapStep(string name, string livePath, string backupPath, string stagedPath)
        {
            Name = name;
            LivePath = livePath;
            BackupPath = backupPath;
            StagedPath = stagedPath;
        }
    }

    /// <summary>
    /// 플러그인 DLL 교체. 로드된 DLL은 NTFS에서 덮어쓰기·삭제는 안 되지만 이름 변경은
    /// 된다 → 현재 DLL을 .old로 옮기고 새 DLL을 넣는다. 한 단계라도 실패하면
    /// 그때까지의 이동을 전부 되돌려 플러그인이 반쯤 바뀐 채로 남지 않게 한다.
    /// </summary>
    public static class PluginSwap
    {
        /// <summary>설치하는 DLL — 0.27부터 하나 (Core는 이 안에 같이 컴파일된다).</summary>
        public static readonly string[] DllNames = { "Nightshift.SimHub.dll" };

        /// <summary>
        /// 0.21~0.26이 따로 두던 DLL. 그 버전의 업데이터는 zip에 이것도 있어야 설치하므로 업데이터용 zip에는
        /// 빈 DLL로 남아 있다 — 플러그인이 시작할 때 치운다 (<see cref="RetireMerged"/>).
        /// </summary>
        public const string MergedDllName = "Nightshift.Core.dll";

        /// <summary>
        /// 예전 이름 (teamradio56 0.20.x까지와 첫 Nightshift 테스트 빌드). 이 이름의 DLL이 같은 폴더에 남아
        /// 있으면 SimHub이 옛 플러그인도 같이 띄운다 — 시작할 때 .old로 비켜 두고(<see cref="RetireLegacy"/>)
        /// 다음 시작에 지운다. 옛 업데이터는 이 두 이름만 꺼내므로 이름을 바꾼 릴리스는 손으로 설치한다.
        /// </summary>
        public static readonly string[] LegacyDllNames = { "TeamRadio56.Core.dll", "TeamRadio56.SimHub.dll" };

        /// <summary>마지막 교체의 백업 파일 목록 — 새 버전이 안 뜰 때 수동 되돌리기 안내용.</summary>
        public const string BackupRecordName = "teamradio56_backup.txt";

        private const int MaxBackupSlots = 50;

        private static readonly Regex Leftover = new Regex(
            @"^(Nightshift|TeamRadio56)\.[^\\/]+\.dll\.old\d*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// 백업 이름 고르기: .old가 있으면 지워 보고, 잠겨 있으면(이전 업데이트 후
        /// 재시작 전이라 아직 로드된 DLL) .old1, .old2 ... 를 쓴다.
        /// </summary>
        public static string ChooseBackupPath(string livePath, IFileOps ops)
        {
            for (int i = 0; i < MaxBackupSlots; i++)
            {
                string candidate = livePath + ".old" + (i == 0 ? "" : i.ToString());
                if (!ops.Exists(candidate))
                    return candidate;
                try
                {
                    ops.Delete(candidate);
                    if (!ops.Exists(candidate))
                        return candidate;
                }
                catch (Exception) { }
            }
            throw new UpdateException(UpdateErrorKind.Io,
                "백업 이름을 정할 수 없음 (.old 파일이 너무 많음) — SimHub 재시작 후 다시 시도");
        }

        /// <summary>
        /// 교체 계획. 새 DLL이 전부 스테이징에 있는지 먼저 확인한다 (없으면 아무것도 안 건드림).
        /// 기존 .old 정리 외에는 파일을 건드리지 않는다.
        /// </summary>
        public static IList<SwapStep> Prepare(string pluginDir, string stagingDir,
                                              IReadOnlyList<string> names, IFileOps ops)
        {
            foreach (string name in names)
            {
                string staged = Path.Combine(stagingDir, name);
                if (!ops.Exists(staged))
                    throw new UpdateException(UpdateErrorKind.BadPackage,
                        "스테이징에 " + name + " 없음");
            }
            var steps = new List<SwapStep>();
            foreach (string name in names)
            {
                string live = Path.Combine(pluginDir, name);
                string backup = ops.Exists(live) ? ChooseBackupPath(live, ops) : null;
                steps.Add(new SwapStep(name, live, backup, Path.Combine(stagingDir, name)));
            }
            return steps;
        }

        /// <summary>
        /// 실행. 실패하면 완료된 이동을 역순으로 되돌린 뒤 예외 — 되돌리기까지
        /// 실패하면 RollbackFailed와 함께 사용자가 직접 바꿔야 할 이름 쌍을 담는다.
        /// </summary>
        public static void Execute(IList<SwapStep> steps, IFileOps ops)
        {
            var done = new List<KeyValuePair<string, string>>();   // (원래 위치, 옮긴 위치)
            try
            {
                foreach (SwapStep s in steps)
                {
                    if (s.BackupPath != null)
                    {
                        ops.Move(s.LivePath, s.BackupPath);
                        done.Add(new KeyValuePair<string, string>(s.LivePath, s.BackupPath));
                    }
                    ops.Move(s.StagedPath, s.LivePath);
                    done.Add(new KeyValuePair<string, string>(s.StagedPath, s.LivePath));
                }
            }
            catch (Exception ex)
            {
                var failedUndo = new List<string>();
                for (int i = done.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        ops.Move(done[i].Value, done[i].Key);
                    }
                    catch (Exception)
                    {
                        failedUndo.Add(done[i].Value + " → " + done[i].Key);
                    }
                }
                UpdateException ue = UpdateException.From(ex, "DLL 교체");
                if (failedUndo.Count == 0)
                    throw new UpdateException(ue.Kind,
                        ue.Message + " — 원래 DLL로 되돌렸음", ex);
                // 사용자 안내는 "백업 → 원래 이름"만: 새 DLL을 스테이징으로 못 돌린 쪽은
                // 원래 이름 자리를 새 DLL이 차지하고 있어 백업 복원도 같이 실패한다
                var restore = new List<KeyValuePair<string, string>>();
                foreach (SwapStep s in steps)
                {
                    if (s.BackupPath != null && ops.Exists(s.BackupPath))
                        restore.Add(new KeyValuePair<string, string>(s.BackupPath, s.LivePath));
                }
                throw new UpdateException(UpdateErrorKind.RollbackFailed,
                    ue.Message + " — 되돌리기 실패, 수동으로 이름을 바꿔 주세요: "
                    + string.Join("; ", failedUndo), ex, restore);
            }
        }

        public static IList<SwapStep> Install(string pluginDir, string stagingDir,
                                              IReadOnlyList<string> names, IFileOps ops)
        {
            IList<SwapStep> steps = Prepare(pluginDir, stagingDir, names, ops);
            Execute(steps, ops);
            return steps;
        }

        /// <summary>
        /// 백업 기록 쓰기 (실패 무시). 각 줄은 "백업 파일 -> 원래 이름" — DLL마다 백업 번호가
        /// 다를 수 있어 사용자가 .old 번호로 짐작하지 않게 정확한 이름을 남긴다.
        /// </summary>
        public static bool WriteBackupRecord(string pluginDir, string version,
                                             IEnumerable<KeyValuePair<string, string>> restore)
        {
            string path = Path.Combine(pluginDir, BackupRecordName);
            try
            {
                var sb = new StringBuilder();
                sb.Append("# teamradio56 플러그인 업데이트 백업 / plugin update backup\r\n");
                sb.Append("# ").Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture))
                  .Append(" → ").Append(version ?? "?").Append("\r\n");
                sb.Append("# 되돌리기: SimHub을 끄고, 각 줄 오른쪽 파일을 지운 뒤 왼쪽 파일을 오른쪽 이름으로 바꾸세요.\r\n");
                sb.Append("# Roll back: close SimHub, delete each right-hand file, then rename the left-hand file to it.\r\n");
                foreach (KeyValuePair<string, string> r in restore)
                    sb.Append(Path.GetFileName(r.Key)).Append(" -> ").Append(Path.GetFileName(r.Value)).Append("\r\n");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>교체 성공 후 기록할 (백업, 원래 이름) 쌍.</summary>
        public static IList<KeyValuePair<string, string>> BackupPairs(IEnumerable<SwapStep> steps)
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (SwapStep s in steps)
            {
                if (s.BackupPath != null)
                    list.Add(new KeyValuePair<string, string>(s.BackupPath, s.LivePath));
            }
            return list;
        }

        /// <summary>
        /// 예전 이름의 DLL(<see cref="LegacyDllNames"/>)을 .old로 비켜 둔다 — 로드돼 있어도 이름 변경은 된다.
        /// 다음 시작의 <see cref="CleanupLeftovers"/>가 지운다. 지금 도는 플러그인 파일(runningFile)이 예전
        /// 이름이면 건드리지 않는다 (누가 파일 이름을 되돌린 경우). 비켜 둔 개수를 돌려준다 (실패는 무시).
        /// </summary>
        public static int RetireLegacy(string pluginDir, string runningFile, IFileOps ops)
        {
            foreach (string name in LegacyDllNames)
            {
                if (string.Equals(Path.GetFileName(runningFile ?? ""), name, StringComparison.OrdinalIgnoreCase))
                    return 0;
            }
            int moved = 0;
            foreach (string name in LegacyDllNames)
            {
                string live = Path.Combine(pluginDir, name);
                try
                {
                    if (!ops.Exists(live))
                        continue;
                    ops.Move(live, ChooseBackupPath(live, ops));
                    moved++;
                }
                catch (Exception) { }
            }
            return moved;
        }

        /// <summary>
        /// 이제 안 쓰는 <see cref="MergedDllName"/>을 치운다. 잠겨 있으면 .old로 비켜 두고 다음 시작의
        /// <see cref="CleanupLeftovers"/>가 지운다. 플러그인이 아니라 라이브러리였으므로 SimHub을 다시 시작할
        /// 필요는 없다. 치웠으면 true (실패는 무시 — 남아 있어도 아무도 쓰지 않는다).
        /// </summary>
        public static bool RetireMerged(string pluginDir, IFileOps ops)
        {
            string live = Path.Combine(pluginDir, MergedDllName);
            try
            {
                if (!ops.Exists(live))
                    return false;
                try
                {
                    ops.Delete(live);
                    if (!ops.Exists(live))
                        return true;
                }
                catch (Exception) { }
                ops.Move(live, ChooseBackupPath(live, ops));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>플러그인 시작 시 지난 업데이트의 Nightshift.*/TeamRadio56.*.dll.old* 정리 (실패는 무시).</summary>
        public static int CleanupLeftovers(string pluginDir, IFileOps ops)
        {
            int removed = 0;
            string[] files;
            try
            {
                files = ops.List(pluginDir);
            }
            catch (Exception)
            {
                return 0;
            }
            foreach (string f in files)
            {
                if (!Leftover.IsMatch(Path.GetFileName(f)))
                    continue;
                try
                {
                    ops.Delete(f);
                    removed++;
                }
                catch (Exception) { }
            }
            // 이 시점엔 플러그인이 떴으므로 되돌리기 기록은 더 쓸 데가 없다
            try
            {
                string record = Path.Combine(pluginDir, BackupRecordName);
                if (ops.Exists(record))
                    ops.Delete(record);
            }
            catch (Exception) { }
            return removed;
        }
    }
}
