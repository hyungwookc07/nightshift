using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Core.Dashboards
{
    /// <summary>플러그인이 설치한 대시 하나의 기록.</summary>
    public sealed class DashRecord
    {
        public string Folder { get; set; }
        public string Slug { get; set; }
        /// <summary>설치한 .simhubdash 의 sha256 — 목록의 sha256 과 다르면 업데이트가 있다.</summary>
        public string ZipSha256 { get; set; }
        /// <summary>설치 직후 &lt;folder&gt;.djson 의 sha256 — 지금 것과 다르면 사용자가 고쳤다.</summary>
        public string DjsonSha256 { get; set; }
        /// <summary>설치 직후 .djson 의 그림 내용 지문(<see cref="DashFingerprint"/>) — SimHub 이 다시 저장만 한 것은
        /// 고친 것으로 보지 않게. 예전 기록에는 없다(null) — 그때는 목록을 받을 때 같은 판을 다시 받아 채운다.</summary>
        public string LayoutSha256 { get; set; }
    }

    public enum DashStatus
    {
        NotInstalled,       // DashTemplates 에 그 폴더의 .djson 이 없다
        Installed,          // 플러그인이 설치했고 목록과 같다
        UpdateAvailable,    // 플러그인이 설치했고 목록의 파일이 바뀌었다
        Modified,           // 플러그인이 설치한 뒤 .djson 이 바뀌었다 (Dash Studio 에서 고침) — 덮기 전에 묻는다
        Foreign,            // 폴더는 있는데 설치 기록이 없다 (직접 가져온 것) — 덮기 전에 묻는다
    }

    /// <summary>
    /// 설치 기록 파일 (플러그인 폴더의 nightshift_dashboards.txt). 줄마다 폴더·slug·zip sha256·djson sha256,
    /// 탭으로 나눈다. 플러그인만 쓴다 — 없거나 깨진 줄은 무시한다 (그 대시는 "직접 넣은 것"으로 보인다).
    /// </summary>
    public static class DashRecords
    {
        public const string FileName = "nightshift_dashboards.txt";
        private const string Header =
            "# Nightshift 대시보드 설치 기록 — 플러그인이 쓴다. 폴더\tslug\tzip sha256\tdjson sha256\t그림 지문";

        public static Dictionary<string, DashRecord> Load(string path)
        {
            var map = new Dictionary<string, DashRecord>(StringComparer.OrdinalIgnoreCase);
            string[] lines;
            try
            {
                if (!File.Exists(path))
                    return map;
                lines = File.ReadAllLines(path, Encoding.UTF8);
            }
            catch (Exception)
            {
                return map;
            }
            foreach (string line in lines)
            {
                if (line.Length == 0 || line[0] == '#')
                    continue;
                string[] f = line.Split('\t');
                if (f.Length < 4 || !DashCatalog.IsSafeFolder(f[0]) || !Sha256Util.IsHex64(f[2])
                    || !Sha256Util.IsHex64(f[3]))
                    continue;
                map[f[0]] = new DashRecord
                {
                    Folder = f[0],
                    Slug = f[1],
                    ZipSha256 = f[2].ToLowerInvariant(),
                    DjsonSha256 = f[3].ToLowerInvariant(),
                    LayoutSha256 = f.Length >= 5 && Sha256Util.IsHex64(f[4]) ? f[4].ToLowerInvariant() : null,
                };
            }
            return map;
        }

        /// <summary>임시 파일에 쓴 뒤 바꿔 끼운다 — 쓰다 끊겨도 예전 기록이 남는다.</summary>
        public static void Save(string path, IEnumerable<DashRecord> records)
        {
            var sb = new StringBuilder();
            sb.Append(Header).Append('\n');
            var sorted = new List<DashRecord>(records);
            sorted.Sort((a, b) => string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase));
            foreach (DashRecord r in sorted)
            {
                sb.Append(r.Folder).Append('\t').Append(r.Slug).Append('\t')
                  .Append(r.ZipSha256).Append('\t').Append(r.DjsonSha256);
                if (r.LayoutSha256 != null)
                    sb.Append('\t').Append(r.LayoutSha256);
                sb.Append('\n');
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>목록의 대시 하나가 지금 어떤 상태인가 (.djson 을 한 번 해시한다).</summary>
        public static DashStatus StatusOf(DashEntry entry, string templatesDir, DashRecord record)
        {
            string djson = DashInstaller.DjsonPath(templatesDir, entry.Folder);
            string sha;
            try
            {
                if (!File.Exists(djson))
                    return DashStatus.NotInstalled;
                sha = Sha256Util.OfFile(djson);
            }
            catch (Exception)
            {
                return record == null ? DashStatus.Foreign : DashStatus.Modified;
            }
            if (record == null)
                return DashStatus.Foreign;
            if (!string.Equals(sha, record.DjsonSha256, StringComparison.OrdinalIgnoreCase)
                && (record.LayoutSha256 == null
                    || !string.Equals(DashFingerprint.OfFile(djson), record.LayoutSha256, StringComparison.OrdinalIgnoreCase)))
                return DashStatus.Modified;
            if (!string.Equals(record.ZipSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                return DashStatus.UpdateAvailable;
            return DashStatus.Installed;
        }
    }
}
