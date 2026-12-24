using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using TeamRadio56.Core.Diagnostics;

namespace TeamRadio56.Core.Touchpad
{
    /// <summary>
    /// 아이패드 터치패드 — 같은 네트워크의 태블릿이 브라우저로 여는 작은 웹 서버.
    /// <list type="bullet">
    /// <item>GET / → 페이지(버튼박스 + 터치패드/SimHub 대시, 임베디드 touchpad.html)</item>
    /// <item>GET /__ns/ws → WebSocket. 페이지가 입력 명령(<see cref="TouchCommands"/>)을 보내고,
    /// 서버는 상태 JSON <c>{"race":true,…}</c> 을 바뀔 때마다 보낸다 (레이스 중이면 대시, 아니면 패드).</item>
    /// </list>
    /// HttpListener 는 관리자 권한 없이 LAN 주소로 열 수 없어(URL ACL) TcpListener 로 직접 받는다.
    /// 마우스·키보드를 움직이는 서버라 사설망·루프백 주소에서 온 연결만 받는다.
    /// </summary>
    public sealed class TouchServer : IDisposable
    {
        public const int DefaultPort = 8890;
        private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxFrame = 64 * 1024;

        private readonly ITouchInput _input;
        private readonly object _gate = new object();
        private readonly List<Client> _clients = new List<Client>();
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private string _stateJson = "{}";
        private string _bandJson = "";
        private string _config;   // 페이지 설정(버튼박스·감도 등) JSON — 플러그인 설정에 저장
        private byte[] _page;

        public TouchServer(ITouchInput input)
        {
            _input = input;
        }

        public int Port { get; private set; }

        /// <summary>기기 등록(네 자리 번호·등록 토큰). PC 자신(localhost 로 연 설정 화면)은 번호 없이 붙는다.</summary>
        public readonly TouchPairing Pairing = new TouchPairing();

        /// <summary>
        /// 페이지 설정 JSON (버튼 목록, 감도, 배치, 대시 주소). 플러그인이 시작할 때 저장된 값을 넣고,
        /// 페이지가 바꾸면 <see cref="ConfigChanged"/> 로 알린다. 어느 기기로 열어도 같은 설정이 뜬다.
        /// </summary>
        public string Config
        {
            get { lock (_gate) return _config; }
            set { lock (_gate) _config = IsConfigJson(value) ? value : null; }
        }

        /// <summary>페이지가 설정을 바꿨을 때 (네트워크 스레드에서 불림).</summary>
        public event Action<string> ConfigChanged;

        /// <summary>설정으로 받을 만한 JSON 인지: 객체 하나, 크기 제한 안.</summary>
        public static bool IsConfigJson(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > MaxFrame - 8)
                return false;
            string t = json.Trim();
            return t.StartsWith("{", StringComparison.Ordinal) && t.EndsWith("}", StringComparison.Ordinal);
        }

        /// <summary>
        /// 설치된 SimHub 대시 폴더 이름 목록을 주는 함수 (DashTemplates 의 하위 폴더). 기기가 붙을 때마다 불러
        /// {"dashes":[...]} 로 보낸다 — PC 설정 화면이 대시를 목록에서 고르게. SimHub 웹 대시 주소는
        /// http://PC:8888/Dash#폴더이름 이다.
        /// </summary>
        public Func<IList<string>> DashList { get; set; }

        /// <summary>대시 폴더 이름 → "가로x세로" (djson.metadata 의 Width·Height). 모르면 null — 페이지가 대시 칸 비율을 맞추는 데 쓴다.</summary>
        public Func<string, string> DashSize { get; set; }

        /// <summary>버튼박스 슬라이더가 바꾸는 볼륨. null 이면 볼륨 명령을 버린다.</summary>
        public ITouchVolume Volume { get; set; }

        /// <summary>
        /// SimHub 웹 대시 포트(보통 8888). 0 이면 끔. 켜면 이 서버가 자기 것(/, /__ns/ws) 말고의 요청을 그 포트로
        /// 그대로 넘긴다 — 페이지가 대시를 같은 출처(/Dash?…)로 띄워 SimHub 위 메뉴를 숨길 수 있게.
        /// </summary>
        public int DashProxyPort { get; set; }

        private static void AppendJsonString(StringBuilder sb, string n)
        {
            sb.Append('"');
            foreach (char ch in n)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < ' ') sb.Append(' ');
                else sb.Append(ch);
            }
            sb.Append('"');
        }

        private string DashesMessage()
        {
            IList<string> names = null;
            try { names = DashList != null ? DashList() : null; }
            catch (Exception ex) { FileLog.Warn("대시 목록을 못 읽음: " + ex.Message); }
            var sb = new StringBuilder("{\"dashes\":[");
            if (names != null)
            {
                bool first = true;
                foreach (string n in names)
                {
                    if (string.IsNullOrEmpty(n))
                        continue;
                    if (!first) sb.Append(',');
                    first = false;
                    AppendJsonString(sb, n);
                }
            }
            sb.Append("],\"sizes\":{");
            if (names != null && DashSize != null)
            {
                bool first = true;
                foreach (string n in names)
                {
                    string size = null;
                    try { size = DashSize(n); } catch (Exception) { size = null; }
                    if (string.IsNullOrEmpty(size) || !System.Text.RegularExpressions.Regex.IsMatch(size, @"^\d{1,5}x\d{1,5}$"))
                        continue;
                    if (!first) sb.Append(',');
                    first = false;
                    AppendJsonString(sb, n);
                    sb.Append(":\"").Append(size).Append('"');
                }
            }
            sb.Append("},\"proxy\":").Append(DashProxyPort > 0 ? "true" : "false");
            sb.Append(",\"page\":\"").Append(PageTag).Append('"');
            return sb.Append("}").ToString();
        }

        private static string CfgMessage(string config)
        {
            return "{\"cfg\":" + (config ?? "null") + "}";
        }
        public bool Running { get { return _running; } }
        /// <summary>마지막 시작 실패 이유 (포트가 이미 쓰임 등). 잘 돌면 null.</summary>
        public string Error { get; private set; }

        public int ClientCount
        {
            get { lock (_gate) return _clients.Count; }
        }

        public bool Start(int port)
        {
            Stop();
            Error = null;
            Port = port;
            try
            {
                var l = new TcpListener(IPAddress.Any, port);
                l.Start();
                _listener = l;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                FileLog.Warn("터치패드 서버를 못 열었습니다 (포트 " + port + "): " + ex.Message);
                return false;
            }
            _running = true;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Nightshift touchpad" };
            _acceptThread.Start();
            FileLog.Info("터치패드 서버 시작: 포트 {0} ({1})", port, string.Join(", ", Addresses(port)));
            return true;
        }

        public void Stop()
        {
            if (!_running && _listener == null)
                return;
            _running = false;
            try { _listener?.Stop(); } catch (Exception) { }
            _listener = null;
            Client[] all;
            lock (_gate)
            {
                all = _clients.ToArray();
                _clients.Clear();
            }
            foreach (Client c in all)
                c.Close();
            FileLog.Info("터치패드 서버 멈춤");
        }

        public void Dispose() { Stop(); }

        /// <summary>
        /// 페이지에 알릴 상태. race: 차에 타고 달리는 중(게임 연결 + 실시간) — 페이지는 이때 대시를 띄운다.
        /// 바뀌었을 때만 보낸다.
        /// </summary>
        /// <param name="lamps">켜진 차 상태 불빛 이름을 쉼표로 ("tc,pit,ign") — 버튼박스 LED 용. 이름은 영문 소문자만.</param>
        public void SetState(bool connected, bool race, string lamps = "")
        {
            string clean = new string((lamps ?? "").Where(ch => (ch >= 'a' && ch <= 'z') || ch == ',').ToArray());
            string json = "{\"connected\":" + (connected ? "true" : "false")
                        + ",\"race\":" + (race ? "true" : "false")
                        + ",\"lamps\":\"" + clean + "\"}";
            Client[] all;
            lock (_gate)
            {
                if (json == _stateJson)
                    return;
                _stateJson = json;
                all = _clients.ToArray();
            }
            foreach (Client c in all)
                c.SendText(json);
        }

        /// <summary>
        /// 버튼박스 위 상태 띠 값. 바뀔 때만 보낸다 — 부르는 쪽이 값을 칸 단위로 끊어서 넘기므로
        /// 같은 값이 계속 오면 아무것도 보내지 않는다.
        /// </summary>
        public void SetBand(TouchBand band)
        {
            string json = band == null ? "" : band.ToJson();
            Client[] all;
            lock (_gate)
            {
                if (json == _bandJson)
                    return;
                _bandJson = json;
                all = _clients.ToArray();
            }
            if (json.Length == 0)
                return;
            foreach (Client c in all)
                c.SendText(json);
        }

        /// <summary>이 PC 의 LAN 주소로 만든 페이지 주소들 (설정 화면 표시용).</summary>
        public static List<string> Addresses(int port)
        {
            var list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up
                        || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback
                        || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;
                    foreach (UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        byte[] b = a.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254)
                            continue;   // 링크 로컬 — 연결 안 된 어댑터
                        if (IsPrivate(a.Address))
                            list.Add("http://" + a.Address + ":" + port + "/");
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>사설망(10/8 · 172.16/12 · 192.168/16 · 169.254/16 · 100.64/10) 또는 루프백.</summary>
        public static bool IsPrivate(IPAddress addr)
        {
            if (addr == null)
                return false;
            if (addr.IsIPv4MappedToIPv6)
                addr = addr.MapToIPv4();
            if (IPAddress.IsLoopback(addr))
                return true;
            if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] v6 = addr.GetAddressBytes();
                return addr.IsIPv6LinkLocal || (v6[0] & 0xFE) == 0xFC;
            }
            byte[] b = addr.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient tcp;
                try
                {
                    tcp = _listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    if (!_running)
                        return;
                    Thread.Sleep(200);
                    continue;
                }
                var t = new Thread(() => Serve(tcp)) { IsBackground = true, Name = "Nightshift touchpad client" };
                t.Start();
            }
        }

        private void Serve(TcpClient tcp)
        {
            Client client = null;
            try
            {
                var remote = tcp.Client.RemoteEndPoint as IPEndPoint;
                if (remote == null || !IsPrivate(remote.Address))
                {
                    tcp.Close();
                    return;
                }
                tcp.NoDelay = true;
                NetworkStream stream = tcp.GetStream();
                stream.ReadTimeout = 10000;
                Dictionary<string, string> headers;
                string method, head;
                string path = ReadRequest(stream, out headers, out method, out head);
                if (path == null)
                {
                    tcp.Close();
                    return;
                }
                string upgrade;
                if (!IsOwnPath(path) && DashProxyPort > 0)
                {
                    ProxyToDash(tcp, stream, head, headers);
                    return;
                }
                if (method != "GET")
                {
                    Respond(stream, "405 Method Not Allowed", "text/plain", Encoding.UTF8.GetBytes("method not allowed"));
                    tcp.Close();
                    return;
                }
                string wsPath = path.Split('?')[0];
                if (wsPath == WsPath && headers.TryGetValue("upgrade", out upgrade)
                    && upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                {
                    string key;
                    if (!headers.TryGetValue("sec-websocket-key", out key))
                    {
                        Respond(stream, "400 Bad Request", "text/plain", Encoding.UTF8.GetBytes("bad request"));
                        tcp.Close();
                        return;
                    }
                    // 다른 사이트가 연 페이지(브라우저는 늘 Origin 을 붙임)가 이 서버에 붙지 못하게
                    string origin, host;
                    headers.TryGetValue("origin", out origin);
                    headers.TryGetValue("host", out host);
                    if (!OriginAllowed(origin, host))
                    {
                        FileLog.Warn("터치패드: 다른 출처 연결 거절 — " + origin);
                        Respond(stream, "403 Forbidden", "text/plain", Encoding.UTF8.GetBytes("forbidden"));
                        tcp.Close();
                        return;
                    }
                    bool local = IPAddress.IsLoopback(remote.Address) && IsLocalHost(host);
                    string accept = Convert.ToBase64String(
                        SHA1.Create().ComputeHash(Encoding.ASCII.GetBytes(key.Trim() + WsGuid)));
                    byte[] hs = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n");
                    stream.Write(hs, 0, hs.Length);
                    stream.ReadTimeout = Timeout.Infinite;
                    var pending = new Client(tcp, stream);
                    if (!local && !Pairing.IsPaired(QueryValue(path, "t")))
                    {
                        if (!PairLoop(pending, remote.Address.ToString()))
                        {
                            pending.Close();
                            return;
                        }
                    }
                    client = pending;
                    string state, config, band;
                    lock (_gate)
                    {
                        _clients.Add(client);
                        state = _stateJson;
                        config = _config;
                        band = _bandJson;
                    }
                    FileLog.Info("터치패드 연결: {0}", remote.Address);
                    client.SendText(CfgMessage(config));
                    client.SendText(DashesMessage());
                    client.SendText(state);
                    if (band.Length > 0)
                        client.SendText(band);
                    WsLoop(client);
                    return;
                }
                if (path == "/" || path.StartsWith("/?", StringComparison.Ordinal) || path == "/index.html")
                {
                    Respond(stream, "200 OK", "text/html; charset=utf-8", Page());
                }
                else
                {
                    Respond(stream, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("not found"));
                }
                tcp.Close();
            }
            catch (Exception)
            {
                try { tcp.Close(); } catch (Exception) { }
            }
            finally
            {
                if (client != null)
                {
                    lock (_gate)
                        _clients.Remove(client);
                    client.Close();
                    ReleaseHeld();
                }
            }
        }

        /// <summary>페이지가 보낸 설정: 저장하고(ConfigChanged), 다른 기기에도 알린다.</summary>
        private void OnConfig(Client from, string json)
        {
            if (!IsConfigJson(json))
                return;
            Client[] others;
            lock (_gate)
            {
                if (json == _config)
                    return;
                _config = json;
                others = _clients.Where(x => x != from).ToArray();
            }
            string msg = CfgMessage(json);
            foreach (Client o in others)
                o.SendText(msg);
            try { ConfigChanged?.Invoke(json); }
            catch (Exception ex) { FileLog.Warn("터치패드 설정 저장 실패: " + ex.Message); }
        }

        /// <summary>연결이 끊겼을 때 눌린 채 남은 버튼을 뗀다 (드래그 중 화면이 꺼진 경우 등).</summary>
        private void ReleaseHeld()
        {
            if (ClientCount > 0)
                return;
            try
            {
                _input.Button('l', false);
                _input.Button('r', false);
                _input.Button('m', false);
            }
            catch (Exception) { }
        }

        private void WsLoop(Client c)
        {
            var text = new StringBuilder();
            while (_running)
            {
                int opcode;
                bool fin;
                byte[] payload = ReadFrame(c.Stream, out opcode, out fin);
                if (payload == null)
                    return;
                switch (opcode)
                {
                    case 0x1:   // text
                    case 0x0:   // continuation
                        text.Append(Encoding.UTF8.GetString(payload));
                        if (text.Length > MaxFrame)
                            return;
                        if (fin)
                        {
                            string msg = text.ToString();
                            if (msg.StartsWith("cfg ", StringComparison.Ordinal))
                            {
                                OnConfig(c, msg.Substring(4));
                            }
                            else if (VolumeCommands.IsVolume(msg))
                            {
                                string reply = null;
                                try { reply = VolumeCommands.Handle(msg, Volume); }
                                catch (Exception ex) { FileLog.Warn("볼륨 명령 실패: " + ex.Message); }
                                if (reply != null)
                                    c.SendText(reply);
                            }
                            else
                            {
                                try { TouchCommands.Apply(msg, _input); }
                                catch (Exception ex) { FileLog.Warn("터치패드 입력 실패: " + ex.Message); }
                            }
                            text.Clear();
                        }
                        break;
                    case 0x8:   // close
                        c.SendFrame(0x8, new byte[0]);
                        return;
                    case 0x9:   // ping
                        c.SendFrame(0xA, payload);
                        break;
                }
            }
        }

        private static byte[] ReadFrame(Stream s, out int opcode, out bool fin)
        {
            opcode = -1;
            fin = false;
            byte[] h = ReadExact(s, 2);
            if (h == null)
                return null;
            fin = (h[0] & 0x80) != 0;
            opcode = h[0] & 0x0F;
            bool masked = (h[1] & 0x80) != 0;
            long len = h[1] & 0x7F;
            if (len == 126)
            {
                byte[] e = ReadExact(s, 2);
                if (e == null) return null;
                len = (e[0] << 8) | e[1];
            }
            else if (len == 127)
            {
                byte[] e = ReadExact(s, 8);
                if (e == null) return null;
                len = 0;
                for (int i = 0; i < 8; i++)
                    len = (len << 8) | e[i];
            }
            if (len < 0 || len > MaxFrame)
                return null;
            byte[] mask = masked ? ReadExact(s, 4) : null;
            if (masked && mask == null)
                return null;
            byte[] data = len == 0 ? new byte[0] : ReadExact(s, (int)len);
            if (data == null)
                return null;
            if (mask != null)
                for (int i = 0; i < data.Length; i++)
                    data[i] ^= mask[i & 3];
            return data;
        }

        private static byte[] ReadExact(Stream s, int n)
        {
            var buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0)
                    return null;
                got += r;
            }
            return buf;
        }

        /// <summary>이 서버가 직접 답하는 경로: 페이지(/, /?…, /index.html)와 WebSocket(/ws). 나머지는 대시 중계 대상.</summary>
        /// <summary>
        /// WebSocket Origin 확인: 없으면(브라우저가 아닌 도구) 통과, 있으면 Host 와 같은 주소여야 함.
        /// 같아도 Host 가 IP·localhost·이 PC 이름이 아니면(DNS 리바인딩) 거절.
        /// </summary>
        public static bool OriginAllowed(string origin, string host)
        {
            if (string.IsNullOrEmpty(origin))
                return true;
            if (string.IsNullOrEmpty(host))
                return false;
            if (!string.Equals(origin.TrimEnd('/'), "http://" + host, StringComparison.OrdinalIgnoreCase))
                return false;
            string h = HostName(host);
            IPAddress ip;
            if (IPAddress.TryParse(h, out ip))
                return true;
            if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                return true;
            string me = "";
            try { me = Dns.GetHostName(); } catch (Exception) { }
            return me.Length > 0 && (h.Equals(me, StringComparison.OrdinalIgnoreCase)
                || h.StartsWith(me + ".", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Host 머리가 이 PC 자신(localhost·127.0.0.1·[::1])인지.</summary>
        public static bool IsLocalHost(string host)
        {
            if (string.IsNullOrEmpty(host))
                return false;
            string h = HostName(host);
            IPAddress ip;
            return h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(h, out ip) && IPAddress.IsLoopback(ip));
        }

        private static string HostName(string host)
        {
            string h = host.Trim();
            if (h.StartsWith("[", StringComparison.Ordinal))
            {
                int e = h.IndexOf(']');
                return e > 0 ? h.Substring(1, e - 1) : h;
            }
            int c = h.LastIndexOf(':');
            return c > 0 && h.IndexOf(':') == c ? h.Substring(0, c) : h;
        }

        /// <summary>주소의 ?a=b&amp;… 에서 값 하나.</summary>
        public static string QueryValue(string path, string name)
        {
            int q = path.IndexOf('?');
            if (q < 0)
                return null;
            foreach (string part in path.Substring(q + 1).Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == name)
                    return Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return null;
        }

        /// <summary>
        /// 등록 안 된 기기: 번호를 받을 때까지 "pair 1234" 말고는 아무것도 안 받고 아무것도 안 보낸다(키·설정·상태 모두).
        /// 맞으면 토큰을 보내고 true.
        /// </summary>
        private bool PairLoop(Client c, string address)
        {
            int lockedFor = Pairing.LockedSeconds(address);
            c.SendText(lockedFor > 0 ? "{\"pair\":\"locked\",\"sec\":" + lockedFor + "}" : "{\"pair\":\"need\"}");
            var text = new StringBuilder();
            while (_running)
            {
                int opcode;
                bool fin;
                byte[] payload = ReadFrame(c.Stream, out opcode, out fin);
                if (payload == null || opcode == 0x8)
                    return false;
                if (opcode == 0x9)
                {
                    c.SendFrame(0xA, payload);
                    continue;
                }
                if (opcode != 0x1 && opcode != 0x0)
                    continue;
                text.Append(Encoding.UTF8.GetString(payload));
                if (text.Length > 256)
                    return false;
                if (!fin)
                    continue;
                string msg = text.ToString();
                text.Clear();
                foreach (string line in msg.Split('\n'))
                {
                    if (!line.StartsWith("pair ", StringComparison.Ordinal))
                        continue;
                    string token;
                    int left;
                    TouchPairing.Result r = Pairing.TryPair(address, line.Substring(5), out token, out left);
                    if (r == TouchPairing.Result.Ok)
                    {
                        FileLog.Info("터치패드 기기 등록: {0}", address);
                        c.SendText("{\"token\":\"" + token + "\"}");
                        return true;
                    }
                    FileLog.Warn("터치패드 등록 번호 틀림: " + address);
                    c.SendText(r == TouchPairing.Result.Locked
                        ? "{\"pair\":\"locked\",\"sec\":" + left + "}"
                        : "{\"pair\":\"bad\",\"left\":" + left + "}");
                    break;
                }
            }
            return false;
        }

        /// <summary>등록 기기를 모두 지우고 번호를 새로 뽑은 뒤, 붙어 있는 다른 기기 연결을 끊는다.</summary>
        public void ForgetDevices()
        {
            Pairing.Forget();
            Client[] all;
            lock (_gate)
            {
                all = _clients.ToArray();
                _clients.Clear();
            }
            foreach (Client c in all)
                c.Close();
        }

        /// <summary>이 서버의 WebSocket 경로. SimHub 대시가 자기 실시간 연결에 /ws 를 쓸 수 있어 겹치지 않는 이름으로 둔다(겹치면 대시가 "Reconnecting" 에서 멈춤).</summary>
        public const string WsPath = "/__ns/ws";

        public static bool IsOwnPath(string path)
        {
            return path == "/" || path == WsPath || path == "/index.html"
                || path.StartsWith("/?", StringComparison.Ordinal) || path.StartsWith(WsPath + "?", StringComparison.Ordinal);
        }

        /// <summary>
        /// 요청을 SimHub 웹 대시(127.0.0.1:DashProxyPort)로 넘기고 답을 그대로 돌려준다. 보통 요청은 Connection: close 로
        /// 바꿔 한 번 오가고 끝(같은 연결로 이 서버 페이지 요청이 섞이지 않게), WebSocket 업그레이드는 양쪽을 끝까지 잇는다.
        /// </summary>
        private void ProxyToDash(TcpClient tcp, NetworkStream client, string head, Dictionary<string, string> headers)
        {
            string up;
            bool upgrade = headers.TryGetValue("upgrade", out up) && up.Length > 0;
            TcpClient back = null;
            try
            {
                back = new TcpClient();
                back.NoDelay = true;
                back.Connect(IPAddress.Loopback, DashProxyPort);
                NetworkStream server = back.GetStream();
                byte[] h = Encoding.ASCII.GetBytes(ProxyHead(head, upgrade, Port, DashProxyPort));
                server.Write(h, 0, h.Length);
                string len;
                long body;
                if (headers.TryGetValue("content-length", out len) && long.TryParse(len, out body) && body > 0)
                    Copy(client, server, body);
                if (upgrade)
                {
                    client.ReadTimeout = Timeout.Infinite;
                    var pump = new Thread(() => { try { Copy(client, server, -1); } catch (Exception) { } try { back.Close(); } catch (Exception) { } })
                    { IsBackground = true, Name = "Nightshift dash proxy" };
                    pump.Start();
                }
                if (upgrade)
                {
                    Copy(server, client, -1);
                    return;
                }
                // 보통 요청: 답 머리의 Connection 도 close 로 바꿔 브라우저가 이 연결을 다시 쓰지 않게 하고,
                // 몸 길이를 알면 그만큼만 넘기고 끊는다(SimHub 이 연결을 안 닫아도 기다리지 않게)
                server.ReadTimeout = 120000;
                Dictionary<string, string> rh;
                string rmethod, rhead;
                if (ReadRequest(server, out rh, out rmethod, out rhead, true) == null || rhead == null)
                    return;
                byte[] oh = Encoding.ASCII.GetBytes(ProxyHead(rhead, false));
                client.Write(oh, 0, oh.Length);
                string rlen;
                long rbody;
                string te, status = rhead.Length > 12 ? rhead.Substring(9, 3) : "";
                if (status == "204" || status == "304" || status.StartsWith("1", StringComparison.Ordinal)
                    || head.StartsWith("HEAD ", StringComparison.Ordinal))
                    return;
                if (rh.TryGetValue("transfer-encoding", out te) && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    CopyChunked(server, client);   // 끝 조각(0)까지만 — SimHub 이 연결을 열어 둬도 기다리지 않게
                else if (rh.TryGetValue("content-length", out rlen) && long.TryParse(rlen, out rbody))
                    Copy(server, client, rbody);
                else
                    Copy(server, client, -1);
            }
            catch (Exception ex)
            {
                if (back == null || !back.Connected)
                {
                    FileLog.Warn("대시 중계: SimHub 웹(" + DashProxyPort + ")에 못 붙음 — " + ex.Message);
                    try { Respond(client, "502 Bad Gateway", "text/plain", Encoding.UTF8.GetBytes("SimHub web dash not reachable")); } catch (Exception) { }
                }
            }
            finally
            {
                try { if (back != null) back.Close(); } catch (Exception) { }
                try { tcp.Close(); } catch (Exception) { }
            }
        }

        /// <summary>chunked 몸을 끝 조각(크기 0 + 빈 줄)까지 그대로 넘긴다.</summary>
        private static void CopyChunked(Stream from, Stream to)
        {
            while (true)
            {
                string line = ReadLine(from);
                if (line == null)
                    return;
                byte[] lb = Encoding.ASCII.GetBytes(line + "\r\n");
                to.Write(lb, 0, lb.Length);
                int semi = line.IndexOf(';');
                long size;
                if (!long.TryParse(semi >= 0 ? line.Substring(0, semi).Trim() : line.Trim(),
                        System.Globalization.NumberStyles.HexNumber, null, out size))
                    return;
                if (size == 0)
                {
                    // 꼬리 머리들 + 빈 줄
                    string t;
                    while ((t = ReadLine(from)) != null)
                    {
                        byte[] tb = Encoding.ASCII.GetBytes(t + "\r\n");
                        to.Write(tb, 0, tb.Length);
                        if (t.Length == 0)
                            break;
                    }
                    to.Flush();
                    return;
                }
                Copy(from, to, size + 2);   // 몸 + CRLF
            }
        }

        private static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            var one = new byte[1];
            while (sb.Length < 4096)
            {
                int r = s.Read(one, 0, 1);
                if (r <= 0)
                    return sb.Length > 0 ? sb.ToString() : null;
                if (one[0] == '\n')
                    return sb.ToString().TrimEnd('\r');
                sb.Append((char)one[0]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 넘길 요청 머리: 보통 요청은 Connection: close, 업그레이드는 그대로. ownPort·dashPort 를 주면 Host·Origin·Referer 의
        /// 포트를 SimHub 쪽(dashPort)으로 바꾼다 — SimHub 웹 서버가 자기 포트가 아닌 Host 를 거부할 수 있어서.
        /// </summary>
        public static string ProxyHead(string head, bool upgrade, int ownPort = 0, int dashPort = 0)
        {
            var sb = new StringBuilder();
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            bool connSet = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i];
                if (l.Length == 0)
                    continue;
                if (i > 0)
                {
                    int c = l.IndexOf(':');
                    string name = c > 0 ? l.Substring(0, c).Trim().ToLowerInvariant() : "";
                    if (dashPort > 0 && ownPort > 0 && (name == "host" || name == "origin" || name == "referer"))
                        l = System.Text.RegularExpressions.Regex.Replace(l, ":" + ownPort + "(?=[/\\s]|$)", ":" + dashPort);
                    if (!upgrade && (name == "connection" || name == "keep-alive" || name == "proxy-connection"))
                    {
                        if (!connSet) { sb.Append("Connection: close\r\n"); connSet = true; }
                        continue;
                    }
                }
                sb.Append(l).Append("\r\n");
            }
            if (!upgrade && !connSet)
                sb.Append("Connection: close\r\n");
            return sb.Append("\r\n").ToString();
        }

        private static void Copy(Stream from, Stream to, long count)
        {
            var buf = new byte[16384];
            while (count != 0)
            {
                int want = count < 0 || count > buf.Length ? buf.Length : (int)count;
                int n = from.Read(buf, 0, want);
                if (n <= 0)
                    break;
                to.Write(buf, 0, n);
                to.Flush();
                if (count > 0)
                    count -= n;
            }
        }

        /// <summary>요청 줄과 헤더를 읽는다. 경로(쿼리 포함) 또는 null. 헤더 이름은 소문자. head 는 받은 그대로(빈 줄까지).</summary>
        private static string ReadRequest(Stream s, out Dictionary<string, string> headers, out string method, out string head,
                                          bool response = false)
        {
            headers = new Dictionary<string, string>();
            method = null;
            head = null;
            var sb = new StringBuilder();
            var one = new byte[1];
            while (sb.Length < 8192)
            {
                int r = s.Read(one, 0, 1);
                if (r <= 0)
                    return null;
                sb.Append((char)one[0]);
                if (sb.Length >= 4 && sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r'
                    && sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r')
                    break;
            }
            string[] lines = sb.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 2 || first[0].Length == 0)
                return null;
            if (response && !first[0].StartsWith("HTTP/", StringComparison.Ordinal))
                return null;
            method = first[0];
            head = sb.ToString();
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                    headers[lines[i].Substring(0, colon).Trim().ToLowerInvariant()] = lines[i].Substring(colon + 1).Trim();
            }
            return first[1];
        }

        private static void Respond(Stream s, string status, string type, byte[] body)
        {
            byte[] head = Encoding.ASCII.GetBytes(
                "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length
                + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            s.Write(head, 0, head.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }

        private byte[] Page()
        {
            if (_page != null)
                return _page;
            byte[] page = LoadPage();
            if (page != null)
                page = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(page).Replace(PageTagSlot, PageTag));
            _page = page ?? Encoding.UTF8.GetBytes("<!doctype html><p>touchpad.html missing</p>");
            return _page;
        }

        /// <summary>페이지 안의 자리 표시. 서버가 이 페이지 판의 표(<see cref="PageTag"/>)로 바꿔 낸다.</summary>
        public const string PageTagSlot = "__NS_PAGE_TAG__";
        private static string _pageTag;
        /// <summary>
        /// 임베디드 페이지의 판 표(내용 sha256 앞 12자리). 연결 때 {"dashes":…,"page":표} 로도 보낸다 — 플러그인을 업데이트한
        /// 뒤에도 기기에 옛 페이지가 열려 있으면 표가 달라 페이지가 스스로 새로 고친다(옛 페이지가 바뀐 연결 주소·명령을 몰라 멈추지 않게).
        /// </summary>
        public static string PageTag
        {
            get
            {
                if (_pageTag == null)
                {
                    byte[] raw = LoadPage();
                    _pageTag = raw == null ? "none" : TeamRadio56.Core.Update.Sha256Util.OfBytes(raw).Substring(0, 12);
                }
                return _pageTag;
            }
        }

        /// <summary>임베디드 touchpad.html (테스트도 읽는다).</summary>
        public static byte[] LoadPage()
        {
            Assembly asm = typeof(TouchServer).Assembly;
            using (Stream st = asm.GetManifestResourceStream("Nightshift.touchpad.html"))
            {
                if (st == null)
                    return null;
                var ms = new MemoryStream();
                st.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private sealed class Client
        {
            private readonly TcpClient _tcp;
            private readonly object _send = new object();
            public readonly NetworkStream Stream;

            public Client(TcpClient tcp, NetworkStream stream)
            {
                _tcp = tcp;
                Stream = stream;
            }

            public void SendText(string text)
            {
                SendFrame(0x1, Encoding.UTF8.GetBytes(text));
            }

            public void SendFrame(int opcode, byte[] payload)
            {
                try
                {
                    var ms = new MemoryStream();
                    ms.WriteByte((byte)(0x80 | opcode));
                    if (payload.Length < 126)
                    {
                        ms.WriteByte((byte)payload.Length);
                    }
                    else
                    {
                        ms.WriteByte(126);
                        ms.WriteByte((byte)(payload.Length >> 8));
                        ms.WriteByte((byte)payload.Length);
                    }
                    ms.Write(payload, 0, payload.Length);
                    byte[] frame = ms.ToArray();
                    lock (_send)
                        Stream.Write(frame, 0, frame.Length);
                }
                catch (Exception)
                {
                    Close();
                }
            }

            public void Close()
            {
                try { _tcp.Close(); } catch (Exception) { }
            }
        }
    }
}
