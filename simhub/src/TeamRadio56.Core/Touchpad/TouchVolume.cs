using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TeamRadio56.Core.Touchpad
{
    /// <summary>
    /// 버튼박스 슬라이더가 바꾸는 PC 볼륨 (Windows 에선 Core Audio, 테스트에선 기록).
    /// 대상은 "master"(기본 출력 장치 전체) 또는 앱의 프로세스 이름(.exe 없이, 대소문자 무시 — "Discord", "Spotify").
    /// </summary>
    public interface ITouchVolume
    {
        /// <summary>0~100. 대상이 없으면(앱이 소리를 낸 적 없음) false.</summary>
        bool Set(string target, int percent);

        /// <summary>0~100, 대상이 없으면 -1.</summary>
        int Get(string target);
    }

    /// <summary>
    /// 페이지 → 플러그인 볼륨 명령 (한 메시지에 한 줄):
    /// <code>
    /// v 대상 0~100       볼륨 정하기
    /// vq 대상 대상 …     지금 볼륨 묻기 → {"vol":{"대상":42,"앱":-1}} 를 그 기기에만 돌려줌
    /// </code>
    /// </summary>
    public static class VolumeCommands
    {
        /// <summary>한 번에 묻는 대상 수 상한.</summary>
        public const int MaxQuery = 16;

        private static readonly Regex TargetRx = new Regex("^[A-Za-z0-9._-]{1,40}$", RegexOptions.CultureInvariant);

        public static bool IsVolume(string msg)
        {
            return msg != null && (msg.StartsWith("v ", StringComparison.Ordinal) || msg.StartsWith("vq ", StringComparison.Ordinal));
        }

        public static bool IsTarget(string t) { return t != null && TargetRx.IsMatch(t); }

        /// <returns>그 기기에 돌려줄 JSON, 없으면 null</returns>
        public static string Handle(string msg, ITouchVolume volume)
        {
            if (volume == null || !IsVolume(msg))
                return null;
            string[] p = msg.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p[0] == "v")
            {
                if (p.Length != 3 || !IsTarget(p[1]))
                    return null;
                int pct;
                if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out pct))
                    return null;
                volume.Set(p[1], Math.Max(0, Math.Min(100, pct)));
                return null;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder("{\"vol\":{");
            bool first = true;
            for (int i = 1; i < p.Length && seen.Count < MaxQuery; i++)
            {
                if (!IsTarget(p[i]) || !seen.Add(p[i]))
                    continue;
                int v;
                try { v = volume.Get(p[i]); } catch (Exception) { v = -1; }
                if (v < -1 || v > 100) v = -1;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(p[i]).Append("\":").Append(v.ToString(CultureInfo.InvariantCulture));
            }
            return sb.Append("}}").ToString();
        }
    }
}
