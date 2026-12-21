using System;
using System.Runtime.InteropServices;
using TeamRadio56.Core.Touchpad;

namespace TeamRadio56.SimHub
{
    /// <summary>
    /// 터치패드 명령 → Windows SendInput. 키는 스캔 코드로 보낸다 (DirectInput 으로 읽는 게임은 가상 키만
    /// 보낸 입력을 못 본다). SimHub 이 관리자 권한이 아니면 관리자 권한 창(작업 관리자 등)에는 안 들어간다 — Windows 규칙.
    /// </summary>
    internal sealed class WinInput : ITouchInput
    {
        private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
            MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
            MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008;
        private const uint MAPVK_VK_TO_VSC = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        private static readonly int Size = Marshal.SizeOf(typeof(INPUT));

        public void Move(int dx, int dy)
        {
            Mouse(MOUSEEVENTF_MOVE, dx, dy, 0);
        }

        public void Button(char button, bool down)
        {
            uint flag;
            switch (button)
            {
                case 'l': flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
                case 'r': flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
                case 'm': flag = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
                default: return;
            }
            Mouse(flag, 0, 0, 0);
        }

        public void Wheel(int vertical, int horizontal)
        {
            if (vertical != 0)
                Mouse(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)vertical));
            if (horizontal != 0)
                Mouse(MOUSEEVENTF_HWHEEL, 0, 0, unchecked((uint)horizontal));
        }

        public void Key(KeyStroke[] keys, bool down)
        {
            var inputs = new INPUT[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                // 누를 땐 앞에서부터(Ctrl → F1), 뗄 땐 뒤에서부터(F1 → Ctrl)
                KeyStroke k = down ? keys[i] : keys[keys.Length - 1 - i];
                ushort scan = (ushort)MapVirtualKey(k.Vk, MAPVK_VK_TO_VSC);
                uint flags = (down ? 0 : KEYEVENTF_KEYUP) | (k.Extended ? KEYEVENTF_EXTENDEDKEY : 0);
                if (scan != 0)
                    flags |= KEYEVENTF_SCANCODE;
                inputs[i] = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion { ki = new KEYBDINPUT { wVk = scan != 0 ? (ushort)0 : k.Vk, wScan = scan, dwFlags = flags } },
                };
            }
            SendInput((uint)inputs.Length, inputs, Size);
        }

        private static void Mouse(uint flags, int dx, int dy, uint data)
        {
            var input = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
                },
            };
            SendInput(1, input, Size);
        }
    }
}
