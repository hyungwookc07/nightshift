using System;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// 무전 신호음 — 말을 새로 걸 때 앞에 붙는 네 음(C6 · G5 · D6 · B5, 0.4초). 녹음이 아니라 계산으로
    /// 만든다. 음 높이와 박자는 F1 중계음을 신시사이저로 재현한 CC0 소리(freesound 825219, Fenrir21)를
    /// 분석한 값. 음성 팩과 상관없이 나고, 급한 콜에는 붙이지 않는다 (VoiceWorker가 정한다).
    /// </summary>
    public static class RadioChirp
    {
        private static readonly double[] Notes = { 1046.5, 784.0, 1174.7, 987.8 };
        private const double NoteSec = 0.098, FadeInSec = 0.006, FadeOutSec = 0.022;
        /// <summary>신호음과 말 사이.</summary>
        private const double GapSec = 0.09;
        private const double Level = 0.30;       // 최대 진폭 — 말소리의 체감 크기 아래

        private static readonly short[] Samples = Build();

        /// <summary>신호음 + 뒤따르는 쉼의 길이(초).</summary>
        public static double Seconds
        {
            get { return Samples.Length / (double)RadioAssembler.SampleRate; }
        }

        private static short[] Build()
        {
            int n = (int)(RadioAssembler.SampleRate * NoteSec);
            var s = new short[n * Notes.Length + (int)(RadioAssembler.SampleRate * GapSec)];
            for (int k = 0; k < Notes.Length; k++)
            {
                for (int i = 0; i < n; i++)
                {
                    double t = i / (double)RadioAssembler.SampleRate;
                    double env = Math.Min(1.0, Math.Min(t / FadeInSec, (NoteSec - t) / FadeOutSec));
                    double w = 2 * Math.PI * Notes[k] * t;
                    // 첫 음만 한 옥타브 아래가 섞여 있다
                    double x = k == 0 ? (Math.Sin(w) + 0.4 * Math.Sin(w / 2)) / 1.4 : Math.Sin(w);
                    s[k * n + i] = (short)Math.Round(32767 * Level * env * x);
                }
            }
            return s;
        }

        /// <summary>말 앞에 신호음을 붙인 WAV. 못 읽는 소리면 null (신호음 없이 그대로 튼다).</summary>
        public static byte[] Prepend(short[] speech)
        {
            return speech == null ? null : RadioAssembler.Wav(Samples, speech);
        }
    }
}
