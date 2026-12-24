using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Core.Dashboards
{
    /// <summary>
    /// 확인을 마친 .simhubdash(zip)를 DashTemplates/폴더 에 푼다. SimHub 이 대시를 고를 때 읽는 바로 그 폴더다.
    ///
    /// 반쯤 설치된 대시를 남기지 않는다 (플러그인 업데이터와 같은 생각):
    /// 1. 바뀐 파일만 옆에 ".nsnew"로 다 써 둔다 — 여기서 실패하면 .nsnew 만 지우고 끝, 원래 대시는 그대로.
    /// 2. 파일마다 원래 것을 ".nsold"로 비키고 .nsnew 를 제 이름으로. 하나라도 실패하면 바꾼 것을 전부 되돌린다.
    /// 3. .nsold 를 지운다 (실패하면 다음 설치·시작 때 <see cref="CleanupLeftovers"/>).
    /// 내용이 같은 파일은 건드리지 않는다 — SimHub 이 쥐고 있을 수 있는 글꼴(_SHFonts)이 보통 그렇다.
    /// 새 zip 에 없는 예전 파일은 지우지 않는다 (SimHub 이나 사용자가 넣은 것일 수 있다).
    /// </summary>
    public static class DashInstaller
    {
        public const string NewSuffix = ".nsnew";
        public const string OldSuffix = ".nsold";

        public sealed class Result
        {
            /// <summary>새로 쓰거나 바꾼 파일 수 (같은 내용이라 건너뛴 것은 빼고).</summary>
            public int Changed { get; internal set; }
            public int Total { get; internal set; }
            /// <summary>설치한 &lt;folder&gt;.djson 의 sha256 — 나중에 사용자가 고쳤는지 볼 때 기준.</summary>
            public string DjsonSha256 { get; internal set; }
            /// <summary>그 .djson 의 그림 내용 지문 (<see cref="DashFingerprint"/>, 못 읽으면 null).</summary>
            public string LayoutSha256 { get; internal set; }
        }

        public static string DjsonPath(string templatesDir, string folder) =>
            Path.Combine(templatesDir, folder, folder + ".djson");

        public static Result Install(string zipPath, string templatesDir, string folder, IFileOps ops = null)
        {
            ops = ops ?? RealFileOps.Instance;
            if (!DashCatalog.IsSafeFolder(folder))
                throw new UpdateException(UpdateErrorKind.BadPackage, "쓸 수 없는 폴더 이름: " + folder);
            if (!Directory.Exists(templatesDir))
                throw new UpdateException(UpdateErrorKind.Io, "DashTemplates 폴더가 없음: " + templatesDir);
            string live = Path.Combine(templatesDir, folder);
            bool created = !Directory.Exists(live);
            var staged = new List<KeyValuePair<string, string>>();   // (.nsnew, 제 이름)
            string djsonSha = null, layoutSha = null;
            int total = 0;

            try
            {
                using (var fs = File.OpenRead(zipPath))
                using (var zip = OpenZip(fs))
                {
                    // 먼저 이름만 전부 검사 — 이상한 항목이 하나라도 있으면 아무것도 쓰지 않는다
                    var files = new List<KeyValuePair<ZipArchiveEntry, string>>();
                    foreach (ZipArchiveEntry e in zip.Entries)
                    {
                        string rel = SafeZip.FolderFileName(e.FullName, folder);
                        if (rel == null)
                            continue;
                        string dest = Path.Combine(live, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (!SafeZip.IsUnder(live, dest))
                            throw new UpdateException(UpdateErrorKind.BadPackage, "zip 항목이 폴더 밖: " + e.FullName);
                        if (rel.EndsWith(NewSuffix, StringComparison.OrdinalIgnoreCase)
                            || rel.IndexOf(OldSuffix, StringComparison.OrdinalIgnoreCase) >= 0)
                            throw new UpdateException(UpdateErrorKind.BadPackage, "zip 항목 이름이 임시 이름과 겹침: " + e.FullName);
                        files.Add(new KeyValuePair<ZipArchiveEntry, string>(e, dest));
                    }
                    total = files.Count;
                    if (!files.Exists(f => string.Equals(f.Value, Path.Combine(live, folder + ".djson"),
                                                          StringComparison.OrdinalIgnoreCase)))
                        throw new UpdateException(UpdateErrorKind.BadPackage, "zip 에 " + folder + "/" + folder + ".djson 없음");

                    // 1단계: 바뀐 파일만 .nsnew 로
                    foreach (var f in files)
                    {
                        byte[] data = ReadAll(f.Key);
                        if (string.Equals(Path.GetFileName(f.Value), folder + ".djson", StringComparison.OrdinalIgnoreCase))
                        {
                            djsonSha = Sha256Util.OfBytes(data);
                            layoutSha = DashFingerprint.OfBytes(data);
                        }
                        if (SameContent(f.Value, data))
                            continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(f.Value));
                        string tmp = f.Value + NewSuffix;
                        File.WriteAllBytes(tmp, data);
                        staged.Add(new KeyValuePair<string, string>(tmp, f.Value));
                    }
                }
            }
            catch (Exception ex)
            {
                DeleteStaged(staged, ops);
                if (created)
                    TryRemoveEmpty(live);
                throw ex as UpdateException ?? UpdateException.From(ex, "대시보드 파일 쓰기");
            }

            // 2단계: 바꿔 끼우기 — 실패하면 되돌린다
            var done = new List<KeyValuePair<string, string>>();   // (제 이름, 비킨 이름 또는 null)
            try
            {
                foreach (var s in staged)
                {
                    string backup = null;
                    if (ops.Exists(s.Value))
                    {
                        backup = FreeName(s.Value + OldSuffix, ops);
                        ops.Move(s.Value, backup);
                    }
                    done.Add(new KeyValuePair<string, string>(s.Value, backup));
                    ops.Move(s.Key, s.Value);
                }
            }
            catch (Exception ex)
            {
                RollBack(done, ops);
                DeleteStaged(staged, ops);
                if (created)
                    TryRemoveEmpty(live);
                throw UpdateException.From(ex, "대시보드 파일 바꾸기");
            }

            // 3단계: 비킨 것 지우기 (실패는 다음에)
            foreach (var d in done)
                if (d.Value != null)
                    TryDelete(d.Value, ops);
            return new Result { Changed = staged.Count, Total = total, DjsonSha256 = djsonSha, LayoutSha256 = layoutSha };
        }

        /// <summary>받은 .simhubdash 안의 &lt;folder&gt;/&lt;folder&gt;.djson 내용. 없으면 null.</summary>
        public static byte[] ReadDjson(string zipPath, string folder)
        {
            using (var fs = File.OpenRead(zipPath))
            using (var zip = OpenZip(fs))
                foreach (ZipArchiveEntry e in zip.Entries)
                    if (string.Equals(SafeZip.FolderFileName(e.FullName, folder), folder + ".djson", StringComparison.OrdinalIgnoreCase))
                        return ReadAll(e);
            return null;
        }

        /// <summary>
        /// 지난 설치가 남긴 .nsnew·.nsold* 를 지운다 (폴더마다, 하위 폴더 포함). 지운 수. 실패는 무시.
        /// </summary>
        public static int CleanupLeftovers(string templatesDir, IEnumerable<string> folders, IFileOps ops = null)
        {
            ops = ops ?? RealFileOps.Instance;
            int removed = 0;
            foreach (string folder in folders)
            {
                if (!DashCatalog.IsSafeFolder(folder))
                    continue;
                string dir = Path.Combine(templatesDir, folder);
                string[] files;
                try
                {
                    if (!Directory.Exists(dir))
                        continue;
                    files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (string f in files)
                {
                    string name = Path.GetFileName(f);
                    bool leftover = name.EndsWith(NewSuffix, StringComparison.OrdinalIgnoreCase)
                                    || IsOldName(name);
                    if (leftover && TryDelete(f, ops))
                        removed++;
                }
            }
            return removed;
        }

        private static bool IsOldName(string name)
        {
            int i = name.LastIndexOf(OldSuffix, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                return false;
            for (int j = i + OldSuffix.Length; j < name.Length; j++)
                if (!char.IsDigit(name[j]))
                    return false;
            return true;
        }

        private static ZipArchive OpenZip(Stream fs)
        {
            try
            {
                return new ZipArchive(fs, ZipArchiveMode.Read);
            }
            catch (InvalidDataException ex)
            {
                throw new UpdateException(UpdateErrorKind.BadPackage, "대시보드 zip 을 읽을 수 없음", ex);
            }
        }

        private static byte[] ReadAll(ZipArchiveEntry e)
        {
            if (e.Length > DashCatalog.MaxDashBytes)
                throw new UpdateException(UpdateErrorKind.BadPackage, "zip 항목이 너무 큼: " + e.FullName);
            using (Stream src = e.Open())
            using (var ms = new MemoryStream())
            {
                src.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static bool SameContent(string path, byte[] data)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != data.Length)
                    return false;
                return string.Equals(Sha256Util.OfFile(path), Sha256Util.OfBytes(data), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;   // 읽을 수 없으면 바꾸는 쪽으로 — 바꾸기가 실패하면 되돌린다
            }
        }

        private static string FreeName(string wanted, IFileOps ops)
        {
            if (!ops.Exists(wanted) || TryDelete(wanted, ops))
                return wanted;
            for (int i = 1; i < 50; i++)
            {
                string alt = wanted + i;
                if (!ops.Exists(alt) || TryDelete(alt, ops))
                    return alt;
            }
            throw new UpdateException(UpdateErrorKind.Io, "비켜 둘 이름이 없음: " + wanted);
        }

        private static void RollBack(List<KeyValuePair<string, string>> done, IFileOps ops)
        {
            for (int i = done.Count - 1; i >= 0; i--)
            {
                string live = done[i].Key, backup = done[i].Value;
                try
                {
                    if (backup == null)
                    {
                        // 새로 생긴 파일 — 제자리에 들어갔으면 지운다
                        if (ops.Exists(live))
                            ops.Delete(live);
                        continue;
                    }
                    if (ops.Exists(backup))
                    {
                        if (ops.Exists(live))
                            ops.Delete(live);
                        ops.Move(backup, live);
                    }
                }
                catch (Exception)
                {
                    // 되돌리기 실패 — .nsold 가 남아 있어 손으로 되돌릴 수 있다 (로그에 남는다)
                }
            }
        }

        private static void DeleteStaged(List<KeyValuePair<string, string>> staged, IFileOps ops)
        {
            foreach (var s in staged)
                if (ops.Exists(s.Key))
                    TryDelete(s.Key, ops);
        }

        private static void TryRemoveEmpty(string dir)
        {
            try
            {
                if (Directory.Exists(dir) && Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 0)
                    Directory.Delete(dir, true);
            }
            catch (Exception) { }
        }

        private static bool TryDelete(string path, IFileOps ops)
        {
            try
            {
                ops.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
