using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TeamRadio56.Core.Diagnostics;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Core.Dashboards
{
    /// <summary>대시보드 탭이 그리는 상태 — 바뀔 때마다 새로 만들어 통째로 갈아 끼운다 (읽는 쪽은 잠그지 않는다).</summary>
    public sealed class DashState
    {
        public DashCatalog Catalog { get; internal set; }
        /// <summary>slug → 상태. 목록을 받은 뒤, 설치한 뒤 다시 잰다.</summary>
        public IReadOnlyDictionary<string, DashStatus> Status { get; internal set; }
            = new Dictionary<string, DashStatus>();
        public bool Busy { get; internal set; }
        /// <summary>설치 중이거나 받는 중인 대시 — MOZA 판이면 그 slug (목록 받는 중이면 null).</summary>
        public string BusySlug { get; internal set; }
        public DateTime? CheckedAt { get; internal set; }
        /// <summary>마지막 작업의 실패 — 성공하면 지워진다.</summary>
        public UpdateErrorKind? Error { get; internal set; }
        /// <summary>실패한 설치·저장의 대시 — MOZA 판이면 그 slug (목록 받기 실패면 null).</summary>
        public string ErrorSlug { get; internal set; }
        /// <summary>방금 설치한 대시 — 화면이 "설치했습니다"를 보이게.</summary>
        public string InstalledSlug { get; internal set; }
        /// <summary>방금 저장한 MOZA 대시와 저장한 곳 — 화면이 "저장했습니다"를 보이게.</summary>
        public string SavedSlug { get; internal set; }
        public string SavedPath { get; internal set; }
        /// <summary>설치 기록이 있고 djson 이 DashTemplates 에 그대로 있는 대시 수 — 목록 없이도 안다 (상태 탭 요약).</summary>
        public int Installed { get; internal set; }
        /// <summary>받아서 해시를 확인한 카드 그림 — sha256 → 파일 경로. 목록을 받은 뒤 한 장씩 늘어난다.</summary>
        public IReadOnlyDictionary<string, string> Shots { get; internal set; }
            = new Dictionary<string, string>();

        internal DashState Copy() => (DashState)MemberwiseClone();
    }

    /// <summary>
    /// Dashboards 모듈 — 사이트 목록 받기, 대시 받기·확인·설치, 설치 기록, MOZA 판 받아 저장하기, 카드 그림 캐시. 화면은
    /// Start* 로 백그라운드에서 돌리고 Changed 를 받아 State 를 다시 그린다. 셀프테스트는 Refresh/Install/SaveMoza 를
    /// 바로 부른다.
    /// 다른 모듈을 참조하지 않는다 (Update 의 받기·해시·zip 검사만 쓴다).
    /// </summary>
    public sealed class DashController
    {
        private readonly object _gate = new object();
        /// <summary>그림 받기는 한 번에 하나 — 목록을 두 번 받아도 같은 파일을 둘이 쓰지 않게.</summary>
        private readonly object _shotsGate = new object();
        private readonly string _shotsDir;
        private readonly string _templatesDir;
        private readonly string _recordPath;
        private readonly string _workDir;
        private readonly IDownloader _downloader;
        private readonly Uri _catalogUrl;
        private readonly string _pluginVersion;
        private DashState _state = new DashState();

        public event Action Changed;

        /// <param name="templatesDir">SimHub 의 DashTemplates 폴더</param>
        /// <param name="recordPath">설치 기록 파일 (플러그인 폴더의 nightshift_dashboards.txt)</param>
        /// <param name="workDir">받는 동안 둘 폴더 (끝나면 받은 파일을 지운다). 카드 그림은 그 안의 shots 에 남긴다.</param>
        public DashController(string templatesDir, string recordPath, string workDir, IDownloader downloader,
                              Uri catalogUrl, string pluginVersion)
        {
            _templatesDir = templatesDir;
            _recordPath = recordPath;
            _workDir = workDir;
            _shotsDir = Path.Combine(workDir, "shots");
            _downloader = downloader;
            _catalogUrl = catalogUrl;
            _pluginVersion = pluginVersion;
            _state.Installed = CountInstalled();
        }

        public DashState State => _state;
        public string TemplatesDir => _templatesDir;
        public bool TemplatesDirExists => Directory.Exists(_templatesDir);

        /// <summary>받아서 확인한 그림 파일 — 아직 없거나 받지 못했으면 null.</summary>
        public string ShotPath(DashShot shot)
        {
            if (shot == null)
                return null;
            return _state.Shots.TryGetValue(shot.Sha256, out string path) ? path : null;
        }

        /// <summary>이 대시가 이 플러그인보다 새 버전을 바라는가 (설치는 막지 않는다 — 그 칸만 - 가 된다).</summary>
        public bool NeedsNewerPlugin(DashEntry e) =>
            e != null && e.MinPlugin != null && PluginVersion.Compare(_pluginVersion, e.MinPlugin) < 0;

        public bool StartRefresh() => Start(null, () => Refresh());

        public bool StartInstall(string slug) => Start(slug, () => Install(slug));

        public bool StartSaveMoza(string slug, string target) => Start(slug, () => SaveMoza(slug, target));

        private bool Start(string slug, Action work)
        {
            lock (_gate)
            {
                if (_state.Busy)
                    return false;
                DashState s = _state.Copy();
                s.Busy = true;
                s.BusySlug = slug;
                s.InstalledSlug = null;
                s.SavedSlug = null;
                s.SavedPath = null;
                _state = s;
            }
            Raise();
            var t = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    FileLog.Warn("대시보드 작업 예외: " + ex.Message);
                }
            })
            { IsBackground = true, Name = "nightshift-dashboards" };
            t.Start();
            return true;
        }

        /// <summary>
        /// 목록을 받아 상태를 잰다. 실패는 State.Error 로 (예외를 던지지 않는다). 목록을 받았으면 이어서 카드 그림을
        /// 받는다 — 그동안 Busy 는 풀려 있어 설치할 수 있다.
        /// </summary>
        public void Refresh()
        {
            DashCatalog catalog = null;
            UpdateErrorKind? error = null;
            IReadOnlyDictionary<string, DashStatus> status = null;
            try
            {
                string json = _downloader.DownloadText(_catalogUrl.AbsoluteUri, CancellationToken.None);
                catalog = DashCatalog.Parse(json, _catalogUrl);
                foreach (string why in catalog.Skipped)
                    FileLog.Warn("대시보드 목록에서 뺀 항목 — " + why);
                Dictionary<string, DashRecord> records = DashRecords.Load(_recordPath);
                var folders = new List<string>();
                foreach (DashEntry e in catalog.AllEntries)
                    folders.Add(e.Folder);
                int removed = DashInstaller.CleanupLeftovers(_templatesDir, folders);
                if (removed > 0)
                    FileLog.Info("지난 대시보드 설치의 임시 파일 " + removed + "개 정리");
                status = Measure(catalog, records);
                if (FillFingerprints(catalog, records, status))
                    status = Measure(catalog, records);
            }
            catch (Exception ex)
            {
                UpdateException ue = UpdateException.From(ex, "대시보드 목록");
                error = ue.Kind;
                FileLog.Warn("대시보드 목록을 받지 못함: " + ue.Message);
            }
            int installed = CountInstalled();
            Finish(s =>
            {
                if (error == null)
                {
                    s.Catalog = catalog;
                    s.Status = status;
                    s.CheckedAt = DateTime.Now;
                }
                s.Error = error;
                s.ErrorSlug = null;
                s.Installed = installed;
            });
            if (catalog != null)
                FetchShots(catalog);
        }

        /// <summary>
        /// 목록의 그림을 shots 폴더에 &lt;sha256&gt;.png 로 받아 둔다. 이미 있으면 해시만 다시 보고, 없으면 받아서 크기·
        /// 해시를 확인한 것만 남긴다. 한 장 늘 때마다 State.Shots 를 갈아 Changed 를 낸다. 목록에 없는 그림은 지운다.
        /// 실패는 로그만 — 그림이 없으면 카드가 그림 없이 보인다. 다른 스레드가 받고 있으면 그냥 돌아간다.
        /// </summary>
        internal void FetchShots(DashCatalog catalog)
        {
            if (!Monitor.TryEnter(_shotsGate))
                return;
            try
            {
                var want = new Dictionary<string, DashShot>(StringComparer.Ordinal);
                foreach (DashEntry e in catalog.AllEntries)
                    if (e.Shot != null)
                        want[e.Shot.Sha256] = e.Shot;
                foreach (MozaEntry m in catalog.Moza)
                    if (m.Shot != null)
                        want[m.Shot.Sha256] = m.Shot;
                foreach (MozaEntry m in catalog.Leds)
                    if (m.Shot != null)
                        want[m.Shot.Sha256] = m.Shot;
                Directory.CreateDirectory(_shotsDir);

                var have = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (DashShot shot in want.Values)
                {
                    string path = ShotFile(shot);
                    if (File.Exists(path) && Sha256Util.FileMatches(path, shot.Sha256))
                        have[shot.Sha256] = path;
                }
                PublishShots(have);

                foreach (DashShot shot in want.Values)
                {
                    if (have.ContainsKey(shot.Sha256))
                        continue;
                    string path = ShotFile(shot);
                    string tmp = path + ".download";
                    try
                    {
                        _downloader.DownloadFile(shot.Url.AbsoluteUri, tmp, (done, total) =>
                        {
                            // 목록이 적은 크기보다 길면 끝까지 받지 않는다
                            if (done > shot.Size || total > shot.Size)
                                throw new UpdateException(UpdateErrorKind.Integrity, "그림이 목록의 크기보다 큼");
                        }, CancellationToken.None);
                        long size = new FileInfo(tmp).Length;
                        if (size != shot.Size)
                            throw new UpdateException(UpdateErrorKind.Integrity,
                                "받은 그림 크기가 목록과 다름: " + size + " ≠ " + shot.Size);
                        Sha256Util.Verify(tmp, shot.Sha256);
                        DeleteQuietly(path);
                        File.Move(tmp, path);
                        have[shot.Sha256] = path;
                        PublishShots(have);
                    }
                    catch (Exception ex)
                    {
                        UpdateException ue = UpdateException.From(ex, "대시 그림");
                        FileLog.Warn("대시 그림을 받지 못함 (" + shot.Url.AbsoluteUri + "): " + ue.Message);
                    }
                    finally
                    {
                        DeleteQuietly(tmp);
                    }
                }

                // 목록에서 빠졌거나 바뀐 그림 — 화면이 읽는 중이면 못 지우고, 다음에 지운다
                foreach (string file in Directory.GetFiles(_shotsDir))
                {
                    string name = Path.GetFileName(file);
                    string sha = name.EndsWith(".png", StringComparison.Ordinal) ? name.Substring(0, name.Length - 4) : null;
                    if (sha == null || !want.ContainsKey(sha))
                        DeleteQuietly(file);
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("대시 그림 정리 실패: " + ex.Message);
            }
            finally
            {
                Monitor.Exit(_shotsGate);
            }
        }

        private string ShotFile(DashShot shot) => Path.Combine(_shotsDir, shot.Sha256 + ".png");

        private void PublishShots(Dictionary<string, string> have)
        {
            lock (_gate)
            {
                DashState s = _state.Copy();
                s.Shots = new Dictionary<string, string>(have, StringComparer.Ordinal);
                _state = s;
            }
            Raise();
        }

        /// <summary>
        /// 목록의 대시 하나를 받아 확인하고 설치한다. 사용자가 고친 대시(Modified·Foreign)를 덮을지는
        /// 부르는 쪽이 먼저 묻는다. 실패는 State.Error 로.
        /// </summary>
        public void Install(string slug)
        {
            UpdateErrorKind? error = null;
            IReadOnlyDictionary<string, DashStatus> status = null;
            DashCatalog catalog = _state.Catalog;
            DashEntry entry = Find(catalog, slug);
            string file = null;
            try
            {
                if (entry == null)
                    throw new UpdateException(UpdateErrorKind.NotFound, "목록에 없는 대시: " + slug);
                if (!Directory.Exists(_templatesDir))
                    throw new UpdateException(UpdateErrorKind.Io, "DashTemplates 폴더가 없음: " + _templatesDir);
                Directory.CreateDirectory(_workDir);
                file = Path.Combine(_workDir, entry.Folder + ".simhubdash");
                _downloader.DownloadFile(entry.Url.AbsoluteUri, file, null, CancellationToken.None);
                long size = new FileInfo(file).Length;
                if (size != entry.Size)
                    throw new UpdateException(UpdateErrorKind.Integrity,
                        "받은 대시 크기가 목록과 다름: " + size + " ≠ " + entry.Size);
                Sha256Util.Verify(file, entry.Sha256);

                DashInstaller.Result r = DashInstaller.Install(file, _templatesDir, entry.Folder);
                Dictionary<string, DashRecord> records = DashRecords.Load(_recordPath);
                records[entry.Folder] = new DashRecord
                {
                    Folder = entry.Folder,
                    Slug = entry.Slug,
                    ZipSha256 = entry.Sha256,
                    DjsonSha256 = r.DjsonSha256,
                    LayoutSha256 = r.LayoutSha256,
                };
                DashRecords.Save(_recordPath, records.Values);
                FileLog.Info("대시보드 설치: " + entry.Name + " → " + Path.Combine(_templatesDir, entry.Folder)
                             + " (파일 " + r.Changed + "/" + r.Total + "개 바뀜)");
                status = Measure(catalog, records);
            }
            catch (Exception ex)
            {
                UpdateException ue = UpdateException.From(ex, "대시보드 설치");
                error = ue.Kind;
                FileLog.Warn("대시보드 설치 실패 (" + slug + "): " + ue.Message);
            }
            finally
            {
                DeleteQuietly(file);
            }
            int installed = CountInstalled();
            Finish(s =>
            {
                if (status != null)
                    s.Status = status;
                s.Error = error;
                s.ErrorSlug = error == null ? null : slug;
                s.InstalledSlug = error == null ? slug : null;
                s.Installed = installed;
            });
        }

        /// <summary>
        /// 목록의 MOZA 대시 하나를 받아 확인하고 target(절대 경로, 사용자가 고른 곳)에 쓴다. 설치는 하지 않는다 —
        /// 사용자가 Pit House 에서 가져온다. 받은 것이 맞을 때만 target 을 건드린다 (같은 폴더의 임시 이름에 쓴 뒤
        /// 바꿔 끼운다). 실패는 State.Error 로.
        /// </summary>
        public void SaveMoza(string slug, string target)
        {
            UpdateErrorKind? error = null;
            MozaEntry entry = FindMoza(_state.Catalog, slug);
            string file = null;
            string part = null;
            try
            {
                if (entry == null)
                    throw new UpdateException(UpdateErrorKind.NotFound, "목록에 없는 MOZA 대시: " + slug);
                if (string.IsNullOrEmpty(target) || !Path.IsPathRooted(target))
                    throw new UpdateException(UpdateErrorKind.Io, "저장할 곳이 절대 경로가 아님: " + target);
                Directory.CreateDirectory(_workDir);
                file = Path.Combine(_workDir, "moza-" + entry.Slug + ".download");
                _downloader.DownloadFile(entry.Url.AbsoluteUri, file, null, CancellationToken.None);
                long size = new FileInfo(file).Length;
                if (size != entry.Size)
                    throw new UpdateException(UpdateErrorKind.Integrity,
                        "받은 MOZA 대시 크기가 목록과 다름: " + size + " ≠ " + entry.Size);
                Sha256Util.Verify(file, entry.Sha256);

                part = target + ".nightshift-part";
                File.Copy(file, part, true);
                if (File.Exists(target))
                {
                    try
                    {
                        File.Replace(part, target, null);
                    }
                    catch (IOException)
                    {
                        // 바꿔 끼우기를 못 하는 드라이브 (일부 네트워크·USB) — 받은 것은 이미 확인했으니 덮어 쓴다
                        File.Copy(part, target, true);
                    }
                }
                else
                    File.Move(part, target);
                part = null;
                FileLog.Info("MOZA 대시 저장: " + entry.Name + " → " + target);
            }
            catch (Exception ex)
            {
                UpdateException ue = UpdateException.From(ex, "MOZA 대시 저장");
                error = ue.Kind;
                FileLog.Warn("MOZA 대시 저장 실패 (" + slug + "): " + ue.Message);
            }
            finally
            {
                DeleteQuietly(file);
                DeleteQuietly(part);
            }
            Finish(s =>
            {
                s.Error = error;
                s.ErrorSlug = error == null ? null : slug;
                s.SavedSlug = error == null ? slug : null;
                s.SavedPath = error == null ? target : null;
            });
        }

        private static void DeleteQuietly(string path)
        {
            if (path == null)
                return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 예전 기록(그림 지문 없음)인데 "고친 흔적"으로 보이는 대시 — SimHub 이 다시 저장만 했을 수 있다. 설치한 판이
        /// 목록의 판과 같으면 다시 받아 그 지문을 기록에 채운다(한 번만). 지금 파일과 지문이 다르면 처음 다른 곳을 로그에 남긴다.
        /// 기록을 바꿨으면 true. 실패는 로그만.
        /// </summary>
        private bool FillFingerprints(DashCatalog catalog, Dictionary<string, DashRecord> records,
                                      IReadOnlyDictionary<string, DashStatus> status)
        {
            bool changed = false;
            foreach (DashEntry e in catalog.AllEntries)
            {
                if (!status.TryGetValue(e.Slug, out DashStatus st) || st != DashStatus.Modified)
                    continue;
                if (!records.TryGetValue(e.Folder, out DashRecord rec) || rec.Slug != e.Slug || rec.LayoutSha256 != null
                    || !string.Equals(rec.ZipSha256, e.Sha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                string file = null;
                try
                {
                    Directory.CreateDirectory(_workDir);
                    file = Path.Combine(_workDir, e.Folder + ".check.simhubdash");
                    _downloader.DownloadFile(e.Url.AbsoluteUri, file, null, CancellationToken.None);
                    Sha256Util.Verify(file, e.Sha256);
                    byte[] data = DashInstaller.ReadDjson(file, e.Folder);
                    if (data == null || !string.Equals(Sha256Util.OfBytes(data), rec.DjsonSha256, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string layout = DashFingerprint.OfBytes(data);
                    if (layout == null)
                        continue;
                    rec.LayoutSha256 = layout;
                    changed = true;
                    string live = DashInstaller.DjsonPath(_templatesDir, e.Folder);
                    string now = DashFingerprint.Canonical(File.ReadAllBytes(live));
                    string diff = DashFingerprint.FirstDifference(DashFingerprint.Canonical(data), now);
                    FileLog.Info("대시 " + e.Folder + ": 설치 판 그림 지문 채움 — "
                                 + (diff == null ? "SimHub 이 다시 저장만 함 (고친 흔적 아님)" : "그림 내용이 다름 " + diff));
                }
                catch (Exception ex)
                {
                    FileLog.Warn("대시 " + e.Folder + " 지문 확인 실패: " + UpdateException.From(ex, "대시 지문").Message);
                }
                finally
                {
                    DeleteQuietly(file);
                }
            }
            if (changed)
                DashRecords.Save(_recordPath, records.Values);
            return changed;
        }

        private IReadOnlyDictionary<string, DashStatus> Measure(DashCatalog catalog, Dictionary<string, DashRecord> records)
        {
            var map = new Dictionary<string, DashStatus>();
            if (catalog == null)
                return map;
            foreach (DashEntry e in catalog.AllEntries)
            {
                records.TryGetValue(e.Folder, out DashRecord rec);
                // 기록은 폴더로 찾는다. 다른 slug 가 같은 폴더를 쓰던 기록이면 그 대시의 것이 아니다
                if (rec != null && rec.Slug != e.Slug)
                    rec = null;
                map[e.Slug] = DashRecords.StatusOf(e, _templatesDir, rec);
            }
            return map;
        }

        /// <summary>기록이 있고 그 djson 이 아직 있는 대시 수. 기록을 못 읽으면 0.</summary>
        private int CountInstalled()
        {
            try
            {
                int n = 0;
                foreach (DashRecord r in DashRecords.Load(_recordPath).Values)
                    if (File.Exists(DashInstaller.DjsonPath(_templatesDir, r.Folder)))
                        n++;
                return n;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static DashEntry Find(DashCatalog catalog, string slug)
        {
            if (catalog == null)
                return null;
            foreach (DashEntry e in catalog.AllEntries)
                if (e.Slug == slug)
                    return e;
            return null;
        }

        private static MozaEntry FindMoza(DashCatalog catalog, string slug)
        {
            if (catalog == null)
                return null;
            foreach (MozaEntry m in catalog.Moza)
                if (m.Slug == slug)
                    return m;
            foreach (MozaEntry m in catalog.Leds)
                if (m.Slug == slug)
                    return m;
            return null;
        }

        private void Finish(Action<DashState> change)
        {
            lock (_gate)
            {
                DashState s = _state.Copy();
                change(s);
                s.Busy = false;
                s.BusySlug = null;
                _state = s;
            }
            Raise();
        }

        private void Raise()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception) { }
        }
    }
}
