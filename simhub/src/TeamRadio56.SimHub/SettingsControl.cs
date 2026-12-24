using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using TeamRadio56.Core.Config;
using TeamRadio56.Core.Dashboards;
using TeamRadio56.Core.Diagnostics;
using TeamRadio56.Core.Logic;
using TeamRadio56.Core.Telemetry;
using TeamRadio56.Core.Update;

namespace TeamRadio56.SimHub
{
    /// <summary>
    /// SimHub 좌측 메뉴에 붙는 설정 화면.
    ///
    /// XAML 없이 코드로 조립한다 — x:Class 매칭이나 .g.cs 생성 같은
    /// XAML 빌드 실패 지점을 없애기 위함 (개발 환경에서 컴파일 검증 불가).
    /// 문자열은 전부 Loc(ko/en)을 거친다 — 화면 언어를 바꾸면 즉시 재조립.
    /// 항목 설명은 늘 보이는 회색 글씨 대신 마우스를 올렸을 때 툴팁으로 (ⓘ 표시가 있는 곳).
    /// 상태·경고·눌러야 할 안내는 그대로 보인다.
    /// 탭: 상태(모듈마다 요약 칸) · 대시보드 · 데이터 · 팀라디오 · 업데이트.
    /// 모양은 Nightshift 대시 시리즈와 같다 (Theme.cs) — 검정 바탕, 잘린 모서리 칸, 라임 하나.
    /// 칸의 잘린 모서리는 그 칸에 알릴 것이 있을 때만 켠다 (업데이트 있음 라임, 주의 호박색, 실패 빨강).
    /// </summary>
    public class SettingsControl : UserControl
    {
        private static readonly Brush Fg = NsTheme.Ink;
        private static readonly Brush Dim = NsTheme.Dim;
        private static readonly Brush Accent = NsTheme.Lime;
        private static readonly Brush Ok = NsTheme.Mint;
        private static readonly Brush Warn = NsTheme.Amber;
        private static readonly Brush Off = NsTheme.Red;
        // 툴팁을 단 패널의 배경. 배경이 없는(null) 패널은 자식 위에서만 마우스가 걸려, 라벨 칸의 빈 곳·
        // 글자와 ⓘ 사이 여백·라벨과 컨트롤 사이를 지날 때 툴팁이 닫혔다가 새 자리에서 다시 뜬다
        // (깜빡이며 튄다). 투명으로라도 칠하면 패널 전체가 툴팁 영역이 된다
        private static readonly Brush HitArea = Brushes.Transparent;

        // 툴팁 — 기본 표시 시간 5초는 문단 하나 읽기에 짧다. 폭은 긴 설명이 화면 끝까지
        // 늘어지지 않게 줄바꿈하는 기준
        private const int TipShowMs = 60000;
        private const int TipDelayMs = 400;
        private const double TipMaxWidth = 420;

        private readonly Nightshift _plugin;
        // 화면을 다시 그릴 때마다 새로 만든다 — WPF는 이미 다른 패널에 붙은
        // 요소를 새 패널에 붙이면 예외를 던져, 재조립(언어 전환)이 실패한다
        private TextBlock _connection = new TextBlock();
        private TextBlock _status = new TextBlock();
        private TextBlock _recent = new TextBlock();
        private TextBlock _engineState = new TextBlock();
        // 엔진 상태 블록(글 + ⓘ)과 그 툴팁(음성 팩 폴더 경로) — 매초 갱신이라 글이 바뀔 때만 손댄다
        private DockPanel _engineInfo = new DockPanel();
        private Border _engineMark = new Border();
        private string _engineTip;
        // [엔진 재시작] 옆 "설정이 바뀌었습니다" — 엔진이 아직 안 읽은 변경이 있을 때만 보인다
        private TextBlock _enginePending = new TextBlock();
        private TextBlock _testSpeak = new TextBlock();
        private readonly DispatcherTimer _timer = new DispatcherTimer();

        // 업데이트 섹션 — Build마다 새로 만든다 (상태는 플러그인의 UpdateController에)
        private TextBlock _updBanner;
        private CutPanel _bannerBox;
        private TextBlock _bannerSlashes;
        private TextBlock _updVersions;
        private TextBlock _updAudio;
        private TextBlock _updStatus;
        private Button _btnUpdCheck;
        private Button _btnUpdPlugin;
        private Button _btnUpdAudio;
        private Button _btnUpdCancel;
        private int _updRefreshQueued;
        // 보던 탭 — 언어를 바꿔 화면을 다시 그려도 그 탭에 남게
        private int _tab;
        private TabControl _tabs;
        private TabItem _updTab;
        private TabItem _radioTab;
        // 상태 탭의 요약 칸 — 매초 Refresh 가 채운다
        private HomeTile _tileGame;
        private HomeTile _tileDash;
        private HomeTile _tileRadio;
        private HomeTile _tileUpdate;
        // 데이터 탭 — 낸 속성마다 지금 값 칸 (탭이 보일 때만 새로 읽는다)
        private TabItem _dataTab;
        private readonly List<KeyValuePair<Nightshift.ExposedProperty, TextBlock>> _propValues =
            new List<KeyValuePair<Nightshift.ExposedProperty, TextBlock>>();
        private TextBlock _propCopied;
        // 대시보드 탭 — 컨트롤러 상태가 바뀌면(참조가 달라지면) 목록을 다시 그린다. 탭 안에서 Nightshift 시리즈와
        // 그 밖의 대시를 골라 본다 (같은 목록을 series 로 나눠 그린다)
        private DashPane _dashPane;
        private DashPane _ledPane;
        /// <summary>기기별 판이 있는 카드에서 고른 판 — 카드 slug → 판 id. 고른 적 없으면 설치된 판, 그것도 없으면 기본 판.</summary>
        private readonly Dictionary<string, string> _dashPick = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>[칸 바꾸기]를 펼친 카드 (카드 slug) — 목록을 다시 그려도 펼친 채로.</summary>
        private readonly HashSet<string> _slotsOpen = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>자유 칸에서 고른 칸 번호 ("묶음@카드" → 칸) — 다시 그려도 그 칸에.</summary>
        private readonly Dictionary<string, int> _slotSel = new Dictionary<string, int>(StringComparer.Ordinal);
        private bool _dashAsked;
        /// <summary>읽어 둔 카드 그림 — sha256 → 그림 (읽지 못했으면 null).</summary>
        private readonly Dictionary<string, ImageSource> _shotImages = new Dictionary<string, ImageSource>();
        // 팀라디오 탭 — 꺼져 있으면 설정 대신 짧은 안내만
        private StackPanel _radioBody;
        private TextBlock _radioOffNote;
        // 팀라디오를 켠 뒤 음성 팩이 없으면 받을지 한 번 묻는다 (확인 결과가 없으면 먼저 확인)
        private bool _offerPack;
        private bool _offerPackChecked;

        public SettingsControl(Nightshift plugin)
        {
            _plugin = plugin;
            Loc.Lang = (S != null ? S.UiLanguage : null) ?? "ko";
            Build();

            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += (s, e) => Refresh();
            Loaded += (s, e) =>
            {
                SubscribeUpdater(true);
                Refresh();
                _timer.Start();
            };
            Unloaded += (s, e) =>
            {
                _timer.Stop();
                SubscribeUpdater(false);
                // 디바운스 중이던 저장이 있으면 화면을 떠날 때 마저 쓴다
                if (_saveTimer != null && _saveTimer.IsEnabled)
                {
                    _saveTimer.Stop();
                    _plugin.SaveSettings();
                }
            };
        }

        private PluginSettings S { get { return _plugin.Settings; } }

        private static string L(string key)
        {
            return Loc.L(key);
        }

        /// <summary>콤보 표시명: "{prefix}{값}" Loc 키가 있으면 그걸, 없으면 값 그대로.</summary>
        private static Func<string, string> Choice(string prefix)
        {
            return v =>
            {
                string key = prefix + v;
                string text = Loc.L(key);
                return text == key ? v : text;
            };
        }

        private DispatcherTimer _saveTimer;

        /// <summary>
        /// 저장 디바운스 — 슬라이더 드래그 한 번에 수십 번 파일을 쓰면
        /// UI가 버벅인다. 마지막 변경 후 잠깐 쉬면 한 번만 저장.
        /// </summary>
        private void Save()
        {
            if (_saveTimer == null)
            {
                _saveTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(600),
                };
                _saveTimer.Tick += (s, e) =>
                {
                    _saveTimer.Stop();
                    _plugin.SaveSettings();
                };
            }
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        // -- 화면 구성 -------------------------------------------------------

        private void Build()
        {
            // 위: 워드마크·게임 연결·언어, 알림 띠 (어느 탭에서나 보인다). 아래: 모듈별 탭.
            // 바탕은 SimHub 테마와 상관없이 Nightshift 검정 — 글자색을 밝게 박아 두는 화면이라 바탕도 여기서 정한다
            var root = new DockPanel { Margin = new Thickness(20, 16, 20, 0) };
            var top = new StackPanel();
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var header = new DockPanel { LastChildFill = true };
            // 오른쪽: 게임 연결 · 화면 언어 (바꾸면 화면을 즉시 다시 그린다)
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            DockPanel.SetDock(right, Dock.Right);
            _connection = new TextBlock
            {
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 18, 0),
            };
            right.Children.Add(_connection);
            var langCombo = MakeCombo(PluginSettings.UiLanguageChoices,
                S != null ? S.UiLanguage : "ko", v =>
                {
                    if (S != null)
                        S.UiLanguage = v;
                    Loc.Lang = v;
                    RebuildLater();   // 콤보 이벤트가 끝난 뒤 새 언어로 재조립
                }, v => v == "ko" ? "한국어" : "English");
            ((FrameworkElement)langCombo).Width = 100;
            right.Children.Add(langCombo);
            header.Children.Add(right);

            // 왼쪽: NIGHTSHIFT //// ⓘ — 무엇을 하는 플러그인인지는 호버로, 늘 보이는 줄은 버전만.
            // 투명 배경: 글자와 ⓘ 사이 여백도 툴팁 영역이 되게 (HitArea 주석 참고)
            var brand = new StackPanel();
            var title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = HitArea,
            };
            var titleText = new TextBlock
            {
                Text = NsTheme.Spaced("NIGHTSHIFT"),
                FontFamily = NsTheme.Display,
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                Foreground = Fg,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(titleText, "Nightshift");
            title.Children.Add(titleText);
            TextBlock mark = NsTheme.Slashes(4, Accent, 20);
            mark.Margin = new Thickness(10, 0, 2, 0);
            title.Children.Add(mark);
            title.Children.Add(InfoMark());
            Tip(title, L("app_hint"), titleText);
            brand.Children.Add(title);
            brand.Children.Add(new TextBlock
            {
                Text = string.Format(L("version"), Nightshift.Version),
                Foreground = Dim,
                FontFamily = NsTheme.Display,
                FontSize = 12,
                Margin = new Thickness(1, 1, 0, 0),
            });
            header.Children.Add(brand);
            top.Children.Add(header);

            // 알림 띠 — 새 버전·재시작·음성 팩 없음 등. //// 와 잘린 모서리가 알림의 색. 누르면 업데이트 탭으로
            _updBanner = new TextBlock
            {
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _bannerSlashes = NsTheme.Slashes(4, Accent, 14);
            _bannerSlashes.Margin = new Thickness(0, 0, 10, 0);
            var bannerRow = new DockPanel();
            DockPanel.SetDock(_bannerSlashes, Dock.Left);
            bannerRow.Children.Add(_bannerSlashes);
            bannerRow.Children.Add(_updBanner);
            _bannerBox = new CutPanel
            {
                Fill = NsTheme.Panel,
                Cut = 12,
                Padding = new Thickness(14, 9, 24, 9),
                Margin = new Thickness(0, 12, 0, 0),
                Child = bannerRow,
                Visibility = Visibility.Collapsed,
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            _bannerBox.MouseLeftButtonUp += (s, e) => SelectTab(_updTab);
            top.Children.Add(_bannerBox);

            var tabs = new TabControl
            {
                Style = NsTheme.TabControlStyle,
                Margin = new Thickness(0, 16, 0, 0),
            };
            tabs.Items.Add(Tab(L("sec_status"), BuildStatusTab));
            // 언어를 바꿔 화면을 다시 만들어도 보던 쪽(Nightshift / 그 밖의 대시)은 그대로
            _dashPane = new DashPane { Nightshift = _dashPane == null || _dashPane.Nightshift,
                                     Companion = _dashPane != null && _dashPane.Companion };
            _dashPane.Tab = Tab(L("tab_dash"), p => BuildDashPane(p, _dashPane));
            tabs.Items.Add(_dashPane.Tab);
            // LED 프로파일은 대시보드 옆 탭 (사이트 Nightshift 페이지의 플러그인 | 대시보드 | LED 와 같은 구조)
            _ledPane = new DashPane { Leds = true };
            _ledPane.Tab = Tab(L("tab_led"), p => BuildDashPane(p, _ledPane));
            tabs.Items.Add(_ledPane.Tab);
            _dataTab = Tab(L("tab_data"), BuildDataTab);
            tabs.Items.Add(_dataTab);
            tabs.Items.Add(Tab(L("tab_touch"), BuildTouchTab));
            _radioTab = Tab(L("tab_radio"), BuildRadioTab);
            tabs.Items.Add(_radioTab);
            _updTab = Tab(L("tab_update"), BuildUpdate);
            tabs.Items.Add(_updTab);
            _tabs = tabs;
            tabs.SelectedIndex = Math.Max(0, Math.Min(_tab, tabs.Items.Count - 1));
            // 탭 안의 콤보도 SelectionChanged를 올려 보낸다 — 탭 자신의 것만 기억한다
            tabs.SelectionChanged += (s, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, tabs))
                {
                    _tab = tabs.SelectedIndex;
                    RefreshProps();   // 데이터 탭을 열자마자 값이 보이게 (다음 타이머 틱까지 - 로 두지 않고)
                    RefreshDash();    // 대시보드 탭을 처음 열면 목록을 받는다
                }
            };
            root.Children.Add(tabs);
            RefreshUpdate();

            var ground = new Border { Background = NsTheme.Ground, Child = root };
            NsTheme.AccentResources(ground.Resources);
            UseLayoutRounding = true;
            Content = ground;
            if (IsLoaded)
                Refresh();   // 새 상태 표시가 다음 타이머 틱까지 비어 있지 않게
        }

        // -- 터치패드 --------------------------------------------------------
        private TextBlock _touchState;

        /// <summary>
        /// 터치패드 탭 — 같은 네트워크의 아이패드 브라우저로 여는 페이지(버튼박스 + 터치패드, 레이스 중엔
        /// SimHub 대시). 켜기·포트와 페이지 주소.
        /// </summary>
        private void BuildTouchTab(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_touch"));
            Row(box, L("row_touch_on"), MakeCheck(S.TouchpadEnabled, v =>
            {
                S.TouchpadEnabled = v;
                _plugin.ApplyTouchpad();
                RefreshTouch();
            }), L("hint_touch_on"));
            Row(box, L("row_touch_port"), MakeText(S.TouchpadPort.ToString(), v =>
            {
                int port;
                if (int.TryParse(v.Trim(), out port) && port > 0 && port < 65536)
                    S.TouchpadPort = port;
                _plugin.ApplyTouchpad();
                RefreshTouch();
            }), L("hint_touch_port"));
            _touchState = new TextBlock
            {
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 10),
            };
            box.Children.Add(_touchState);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MakeButton(L("btn_touch_open"), () =>
                OpenFile("http://localhost:" + _plugin.Touchpad.Port + "/?setup")));
            buttons.Children.Add(MakeButton(L("btn_touch_forget"), () =>
            {
                _plugin.Touchpad.ForgetDevices();
                RefreshTouch();
            }));
            box.Children.Add(buttons);
            RefreshTouch();

            // 처음 보는 사람이 무엇이 나오는지 알 수 있게 — 레이스카 프리셋 예시 그림(임베디드)과 쓰는 순서
            StackPanel ex = Section(root, L("sec_touch_example"));
            var pics = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (string name in new[] { "landscape", "portrait" })
            {
                ImageSource src = TouchExample(name);
                if (src == null)
                    continue;
                pics.Children.Add(new Image
                {
                    Source = src,
                    Height = 260,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(0, 4, 12, 4),
                    SnapsToDevicePixels = true,
                });
            }
            if (pics.Children.Count > 0)
                ex.Children.Add(pics);
            ex.Children.Add(new TextBlock
            {
                Text = L("touch_example_cap"),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });
            StackPanel steps = Section(root, L("sec_touch_steps"));
            steps.Children.Add(new TextBlock
            {
                Text = L("touch_steps"),
                Foreground = Fg,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 22,
            });
        }

        private static readonly Dictionary<string, ImageSource> _touchExamples = new Dictionary<string, ImageSource>();

        /// <summary>버튼박스 예시 그림 (Nightshift.buttonbox-{name}.jpg 임베디드). 없거나 못 읽으면 null.</summary>
        private static ImageSource TouchExample(string name)
        {
            if (_touchExamples.TryGetValue(name, out ImageSource cached))
                return cached;
            ImageSource img = null;
            try
            {
                using (var s = typeof(SettingsControl).Assembly.GetManifestResourceStream("Nightshift.buttonbox-" + name + ".jpg"))
                {
                    if (s != null)
                    {
                        var bmp = new System.Windows.Media.Imaging.BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bmp.StreamSource = s;
                        bmp.EndInit();
                        bmp.Freeze();
                        img = bmp;
                    }
                }
            }
            catch (Exception)
            {
                img = null;   // 그림 때문에 설정 화면이 죽지 않게
            }
            _touchExamples[name] = img;
            return img;
        }

        private void RefreshTouch()
        {
            if (_touchState == null)
                return;
            TeamRadio56.Core.Touchpad.TouchServer t = _plugin.Touchpad;
            if (!S.TouchpadEnabled)
            {
                SetText(_touchState, L("touch_off"), Dim);
                return;
            }
            if (!t.Running)
            {
                SetText(_touchState, string.Format(L("touch_error"), t.Error ?? ""), Off);
                return;
            }
            var urls = TeamRadio56.Core.Touchpad.TouchServer.Addresses(t.Port);
            string list = urls.Count > 0 ? string.Join("\n", urls) : L("touch_no_lan");
            SetText(_touchState, string.Format(L("touch_running"), list, t.ClientCount)
                + "\n" + string.Format(L("touch_pin"), t.Pairing.Pin, t.Pairing.DeviceCount), Fg);
        }

        private void SelectTab(TabItem tab)
        {
            if (_tabs != null && tab != null)
                _tabs.SelectedItem = tab;
        }

        /// <summary>탭 하나 — 내용은 탭마다 따로 스크롤한다.</summary>
        private static TabItem Tab(string title, Action<StackPanel> build)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 20) };
            build(panel);
            return new TabItem
            {
                Style = NsTheme.TabItemStyle,
                Header = title,
                Content = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = panel,
                },
            };
        }

        /// <summary>
        /// 상태 탭 — 모듈마다 요약 칸 하나 (게임 연결 · 대시보드 · 팀라디오 · 업데이트). 칸을 누르면 그 탭으로.
        /// 아래에 로그·설정 파일.
        /// </summary>
        private void BuildStatusTab(StackPanel root)
        {
            // 칸 사이 10px — 오른쪽 칸의 바깥 여백은 격자 밖으로 밀어낸다
            var grid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, -10, 0) };
            _tileGame = HomeTile.Add(grid, L("tile_game"), null);
            _tileDash = HomeTile.Add(grid, L("tab_dash"), OpenDashTab);
            _tileRadio = HomeTile.Add(grid, L("tab_radio"), () => SelectTab(_radioTab));
            _tileUpdate = HomeTile.Add(grid, L("tab_update"), () => SelectTab(_updTab));
            root.Children.Add(grid);

            StackPanel box = Section(root, L("sec_files"));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MakeButton(L("btn_open_log"), () => OpenFile(FileLog.Path)));
            buttons.Children.Add(MakeButton(L("btn_open_settings"), () => OpenFile(SettingsStore.Path)));
            box.Children.Add(buttons);
        }

        /// <summary>
        /// 상태 탭의 요약 칸 — 이름, 큰 값, 한두 줄. 알릴 것이 있으면 잘린 모서리를 그 색으로 켠다.
        /// open 이 있으면 칸 전체가 그 탭으로 가는 버튼 (마우스를 올리면 칸이 밝아진다).
        /// </summary>
        private sealed class HomeTile
        {
            private CutPanel _box;
            private readonly TextBlock _value = new TextBlock
            {
                FontFamily = NsTheme.Display,
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = Fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
            };
            private readonly TextBlock _sub = new TextBlock
            {
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
            };

            public static HomeTile Add(System.Windows.Controls.Panel parent, string caption, Action open)
            {
                var tile = new HomeTile();
                var capRow = new DockPanel();
                if (open != null)
                {
                    var arrow = new TextBlock { Text = "›", Foreground = Dim, FontSize = 16, Margin = new Thickness(8, -4, 0, 0) };
                    DockPanel.SetDock(arrow, Dock.Right);
                    capRow.Children.Add(arrow);
                }
                capRow.Children.Add(new TextBlock
                {
                    Text = caption,
                    Foreground = Dim,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.5,
                });
                var body = new StackPanel();
                body.Children.Add(capRow);
                body.Children.Add(tile._value);
                body.Children.Add(tile._sub);
                tile._box = new CutPanel
                {
                    Fill = NsTheme.Panel,
                    Cut = 16,
                    Padding = new Thickness(16, 12, 18, 14),
                    Margin = new Thickness(0, 0, 10, 10),
                    MinHeight = 104,
                    Child = body,
                };
                AutomationProperties.SetName(tile._box, caption);
                if (open != null)
                {
                    CutPanel box = tile._box;
                    box.Cursor = System.Windows.Input.Cursors.Hand;
                    box.MouseEnter += (s, e) => box.Fill = NsTheme.PanelHover;
                    box.MouseLeave += (s, e) => box.Fill = NsTheme.Panel;
                    box.MouseLeftButtonUp += (s, e) => open();
                }
                parent.Children.Add(tile._box);
                return tile;
            }

            public void Set(string value, Brush valueBrush, string sub, Brush subBrush, Brush corner)
            {
                SetText(_value, value ?? "", valueBrush);
                SetText(_sub, sub ?? "", subBrush);
                if (!ReferenceEquals(_box.CornerFill, corner))
                    _box.CornerFill = corner;
            }
        }

        /// <summary>
        /// 대시보드 탭 — 같은 목록(DashController)을 series 로 나눠, 위의 전환(NIGHTSHIFT / 그 밖의 대시보드)으로
        /// 한쪽씩 그린다. 두 쪽이 [목록 새로고침]·[폴더 열기]와 목록 상태 한 줄을 같이 쓴다.
        /// </summary>
        private sealed class DashPane
        {
            /// <summary>지금 보이는 쪽 — true 면 Nightshift 시리즈, false 면 레플리카(그 밖의 대시).</summary>
            public bool Nightshift;
            /// <summary>true 면 LED 탭(LED 프로파일만, 위의 전환 없음).</summary>
            public bool Leds;
            /// <summary>Nightshift 가 아닐 때 — true 면 보조 화면(series companion), false 면 레플리카(그 밖의 것).</summary>
            public bool Companion;
            public TabItem SubCompanion;
            public TextBlock CompanionCount;
            public TabItem Tab;
            public TabControl Sub;
            public TabItem SubNs;
            public TabItem SubOther;
            public TextBlock NsCount;
            public TextBlock OtherCount;
            public TextBlock Intro;
            public StackPanel List;
            public TextBlock Status;
            public Button Refresh;
            /// <summary>마지막으로 그린 상태 — 컨트롤러 상태의 참조가 바뀔 때만 다시 그린다.</summary>
            public DashState Drawn;

            public bool Holds(DashEntry e) => !Leds && (Nightshift ? e.IsNightshift
                                                                   : !e.IsNightshift && IsCompanion(e) == Companion);
            public static bool IsCompanion(DashEntry e) => e.Series == "companion";
            /// <summary>짝 없는 MOZA 대시 — Nightshift 는 대시보드 쪽에, 그 밖의 것은 레플리카(실차 재현은 MOZA 대시뿐)나
            /// 보조 화면 쪽에 따로 (짝이 있으면 그 SimHub 카드가 같이 보인다).</summary>
            public bool Holds(MozaEntry m) => !Leds && m.Simhub == null && (Nightshift ? m.IsNightshift
                                                                              : !Companion && !m.IsNightshift && m.Series != "companion");
            /// <summary>LED 프로파일은 LED 탭에만.</summary>
            public bool HoldsLed(MozaEntry m) => Leds;
            public TabItem Selected => Nightshift ? SubNs : Companion ? SubCompanion : SubOther;
        }

        /// <summary>
        /// 대시보드 탭의 내용 — 사이트(simracing-utils)의 SimHub 대시를 DashTemplates 에 설치·업데이트. 맨 위의 전환으로
        /// Nightshift 시리즈와 그 밖의 대시를 골라 본다(한 번에 한쪽만). 목록은 탭을 처음 열 때 받는다 (시작할 때는
        /// 받지 않는다). 기기마다 어떤 대시를 띄울지는 SimHub 에서 고른다 — 플러그인이 할 수 있는 일이 아니다. 화면은
        /// 컨트롤러 상태(DashState)를 그대로 그린다.
        /// </summary>
        private void BuildDashPane(StackPanel root, DashPane pane)
        {
            pane.Drawn = null;
            if (!pane.Leds)
                BuildDashSwitch(root, pane);

            pane.Intro = new TextBlock
            {
                Text = IntroOf(pane),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            };
            root.Children.Add(pane.Intro);
            DashController d = _plugin.Dashboards;
            // [목록 새로고침] [폴더 열기]  목록 상태 한 줄
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Left);
            pane.Refresh = (Button)MakeButton(L("btn_dash_refresh"), () =>
            {
                if (_plugin.Dashboards != null && _plugin.Dashboards.StartRefresh())
                    RefreshDash();
            });
            buttons.Children.Add(pane.Refresh);
            if (d != null)
                buttons.Children.Add(MakeButton(L("btn_dash_folder"), () => OpenFile(d.TemplatesDir)));
            bar.Children.Add(buttons);
            pane.Status = new TextBlock
            {
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            };
            bar.Children.Add(pane.Status);
            root.Children.Add(bar);
            pane.List = new StackPanel();
            root.Children.Add(pane.List);
            if (d == null)
            {
                pane.Refresh.IsEnabled = false;
                SetText(pane.Status, L("dash_unavailable"), Off);
            }
        }

        /// <summary>탭 맨 위 설명 한 줄 — 보이는 쪽(LED / NIGHTSHIFT / 레플리카 / 보조 화면)에 맞게.</summary>
        private string IntroOf(DashPane p) => p.Leds ? L("ns_led_intro")
                                            : p.Nightshift ? L("ns_intro")
                                            : p.Companion ? L("dash_intro_companion") : L("dash_intro");

        /// <summary>대시보드 탭 맨 위의 전환: NIGHTSHIFT | 레플리카 | 보조 화면 (LED 탭엔 없음).</summary>
        private void BuildDashSwitch(StackPanel root, DashPane pane)
        {
            // NIGHTSHIFT ////  2      그 밖의 대시보드  3   — 탭과 같은 모양의 전환 (내용은 아래에 하나)
            var nsHead = new StackPanel { Orientation = Orientation.Horizontal };
            nsHead.Children.Add(SubHeadText(new TextBlock
            {
                Text = "NIGHTSHIFT",
                FontFamily = NsTheme.Display,
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
            }));
            TextBlock slashes = NsTheme.Slashes(4, Accent, 14);
            slashes.Margin = new Thickness(8, 0, 0, 0);
            nsHead.Children.Add(slashes);
            pane.NsCount = SubCount();
            nsHead.Children.Add(pane.NsCount);
            AutomationProperties.SetName(nsHead, "Nightshift");
            var otherHead = new StackPanel { Orientation = Orientation.Horizontal };
            otherHead.Children.Add(SubHeadText(new TextBlock { Text = L("dash_sub_other"), VerticalAlignment = VerticalAlignment.Center }));
            pane.OtherCount = SubCount();
            otherHead.Children.Add(pane.OtherCount);
            var compHead = new StackPanel { Orientation = Orientation.Horizontal };
            compHead.Children.Add(SubHeadText(new TextBlock { Text = L("dash_sub_companion"), VerticalAlignment = VerticalAlignment.Center }));
            pane.CompanionCount = SubCount();
            compHead.Children.Add(pane.CompanionCount);
            pane.SubNs = new TabItem { Style = NsTheme.TabItemStyle, Header = nsHead };
            pane.SubOther = new TabItem { Style = NsTheme.TabItemStyle, Header = otherHead };
            pane.SubCompanion = new TabItem { Style = NsTheme.TabItemStyle, Header = compHead };
            pane.Sub = new TabControl { Style = NsTheme.TabControlStyle, Margin = new Thickness(0, 0, 0, 0) };
            pane.Sub.Items.Add(pane.SubNs);
            pane.Sub.Items.Add(pane.SubOther);
            pane.Sub.Items.Add(pane.SubCompanion);
            pane.Sub.SelectedItem = pane.Selected;
            root.Children.Add(pane.Sub);
            pane.Sub.SelectionChanged += (s, ev) =>
            {
                if (!ReferenceEquals(ev.OriginalSource, pane.Sub))
                    return;
                ev.Handled = true;   // 바깥 탭(설정 화면의 탭)의 선택이 바뀐 것이 아니다
                pane.Nightshift = ReferenceEquals(pane.Sub.SelectedItem, pane.SubNs);
                pane.Companion = ReferenceEquals(pane.Sub.SelectedItem, pane.SubCompanion);
                pane.Intro.Text = IntroOf(pane);
                pane.Drawn = null;
                RefreshDash();
            };
        }

        /// <summary>전환 옆의 개수 — 목록을 받기 전엔 비어 있다.</summary>
        /// <summary>
        /// 하위 탭 머리 글. 머리가 StackPanel(요소)이면 그 안 글은 탭 템플릿의 머리 글색(ContentPresenter)이 아니라
        /// 논리 부모(TabItem → SimHub 창)의 글색을 물려받아 어두운 바탕에서 안 보인다 — 머리 글색에 직접 묶는다.
        /// </summary>
        private static TextBlock SubHeadText(TextBlock t)
        {
            var src = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ContentPresenter), 1);
            t.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding { RelativeSource = src, Path = new PropertyPath(System.Windows.Documents.TextElement.ForegroundProperty), FallbackValue = NsTheme.Ink });
            if (t.FontFamily == null || !ReferenceEquals(t.FontFamily, NsTheme.Display))
            {
                t.FontSize = 14;
                t.FontWeight = FontWeights.SemiBold;
            }
            return t;
        }

        private static TextBlock SubCount() => new TextBlock
        {
            Foreground = NsTheme.Faint,
            FontSize = 12.5,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        /// <summary>대시보드 탭이 보이면 그 칸. 아니면 null.</summary>
        private DashPane VisibleDashPane()
        {
            if (_tabs == null)
                return null;
            if (_dashPane != null && _dashPane.Tab != null && ReferenceEquals(_tabs.SelectedItem, _dashPane.Tab))
                return _dashPane;
            if (_ledPane != null && _ledPane.Tab != null && ReferenceEquals(_tabs.SelectedItem, _ledPane.Tab))
                return _ledPane;
            return null;
        }

        /// <summary>
        /// 상태 탭의 대시보드 칸을 누르면 — 대시보드 탭을 열고, 업데이트가 그 밖의 대시에만 있으면 그쪽을, 아니면
        /// 보던 쪽을 그대로 보인다.
        /// </summary>
        private void OpenDashTab()
        {
            DashController d = _plugin.Dashboards;
            if (_dashPane == null)
                return;
            if (d != null && d.State.Catalog != null && _dashPane.Sub != null)
            {
                bool nsUpdate = false, otherUpdate = false, compUpdate = false;
                foreach (DashEntry e in d.State.Catalog.AllEntries)
                {
                    DashStatus status;
                    if (d.State.Status.TryGetValue(e.Slug, out status) && status == DashStatus.UpdateAvailable)
                    {
                        if (e.IsNightshift)
                            nsUpdate = true;
                        else if (DashPane.IsCompanion(e))
                            compUpdate = true;
                        else
                            otherUpdate = true;
                    }
                }
                // 업데이트가 한쪽에만 있으면 그쪽을 연다 (Nightshift 면 대시보드 쪽)
                int sides = (nsUpdate ? 1 : 0) + (otherUpdate ? 1 : 0) + (compUpdate ? 1 : 0);
                if (sides == 1)
                {
                    _dashPane.Sub.SelectedItem = nsUpdate ? _dashPane.SubNs : compUpdate ? _dashPane.SubCompanion : _dashPane.SubOther;
                }
            }
            SelectTab(_dashPane.Tab);
        }

        /// <summary>대시 탭이 보이면 그 탭의 대시를 그린다. 둘 중 한 탭을 처음 열 때 한 번 목록을 받는다.</summary>
        private void RefreshDash()
        {
            DashController d = _plugin.Dashboards;
            DashPane pane = VisibleDashPane();
            if (d == null || pane == null)
                return;
            DashState st = d.State;
            if (!_dashAsked && st.Catalog == null && !st.Busy && st.Error == null)
            {
                _dashAsked = true;
                if (d.StartRefresh())
                    st = d.State;
            }
            if (ReferenceEquals(st, pane.Drawn))
                return;
            pane.Drawn = st;
            pane.Refresh.IsEnabled = !st.Busy;

            var entries = new List<DashEntry>();
            var mozaOnly = new List<MozaEntry>();
            int nsCount = 0, otherCount = 0, compCount = 0;
            if (st.Catalog != null)
            {
                foreach (DashEntry e in st.Catalog.Entries)
                {
                    if (e.IsNightshift)
                        nsCount++;
                    else if (DashPane.IsCompanion(e))
                        compCount++;
                    else
                        otherCount++;
                    if (pane.Holds(e))
                        entries.Add(e);
                }
                // 기기별 판인 MOZA 대시는 그 카드에서 고른다 — 따로 카드를 만들지 않는다
                var inVariants = new HashSet<MozaEntry>();
                foreach (DashEntry e in st.Catalog.Entries)
                    foreach (DashVariant v in e.Variants)
                        if (v.Moza != null)
                            inVariants.Add(v.Moza);
                foreach (MozaEntry m in st.Catalog.Moza)
                {
                    if (inVariants.Contains(m))
                        continue;
                    if (m.IsNightshift && m.Simhub == null)
                        nsCount++;
                    else if (!m.IsNightshift && m.Simhub == null)
                    {
                        if (m.Series == "companion")
                            compCount++;
                        else
                            otherCount++;
                    }
                    if (pane.Holds(m))
                        mozaOnly.Add(m);
                }
                // LED 프로파일 — MOZA 대시처럼 받아 저장만, LED 탭에
                foreach (MozaEntry m in st.Catalog.Leds)
                    if (pane.HoldsLed(m))
                        mozaOnly.Add(m);
            }
            int count = entries.Count + mozaOnly.Count;
            if (!pane.Leds)
            {
                SetText(pane.NsCount, st.Catalog != null ? nsCount.ToString(CultureInfo.InvariantCulture) : "", NsTheme.Faint);
                SetText(pane.OtherCount, st.Catalog != null ? otherCount.ToString(CultureInfo.InvariantCulture) : "", NsTheme.Faint);
                SetText(pane.CompanionCount, st.Catalog != null ? compCount.ToString(CultureInfo.InvariantCulture) : "", NsTheme.Faint);
            }

            if (!d.TemplatesDirExists)
                SetText(pane.Status, string.Format(L("dash_no_templates"), d.TemplatesDir), Off);
            else if (st.Busy && st.BusySlug == null)
                SetText(pane.Status, L("dash_loading"), Dim);
            else if (st.Error != null && st.ErrorSlug == null)
                SetText(pane.Status, string.Format(L("dash_failed_list"), DashError(st.Error.Value)), Off);
            else if (st.Catalog != null)
                SetText(pane.Status, count == 0 ? L("dash_none") : string.Format(L("dash_count"), count,
                        st.CheckedAt.HasValue ? st.CheckedAt.Value.ToString("HH:mm") : "-"), Dim);
            else
                SetText(pane.Status, "", Dim);

            pane.List.Children.Clear();
            foreach (DashEntry e in entries)
                DashRow(pane.List, d, st, e);
            foreach (MozaEntry m in mozaOnly)
                MozaRow(pane.List, d, st, m);
        }

        /// <summary>
        /// 대시 하나 — 왼쪽에 그림, 오른쪽에 이름과 상태, 소개, [설치]·([MOZA 판 받기])·[사이트에서 보기], 진행·결과 한 줄.
        /// 같은 배치의 MOZA 판이 있으면 같은 카드에서 파일로 받는다. 잘린 모서리는 업데이트 있음 라임, 고친 흔적·
        /// 새 플러그인 필요 호박색, 이 대시(또는 그 MOZA 판)의 설치·저장 실패 빨강.
        /// </summary>
        private void DashRow(StackPanel list, DashController d, DashState st, DashEntry card)
        {
            // 기기별 판이 있으면 고른 판이 이 카드가 다루는 대시다 — SimHub 판은 그 항목을 설치하고, MOZA 판은 파일로 받는다
            DashVariant pick = PickVariant(card, st);
            if (pick != null && pick.Moza != null)
            {
                MozaRow(list, d, st, pick.Moza, card, pick);
                return;
            }
            DashEntry e = pick?.Simhub ?? card;
            // 판을 고르는 카드에서는 MOZA 판도 판 하나로 고른다 — 짝 버튼을 따로 두지 않는다
            MozaEntry pair = card.Variants.Count > 0 ? null : card.Moza;
            DashStatus status;
            if (!st.Status.TryGetValue(e.Slug, out status))
                status = DashStatus.NotInstalled;
            bool needsPlugin = d.NeedsNewerPlugin(e);
            bool failed = st.Error != null && st.ErrorSlug == e.Slug;
            bool mozaFailed = pair != null && st.Error != null && st.ErrorSlug == pair.Slug;

            var buttons = CardButtons();
            // 고친 흔적이 있는 대시는 사이트 것으로 다시 덮는다 — "다시 설치" (덮기 전에 묻는다)
            string label = status == DashStatus.UpdateAvailable ? L("btn_dash_update")
                         : status == DashStatus.Installed || status == DashStatus.Modified ? L("btn_dash_reinstall")
                         : L("btn_dash_install");
            // 할 일이 있는 대시(설치 안 됨·업데이트 있음)만 주 버튼
            bool main = status == DashStatus.NotInstalled || status == DashStatus.UpdateAvailable;
            var install = (Button)MakeButton(label, () => InstallDash(e, status), main);
            install.IsEnabled = !st.Busy && d.TemplatesDirExists;
            buttons.Children.Add(install);
            if (pair != null)
            {
                var moza = (Button)MakeButton(L("btn_dash_moza"), () => SaveMoza(pair));
                moza.IsEnabled = !st.Busy;
                buttons.Children.Add(moza);
            }
            Uri page = e.Page(Loc.Lang);
            if (page != null)
                buttons.Children.Add(MakeButton(L("btn_dash_page"), () => OpenFile(page.AbsoluteUri)));
            FrameworkElement slotsPanel = null;
            if (e.Slots != null)
                slotsPanel = SlotsPanel(d, e, card.Slug, buttons);

            var info = new StackPanel();
            var nameRow = new WrapPanel();
            nameRow.Children.Add(new TextBlock
            {
                Text = e.Name,
                FontFamily = NsTheme.Display,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = Fg,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            Brush brush;
            string state = DashStatusText(status, out brush);
            nameRow.Children.Add(new TextBlock
            {
                Text = state,
                Foreground = brush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
            info.Children.Add(nameRow);
            if (pick != null)
                info.Children.Add(VariantPicker(card, st, pick));
            info.Children.Add(new TextBlock
            {
                Text = e.Summary(Loc.Lang),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
            if (needsPlugin)
                info.Children.Add(new TextBlock
                {
                    Text = string.Format(L("dash_needs_plugin"), e.MinPlugin),
                    Foreground = Warn,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            if (pair != null)
                info.Children.Add(new TextBlock
                {
                    Text = string.Format(L("dash_moza_pair"), pair.Name),
                    Foreground = Dim,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            info.Children.Add(buttons);
            if (slotsPanel != null)
                info.Children.Add(slotsPanel);

            string note = null;
            Brush noteBrush = Dim;
            if (st.Busy && st.BusySlug == e.Slug)
                note = L("dash_installing");
            else if (st.InstalledSlug == e.Slug)
            {
                note = L("dash_installed_note");
                noteBrush = Ok;
            }
            else if (failed)
            {
                note = string.Format(L("dash_failed_install"), DashError(st.Error.Value));
                noteBrush = Off;
            }
            if (note != null)
                info.Children.Add(new TextBlock
                {
                    Text = note,
                    Foreground = noteBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                });
            if (pair != null)
                MozaNote(info, st, pair);

            list.Children.Add(new CutPanel
            {
                Fill = NsTheme.Panel,
                Cut = 16,
                CornerFill = failed || mozaFailed ? Off
                           : status == DashStatus.UpdateAvailable ? Accent
                           : status == DashStatus.Modified || needsPlugin ? Warn
                           : null,
                Padding = new Thickness(14, 14, 18, 14),
                Margin = new Thickness(0, 0, 0, 10),
                Child = CardBody(d, e.Shot, page, info),
            });
        }

        /// <summary>
        /// 카드의 판 — 고른 적 있으면 그 판, 아니면 이 PC 에 설치된 SimHub 판(먼저 나온 것), 그것도 없으면 기본 판.
        /// 판이 없는 카드는 null.
        /// </summary>
        private DashVariant PickVariant(DashEntry card, DashState st)
        {
            if (card.Variants.Count == 0)
                return null;
            string id;
            if (_dashPick.TryGetValue(card.Slug, out id))
                foreach (DashVariant v in card.Variants)
                    if (v.Id == id)
                        return v;
            foreach (DashVariant v in card.Variants)
            {
                DashStatus status;
                if (v.Simhub != null && st.Status != null && st.Status.TryGetValue(v.Simhub.Slug, out status)
                    && status != DashStatus.NotInstalled)
                    return v;
            }
            foreach (DashVariant v in card.Variants)
                if (v.IsDefault)
                    return v;
            return card.Variants[0];
        }

        /// <summary>
        /// 기기 고르기 — "기기" 와 콤보 하나. 항목은 "기기 이름 · 가로×세로 · 형식", 이 PC 에 설치된 SimHub 판은 그 상태를
        /// 붙인다. 고르면 카드를 그 판으로 다시 그린다.
        /// </summary>
        private FrameworkElement VariantPicker(DashEntry card, DashState st, DashVariant pick)
        {
            var pickRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            pickRow.Children.Add(new TextBlock
            {
                Text = L("dash_device"),
                Foreground = Dim,
                FontSize = 12.5,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var combo = new ComboBox { MinWidth = 260, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !st.Busy };
            int index = 0;
            for (int i = 0; i < card.Variants.Count; i++)
            {
                DashVariant v = card.Variants[i];
                string text = v.Device(Loc.Lang) + " · " + v.Width.ToString(CultureInfo.InvariantCulture) + "×"
                              + v.Height.ToString(CultureInfo.InvariantCulture) + " · " + (v.Moza != null ? "MOZA" : "SimHub");
                DashStatus status;
                if (v.Simhub != null && st.Status != null && st.Status.TryGetValue(v.Simhub.Slug, out status)
                    && status != DashStatus.NotInstalled)
                {
                    Brush ignored;
                    text += " — " + DashStatusText(status, out ignored);
                }
                combo.Items.Add(text);
                if (ReferenceEquals(v, pick))
                    index = i;
            }
            combo.SelectedIndex = index;
            combo.SelectionChanged += (s, ev) =>
            {
                int i = combo.SelectedIndex;
                if (i < 0 || i >= card.Variants.Count)
                    return;
                _dashPick[card.Slug] = card.Variants[i].Id;
                // 콤보의 이벤트가 끝난 뒤에 카드를 다시 그린다 (이 콤보가 그 안에 있다)
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    DashPane pane = VisibleDashPane();
                    if (pane != null)
                        pane.Drawn = null;
                    RefreshDash();
                }));
            };
            pickRow.Children.Add(combo);
            return pickRow;
        }

        /// <summary>
        /// 자유 칸 — 버튼 줄에 [칸 바꾸기]를 더하고, 펼치면 왼쪽에 대시 그림(고른 판)과 그 위의 칸 테두리, 오른쪽에 고른
        /// 칸의 항목 버튼(맨 앞은 기본값). 칸을 누르면 그 칸을 고르고, 항목을 누르면 설정의 Slots 를 바꿔 저장한다 —
        /// SimHub 속성 Nightshift.Slots 로 나가 대시가 바로 바꿔 띄운다 (다시 설치하지 않는다). 기본값을 고르면 그 칸을
        /// 지운다. 그림이나 칸 자리가 없으면 그림 대신 칸 이름 버튼.
        /// </summary>
        private FrameworkElement SlotsPanel(DashController d, DashEntry e, string cardSlug, StackPanel buttons)
        {
            PluginSettings settings = _plugin.Settings;
            SlotGroup group = e.Slots;
            if (settings == null || group == null)
                return null;
            var panel = new StackPanel
            {
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = _slotsOpen.Contains(cardSlug) ? Visibility.Visible : Visibility.Collapsed,
            };
            Button toggle = null;
            Action label = () =>
            {
                int changed = 0;
                foreach (SlotDef sd in group.Slots)
                    if (SlotPicks.Get(settings.Slots, group.Id, sd.Number) != null)
                        changed++;
                string text = L("btn_dash_slots");
                if (changed > 0)
                    text += " (" + changed.ToString(CultureInfo.InvariantCulture) + ")";
                toggle.Content = text + (panel.Visibility == Visibility.Visible ? "  ▴" : "  ▾");
            };
            toggle = (Button)MakeButton(L("btn_dash_slots"), () =>
            {
                bool open = panel.Visibility != Visibility.Visible;
                panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                if (open)
                    _slotsOpen.Add(cardSlug);
                else
                    _slotsOpen.Remove(cardSlug);
                label();
            });
            buttons.Children.Add(toggle);

            panel.Children.Add(new TextBlock
            {
                Text = L("dash_slots_note"),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            });
            var body = new DockPanel();
            panel.Children.Add(body);
            string selKey = group.Id + "@" + cardSlug;
            Action draw = null;
            draw = () =>
            {
                body.Children.Clear();
                int sel;
                if (!_slotSel.TryGetValue(selKey, out sel) || sel < 1 || sel > group.Slots.Count)
                    sel = 1;
                SlotDef slot = group.Slots[sel - 1];
                Action<int> choose = n =>
                {
                    _slotSel[selKey] = n;
                    draw();
                };
                FrameworkElement left = SlotsPicture(d, e, group, sel, choose) ?? SlotsList(group, sel, choose);
                left.Margin = new Thickness(0, 0, 16, 0);
                left.VerticalAlignment = VerticalAlignment.Top;
                DockPanel.SetDock(left, Dock.Left);
                body.Children.Add(left);

                // 오른쪽 — 칸 이름과 지금 것, 항목 버튼
                string picked = SlotPicks.Get(settings.Slots, group.Id, slot.Number);
                SlotItem now = slot.Default;
                foreach (SlotItem it in slot.Items)
                    if (it.Key == picked)
                        now = it;
                var right = new StackPanel();
                right.Children.Add(new TextBlock
                {
                    Text = string.Format(L("dash_slots_now"), slot.Name(Loc.Lang), now.Name(Loc.Lang)),
                    Foreground = Fg,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8),
                });
                var chips = new WrapPanel();
                Action<string, string, bool> chip = (text, key, on) =>
                {
                    var b = (Button)MakeButton(text, () =>
                    {
                        string k = key == slot.Default.Key ? null : key;
                        try
                        {
                            settings.Slots = SlotPicks.Set(settings.Slots, group.Id, slot.Number, k);
                            _plugin.SaveSettings();
                            FileLog.Info("자유 칸: " + group.Id + "." + slot.Number + " = " + (k ?? "기본값"));
                        }
                        catch (Exception ex)
                        {
                            FileLog.Error("자유 칸 저장 실패", ex);
                        }
                        label();
                        draw();
                    }, on);
                    b.MinWidth = 0;
                    b.Margin = new Thickness(0, 0, 6, 6);
                    chips.Children.Add(b);
                };
                chip(string.Format(L("dash_slots_default"), slot.Default.Name(Loc.Lang)), slot.Default.Key, now == slot.Default);
                foreach (SlotItem it in slot.Items)
                    if (it != slot.Default)
                        chip(it.Name(Loc.Lang), it.Key, it == now);
                right.Children.Add(chips);
                body.Children.Add(right);
            };
            draw();
            label();
            return panel;
        }

        /// <summary>
        /// 대시 그림 위에 칸 테두리 — 고른 칸은 굵은 라임에 옅은 채움, 나머지는 점선. 누르면 그 칸을 고른다.
        /// 그림이 아직 없거나 칸 자리를 모르면 null.
        /// </summary>
        private FrameworkElement SlotsPicture(DashController d, DashEntry e, SlotGroup group, int sel, Action<int> choose)
        {
            if (e.SlotRects == null || e.Shot == null)
                return null;
            ImageSource img = ShotImage(d, e.Shot);
            var bmp = img as System.Windows.Media.Imaging.BitmapSource;
            if (bmp == null || bmp.PixelWidth <= 0)
                return null;
            double w = SlotsPicW, h = w * bmp.PixelHeight / bmp.PixelWidth;
            var canvas = new Canvas { Width = w, Height = h, Background = NsTheme.Ground, ClipToBounds = true };
            var image = new Image { Source = img, Width = w, Height = h, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            canvas.Children.Add(image);
            var fill = new SolidColorBrush(Color.FromArgb(0x38, 0xC8, 0xF0, 0x00));
            fill.Freeze();
            for (int i = 0; i < e.SlotRects.Count; i++)
            {
                SlotRect r = e.SlotRects[i];
                int n = i + 1;
                bool on = n == sel;
                const double pad = 3;
                var box = new System.Windows.Shapes.Rectangle
                {
                    Width = r.W * w + 2 * pad,
                    Height = r.H * h + 2 * pad,
                    Stroke = Accent,
                    StrokeThickness = on ? 2.5 : 1.5,
                    StrokeDashArray = on ? null : new DoubleCollection { 3, 2 },
                    Fill = on ? fill : Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                Canvas.SetLeft(box, r.X * w - pad);
                Canvas.SetTop(box, r.Y * h - pad);
                box.MouseLeftButtonUp += (s, ev) => choose(n);
                AutomationProperties.SetName(box, group.Slots[i].Name(Loc.Lang));
                Tip(box, group.Slots[i].Name(Loc.Lang));
                canvas.Children.Add(box);
                var tag = new TextBlock
                {
                    Text = n.ToString(CultureInfo.InvariantCulture),
                    Foreground = Brushes.Black,
                    Background = Accent,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(4, 0, 4, 0),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(tag, r.X * w - pad);
                Canvas.SetTop(tag, r.Y * h - pad);
                canvas.Children.Add(tag);
            }
            return canvas;
        }

        /// <summary>그림을 못 쓸 때 — 칸 이름 버튼을 세로로. 고른 칸은 주 버튼.</summary>
        private FrameworkElement SlotsList(SlotGroup group, int sel, Action<int> choose)
        {
            var list = new StackPanel { MinWidth = 140 };
            foreach (SlotDef sd in group.Slots)
            {
                int n = sd.Number;
                var b = (Button)MakeButton(sd.Name(Loc.Lang), () => choose(n), n == sel);
                b.Margin = new Thickness(0, 0, 0, 6);
                list.Children.Add(b);
            }
            return list;
        }

        /// <summary>자유 칸 그림의 폭 — 카드 그림(ShotImage)을 그대로 쓰므로 그 해상도(ShotW×2) 안에서.</summary>
        private const double SlotsPicW = 420;

        /// <summary>카드의 버튼 줄 — 소개 아래, 왼쪽부터.</summary>
        private static StackPanel CardButtons() => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0),
        };

        /// <summary>카드 그림 칸의 크기 — 기기마다 그림 비율이 달라(아이패드 4:3, 휠 16:9, 아이폰 가로로 김) 칸 안에 맞춘다.</summary>
        private const double ShotW = 216, ShotH = 132;

        /// <summary>그림(있으면 왼쪽) + 글 칸. 목록에 그림이 없는 대시는 글만.</summary>
        private FrameworkElement CardBody(DashController d, DashShot shot, Uri page, FrameworkElement info)
        {
            if (shot == null)
                return info;
            var body = new DockPanel();
            FrameworkElement box = ShotBox(d, shot, page);
            DockPanel.SetDock(box, Dock.Left);
            body.Children.Add(box);
            body.Children.Add(info);
            return body;
        }

        /// <summary>
        /// 카드의 그림 — 받아서 확인한 것이 있으면 그것, 아직이면 같은 크기의 빈 칸(그림이 와도 카드 높이가 그대로).
        /// 누르면 사이트의 그 대시 페이지.
        /// </summary>
        private FrameworkElement ShotBox(DashController d, DashShot shot, Uri page)
        {
            var box = new Border
            {
                Width = ShotW,
                Height = ShotH,
                Background = NsTheme.Ground,
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            ImageSource img = ShotImage(d, shot);
            if (img != null)
            {
                var image = new Image { Source = img, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                box.Child = image;
            }
            else
            {
                TextBlock mark = NsTheme.Slashes(4, NsTheme.LineStrong, 18);
                mark.HorizontalAlignment = HorizontalAlignment.Center;
                box.Child = mark;
            }
            if (page != null)
            {
                box.Cursor = System.Windows.Input.Cursors.Hand;
                box.MouseLeftButtonUp += (s, ev) => OpenFile(page.AbsoluteUri);
                Tip(box, page.AbsoluteUri);
            }
            return box;
        }

        /// <summary>
        /// 그림 파일을 읽어 둔다 (sha256 별로 한 번). 파일을 열어 둔 채로 두지 않는다 — 컨트롤러가 지난 그림을
        /// 지울 수 있게. 받은 그림이 아직 없으면 null (다음에 다시 본다), 읽다 실패하면 그 그림은 다시 읽지 않는다.
        /// </summary>
        private ImageSource ShotImage(DashController d, DashShot shot)
        {
            if (_shotImages.TryGetValue(shot.Sha256, out ImageSource cached))
                return cached;
            string path = d.ShotPath(shot);
            if (path == null)
                return null;
            ImageSource img = null;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                                                         System.IO.FileShare.Read | System.IO.FileShare.Delete))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = (int)(ShotW * 2);   // 고해상도 화면에서도 또렷하게, 원본(2048px)보다는 작게
                    bmp.StreamSource = fs;
                    bmp.EndInit();
                }
                bmp.Freeze();
                img = bmp;
            }
            catch (Exception ex)
            {
                FileLog.Warn("대시 그림을 읽지 못함 (" + path + "): " + ex.Message);
            }
            _shotImages[shot.Sha256] = img;
            return img;
        }

        private void InstallDash(DashEntry e, DashStatus status)
        {
            DashController d = _plugin.Dashboards;
            if (d == null)
                return;
            // 사용자가 고친 대시, 직접 가져온 대시는 덮기 전에 묻는다
            if (status == DashStatus.Modified && !Confirm(string.Format(L("dash_confirm_modified"), e.Name, e.Folder)))
                return;
            if (status == DashStatus.Foreign && !Confirm(string.Format(L("dash_confirm_foreign"), e.Name, e.Folder)))
                return;
            if (d.StartInstall(e.Slug))
                RefreshDash();
        }

        /// <summary>
        /// 짝 없는 MOZA 대시 하나 — 플러그인은 설치하지 않는다. 왼쪽에 그림, 이름과 "MOZA Pit House용", 소개,
        /// [MOZA 판 받기]·[사이트에서 보기], 진행·결과 한 줄. 잘린 모서리는 저장 실패 빨강만.
        /// </summary>
        private void MozaRow(StackPanel list, DashController d, DashState st, MozaEntry m,
                             DashEntry card = null, DashVariant pick = null)
        {
            var buttons = CardButtons();
            var save = (Button)MakeButton((m.IsLeds ? L("btn_dash_leds") : L("btn_dash_moza")), () => SaveMoza(m), true);
            save.IsEnabled = !st.Busy;
            buttons.Children.Add(save);
            Uri page = m.Page(Loc.Lang);
            if (page != null)
                buttons.Children.Add(MakeButton(L("btn_dash_page"), () => OpenFile(page.AbsoluteUri)));

            var info = new StackPanel();
            var nameRow = new WrapPanel();
            nameRow.Children.Add(new TextBlock
            {
                Text = card != null ? card.Name : m.Name,
                FontFamily = NsTheme.Display,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = Fg,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            nameRow.Children.Add(new TextBlock
            {
                Text = (m.IsLeds ? L("dash_leds_only") : L("dash_moza_only")),
                Foreground = Dim,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            });
            info.Children.Add(nameRow);
            if (pick != null)
                info.Children.Add(VariantPicker(card, st, pick));
            info.Children.Add(new TextBlock
            {
                Text = card != null ? card.Summary(Loc.Lang) : m.Summary(Loc.Lang),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
            info.Children.Add(buttons);
            MozaNote(info, st, m);

            list.Children.Add(new CutPanel
            {
                Fill = NsTheme.Panel,
                Cut = 16,
                CornerFill = st.Error != null && st.ErrorSlug == m.Slug ? Off : null,
                Padding = new Thickness(14, 14, 18, 14),
                Margin = new Thickness(0, 0, 0, 10),
                Child = CardBody(d, m.Shot, page, info),
            });
        }

        /// <summary>MOZA 판 받기의 진행·결과 한 줄 — 저장했으면 넣는 법과 [폴더에서 보기].</summary>
        private void MozaNote(StackPanel info, DashState st, MozaEntry m)
        {
            string note = null;
            Brush noteBrush = Dim;
            bool saved = st.SavedSlug == m.Slug && st.SavedPath != null;
            if (st.Busy && st.BusySlug == m.Slug)
                note = (m.IsLeds ? L("dash_leds_saving") : L("dash_moza_saving"));
            else if (saved)
            {
                bool zip = st.SavedPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                note = string.Format(m.IsLeds ? L("dash_leds_saved") : zip ? L("dash_moza_saved_zip") : L("dash_moza_saved"),
                                     st.SavedPath);
                noteBrush = Ok;
            }
            else if (st.Error != null && st.ErrorSlug == m.Slug)
            {
                note = string.Format((m.IsLeds ? L("dash_leds_failed") : L("dash_moza_failed")), MozaError(st.Error.Value));
                noteBrush = Off;
            }
            if (note == null)
                return;
            info.Children.Add(new TextBlock
            {
                Text = note,
                Foreground = noteBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });
            if (saved)
            {
                string path = st.SavedPath;
                var show = (FrameworkElement)MakeButton(L("btn_dash_show_file"), () => ShowInFolder(path));
                show.HorizontalAlignment = HorizontalAlignment.Left;
                show.Margin = new Thickness(0, 8, 0, 0);
                info.Children.Add(show);
            }
        }

        /// <summary>
        /// 저장할 곳을 묻고(처음엔 다운로드 폴더, 사이트의 파일 이름) 받기를 시작한다. 같은 이름의 파일이 있으면
        /// 대화상자가 덮을지 묻는다.
        /// </summary>
        private void SaveMoza(MozaEntry m)
        {
            DashController d = _plugin.Dashboards;
            if (d == null)
                return;
            string ext = System.IO.Path.GetExtension(m.FileName);
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = string.Format((m.IsLeds ? L("dash_leds_dialog") : L("dash_moza_dialog")), m.Name),
                FileName = m.FileName,
                DefaultExt = ext,
                AddExtension = true,
                OverwritePrompt = true,
                Filter = (m.IsLeds ? L("dash_leds_filter") : L("dash_moza_filter")) + " (*" + ext + ")|*" + ext,
            };
            string downloads = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (System.IO.Directory.Exists(downloads))
                dialog.InitialDirectory = downloads;
            Window owner = Window.GetWindow(this);
            bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            if (ok != true || string.IsNullOrEmpty(dialog.FileName))
                return;
            if (d.StartSaveMoza(m.Slug, dialog.FileName))
                RefreshDash();
        }

        /// <summary>탐색기에서 그 파일을 골라 둔 채로 폴더를 연다.</summary>
        private static void ShowInFolder(string path)
        {
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch (Exception ex)
            {
                FileLog.Error("폴더 열기 실패: " + path, ex);
            }
        }

        /// <summary>MOZA 판 저장 실패의 까닭 — 쓰기 실패는 DashTemplates 가 아니라 고른 폴더 이야기다.</summary>
        private static string MozaError(UpdateErrorKind kind)
        {
            switch (kind)
            {
                case UpdateErrorKind.Network:
                    return L("dash_err_network");
                case UpdateErrorKind.NotFound:
                    return L("dash_err_notfound");
                case UpdateErrorKind.Integrity:
                    return L("dash_err_integrity");
                default:
                    return L("dash_moza_err_write");
            }
        }

        private static string DashStatusText(DashStatus status, out Brush brush)
        {
            switch (status)
            {
                case DashStatus.Installed:
                    brush = Ok;
                    return L("dash_st_installed");
                case DashStatus.UpdateAvailable:
                    brush = Accent;
                    return L("dash_st_update");
                case DashStatus.Modified:
                    brush = Warn;
                    return L("dash_st_modified");
                case DashStatus.Foreign:
                    brush = Dim;
                    return L("dash_st_foreign");
                default:
                    brush = Dim;
                    return L("dash_st_notinstalled");
            }
        }

        private static string DashError(UpdateErrorKind kind)
        {
            switch (kind)
            {
                case UpdateErrorKind.Network:
                    return L("dash_err_network");
                case UpdateErrorKind.NotFound:
                    return L("dash_err_notfound");
                case UpdateErrorKind.BadManifest:
                case UpdateErrorKind.UnsupportedFormat:
                    return L("dash_err_format");
                case UpdateErrorKind.Integrity:
                    return L("dash_err_integrity");
                case UpdateErrorKind.BadPackage:
                    return L("dash_err_package");
                case UpdateErrorKind.AccessDenied:
                    return L("dash_err_denied");
                default:
                    return L("dash_err_io");
            }
        }

        /// <summary>
        /// 데이터 탭 — 플러그인이 SimHub에 낸 속성 전부와 지금 값. 목록은 플러그인의 ExposedProperties
        /// (SimHub에 낸 것과 같은 목록)라 속성을 더하면 여기에도 저절로 나온다. 설명은 "prop_" 키.
        /// 이름을 누르면 "Nightshift.이름"을 복사한다 — 대시·오버레이에 그대로 붙여 넣게.
        /// </summary>
        private void BuildDataTab(StackPanel root)
        {
            _propValues.Clear();
            root.Children.Add(new TextBlock
            {
                Text = L("data_intro"),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
            });
            _propCopied = new TextBlock
            {
                Foreground = Ok,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, -4, 0, 10),
            };
            root.Children.Add(_propCopied);

            FontFamily mono = NsTheme.Mono;
            Nightshift.PropertyGroup? group = null;
            Grid grid = null;
            foreach (Nightshift.ExposedProperty p in _plugin.ExposedProperties)
            {
                if (grid == null || group != p.Group)
                {
                    group = p.Group;
                    string note;
                    StackPanel box = Section(root, GroupTitle(p.Group, out note));
                    if (note != null)
                        box.Children.Add(new TextBlock
                        {
                            Text = note,
                            Foreground = Dim,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 0, 0, 8),
                        });
                    grid = new Grid();
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    box.Children.Add(grid);
                }

                int row = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                string full = "Nightshift." + p.Name;
                string desc = L("prop_" + p.Name.Replace('.', '_').ToLowerInvariant());

                var name = new TextBlock
                {
                    Text = full,
                    Foreground = Fg,
                    FontFamily = mono,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Margin = new Thickness(0, 3, 10, 3),
                };
                name.MouseLeftButtonUp += (s, e) => CopyPropName(full);
                AutomationProperties.SetName(name, full);
                AutomationProperties.SetHelpText(name, desc);
                Cell(grid, name, row, 0);

                var value = new TextBlock
                {
                    Text = "-",
                    Foreground = Dim,
                    FontFamily = mono,
                    FontWeight = FontWeights.Bold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 10, 3),
                };
                Cell(grid, value, row, 1);
                _propValues.Add(new KeyValuePair<Nightshift.ExposedProperty, TextBlock>(p, value));

                Cell(grid, new TextBlock
                {
                    Text = desc,
                    Foreground = Dim,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 3),
                }, row, 2);
            }
        }

        private static string GroupTitle(Nightshift.PropertyGroup group, out string note)
        {
            switch (group)
            {
                case Nightshift.PropertyGroup.Data:
                    note = L("props_note_data");
                    return L("sec_props_data");
                case Nightshift.PropertyGroup.Overlay:
                    note = L("props_note_overlay");
                    return L("sec_props_overlay");
                case Nightshift.PropertyGroup.Radio:
                    note = L("props_note_radio");
                    return L("sec_props_radio");
                default:
                    note = null;
                    return L("sec_connection");
            }
        }

        private static void Cell(Grid grid, UIElement el, int row, int col)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
            grid.Children.Add(el);
        }

        private void CopyPropName(string full)
        {
            try
            {
                Clipboard.SetText(full);
                SetText(_propCopied, string.Format(L("props_copied"), full), Ok);
            }
            catch (Exception)
            {
                // 다른 프로그램이 클립보드를 잡고 있으면 실패한다 — 이름은 화면에 그대로 있다
                SetText(_propCopied, L("props_copy_failed"), Off);
            }
            SetVisible(_propCopied, true);
        }

        /// <summary>데이터 탭이 보이면 속성 값을 새로 읽는다 (1초 타이머, 탭을 열 때).</summary>
        private void RefreshProps()
        {
            if (_dataTab == null || _tabs == null || !ReferenceEquals(_tabs.SelectedItem, _dataTab))
                return;
            foreach (KeyValuePair<Nightshift.ExposedProperty, TextBlock> pv in _propValues)
            {
                object v;
                try
                {
                    v = pv.Key.Read();
                }
                catch (Exception)
                {
                    SetText(pv.Value, "?", Off);
                    continue;
                }
                // 켜진 신호(True)는 라임 — 대시에서 켜지는 칸이 어느 것인지 한눈에
                SetText(pv.Value, PropText(v), v == null ? Dim : v is bool lit ? (lit ? Accent : Dim) : Fg);
            }
        }

        /// <summary>속성 값을 화면 글자로 — null 은 대시처럼 "-", 숫자는 점 소수(문화권 무관).</summary>
        internal static string PropText(object v)
        {
            if (v == null)
                return "-";
            if (v is bool b)
                return b ? "True" : "False";
            if (v is double d)
                return double.IsNaN(d) || double.IsInfinity(d)
                    ? d.ToString(CultureInfo.InvariantCulture)
                    : d.ToString("0.###", CultureInfo.InvariantCulture);
            if (v is IFormattable f)
                return f.ToString(null, CultureInfo.InvariantCulture);
            string s = v.ToString();
            return s.Length == 0 ? "\"\"" : s;
        }

        /// <summary>팀라디오 탭 — 모듈 스위치, 무전 상태, 무전 설정 전부. 꺼져 있으면 스위치와 안내만.</summary>
        private void BuildRadioTab(StackPanel root)
        {
            // 끄면 엔진·음성 워커를 내린다 — 보이스 워커 정지(최대 10초)를 기다리므로 UI 스레드 밖에서
            StackPanel module = Section(root, L("sec_radio_module"));
            Row(module, L("row_radio_on"), MakeCheck(S.RadioEnabled, v =>
            {
                ShowRadioBody(v);
                // 켜면 음성 팩이 없을 때 받을지 묻는다 — 엔진이 팩 상태를 읽은 뒤 RefreshUpdate에서
                _offerPack = v;
                _offerPackChecked = false;
                InBackground(() => _plugin.SetRadioEnabled(v));
            }), L("hint_radio_on"));

            _radioOffNote = new TextBlock
            {
                Text = L("radio_off_note"),
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            };
            module.Children.Add(_radioOffNote);

            _radioBody = new StackPanel();
            root.Children.Add(_radioBody);
            BuildRadioStatus(_radioBody);
            BuildEngine(_radioBody);
            BuildVoice(_radioBody);
            BuildChatter(_radioBody);
            BuildTraffic(_radioBody);
            BuildReports(_radioBody);
            BuildBehaviour(_radioBody);
            ShowRadioBody(S.RadioEnabled);
        }

        private void ShowRadioBody(bool on)
        {
            SetVisible(_radioBody, on);
            SetVisible(_radioOffNote, !on);
        }

        private void BuildRadioStatus(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_radio_status"));

            _status = new TextBlock();
            _recent = new TextBlock();

            _status.Foreground = Fg;
            _status.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(_status);

            _recent.Foreground = Dim;
            _recent.TextWrapping = TextWrapping.Wrap;
            _recent.Margin = new Thickness(0, 6, 0, 0);
            box.Children.Add(_recent);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            buttons.Children.Add(MakeButton(L("btn_test_speak"), () => _plugin.TestSpeak()));
            box.Children.Add(buttons);

            _testSpeak = new TextBlock();
            _testSpeak.Foreground = Dim;
            _testSpeak.TextWrapping = TextWrapping.Wrap;
            _testSpeak.Margin = new Thickness(0, 4, 0, 0);
            box.Children.Add(_testSpeak);

            var where = new TextBlock
            {
                Text = L("radio_buttons_where"),
                Foreground = Dim,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Row(box, L("row_radio_buttons"), where, L("radio_buttons_hint"));
        }

        private void BuildEngine(StackPanel root)
        {
            // 엔진 설명과 "바꾸면 [엔진 재시작]" 안내는 섹션 제목의 툴팁으로
            StackPanel box = Section(root, L("sec_engine"),
                L("engine_hint") + "\n\n" + L("engine_apply_hint"));

            // 상태 블록 — 엔진·효과본 수·설치된 팩·경고는 늘 보이고, 음성 팩 폴더 경로만
            // 블록의 툴팁(ⓘ)으로. ⓘ는 글 오른쪽 위에 붙인다 (블록이 글 폭만큼만 차지하게 Left)
            _engineState = new TextBlock();
            _engineState.Foreground = Dim;
            _engineState.TextWrapping = TextWrapping.Wrap;
            _engineMark = InfoMark();
            _engineMark.VerticalAlignment = VerticalAlignment.Top;
            _engineMark.Margin = new Thickness(6, 1, 0, 0);
            _engineMark.Visibility = Visibility.Collapsed;   // 경로를 알 때 Refresh가 켠다
            DockPanel.SetDock(_engineMark, Dock.Right);
            _engineInfo = new DockPanel
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = HitArea,   // 글과 ⓘ 사이 여백에서도 툴팁이 닫히지 않게
                Margin = new Thickness(0, 2, 0, 6),
            };
            _engineInfo.Children.Add(_engineMark);
            _engineInfo.Children.Add(_engineState);
            _engineTip = null;   // 새 블록엔 툴팁이 없다 — 다음 Refresh가 다시 단다
            box.Children.Add(_engineInfo);

            // 음성 팩(오디오 캐시) 폴더 — 비우면 자동 탐색, [음성 팩 업데이트]도 같은 폴더에 설치
            Row(box, L("row_cache_dir"), MakeText(S.AudioCacheDir, v =>
            {
                S.AudioCacheDir = v;
            }), L("hint_cache_dir"));

            // 버튼 + 오른쪽에 "설정이 바뀌었습니다" 안내 — 같은 줄이라 높이를 더 쓰지 않는다 (좁으면 안내만 줄바꿈)
            var buttons = new DockPanel
            {
                LastChildFill = true,
                Margin = new Thickness(0, 6, 0, 0),
            };
            // 재시작은 보이스 워커 정지(최대 10초)를 기다린다 — UI 스레드 밖에서
            var restart = (Button)MakeButton(L("btn_engine_restart"),
                () => InBackground(_plugin.RestartEngine));
            restart.VerticalAlignment = VerticalAlignment.Center;
            Tip(restart, L("hint_engine_restart"));
            DockPanel.SetDock(restart, Dock.Left);
            buttons.Children.Add(restart);
            // 엔진이 시작할 때만 읽는 설정을 바꿨으면 눌러야 반영된다 — 사용자가 해야 할 일이라
            // 호버로 숨기지 않고, 아직 반영 안 된 변경이 있을 때만 Refresh가 켠다
            _enginePending = new TextBlock
            {
                Text = L("engine_apply_note"),
                Foreground = Accent,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            buttons.Children.Add(_enginePending);
            box.Children.Add(buttons);
        }

        private void BuildVoice(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_voice"));

            // 무전 목소리 — 무전 언어도 이것으로 정해진다. 목소리마다 음성 팩이 따로 있어
            // 바꾸면 [엔진 재시작] 뒤 그 목소리 팩으로 업데이트를 다시 확인한다
            Row(box, L("row_radio_voice"), MakeCombo(PluginSettings.RadioVoiceChoices, S.RadioVoice, v =>
            {
                S.RadioVoice = v;
                RebuildLater();   // AI 합성 음성 안내 줄을 고른 목소리에 맞게
            }, Choice("voice_")), L("hint_radio_voice"));
            // OpenRAIL-M(Supertonic) — 기계로 만든 음성임을 늘 보이게 밝힌다 (툴팁에 숨기지 않는다)
            if (RadioVoices.Get(S.RadioVoice).Engine == "supertonic3")
            {
                box.Children.Add(new TextBlock
                {
                    Text = L("voice_ai_note"),
                    Foreground = Dim,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4),
                });
            }

            Row(box, L("row_voice_on"), MakeCheck(S.VoiceEnabled, v =>
            {
                S.VoiceEnabled = v;
            }), L("hint_voice_on"));

            Row(box, L("row_chirp"), MakeCheck(S.RadioChirp, v =>
            {
                S.RadioChirp = v;
            }), L("hint_chirp"));
        }

        private void BuildChatter(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_chatter"), L("chatter_hint"));
            Row(box, L("row_preset"), MakeCombo(PluginSettings.ChatterChoices, S.ChatterPreset, v =>
            {
                S.ChatterPreset = v;
            }, Choice("choice_")), L("hint_preset"));
        }

        private void BuildTraffic(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_traffic"));

            Row(box, L("row_alongside"), MakeSlider(3.0, 10.0, 0.2, S.AlongsideMeters, v =>
            {
                S.AlongsideMeters = v;
            }, "{0:0.0} m"), L("hint_alongside"));

            Row(box, L("row_spotter"), MakeSlider(0, 120, 5, S.StartSpotterSeconds, v =>
            {
                S.StartSpotterSeconds = v;
            }, L("fmt_seconds")), L("hint_spotter"));

            Row(box, L("row_invert"), MakeCheck(S.SideInvert, v =>
            {
                S.SideInvert = v;
            }), L("hint_invert"));

            Row(box, L("row_race_only"), MakeCheck(S.TrafficRaceOnly, v =>
            {
                S.TrafficRaceOnly = v;
            }), L("hint_race_only"));

            Row(box, L("row_side_calls"), MakeCheck(S.SpotterCalls, v =>
            {
                S.SpotterCalls = v;
            }), L("hint_side_calls"));
        }

        private void BuildReports(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_reports"), L("reports_hint"));

            Row(box, L("row_laptime"), MakeCheck(S.LapTimeEveryLap, v =>
            {
                S.LapTimeEveryLap = v;
            }), L("hint_laptime"));

            // 기본값 0은 "0랩마다"가 아니라 "끔"으로 보인다 — 0의 뜻을 툴팁에만 두면 화면이
            // 0랩마다 리포트를 약속하는 것처럼 읽힌다
            Row(box, L("row_status_report"), MakeSlider(0, 10, 1, S.StatusEveryLaps, v =>
            {
                S.StatusEveryLaps = (int)Math.Round(v);
            }, L("fmt_every_laps"), L("fmt_off")), L("hint_status_report"));
        }

        private void BuildBehaviour(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_behaviour"));

            Row(box, L("row_realtime"), MakeCheck(S.RequireRealtime, v =>
            {
                S.RequireRealtime = v;
            }), L("hint_realtime"));

            Row(box, L("row_record"), MakeCheck(S.RecordSessions, v =>
            {
                S.RecordSessions = v;
            }), string.Format(L("hint_record"), Nightshift.RecordingDir()));
        }


        private void BuildUpdate(StackPanel root)
        {
            StackPanel box = Section(root, L("sec_update"), L("update_hint"));

            _updVersions = new TextBlock { Foreground = Fg, TextWrapping = TextWrapping.Wrap };
            box.Children.Add(_updVersions);
            _updAudio = new TextBlock
            {
                Foreground = Fg,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            };
            box.Children.Add(_updAudio);
            _updStatus = new TextBlock
            {
                Foreground = Dim,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            box.Children.Add(_updStatus);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 4),
            };
            _btnUpdCheck = (Button)MakeButton(L("btn_upd_check"), () =>
            {
                UpdateController u = _plugin.Updater;
                if (u != null)
                    u.StartCheck();
                RefreshUpdate();
            });
            _btnUpdPlugin = (Button)MakeButton(L("btn_upd_plugin"), ConfirmInstallPlugin, true);
            _btnUpdAudio = (Button)MakeButton(L("btn_upd_audio"), ConfirmInstallAudio, true);
            _btnUpdCancel = (Button)MakeButton(L("btn_upd_cancel"), () =>
            {
                UpdateController u = _plugin.Updater;
                if (u != null)
                    u.Cancel();
            });
            buttons.Children.Add(_btnUpdCheck);
            buttons.Children.Add(_btnUpdPlugin);
            buttons.Children.Add(_btnUpdAudio);
            buttons.Children.Add(_btnUpdCancel);
            buttons.Children.Add(MakeButton(L("btn_upd_releases"),
                () => OpenFile(UpdateService.DefaultReleasesUrl)));
            box.Children.Add(buttons);

            Row(box, L("row_check_updates"), MakeCheck(S.CheckUpdates, v =>
            {
                S.CheckUpdates = v;
            }), L("hint_check_updates"));
        }

        private void ConfirmInstallPlugin()
        {
            UpdateController u = _plugin.Updater;
            UpdateState st = u != null ? u.State : null;
            if (st == null || !st.CanInstallPlugin)
                return;
            string text = string.Format(L("upd_confirm_plugin"),
                Nightshift.Version, st.Check.Latest.Version);
            if (Confirm(text))
                u.StartInstallPlugin();
            RefreshUpdate();
        }

        private void ConfirmInstallAudio()
        {
            ConfirmAudio(L("upd_confirm_audio"), false);
        }

        /// <summary>
        /// 음성 팩을 받을지 묻고 받는다. format: {0} 팩 이름, {1} 크기 문구.
        /// showProgress면 받기 시작할 때 진행률과 [취소]가 있는 업데이트 탭으로 옮긴다.
        /// </summary>
        private void ConfirmAudio(string format, bool showProgress)
        {
            UpdateController u = _plugin.Updater;
            UpdateState st = u != null ? u.State : null;
            if (st == null || !st.CanInstallAudio)
                return;
            // 이전 팩이 설치돼 있으면 변경분 zip 크기 (UpdateService가 그 zip만 받는다)
            long size = st.Check.AudioDownloadSize;
            string text = string.Format(format, st.Check.Latest.AudioPack,
                size > 0 ? string.Format(L("upd_confirm_size"), FormatBytes(size)) : "");
            if (Confirm(text) && u.StartInstallAudio() && showProgress && _tabs != null && _updTab != null)
                _tabs.SelectedItem = _updTab;
            RefreshUpdate();
        }

        /// <summary>
        /// 팀라디오를 켠 뒤 음성 팩이 없으면 받을지 한 번 묻는다. 켜기(백그라운드)가 끝나 엔진이 팩
        /// 상태를 읽을 때까지, 확인 결과가 없으면 확인이 끝날 때까지 기다린다. 받을 팩이 없거나
        /// 확인이 실패하면 묻지 않고 맨 위 빨간 안내와 업데이트 탭에 맡긴다.
        /// </summary>
        private void MaybeOfferPack(UpdateController u, UpdateState st)
        {
            if (!_offerPack)
                return;
            if (u == null || st == null)
            {
                _offerPack = false;
                return;
            }
            if (S == null || !S.RadioEnabled)
                return;   // 아직 켜는 중 (끄면 스위치가 _offerPack을 내린다)
            Nightshift.VoiceInfo info = _plugin.CurrentVoiceInfo();
            if (info == null)
                return;   // 엔진이 아직 뜨지 않았다
            if (info.PackUsable)
            {
                _offerPack = false;
                return;
            }
            if (st.Busy)
                return;   // 확인·설치 중
            if (st.CanInstallAudio)
            {
                _offerPack = false;
                // 타이머 틱 안에서 모달 창을 열지 않게 — 이번 갱신이 끝난 뒤에
                Dispatcher.BeginInvoke(new Action(() => ConfirmAudio(L("radio_pack_confirm"), true)));
                return;
            }
            if (st.Check == null && !_offerPackChecked)
            {
                _offerPackChecked = true;
                u.StartCheck();
                return;
            }
            _offerPack = false;
        }

        private bool Confirm(string text)
        {
            Window owner = Window.GetWindow(this);
            MessageBoxResult r = owner != null
                ? MessageBox.Show(owner, text, L("upd_confirm_title"),
                                  MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(text, L("upd_confirm_title"),
                                  MessageBoxButton.YesNo, MessageBoxImage.Question);
            return r == MessageBoxResult.Yes;
        }

        // -- 상태 갱신 -------------------------------------------------------

        /// <summary>
        /// 엔진 재시작은 보이스 워커 정지(최대 10초)를 기다린다 — UI 스레드에서
        /// 돌리면 SimHub 화면이 언다.
        /// </summary>
        private void InBackground(Action work)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    FileLog.Error("엔진 작업 실패", ex);
                }
                try
                {
                    Dispatcher.BeginInvoke(new Action(Refresh));
                }
                catch (Exception) { }
            });
        }

        /// <summary>
        /// 콤보 이벤트 처리 중에 Content를 갈아끼우면 열려 있던 드랍다운이
        /// 고장난다(선택이 씹히거나 팝업이 남음) — 이벤트가 끝난 뒤로 미룬다.
        /// </summary>
        private void RebuildLater()
        {
            // Background 우선순위는 렌더링이 바쁘면 밀릴 수 있다 — Normal로
            Dispatcher.BeginInvoke(new Action(Build), DispatcherPriority.Normal);
        }

        /// <summary>같은 값 재대입으로 매초 레이아웃이 출렁이지 않게.</summary>
        private static void SetText(TextBlock block, string text, Brush brush)
        {
            if (!string.Equals(block.Text, text, StringComparison.Ordinal))
                block.Text = text;
            if (!ReferenceEquals(block.Foreground, brush))
                block.Foreground = brush;
        }

        private static void SetVisible(UIElement el, bool visible)
        {
            Visibility v = visible ? Visibility.Visible : Visibility.Collapsed;
            if (el.Visibility != v)
                el.Visibility = v;
        }

        private void Refresh()
        {
            try
            {
                RefreshTouch();
                bool connected = _plugin.IsConnected;
                bool iracing = _plugin.TelemetrySourceActive
                               == TeamRadio56.Core.Telemetry.TelemetrySourceKind.IRacing;
                // 게임을 기다리는 것은 잘못이 아니다 — 회색. 연결되면 라임
                SetText(_connection, connected ? (iracing ? L("conn_on_iracing") : L("conn_on")) : L("conn_off"),
                        connected ? Accent : Dim);
                bool sourceWarn;
                string source = SourceLine(out sourceWarn);
                SetText(_status, _plugin.StatusText ?? "", Fg);

                bool voiceWarn;
                string voiceLines = VoiceLines(out voiceWarn);
                string cacheDir = _plugin.BuiltinCacheDir;
                string cache = cacheDir == null
                    ? L("cache_unknown")
                    : string.Format(L("cache_count"), _plugin.BuiltinCacheCount);
                SetText(_engineState, string.Format(L("engine_builtin"),
                        Choice("voice_")(_plugin.EngineVoiceId ?? RadioVoices.DefaultId)) + "\n" + cache + voiceLines,
                    _plugin.BuiltinCacheCount > 0 && !voiceWarn ? Dim : Off);
                // 캐시 폴더 경로는 ⓘ 툴팁으로 — "무전이 안 들린다" 진단의 첫 확인 지점이라
                // 숨기지 않고 블록에 붙여 둔다 (긴 경로가 매초 화면을 차지하지 않게)
                UpdateTip(_engineInfo, _engineMark, ref _engineTip,
                    cacheDir == null ? null : string.Format(L("cache_path_hint"), cacheDir),
                    _engineState);
                // 엔진이 시작할 때 읽은 뒤로 바뀐 설정 → [엔진 재시작] 옆 안내 (음성 출력은 바로 반영돼 제외)
                SetVisible(_enginePending, _plugin.EngineSettingsPending);

                RefreshUpdate();
                RefreshProps();
                RefreshDash();

                RecentCall[] calls = _plugin.RecentCallItems();
                RefreshHome(connected, iracing, source, sourceWarn, calls);
                var lines = new string[calls.Length];
                for (int i = 0; i < calls.Length; i++)
                    lines[i] = calls[i].Line + (calls[i].Dropped ? " " + L("recent_dropped") : "");
                SetText(_recent, calls.Length == 0
                    ? L("no_recent")
                    : L("recent_title") + "\n  " + string.Join("\n  ", lines), Dim);
                SetText(_testSpeak, _plugin.TestSpeakResult ?? "", Dim);
            }
            catch (Exception)
            {
                // 설정 화면 때문에 SimHub이 흔들리지 않게
            }
        }

        /// <summary>상태 탭의 요약 칸 네 개 — 매초. 칸마다 큰 값 하나와 한두 줄, 알릴 것이 있으면 모서리 색.</summary>
        private void RefreshHome(bool connected, bool iracing, string source, bool sourceWarn, RecentCall[] calls)
        {
            if (_tileGame == null)
                return;
            _tileGame.Set(connected ? (iracing ? "iRacing" : "LMU") : L("home_game_off"),
                connected ? Accent : Fg, source, sourceWarn ? Off : Dim, sourceWarn ? Off : null);

            DashController d = _plugin.Dashboards;
            if (d == null)
                _tileDash.Set("-", Dim, L("dash_unavailable"), Off, Off);
            else
            {
                DashState st = d.State;
                string value = string.Format(L("home_dash_installed"), st.Installed);
                int updates = 0;
                foreach (DashStatus status in st.Status.Values)
                    if (status == DashStatus.UpdateAvailable)
                        updates++;
                if (!d.TemplatesDirExists)
                    _tileDash.Set(value, Fg, L("home_dash_no_templates"), Off, Off);
                else if (updates > 0)
                    _tileDash.Set(value, Fg, string.Format(L("home_dash_updates"), updates), Accent, Accent);
                else if (st.Catalog != null)
                    _tileDash.Set(value, Fg, L("home_dash_latest"), Dim, null);
                else if (st.Error != null && st.ErrorSlug == null)
                    _tileDash.Set(value, Fg, L("home_dash_failed"), Off, null);
                else
                    _tileDash.Set(value, Fg, L("home_dash_unchecked"), Dim, null);
            }

            if (!RadioOn)
                _tileRadio.Set(L("home_radio_off"), Dim, L("home_radio_off_sub"), Dim, null);
            else if (PackMissing())
                _tileRadio.Set(L("home_radio_on"), Accent, L("home_radio_pack_missing"), Off, Off);
            else
                _tileRadio.Set(L("home_radio_on"), Accent,
                    calls.Length > 0 ? calls[calls.Length - 1].Line : L("no_recent"), Dim, null);

            UpdateController u = _plugin.Updater;
            UpdateState us = u != null ? u.State : null;
            string ver = Nightshift.Version;
            if (us == null)
                _tileUpdate.Set(ver, Fg, L("upd_unavailable"), Off, null);
            else if (us.ManualRestorePending)
                _tileUpdate.Set(ver, Fg, L("home_upd_rollback"), Off, Off);
            else if (us.RestartPending)
                _tileUpdate.Set(ver, Fg, string.Format(L("home_upd_restart"), us.RestartPendingVersion), Ok, Ok);
            else if (us.Busy)
                _tileUpdate.Set(ver, Fg, L("home_upd_busy"), Dim, null);
            else if (us.Check != null && us.Check.PluginUpdateAvailable)
                _tileUpdate.Set(ver, Fg, string.Format(L("home_upd_new"), us.Check.Latest.Version), Accent, Accent);
            else if (us.Check != null)
                _tileUpdate.Set(ver, Fg, L("home_upd_latest"), Dim, null);
            else
                _tileUpdate.Set(ver, Fg, L("home_upd_unchecked"), Dim, null);
        }

        /// <summary>
        /// 텔레메트리 원천 한두 줄 — LMU 내장 메모리(DLL 불필요) / rF2 DLL / 대기 중 안내.
        /// 어떤 줄을 고를지는 Core(TelemetrySource.StatusLineKeys)가 정한다 (셀프테스트로 검사):
        /// 매핑이 있으면 Enable Plugins 안내(src_waiting)는 내지 않고, 형식 문제로 거부했으면 경고.
        /// </summary>
        private string SourceLine(out bool warn)
        {
            string[] keys = _plugin.TelemetryStatusKeys(out warn);
            var lines = new string[keys.Length];
            for (int i = 0; i < keys.Length; i++)
                lines[i] = L(keys[i]);
            return string.Join("\n", lines);
        }

        /// <summary>
        /// 음성 팩 줄들 ("\n"으로 시작, 없으면 ""). 팩이 없거나 설치가 끊겼거나 팩에 없는
        /// 멘트가 있으면 warn — 상태 블록을 경고색으로.
        /// </summary>
        private string VoiceLines(out bool warn)
        {
            warn = false;
            Nightshift.VoiceInfo info = _plugin.CurrentVoiceInfo();
            if (info == null)
                return "";
            var sb = new System.Text.StringBuilder();
            if (info.Note != null)
            {
                // 팩 없음/설치 미완료 → 무음 세션 ([음성 팩 업데이트] 안내), 일부만 → 경고
                warn = true;
                sb.Append("\n").Append(L("voice_note_" + info.Note.Replace('-', '_')));
            }
            else if (info.InstalledPack != null)
            {
                // 표식 없는 개발 캐시(확인 문장만 있음)는 팩 이름 줄을 생략
                sb.Append("\n").Append(string.Format(L("voice_pack_installed"),
                    PackName(info.InstalledPack)));
            }
            if (info.Dropped > 0)
                sb.Append("\n").Append(string.Format(L("voice_dropped"), info.Dropped));
            if (info.Missing > 0)
            {
                warn = true;
                sb.Append("\n").Append(string.Format(L("voice_pack_missing"), info.Missing));
            }
            return sb.ToString();
        }

        /// <summary>팀라디오가 켜져 있나 — 꺼져 있으면 음성 팩 안내·버튼을 숨긴다.</summary>
        private bool RadioOn
        {
            get { return S == null || S.RadioEnabled; }
        }

        /// <summary>음성 팩이 없어(또는 설치가 끊겨) 이번 세션이 무음인가 — 상단 배너용.</summary>
        private bool PackMissing()
        {
            Nightshift.VoiceInfo info = _plugin.CurrentVoiceInfo();
            return info != null && !info.PackUsable;
        }

        /// <summary>업데이트 작업 스레드의 알림 — 여러 번 와도 UI 갱신은 한 번만 예약.</summary>
        private void OnUpdaterChanged()
        {
            if (System.Threading.Interlocked.Exchange(ref _updRefreshQueued, 1) == 1)
                return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _updRefreshQueued, 0);
                    RefreshUpdate();
                }));
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Exchange(ref _updRefreshQueued, 0);
            }
        }

        private void SubscribeUpdater(bool on)
        {
            UpdateController u = _plugin.Updater;
            if (u == null)
                return;
            u.Changed -= OnUpdaterChanged;      // Loaded가 여러 번 와도 중복 구독 없게
            if (on)
                u.Changed += OnUpdaterChanged;
        }

        private void RefreshUpdate()
        {
            try
            {
                RefreshUpdateCore();
            }
            catch (Exception ex)
            {
                FileLog.Error("업데이트 화면 갱신 실패", ex);
            }
        }

        private void RefreshUpdateCore()
        {
            if (_updStatus == null)
                return;
            UpdateController u = _plugin.Updater;
            UpdateState st = u != null ? u.State : null;
            if (st == null)
            {
                SetText(_updVersions, string.Format(L("upd_versions_unknown"), Nightshift.Version), Fg);
                SetText(_updAudio, "", Dim);
                SetText(_updStatus, L("upd_unavailable"), Off);
                _btnUpdCheck.IsEnabled = _btnUpdPlugin.IsEnabled = _btnUpdAudio.IsEnabled = false;
                _btnUpdCancel.Visibility = Visibility.Collapsed;
                SetVisible(_btnUpdAudio, RadioOn);
                MaybeOfferPack(u, st);
                ShowBanner(PackMissing() ? L("pack_missing_banner") : null, Off);
                return;
            }

            UpdateCheck check = st.Check;
            string cur = Nightshift.Version;
            string versions;
            if (check == null)
                versions = string.Format(L("upd_versions_unknown"), cur);
            else
            {
                versions = string.Format(check.PluginUpdateAvailable
                    ? L("upd_versions_new") : L("upd_versions_same"), cur, check.Latest.Version);
                if (!string.IsNullOrEmpty(check.Latest.Notes))
                    versions += "\n" + string.Format(L("upd_notes"), check.Latest.Notes);
            }
            string last = FormatLastCheck(S != null ? S.LastUpdateCheck : null);
            if (last != null)
                versions += "\n" + string.Format(L("upd_last_check"), last);
            SetText(_updVersions, versions,
                    check != null && check.PluginUpdateAvailable && !st.RestartPending ? Accent : Fg);

            // 팀라디오가 꺼져 있으면 음성 팩은 받을 일이 없다 — 켤 때 묻는다
            bool radioOn = RadioOn;
            string audio;
            if (!radioOn)
                audio = L("upd_audio_radio_off");
            else if (check == null)
                audio = L("upd_audio_unknown");
            else if (!check.Latest.HasAudioPack)
                audio = string.Format(L("upd_audio_none_in_release"), PackName(check.InstalledAudioPack));
            else if (check.AudioUpdateAvailable)
            {
                long size = check.AudioDownloadSize;
                audio = string.Format(L("upd_audio_new"), PackName(check.InstalledAudioPack),
                    check.Latest.AudioPack,
                    size > 0 ? string.Format(L("upd_audio_size"), FormatBytes(size)) : "");
            }
            else
                audio = string.Format(L("upd_audio_same"), check.Latest.AudioPack);
            SetText(_updAudio, audio, !radioOn ? Dim : check != null && check.AudioUpdateAvailable ? Accent : Fg);

            // 상태 줄: 진행 중 > 실패 > 완료 안내
            string status = "";
            Brush brush = Dim;
            if (st.Busy)
            {
                status = ProgressText(st);
                brush = Fg;
            }
            else if (st.ErrorKind.HasValue && st.ErrorKind.Value != UpdateErrorKind.RollbackFailed)
            {
                // 되돌리기 실패는 이 줄 대신 아래 수동 복구 안내(ManualRestorePending)로 — upd_err_RollbackFailed 키는 없다.
                // Core의 상세 문구는 한국어 진단용이라 로그에만 — 화면엔 Loc 문구만
                status = L("upd_failed_" + st.FailedActivity) + L("upd_err_" + st.ErrorKind.Value);
                if (st.ErrorKind.Value != UpdateErrorKind.Cancelled)
                    status += "\n" + L("upd_see_log");
                brush = st.ErrorKind.Value == UpdateErrorKind.Cancelled ? Dim : Off;
            }
            if (!st.Busy)
            {
                var notes = new System.Collections.Generic.List<string>();
                if (st.ManualRestorePending)
                {
                    notes.Add(ManualRestoreText(st, u.PluginDir));
                    brush = Off;
                }
                if (status.Length > 0)
                    notes.Add(status);
                if (st.RestartPending)
                    notes.Add(string.Format(L("upd_restart"), st.RestartPendingVersion));
                if (st.AudioInstalledPack != null)
                    notes.Add(string.Format(L("upd_audio_done"), st.AudioInstalledPack));
                if (status.Length == 0 && notes.Count > 0 && !st.ManualRestorePending)
                    brush = Ok;
                status = string.Join("\n", notes);
            }
            SetText(_updStatus, status, brush);
            _updStatus.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            _btnUpdCheck.IsEnabled = !st.Busy;
            _btnUpdPlugin.IsEnabled = st.CanInstallPlugin;
            _btnUpdAudio.IsEnabled = st.CanInstallAudio;
            SetVisible(_btnUpdAudio, radioOn);
            _btnUpdCancel.Visibility = st.CanCancel ? Visibility.Visible : Visibility.Collapsed;
            MaybeOfferPack(u, st);

            // 상단 배너 — 업데이트 섹션이 화면 맨 아래라 놓치지 않게
            string banner = null;
            Brush bannerBrush = Accent;
            if (st.ManualRestorePending)
            {
                banner = L("upd_banner_rollback");
                bannerBrush = Off;
            }
            else if (st.RestartPending)
            {
                banner = string.Format(L("upd_banner_restart"), st.RestartPendingVersion);
                bannerBrush = Ok;
            }
            else if (Nightshift.LegacyDllsRetired > 0)
            {
                // teamradio56 시절 DLL이 남아 이번 실행엔 옛 플러그인도 떠 있다 — 다시 시작하면 정리된다
                banner = L("legacy_dll_banner");
                bannerBrush = Off;
            }
            else if (st.Activity != UpdateActivity.InstallingAudio && PackMissing())
            {
                // 무음 세션 — 무엇을 눌러야 하는지 맨 위에서 바로 알린다
                banner = L("pack_missing_banner");
                bannerBrush = Off;
            }
            else if (check != null && check.PluginUpdateAvailable)
                banner = string.Format(L("upd_banner_new"), check.Latest.Version);
            else if (radioOn && check != null && check.AudioUpdateAvailable)
                banner = L("upd_banner_audio");
            ShowBanner(banner, bannerBrush);
        }

        /// <summary>맨 위 알림 띠 — 글이 없으면 숨긴다. 띠의 //// 와 잘린 모서리가 알림의 색을 따른다.</summary>
        private void ShowBanner(string text, Brush brush)
        {
            if (_bannerBox == null)
                return;
            SetText(_updBanner, text ?? "", brush);
            if (!ReferenceEquals(_bannerSlashes.Foreground, brush))
                _bannerSlashes.Foreground = brush;
            if (!ReferenceEquals(_bannerBox.CornerFill, brush))
                _bannerBox.CornerFill = brush;
            SetVisible(_bannerBox, !string.IsNullOrEmpty(text));
        }

        private static string ProgressText(UpdateState st)
        {
            UpdateProgress p = st.Progress;
            if (p == null)
                return st.Activity == UpdateActivity.Checking ? L("upd_checking") : L("upd_preparing");
            switch (p.Stage)
            {
                case UpdateStage.Downloading:
                    if (p.Total > 0)
                        return string.Format(L("upd_downloading"), p.Item, p.ItemCount, p.Name,
                            FormatBytes(p.Done), FormatBytes(p.Total),
                            (int)Math.Min(100, p.Done * 100 / p.Total));
                    return string.Format(L("upd_downloading_nototal"), p.Item, p.ItemCount, p.Name,
                        FormatBytes(p.Done));
                case UpdateStage.Verifying:
                    return string.Format(L("upd_verifying"), p.Item, p.ItemCount, p.Name);
                case UpdateStage.Extracting:
                    if (p.Total > 0)
                        return string.Format(L("upd_extracting_files"), p.Item, p.ItemCount, p.Name,
                            p.Done, p.Total);
                    return string.Format(L("upd_extracting"), p.Item, p.ItemCount, p.Name);
                case UpdateStage.Installing:
                    return L("upd_installing");
                default:
                    return L("upd_finishing");
            }
        }

        private static string PackName(string pack)
        {
            if (string.IsNullOrEmpty(pack))
                return L("upd_pack_none");
            if (pack.StartsWith(AudioPack.IncompletePrefix, StringComparison.Ordinal))
                return L("upd_pack_incomplete");
            return pack;
        }

        private static string FormatBytes(long bytes)
        {
            double mb = bytes / (1024.0 * 1024.0);
            return mb >= 10 ? mb.ToString("0") + " MB" : mb.ToString("0.0") + " MB";
        }

        /// <summary>저장된 UTC 왕복 시각 → 로컬 "yyyy-MM-dd HH:mm". 없거나 깨졌으면 null.</summary>
        private static string FormatLastCheck(string stored)
        {
            if (string.IsNullOrEmpty(stored))
                return null;
            DateTime t;
            if (!DateTime.TryParse(stored, System.Globalization.CultureInfo.InvariantCulture,
                                   System.Globalization.DateTimeStyles.RoundtripKind, out t))
                return null;
            return t.ToLocalTime().ToString("yyyy-MM-dd HH:mm",
                                            System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string ManualRestoreText(UpdateState st, string pluginDir)
        {
            var lines = new System.Collections.Generic.List<string>();
            foreach (var r in st.ManualRestore)
                lines.Add("  " + System.IO.Path.GetFileName(r.Key) + " → " + System.IO.Path.GetFileName(r.Value));
            return string.Format(L("upd_rollback_failed"), pluginDir, PluginSwap.BackupRecordName,
                                 string.Join("\n", lines));
        }

        // -- 위젯 헬퍼 -------------------------------------------------------

        /// <summary>
        /// 섹션 — 잘린 모서리 칸 하나. 위에 작은 회색 제목 (+ 설명이 있으면 ⓘ와 툴팁: 섹션 설명 문단은
        /// 제목에 마우스를 올렸을 때만). 돌려주는 패널에 내용을 넣는다.
        /// </summary>
        private StackPanel Section(StackPanel parent, string title, string hint = null)
        {
            // 제목 폭만큼(Left)만, 투명 배경으로 — 글자와 ⓘ 사이 여백에서도 툴팁이 닫히지 않게
            var head = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = HitArea,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var text = new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Dim,
                VerticalAlignment = VerticalAlignment.Center,
            };
            head.Children.Add(text);
            if (!string.IsNullOrEmpty(hint))
                head.Children.Add(InfoMark());
            Tip(head, hint, text);
            var inner = new StackPanel();
            inner.Children.Add(head);
            var panel = new StackPanel();
            inner.Children.Add(panel);
            parent.Children.Add(new CutPanel
            {
                Fill = NsTheme.Panel,
                Cut = 12,
                Padding = new Thickness(16, 12, 18, 14),
                Margin = new Thickness(0, 0, 0, 10),
                Child = inner,
            });
            return panel;
        }

        /// <summary>
        /// 라벨 | 컨트롤 한 줄. hint는 컨트롤 오른쪽 회색 글씨가 아니라 줄 전체(라벨 칸·ⓘ·컨트롤)의
        /// 툴팁이다. 줄은 투명 배경이라 라벨 칸의 빈 곳과 ⓘ·컨트롤 사이 틈도 줄의 툴팁 영역 —
        /// 라벨에서 컨트롤로 옮겨 가도 툴팁이 닫혔다 다시 뜨지 않는다.
        /// </summary>
        private StackPanel Row(StackPanel parent, string label, UIElement control, string hint = null)
        {
            bool hasHint = !string.IsNullOrEmpty(hint);
            // 폭은 내용만큼(Left) — 줄 오른쪽 빈 화면에서까지 툴팁이 뜨지 않게
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = HitArea,
                Margin = new Thickness(0, 3, 0, 3),
            };
            // 라벨 칸은 170px 고정 — ⓘ가 붙어도 컨트롤 열이 줄을 맞춘다 (ⓘ 몫 20px은 라벨 폭에서)
            var cell = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Width = 170,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var text = new TextBlock
            {
                Text = label,
                MaxWidth = hasHint ? 150 : 170,
                Foreground = Fg,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            cell.Children.Add(text);
            if (hasHint)
                cell.Children.Add(InfoMark());
            row.Children.Add(cell);
            row.Children.Add(control);
            // 스크린 리더는 포커스를 받은 컨트롤의 이름(라벨)과 HelpText(설명)를 읽는다 —
            // 슬라이더 줄은 컨트롤이 패널이라 그 안의 Slider에
            UIElement focus = FocusTarget(control);
            if (focus != null)
                AutomationProperties.SetLabeledBy(focus, text);
            Tip(row, hint, focus ?? text);
            // 콤보 줄 — 드랍다운이 열려 있는 동안은 줄 툴팁이 선택지 위를 덮지 않게 끈다
            var combo = focus as ComboBox;
            if (combo != null && hasHint)
                MuteTipWhileOpen(combo, row);
            parent.Children.Add(row);
            return row;   // 호출부가 Visibility를 토글할 수 있게
        }

        /// <summary>
        /// 드랍다운이 열려 있는 동안 owner(콤보를 품은 줄)의 툴팁을 끈다. 항목은 Popup 안에 있지만
        /// WPF의 툴팁 찾기는 항목 → Popup → 콤보 → 줄로 올라온다 — 열린 목록 위에서 다른 툴팁(바로 위
        /// 섹션 제목 등)을 거쳐 오거나 키보드로 목록을 열면, 줄 툴팁이 항목 위에 떠 선택지 이름을 가린다
        /// (선택지는 늘 보여야 한다). 끄는 순간 이미 떠 있던 줄 툴팁도 닫는다. 닫히면 다시 켠다.
        /// </summary>
        private static void MuteTipWhileOpen(ComboBox combo, FrameworkElement owner)
        {
            combo.DropDownOpened += (s, e) =>
            {
                ToolTipService.SetIsEnabled(owner, false);
                var tip = owner.ToolTip as ToolTip;
                if (tip != null && tip.IsOpen)
                    tip.IsOpen = false;
            };
            combo.DropDownClosed += (s, e) => owner.ClearValue(ToolTipService.IsEnabledProperty);
        }

        /// <summary>컨트롤이면 그 자신, 패널이면 그 안의 첫 컨트롤 (슬라이더 줄의 Slider). 없으면 null.</summary>
        private static UIElement FocusTarget(UIElement el)
        {
            if (el is Control)
                return el;
            var panel = el as Panel;
            if (panel == null)
                return null;
            foreach (UIElement child in panel.Children)
            {
                UIElement found = FocusTarget(child);
                if (found != null)
                    return found;
            }
            return null;
        }

        /// <summary>
        /// 호버 설명(툴팁)을 단다. 빈 글이면 툴팁을 지운다.
        /// 글자색·배경은 SimHub 테마의 ToolTip 스타일에 맡긴다 — 여기서 Fg(Gainsboro)를 박으면
        /// 밝은 툴팁 위에서 글씨가 안 보인다. 긴 설명은 TipMaxWidth에서 줄바꿈.
        /// 같은 글을 스크린 리더용 HelpText로 reader(없으면 el)에 — 패널은 AutomationPeer가 없어
        /// 거기 단 HelpText는 아무도 읽지 못하므로, 툴팁을 패널에 달 때는 컨트롤·TextBlock을 넘긴다.
        /// ToolTip 객체를 직접 달아 둔다 — 글이 바뀌면 그 안의 TextBlock만 고쳐 떠 있는 툴팁도 새 글을
        /// 보이고, 콤보 줄(MuteTipWhileOpen)은 떠 있는 툴팁을 닫을 수 있다.
        /// </summary>
        private static void Tip(FrameworkElement el, string text, UIElement reader = null)
        {
            if (el == null)
                return;
            UIElement help = reader ?? el;
            if (string.IsNullOrEmpty(text))
            {
                el.ClearValue(FrameworkElement.ToolTipProperty);
                help.ClearValue(AutomationProperties.HelpTextProperty);
                return;
            }
            var tip = el.ToolTip as ToolTip;
            var content = tip != null ? tip.Content as TextBlock : null;
            if (content == null)
            {
                content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = TipMaxWidth,
                };
                el.ToolTip = new ToolTip { Content = content };
            }
            content.Text = text;
            ToolTipService.SetShowDuration(el, TipShowMs);
            ToolTipService.SetInitialShowDelay(el, TipDelayMs);
            ToolTipService.SetShowOnDisabled(el, true);
            AutomationProperties.SetHelpText(help, text);
        }

        /// <summary>
        /// 매초 갱신되는 블록의 툴팁 — 글이 바뀔 때만 Tip을 부른다 (매초 새 툴팁을 만들면
        /// 열려 있던 툴팁이 깜빡인다). 빈 글이면 툴팁과 ⓘ를 함께 숨긴다. reader는 Tip과 같다.
        /// </summary>
        private static void UpdateTip(FrameworkElement owner, FrameworkElement mark,
                                      ref string current, string text, UIElement reader)
        {
            if (string.IsNullOrEmpty(text))
                text = null;
            if (string.Equals(current, text, StringComparison.Ordinal))
                return;
            current = text;
            Tip(owner, text, reader);
            mark.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 설명이 있다는 표시 (ⓘ). 글꼴과 무관하게 그린다 — ⓘ 글리프가 없는 글꼴도 있고,
        /// "i" 글자는 줄 높이가 14px 원 안쪽보다 커서 잘릴 수 있다. 원은 Border, i는 점 + 막대.
        /// 툴팁은 따로 달지 않는다 — 부모(줄·제목·블록)의 툴팁을 물려받는다.
        /// </summary>
        private static Border InfoMark()
        {
            var glyph = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            glyph.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 2,
                Height = 2,
                Fill = Dim,
                Margin = new Thickness(0, 0, 0, 1),
            });
            glyph.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 2,
                Height = 5,
                Fill = Dim,
            });
            return new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(7),
                BorderBrush = Dim,
                BorderThickness = new Thickness(1),
                Background = Brushes.Transparent,   // 원 안쪽도 마우스가 걸리게
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = true,           // 2px 점·막대가 흐려지지 않게 픽셀에 맞춘다
                Cursor = System.Windows.Input.Cursors.Help,
                Child = glyph,
            };
        }

        private UIElement MakeCheck(bool value, Action<bool> setter)
        {
            // 스위치 모양 (Theme) — 켜면 손잡이가 오른쪽으로, 라임
            var box = new CheckBox
            {
                IsChecked = value,
                Style = NsTheme.Toggle,
                VerticalAlignment = VerticalAlignment.Center,
            };
            box.Click += (s, e) =>
            {
                setter(box.IsChecked == true);
                Save();
            };
            return box;
        }

        /// <summary>
        /// 슬라이더 + 오른쪽 값 글. zero가 있으면 값이 0일 때 숫자 대신 그 글을 보인다
        /// ("0랩마다" 대신 "끔") — 0이 꺼짐을 뜻하는 설정은 화면만 봐도 꺼져 있다고 읽혀야 한다.
        /// </summary>
        private UIElement MakeSlider(double min, double max, double step, double value,
                                     Action<double> setter, string format, string zero = null)
        {
            // 눈금에 붙는 슬라이더라 0 근처(눈금 반 칸 안)면 0이다
            Func<double, string> show = v => zero != null && Math.Abs(v) < step / 2
                ? zero
                : string.Format(format, v);
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = Math.Max(min, Math.Min(max, value)),
                Width = 170,
                TickFrequency = step,
                IsSnapToTickEnabled = true,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var label = new TextBlock
            {
                Text = show(slider.Value),
                Width = 90,
                Foreground = Fg,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            slider.ValueChanged += (s, e) =>
            {
                label.Text = show(slider.Value);
                setter(slider.Value);
                Save();
            };
            panel.Children.Add(slider);
            panel.Children.Add(label);
            return panel;
        }

        private UIElement MakeCombo(string[] items, string selected, Action<string> setter,
                                    Func<string, string> display = null)
        {
            // display: 저장값(items)은 그대로 두고 화면에만 설명 붙은 이름을 보여준다
            var combo = new ComboBox
            {
                Width = display == null ? 240 : 320,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var values = new System.Collections.Generic.List<string>(items);
            int index = -1;
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], selected, StringComparison.OrdinalIgnoreCase))
                    index = i;
            }
            if (index < 0 && !string.IsNullOrEmpty(selected))
            {
                values.Add(selected);          // 목록에 없는 값도 유지
                index = values.Count - 1;
            }
            foreach (string v in values)
                combo.Items.Add(display != null ? display(v) : v);
            combo.SelectedIndex = index;
            combo.SelectionChanged += (s, e) =>
            {
                int i = combo.SelectedIndex;
                if (i >= 0 && i < values.Count)
                {
                    setter(values[i]);
                    Save();
                }
            };
            return combo;
        }

        private UIElement MakeText(string value, Action<string> setter)
        {
            var box = new TextBox
            {
                Text = value ?? "",
                Width = 240,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // 타이핑마다 저장하지 않고 포커스가 빠질 때만
            box.LostFocus += (s, e) =>
            {
                setter(box.Text);
                Save();
            };
            return box;
        }

        /// <summary>버튼 — primary 는 그 칸의 주 동작(설치·업데이트, 라임), 나머지는 회색 테두리 (Theme).</summary>
        private UIElement MakeButton(string text, Action onClick, bool primary = false)
        {
            var button = new Button
            {
                Content = text,
                Style = primary ? NsTheme.PrimaryButton : NsTheme.SecondaryButton,
                MinWidth = 96,
                Margin = new Thickness(0, 0, 8, 0),
            };
            button.Click += (s, e) =>
            {
                try
                {
                    onClick();
                }
                catch (Exception ex)
                {
                    FileLog.Error("설정 화면 버튼 처리 실패", ex);
                }
            };
            return button;
        }

        private static void OpenFile(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(path);
            }
            catch (Exception ex)
            {
                FileLog.Error("파일 열기 실패: " + path, ex);
            }
        }
    }
}
