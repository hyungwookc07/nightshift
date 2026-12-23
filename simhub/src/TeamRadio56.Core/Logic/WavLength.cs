using System;

namespace TeamRadio56.Core.Logic
{
    /// <summary>wav 재생 길이 — 비동기 재생이 언제 끝나는지 안다.</summary>
    public static class WavLength
    {
        /// <summary>초. 형식을 못 읽으면 -1.</summary>
        public static double Seconds(byte[] b)
        {
            if (b == null || b.Length < 12 || Tag(b, 0) != "RIFF" || Tag(b, 8) != "WAVE")
                return -1;
            long rate = 0;
            long at = 12;
            while (at + 8 <= b.Length)
            {
                string tag = Tag(b, (int)at);
                long len = BitConverter.ToUInt32(b, (int)at + 4);
                long body = at + 8;
                if (tag == "fmt " && body + 16 <= b.Length)
                    rate = BitConverter.ToUInt32(b, (int)body + 8);
                else if (tag == "data")
                    return rate > 0 ? Math.Min(len, b.Length - body) / (double)rate : -1;
                at = body + len + (len & 1);
            }
            return -1;
        }

        private static string Tag(byte[] b, int at)
        {
            return System.Text.Encoding.ASCII.GetString(b, at, 4);
        }
    }
}
