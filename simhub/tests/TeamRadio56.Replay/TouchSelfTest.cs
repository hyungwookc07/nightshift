using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TeamRadio56.Core.Touchpad;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// --touch-selftest: 터치패드 명령 해석(이동·버튼·휠·키 조합), 사설망 판정, 그리고 루프백으로 띄운
    /// 실제 서버에 페이지 요청과 WebSocket(마스크 프레임) 으로 명령을 보내 기록된 입력과 상태 푸시를 본다.
    /// --touch-serve [포트]: 서버만 띄워 두고 받은 입력을 콘솔에 찍는다 (브라우저로 페이지 시험용).
    /// </summary>
    internal static class TouchSelfTest
    {
        private sealed class Recorder : ITouchInput
        {
            public readonly List<string> Log = new List<string>();
            private readonly bool _echo;
            public Recorder(bool echo = false) { _echo = echo; }
            private void Add(string s) { lock (Log) Log.Add(s); if (_echo) Console.WriteLine(s); }
            public void Move(int dx, int dy) { Add("move " + dx + " " + dy); }
            public void Button(char b, bool down) { Add("btn " + b + (down ? " down" : " up")); }
            public void Wheel(int v, int h) { Add("wheel " + v + " " + h); }
            public void Key(KeyStroke[] keys, bool down)
            {
                Add("key " + (down ? "down " : "up ") + string.Join(",", Array.ConvertAll(keys, k => k.ToString())));
            }
            public string Joined() { lock (Log) return string.Join(" | ", Log); }
        }

        private sealed class FakeVolume : ITouchVolume
        {
            public readonly Dictionary<string, int> Vol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "master", 50 }, { "Discord", 80 } };
            public bool Set(string t, int pct) { lock (Vol) { if (!Vol.ContainsKey(t)) return false; Vol[t] = pct; return true; } }
            public int Get(string t) { lock (Vol) return Vol.TryGetValue(t, out int v) ? v : -1; }
        }

        public static int Serve(int port)
        {
            var server = new TouchServer(new Recorder(true));
            server.Volume = new FakeVolume();
            server.DashList = () => new[] { "Nightshift_Console", "Nightshift_Console_820x640", "Nightshift_Matrix_iPhone", "Nightshift_Pitwall", "Nightshift_iPad", "Nightshift_iPad_1194x834" };
            server.DashSize = n => n == "Nightshift_Console" ? "600x800" : n == "Nightshift_Console_820x640" ? "820x640" : n == "Nightshift_Matrix_iPhone" ? "812x375" : n == "Nightshift_iPad" ? "1024x748" : "1194x834";
            server.DashProxyPort = 8888;   // 시험용 가짜 대시(예: python -m http.server 8888)
            if (!server.Start(port))
            {
                Console.Error.WriteLine("서버 시작 실패: " + server.Error);
                return 1;
            }
            Console.WriteLine("http://127.0.0.1:" + port + "/  (stdin: race / pad / quit)  PIN " + server.Pairing.Pin);
            server.SetState(true, false);
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                line = line.Trim();
                if (line == "race") server.SetState(true, true);
                else if (line == "pad") server.SetState(true, false);
                else if (line.StartsWith("lamps")) server.SetState(true, false, line.Substring(5).Trim());
                else if (line.StartsWith("band "))
                {
                    // band rpm [flag] — 렌더 시험용
                    string[] w = line.Split(' ');
                    var b = new TouchBand { Rpm = int.Parse(w[1]), Delta = -0.4, Fuel = 60, FuelLaps = 8, Throttle = 70, Brake = 0 };
                    b.Shift = b.Rpm >= 97;
                    if (w.Length > 2) b.Flag = w[2];
                    server.SetBand(b);
                }
                else if (line == "quit") break;
            }
            // stdin 이 닫혀도(백그라운드 실행) 계속 돈다
            if (line == null)
                Thread.Sleep(Timeout.Infinite);
            server.Stop();
            return 0;
        }

        public static int Run()
        {
            var failures = new List<string>();
            int pass = 0;
            Action<bool, string> check = (cond, what) => { if (cond) pass++; else failures.Add(what); };

            // -- 명령 해석
            var r = new Recorder();
            int n = TouchCommands.Apply("m 5 -3\nc l\nb r d\nb r u\nw -120 40\nk d Ctrl+Shift+F1\nk u Esc\np\nzz\nm x y\nm 0 0\nm 99999 0", r);
            check(n == 8, "명령 수 8 (받은 " + n + ")");
            check(r.Joined() == "move 5 -3 | btn l down | btn l up | btn r down | btn r up | wheel -120 40 | "
                              + "key down 11,10,70 | key up 1B | move 2000 0",
                  "명령 해석: " + r.Joined());

            KeyStroke[] k = KeyNames.Parse("Alt+Tab");
            check(k != null && k.Length == 2 && k[0].Vk == 0x12 && k[1].Vk == 0x09, "Alt+Tab");
            k = KeyNames.Parse("ctrl + num+");
            check(k != null && k.Length == 2 && k[1].Vk == 0x6B, "Ctrl+Num+");
            k = KeyNames.Parse("Up");
            check(k != null && k[0].Extended && k[0].Vk == 0x26, "Up 은 확장 키");
            k = KeyNames.Parse("a");
            check(k != null && k[0].Vk == 'A', "글자 키");
            check(KeyNames.Parse("F25") == null && KeyNames.Parse("Ctrl+") == null && KeyNames.Parse("") == null,
                  "모르는 키는 null");

            // -- 사설망
            check(TouchServer.IsPrivate(IPAddress.Parse("192.168.0.10")), "192.168 사설");
            check(TouchServer.IsPrivate(IPAddress.Parse("10.1.2.3")), "10/8 사설");
            check(TouchServer.IsPrivate(IPAddress.Parse("172.20.0.1")), "172.16/12 사설");
            check(TouchServer.IsPrivate(IPAddress.Loopback), "루프백");
            check(!TouchServer.IsPrivate(IPAddress.Parse("8.8.8.8")), "공인 주소 거부");
            check(!TouchServer.IsPrivate(IPAddress.Parse("172.32.0.1")), "172.32 는 공인");

            // -- 페이지 리소스
            byte[] page = TouchServer.LoadPage();
            check(page != null && Encoding.UTF8.GetString(page).Contains("ws://\" + location.host + \"/__ns/ws"),
                  "임베디드 touchpad.html");
            check(page != null && Encoding.UTF8.GetString(page).Contains("\"|nocontrols\""), "SimHub 대시는 #이름|nocontrols 로 (위 메뉴 끔)");

            // -- 실제 서버 (루프백)
            var rec = new Recorder();
            var server = new TouchServer(rec);
            int port = FreePort();
            check(server.Start(port), "서버 시작: " + server.Error);
            try
            {
                string html = HttpGet(port, "/");
                check(TouchServer.PageTag.Length == 12 && html.Contains("var PAGE_TAG = \"" + TouchServer.PageTag + "\"")
                      && !html.Contains(TouchServer.PageTagSlot), "페이지에 판 표를 넣어 냄 (업데이트 뒤 옛 페이지 새로 고침)");
                check(html.StartsWith("HTTP/1.1 200") && html.Contains("Nightshift"), "GET / 페이지");
                check(HttpGet(port, "/nope").StartsWith("HTTP/1.1 404"), "없는 경로 404");

                server.SetState(true, false);
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 3000;
                    byte[] req = Encoding.ASCII.GetBytes(
                        "GET /__ns/ws HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    string head = ReadHead(s);
                    check(head.Contains("101") && head.Contains("s3pPLMBiTxaQ9kYGzzhZRbK+xOo="), "WebSocket 핸드셰이크: " + head);
                    check(ReadText(s) == "{\"cfg\":null}", "연결하자마자 설정(아직 없음)");
                    check(ReadText(s) == "{\"dashes\":[],\"sizes\":{},\"proxy\":false,\"page\":\"" + TouchServer.PageTag + "\"}", "연결하자마자 대시 목록(없음)");
                    check(ReadText(s) == "{\"connected\":true,\"race\":false,\"lamps\":\"\"}", "연결하자마자 상태");
                    server.SetState(true, true);
                    check(ReadText(s) == "{\"connected\":true,\"race\":true,\"lamps\":\"\"}", "상태가 바뀌면 푸시");
                    server.SetState(true, true, "tc,ign\"} 1");
                    check(ReadText(s) == "{\"connected\":true,\"race\":true,\"lamps\":\"tc,ign\"}", "불빛 푸시(이름 말고는 걸러냄)");
                    server.SetBand(new TouchBand { Rpm = 64, Delta = -0.437, Fuel = 51, FuelLaps = 7.26, Throttle = 85, Brake = 0, Tc = true, Flag = "Yellow\"<" });
                    check(ReadText(s) == "{\"band\":{\"rpm\":64,\"shift\":false,\"delta\":-0.45,\"fuel\":51,\"laps\":7.3,\"thr\":85,\"brk\":0,\"tc\":true,\"abs\":false,\"flag\":\"\"}}", "상태 띠 푸시(깃발 이름 말고는 버림)");
                    server.SetBand(new TouchBand { Rpm = 64, Delta = -0.437, Fuel = 51, FuelLaps = 7.26, Throttle = 85, Brake = 0, Tc = true, Flag = "Yellow\"<" });
                    check(TouchBand.Percent(7000, 8000) == 88 && TouchBand.Percent(33, 100, 5) == 35 && TouchBand.Percent(1, 0) == -1, "띠 % 계산");
                    SendMasked(s, "m 3 4\nk d Alt+Tab\nk u Alt+Tab");
                    SendMasked(s, "b l d");
                    WaitFor(() => rec.Log.Count >= 4);
                    check(server.ClientCount == 1, "연결 수 1");
                }
                // 끊기면 눌린 버튼을 뗀다
                WaitFor(() => rec.Log.Count >= 7);
                check(rec.Joined() == "move 3 4 | key down 12,09 | key up 12,09 | btn l down | btn l up | btn r up | btn m up",
                      "WebSocket 명령: " + rec.Joined());
                WaitFor(() => server.ClientCount == 0);
                check(server.ClientCount == 0, "끊긴 뒤 연결 수 0");

                // 페이지 설정: 저장(이벤트) + 다음 연결에 그대로
                string saved = null;
                server.ConfigChanged += j => saved = j;
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 3000;
                    byte[] req = Encoding.ASCII.GetBytes(
                        "GET /__ns/ws HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    ReadHead(s); ReadText(s); ReadText(s); ReadText(s);
                    SendMasked(s, "cfg {\"box\":40}");
                    SendMasked(s, "cfg [1]");
                    WaitFor(() => saved != null);
                }
                check(saved == "{\"box\":40}" && server.Config == "{\"box\":40}", "설정 저장: " + saved);
                server.DashList = () => new[] { "Nightshift_Console", "My \"dash\"" };
                server.DashSize = n => n == "Nightshift_Console" ? "600x800" : "bad";
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 3000;
                    byte[] req = Encoding.ASCII.GetBytes(
                        "GET /__ns/ws HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    ReadHead(s);
                    check(ReadText(s) == "{\"cfg\":{\"box\":40}}", "다음 연결이 저장된 설정을 받음");
                    string dl = ReadText(s);
                    check(dl == "{\"dashes\":[\"Nightshift_Console\",\"My \\\"dash\\\"\"],\"sizes\":{\"Nightshift_Console\":\"600x800\"},\"proxy\":false,\"page\":\"" + TouchServer.PageTag + "\"}", "대시 목록(따옴표 이스케이프): " + dl);
                    ReadText(s);   // 상태
                    var fv = new FakeVolume();
                    server.Volume = fv;
                    SendMasked(s, "v master 140");
                    SendMasked(s, "v Discord 25");
                    SendMasked(s, "v ../x 10");
                    SendMasked(s, "vq master discord Spotify bad/name master");
                    string vq = ReadText(s);
                    if (vq.StartsWith("{\"band\"", StringComparison.Ordinal))
                        vq = ReadText(s);   // 새 연결은 마지막 띠 값을 먼저 받는다
                    check(vq == "{\"vol\":{\"master\":100,\"discord\":25,\"Spotify\":-1}}", "볼륨 정하기·묻기: " + vq);
                }
                check(!TouchServer.IsConfigJson("[1]") && !TouchServer.IsConfigJson(null), "객체 아닌 설정 거부");

                // -- 기기 등록: 다른 기기는 번호 없이 아무것도 못 보냄, PC(localhost)는 번호 없이
                check(TouchServer.OriginAllowed(null, "x") && TouchServer.OriginAllowed("http://192.168.0.5:8890", "192.168.0.5:8890")
                      && TouchServer.OriginAllowed("http://localhost:8890", "localhost:8890")
                      && !TouchServer.OriginAllowed("https://evil.example", "localhost:8890")
                      && !TouchServer.OriginAllowed("http://evil.example:8890", "evil.example:8890"), "Origin 확인(다른 사이트·DNS 리바인딩 거절)");
                check(TouchServer.IsLocalHost("localhost:8890") && TouchServer.IsLocalHost("127.0.0.1:1") && TouchServer.IsLocalHost("[::1]:8890")
                      && !TouchServer.IsLocalHost("192.168.0.5:8890") && !TouchServer.IsLocalHost("x"), "localhost 판정");
                check(TouchServer.QueryValue("/ws?a=1&t=ab%20c", "t") == "ab c" && TouchServer.QueryValue("/ws", "t") == null, "주소 값 읽기");
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 3000;
                    byte[] req = Encoding.ASCII.GetBytes("GET /__ns/ws HTTP/1.1\r\nHost: localhost:" + port + "\r\nOrigin: https://evil.example\r\n"
                        + "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    check(ReadHead(s).StartsWith("HTTP/1.1 403"), "다른 사이트 페이지의 연결 403");
                }
                string devices = null;
                server.Pairing.DevicesChanged += d => devices = d;
                string pin = server.Pairing.Pin;
                check(pin.Length == 4 && pin.All(char.IsDigit), "번호 네 자리: " + pin);
                rec.Log.Clear();
                string token;
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = WsOpen(tcp, "192.168.0.5:" + port, "/__ns/ws");
                    check(ReadText(s) == "{\"pair\":\"need\"}", "다른 기기는 등록부터");
                    SendMasked(s, "m 3 4\ncfg {\"box\":1}");
                    string wrong = pin == "0000" ? "1111" : "0000";
                    SendMasked(s, "pair " + wrong);
                    check(ReadText(s) == "{\"pair\":\"bad\",\"left\":4}", "틀린 번호");
                    check(rec.Log.Count == 0 && server.Config == "{\"box\":40}" && server.ClientCount == 0, "등록 전 명령·설정 무시, 상태도 안 보냄");
                    SendMasked(s, "pair " + pin);
                    string tk = ReadText(s);
                    check(tk.StartsWith("{\"token\":\"") && tk.Length == 44, "맞으면 토큰: " + tk);
                    token = tk.Substring(10, 32);
                    check(ReadText(s).StartsWith("{\"cfg\":"), "등록 뒤 설정을 받음");
                    WaitFor(() => devices != null);
                    check(devices == token && server.Pairing.IsPaired(token), "등록 기기 저장");
                }
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = WsOpen(tcp, "192.168.0.5:" + port, "/__ns/ws?t=" + token);
                    check(ReadText(s).StartsWith("{\"cfg\":"), "등록 기기는 바로 붙음");
                    SendMasked(s, "m 1 2");
                    WaitFor(() => rec.Joined().Contains("move 1 2"));
                    check(rec.Joined().Contains("move 1 2") && !rec.Joined().Contains("move 3 4"), "등록 기기 명령(등록 전 것은 없음): " + rec.Joined());
                }
                // 잠금: 주소마다 5번 틀리면 5분
                var pg = new TouchPairing();
                DateTime clock = new DateTime(2026, 1, 1);
                pg.Now = () => clock;
                string bad = pg.Pin == "0000" ? "1111" : "0000", tok2;
                int left = 0;
                TouchPairing.Result last = TouchPairing.Result.Ok;
                for (int f = 0; f < 5; f++)
                    last = pg.TryPair("a", bad, out tok2, out left);
                check(last == TouchPairing.Result.Locked && pg.TryPair("a", pg.Pin, out tok2, out left) == TouchPairing.Result.Locked,
                      "5번 틀리면 맞는 번호도 막힘");
                check(pg.TryPair("b", pg.Pin, out tok2, out left) == TouchPairing.Result.Ok, "다른 주소는 그대로");
                clock = clock.AddMinutes(6);
                check(pg.TryPair("a", pg.Pin, out tok2, out left) == TouchPairing.Result.Ok, "5분 뒤 풀림");
                string oldPin = pg.Pin;
                for (int f = 0; f < 20; f++)
                {
                    clock = clock.AddMinutes(6);
                    pg.TryPair("c" + f, oldPin == "0000" ? "1111" : "0000", out tok2, out left);
                }
                check(pg.TryPair("z", oldPin, out tok2, out left) != TouchPairing.Result.Ok || pg.Pin != oldPin, "모두 합쳐 20번 틀리면 번호 바뀜");
                pg.Devices = "zz," + new string('a', 32) + "," + new string('a', 32);
                check(pg.DeviceCount == 1, "저장된 기기 읽기(잘못된 것·중복 버림)");
                pg.Forget();
                check(pg.DeviceCount == 0, "등록 기기 지우기");


                // -- 대시 중계: 자기 경로 말고는 SimHub 웹(가짜)으로 넘긴다
                check(TouchServer.IsOwnPath("/") && TouchServer.IsOwnPath("/?setup") && TouchServer.IsOwnPath("/__ns/ws") && TouchServer.IsOwnPath("/__ns/ws?t=1")
                      && !TouchServer.IsOwnPath("/ws") && !TouchServer.IsOwnPath("/ws?x=1") && !TouchServer.IsOwnPath("/Dash?v=1") && !TouchServer.IsOwnPath("/signalr/x"), "중계 대상 경로 (SimHub 의 /ws 도 중계)");
                string ph = TouchServer.ProxyHead("GET /Dash HTTP/1.1\r\nHost: x\r\nConnection: keep-alive\r\nKeep-Alive: 5\r\n\r\n", false);
                check(ph == "GET /Dash HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", "보통 요청은 Connection: close");
                string pu = TouchServer.ProxyHead("GET /h HTTP/1.1\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n", true);
                check(pu.Contains("Connection: Upgrade") && pu.Contains("Upgrade: websocket"), "업그레이드는 그대로");
                string hp = TouchServer.ProxyHead("GET /Dash HTTP/1.1\r\nHost: 192.168.0.5:8890\r\nOrigin: http://192.168.0.5:8890\r\nReferer: http://192.168.0.5:8890/?setup\r\n\r\n", false, 8890, 8888);
                check(hp.Contains("Host: 192.168.0.5:8888\r\n") && hp.Contains("Origin: http://192.168.0.5:8888\r\n") && hp.Contains("Referer: http://192.168.0.5:8888/?setup"),
                      "Host·Origin·Referer 포트를 SimHub 쪽으로: " + hp.Replace("\r\n", " | "));
                var fake = new TcpListener(IPAddress.Loopback, 0);
                fake.Start();
                int fport = ((IPEndPoint)fake.LocalEndpoint).Port;
                string seen = null;
                var ft = new System.Threading.Thread(() =>
                {
                    try
                    {
                        for (int k = 0; k < 3; k++)
                        {
                            using (TcpClient c = fake.AcceptTcpClient())
                            {
                                NetworkStream fs = c.GetStream();
                                var sb = new StringBuilder();
                                var one = new byte[1];
                                while (!sb.ToString().EndsWith("\r\n\r\n") && fs.Read(one, 0, 1) > 0) sb.Append((char)one[0]);
                                string rq = sb.ToString();
                                if (rq.Contains("Upgrade: websocket"))
                                {
                                    byte[] a = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
                                    fs.Write(a, 0, a.Length);
                                    var b2 = new byte[4];
                                    int got = 0;
                                    while (got < 4) { int r2 = fs.Read(b2, got, 4 - got); if (r2 <= 0) break; got += r2; }
                                    fs.Write(b2, 0, got);   // 메아리
                                    System.Threading.Thread.Sleep(100);
                                }
                                else if (rq.StartsWith("GET /chunk"))
                                {
                                    byte[] a = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: keep-alive\r\n\r\n3\r\nABC\r\n2\r\nDE\r\n0\r\n\r\n");
                                    fs.Write(a, 0, a.Length);
                                    System.Threading.Thread.Sleep(3000);   // 끝 조각 뒤 안 닫아도 중계는 끊어야 함
                                }
                                else
                                {
                                    seen = rq;
                                    byte[] a = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: keep-alive\r\n\r\nDASH");
                                    fs.Write(a, 0, a.Length);
                                    System.Threading.Thread.Sleep(3000);   // 안 닫아도 중계는 길이만큼 넘기고 끊어야 함
                                }
                            }
                        }
                    }
                    catch (Exception) { }
                }) { IsBackground = true };
                ft.Start();
                server.DashProxyPort = fport;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string pr = HttpGet(port, "/Dash?v=1");
                check(pr.StartsWith("HTTP/1.1 200") && pr.EndsWith("DASH") && pr.Contains("Connection: close") && sw.ElapsedMilliseconds < 2500,
                      "GET /Dash 중계(답 Connection: close, 길이만큼 넘기고 끊음): " + pr.Replace("\r\n", " | ") + " " + sw.ElapsedMilliseconds + "ms");
                check(seen != null && seen.StartsWith("GET /Dash?v=1 HTTP/1.1") && seen.Contains("Connection: close"), "SimHub 쪽이 받은 요청");
                check(HttpGet(port, "/").Contains("Nightshift"), "중계 켜도 / 는 이 페이지");
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 3000;
                    byte[] req = Encoding.ASCII.GetBytes("GET /ws?v=1 HTTP/1.1\r\nHost: x\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
                    s.Write(req, 0, req.Length);
                    string h101 = ReadHead(s);
                    s.Write(new byte[] { 1, 2, 3, 4 }, 0, 4);
                    var e = new byte[4];
                    int got = 0;
                    while (got < 4) { int r2 = s.Read(e, got, 4 - got); if (r2 <= 0) break; got += r2; }
                    check(h101.StartsWith("HTTP/1.1 101") && got == 4 && e[3] == 4, "SimHub 의 /ws 업그레이드는 중계(양쪽 이음)");
                }
                sw.Restart();
                string ck = HttpGet(port, "/chunk");
                check(ck.EndsWith("3\r\nABC\r\n2\r\nDE\r\n0\r\n\r\n") && sw.ElapsedMilliseconds < 2500,
                      "chunked 답은 끝 조각까지 넘기고 끊음 (" + sw.ElapsedMilliseconds + "ms)");
                fake.Stop();
                server.DashProxyPort = FreePort();   // 아무도 안 듣는 포트 → 502
                check(HttpGet(port, "/Dash").StartsWith("HTTP/1.1 502"), "SimHub 웹이 없으면 502");
                server.DashProxyPort = 0;
                check(HttpGet(port, "/nope").StartsWith("HTTP/1.1 404"), "중계 끄면 404");

                // 같은 포트 두 번째 서버는 실패하고 이유를 남긴다
                var second = new TouchServer(new Recorder());
                check(!second.Start(port) && !string.IsNullOrEmpty(second.Error), "포트 겹침은 실패 + 이유");
            }
            catch (Exception ex)
            {
                failures.Add("서버 시험 예외: " + ex.Message);
            }
            finally
            {
                server.Stop();
            }
            check(!server.Running, "멈춤");

            foreach (string f in failures)
                Console.WriteLine("  ❌ " + f);
            Console.WriteLine(failures.Count == 0
                ? "✅ 터치패드 셀프테스트 " + pass + "개 통과"
                : "❌ 터치패드 셀프테스트 실패 " + failures.Count + "개 (통과 " + pass + ")");
            return failures.Count == 0 ? 0 : 1;
        }

        private static NetworkStream WsOpen(TcpClient tcp, string host, string path)
        {
            NetworkStream s = tcp.GetStream();
            s.ReadTimeout = 3000;
            byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nOrigin: http://" + host + "\r\n"
                + "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
            s.Write(req, 0, req.Length);
            ReadHead(s);
            return s;
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private static void WaitFor(Func<bool> cond)
        {
            for (int i = 0; i < 100 && !cond(); i++)
                Thread.Sleep(20);
        }

        private static string HttpGet(int port, string path)
        {
            using (var tcp = new TcpClient("127.0.0.1", port))
            {
                NetworkStream s = tcp.GetStream();
                s.ReadTimeout = 3000;
                byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: x\r\n\r\n");
                s.Write(req, 0, req.Length);
                var ms = new MemoryStream();
                var buf = new byte[8192];
                int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0)
                    ms.Write(buf, 0, r);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static string ReadHead(Stream s)
        {
            var sb = new StringBuilder();
            while (!sb.ToString().EndsWith("\r\n\r\n"))
            {
                int b = s.ReadByte();
                if (b < 0) break;
                sb.Append((char)b);
            }
            return sb.ToString();
        }

        private static string ReadText(Stream s)
        {
            int b0 = s.ReadByte(), b1 = s.ReadByte();
            if (b0 < 0 || b1 < 0) return null;
            int len = b1 & 0x7F;
            if (len == 126) len = (s.ReadByte() << 8) | s.ReadByte();
            var data = new byte[len];
            int got = 0;
            while (got < len) got += s.Read(data, got, len - got);
            return Encoding.UTF8.GetString(data);
        }

        private static void SendMasked(Stream s, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] mask = { 0x12, 0x34, 0x56, 0x78 };
            var ms = new MemoryStream();
            ms.WriteByte(0x81);
            ms.WriteByte((byte)(0x80 | payload.Length));
            ms.Write(mask, 0, 4);
            for (int i = 0; i < payload.Length; i++)
                ms.WriteByte((byte)(payload[i] ^ mask[i & 3]));
            byte[] f = ms.ToArray();
            s.Write(f, 0, f.Length);
        }
    }
}
