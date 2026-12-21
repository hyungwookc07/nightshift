using System;
using System.Collections.Generic;
using System.Globalization;

namespace TeamRadio56.Core.Touchpad
{
    /// <summary>
    /// 터치패드 페이지가 보낸 입력을 PC 에 넣는 쪽 (Windows 에선 SendInput, 테스트에선 기록).
    /// 좌표는 모두 상대값이다 — 페이지가 손가락 움직임을 픽셀 이동량으로 바꿔 보낸다.
    /// </summary>
    public interface ITouchInput
    {
        void Move(int dx, int dy);
        /// <param name="button">'l' 왼쪽 · 'r' 오른쪽 · 'm' 가운데</param>
        void Button(char button, bool down);
        /// <param name="vertical">120 = 휠 한 칸, 양수는 위로</param>
        /// <param name="horizontal">120 = 한 칸, 양수는 오른쪽</param>
        void Wheel(int vertical, int horizontal);
        /// <summary>키 조합 누름/뗌. 누를 땐 앞에서부터, 뗄 땐 뒤에서부터 (Ctrl+Shift+F1).</summary>
        void Key(KeyStroke[] keys, bool down);
    }

    /// <summary>가상 키 하나. Extended 는 화살표·Ins/Del/Home/End/PgUp/PgDn·오른쪽 Ctrl·Win 처럼 E0 접두 키.</summary>
    public struct KeyStroke
    {
        public ushort Vk;
        public bool Extended;

        public KeyStroke(ushort vk, bool extended)
        {
            Vk = vk;
            Extended = extended;
        }

        public override string ToString() { return Vk.ToString("X2") + (Extended ? "e" : ""); }
    }

    /// <summary>
    /// 페이지 → 플러그인 명령 (WebSocket 텍스트, 줄마다 하나):
    /// <code>
    /// m dx dy          커서 이동 (픽셀, 정수)
    /// b l|r|m d|u      버튼 누름/뗌
    /// c l|r|m          클릭 (누름+뗌)
    /// w dy dx          휠 (120 = 한 칸)
    /// k d|u 키조합      키 누름/뗌 — "Ctrl+Shift+F1", "Esc", "Alt+Tab"
    /// p                살아 있음 (무시)
    /// </code>
    /// 모르는 명령·값은 버린다 (로그도 안 남김 — 페이지가 프레임마다 보내므로).
    /// </summary>
    public static class TouchCommands
    {
        /// <summary>한 번에 넣는 이동·휠 상한 — 잘못된 값이 커서를 화면 밖으로 날리지 않게.</summary>
        public const int MaxStep = 2000;

        /// <returns>실행한 명령 수</returns>
        public static int Apply(string text, ITouchInput input)
        {
            if (string.IsNullOrEmpty(text) || input == null)
                return 0;
            int done = 0;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                    continue;
                try
                {
                    if (ApplyLine(line, input))
                        done++;
                }
                catch (FormatException) { }
                catch (OverflowException) { }
            }
            return done;
        }

        private static bool ApplyLine(string line, ITouchInput input)
        {
            string[] p = line.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
            switch (p[0])
            {
                case "m":
                    if (p.Length < 3) return false;
                    string[] xy = (p[1] + " " + p[2]).Split(' ');
                    int dx = Clamp(Int(xy[0])), dy = Clamp(Int(xy[1]));
                    if (dx == 0 && dy == 0) return false;
                    input.Move(dx, dy);
                    return true;
                case "b":
                    if (p.Length < 3 || !IsButton(p[1]) || (p[2] != "d" && p[2] != "u")) return false;
                    input.Button(p[1][0], p[2] == "d");
                    return true;
                case "c":
                    if (p.Length < 2 || !IsButton(p[1])) return false;
                    input.Button(p[1][0], true);
                    input.Button(p[1][0], false);
                    return true;
                case "w":
                    if (p.Length < 3) return false;
                    string[] w = (p[1] + " " + p[2]).Split(' ');
                    int v = Clamp(Int(w[0])), h = Clamp(Int(w[1]));
                    if (v == 0 && h == 0) return false;
                    input.Wheel(v, h);
                    return true;
                case "k":
                    if (p.Length < 3 || (p[1] != "d" && p[1] != "u")) return false;
                    KeyStroke[] keys = KeyNames.Parse(p[2]);
                    if (keys == null) return false;
                    input.Key(keys, p[1] == "d");
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsButton(string s) { return s == "l" || s == "r" || s == "m"; }

        private static int Int(string s) { return int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture); }

        private static int Clamp(int v) { return Math.Max(-MaxStep, Math.Min(MaxStep, v)); }
    }

    /// <summary>키 이름 → Windows 가상 키. 페이지의 버튼박스가 "Ctrl+Shift+F1" 같은 글로 키를 적는다.</summary>
    public static class KeyNames
    {
        private static readonly Dictionary<string, KeyStroke> Named = Build();

        private static Dictionary<string, KeyStroke> Build()
        {
            var d = new Dictionary<string, KeyStroke>(StringComparer.OrdinalIgnoreCase);
            void N(ushort vk, params string[] names) { foreach (string n in names) d[n] = new KeyStroke(vk, false); }
            void E(ushort vk, params string[] names) { foreach (string n in names) d[n] = new KeyStroke(vk, true); }

            N(0x08, "Backspace", "Back", "BS");
            N(0x09, "Tab");
            N(0x0D, "Enter", "Return");
            N(0x10, "Shift");
            N(0x11, "Ctrl", "Control");
            N(0x12, "Alt");
            N(0x13, "Pause");
            N(0x14, "CapsLock", "Caps");
            N(0x1B, "Esc", "Escape");
            N(0x20, "Space", "Spacebar");
            E(0x21, "PageUp", "PgUp");
            E(0x22, "PageDown", "PgDn");
            E(0x23, "End");
            E(0x24, "Home");
            E(0x25, "Left", "←");
            E(0x26, "Up", "↑");
            E(0x27, "Right", "→");
            E(0x28, "Down", "↓");
            E(0x2C, "PrintScreen", "PrtSc");
            E(0x2D, "Insert", "Ins");
            E(0x2E, "Delete", "Del");
            E(0x5B, "Win", "Windows", "LWin");
            E(0x5D, "Menu", "Apps");
            for (int i = 0; i <= 9; i++)
                N((ushort)(0x60 + i), "Num" + i, "Numpad" + i);
            N(0x6A, "NumMultiply", "Num*");
            N(0x6B, "NumAdd", "Num+", "NumPlus");
            N(0x6D, "NumSubtract", "Num-", "NumMinus");
            N(0x6E, "NumDecimal", "Num.");
            E(0x6F, "NumDivide", "Num/");
            for (int i = 1; i <= 24; i++)
                N((ushort)(0x70 + i - 1), "F" + i);
            N(0x90, "NumLock");
            N(0x91, "ScrollLock");
            N(0xA0, "LShift");
            N(0xA1, "RShift");
            N(0xA2, "LCtrl");
            E(0xA3, "RCtrl");
            N(0xA4, "LAlt");
            E(0xA5, "RAlt", "AltGr");
            N(0xBA, ";");
            N(0xBB, "=");
            N(0xBC, ",", "Comma");
            N(0xBD, "-", "Minus");
            N(0xBE, ".", "Period");
            N(0xBF, "/");
            N(0xC0, "`");
            N(0xDB, "[");
            N(0xDC, "\\");
            N(0xDD, "]");
            N(0xDE, "'");
            return d;
        }

        /// <summary>"Ctrl+Shift+F1" → [Ctrl, Shift, F1]. 하나라도 모르면 null. 키는 최대 5개.</summary>
        public static KeyStroke[] Parse(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo))
                return null;
            string s = combo.Trim();
            var parts = new List<string>();
            // "+" 자체(Num+ 가 아닌 단독 +)는 지원하지 않는다 — "=" 와 Shift 로 적는다
            foreach (string part in s.Split('+'))
            {
                string t = part.Trim();
                if (t.Length == 0)
                {
                    // "Num+" 처럼 이름 끝의 + : 앞 조각에 붙인다
                    if (parts.Count > 0 && parts[parts.Count - 1].StartsWith("Num", StringComparison.OrdinalIgnoreCase))
                    {
                        parts[parts.Count - 1] += "+";
                        continue;
                    }
                    return null;
                }
                parts.Add(t);
            }
            if (parts.Count == 0 || parts.Count > 5)
                return null;
            var keys = new KeyStroke[parts.Count];
            for (int i = 0; i < parts.Count; i++)
            {
                KeyStroke k;
                if (!TryOne(parts[i], out k))
                    return null;
                keys[i] = k;
            }
            return keys;
        }

        private static bool TryOne(string name, out KeyStroke key)
        {
            if (Named.TryGetValue(name, out key))
                return true;
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                {
                    key = new KeyStroke(c, false);
                    return true;
                }
            }
            key = default(KeyStroke);
            return false;
        }
    }
}
