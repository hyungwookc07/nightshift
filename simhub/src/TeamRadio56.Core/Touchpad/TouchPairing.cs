using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TeamRadio56.Core.Touchpad
{
    /// <summary>
    /// 버튼박스 기기 등록. 같은 와이파이의 모르는 기기가 PC 에 키를 보내지 못하게, 처음 여는 기기는
    /// SimHub 버튼박스 탭에 보이는 네 자리 번호를 넣어야 한다. 맞으면 기기마다 긴 토큰을 주고 기억한다
    /// (페이지가 localStorage 에 두고 다음부터 /ws?t=토큰 으로 붙음). 번호는 SimHub 을 켤 때마다 새로 뽑는다.
    /// 틀리면 주소마다 5번에 5분 막고, 모두 합쳐 20번 틀리면 번호를 새로 뽑는다.
    /// </summary>
    public sealed class TouchPairing
    {
        public const int MaxFailsPerAddress = 5;
        public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(5);
        public const int MaxFailsTotal = 20;
        public const int MaxDevices = 20;

        private readonly object _gate = new object();
        private readonly List<string> _tokens = new List<string>();   // 오래된 것부터
        private readonly Dictionary<string, Fail> _fails = new Dictionary<string, Fail>();
        private int _failsTotal;
        private string _pin;

        private sealed class Fail { public int Count; public DateTime Until; }

        /// <summary>시계 (셀프테스트가 바꿈).</summary>
        public Func<DateTime> Now = () => DateTime.UtcNow;

        public TouchPairing()
        {
            _pin = NewPin();
        }

        /// <summary>등록 기기가 바뀌었을 때 (저장할 쉼표 목록). 네트워크 스레드에서 불림.</summary>
        public event Action<string> DevicesChanged;
        /// <summary>번호가 바뀌었을 때 (설정 화면이 다시 그림).</summary>
        public event Action PinChanged;

        public string Pin { get { lock (_gate) return _pin; } }

        public int DeviceCount { get { lock (_gate) return _tokens.Count; } }

        /// <summary>저장된 등록 기기(쉼표로 이은 토큰). 플러그인이 시작할 때 넣는다.</summary>
        public string Devices
        {
            get { lock (_gate) return string.Join(",", _tokens); }
            set
            {
                lock (_gate)
                {
                    _tokens.Clear();
                    foreach (string t in (value ?? "").Split(','))
                        if (IsToken(t) && !_tokens.Contains(t))
                            _tokens.Add(t);
                    while (_tokens.Count > MaxDevices)
                        _tokens.RemoveAt(0);
                }
            }
        }

        public bool IsPaired(string token)
        {
            if (!IsToken(token))
                return false;
            lock (_gate)
                return _tokens.Contains(token);
        }

        /// <summary>남은 잠금 시간(초). 0 이면 안 잠김.</summary>
        public int LockedSeconds(string address)
        {
            lock (_gate)
            {
                Fail f;
                if (!_fails.TryGetValue(address ?? "", out f))
                    return 0;
                double s = (f.Until - Now()).TotalSeconds;
                return s > 0 ? (int)Math.Ceiling(s) : 0;
            }
        }

        public enum Result { Ok, Bad, Locked }

        /// <summary>번호를 맞춰 본다. 맞으면 token 에 새 토큰. left 는 잠기기까지 남은 횟수, 잠겼으면 남은 초.</summary>
        public Result TryPair(string address, string pin, out string token, out int left)
        {
            token = null;
            left = 0;
            string changedDevices = null;
            bool pinChanged = false;
            Result r;
            lock (_gate)
            {
                string a = address ?? "";
                Fail f;
                _fails.TryGetValue(a, out f);
                DateTime now = Now();
                if (f != null && f.Until > now)
                {
                    left = (int)Math.Ceiling((f.Until - now).TotalSeconds);
                    return Result.Locked;
                }
                if (f != null && f.Until != default(DateTime) && f.Until <= now)
                {
                    _fails.Remove(a);   // 잠금이 풀리면 다시 5번
                    f = null;
                }
                if (pin != null && FixedEquals(pin.Trim(), _pin))
                {
                    _fails.Remove(a);
                    token = NewToken();
                    _tokens.Add(token);
                    while (_tokens.Count > MaxDevices)
                        _tokens.RemoveAt(0);
                    changedDevices = string.Join(",", _tokens);
                    r = Result.Ok;
                }
                else
                {
                    if (f == null)
                        _fails[a] = f = new Fail();
                    f.Count++;
                    _failsTotal++;
                    if (_failsTotal >= MaxFailsTotal)
                    {
                        _failsTotal = 0;
                        _pin = NewPin();
                        pinChanged = true;
                    }
                    if (f.Count >= MaxFailsPerAddress)
                    {
                        f.Until = now + LockTime;
                        left = (int)Math.Ceiling(LockTime.TotalSeconds);
                        r = Result.Locked;
                    }
                    else
                    {
                        left = MaxFailsPerAddress - f.Count;
                        r = Result.Bad;
                    }
                }
            }
            if (changedDevices != null)
                Raise(DevicesChanged, changedDevices);
            if (pinChanged)
                RaisePin();
            return r;
        }

        /// <summary>등록 기기를 모두 지우고 번호를 새로 뽑는다.</summary>
        public void Forget()
        {
            lock (_gate)
            {
                _tokens.Clear();
                _fails.Clear();
                _failsTotal = 0;
                _pin = NewPin();
            }
            Raise(DevicesChanged, "");
            RaisePin();
        }

        private void RaisePin()
        {
            try { PinChanged?.Invoke(); } catch (Exception) { }
        }

        private static void Raise(Action<string> e, string v)
        {
            try { e?.Invoke(v); } catch (Exception) { }
        }

        public static bool IsToken(string t)
        {
            return t != null && t.Length == 32 && t.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }

        private static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++)
                d |= a[i] ^ b[i];
            return d == 0;
        }

        private static string NewPin()
        {
            byte[] b = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(b);
            uint v = BitConverter.ToUInt32(b, 0) % 10000;
            return v.ToString("0000");
        }

        private static string NewToken()
        {
            byte[] b = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(b);
            var sb = new StringBuilder(32);
            foreach (byte x in b)
                sb.Append(x.ToString("x2"));
            return sb.ToString();
        }
    }
}
