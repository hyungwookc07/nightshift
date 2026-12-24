using System;
using System.Collections.Generic;
using System.Threading;
using TeamRadio56.Core.Diagnostics;

namespace TeamRadio56.Core.Logic
{
    /// <summary>발화 출력 계층 — RadioVoice (kokoro 음성 팩으로 재생, 없으면 무음).</summary>
    public interface IVoiceSink
    {
        /// <summary>완성된 멘트를 소리로 낸다. 블로킹해도 된다 (전용 스레드).</summary>
        /// <param name="cut">재생 중에 되풀이해 묻는다 — 참이면 그 자리에서 끊고 SpeakResult.Cut (null이면 끝까지).</param>
        /// <param name="chirp">말 앞에 무전 신호음을 붙인다.</param>
        SpeakResult Speak(string text, string tone, bool urgent, Func<bool> cut = null, bool chirp = false);
    }

    /// <summary>최근 무전 한 줄 — Dropped면 음성 팩에 없어 자막으로만 낸 콜.</summary>
    public sealed class RecentCall
    {
        public RecentCall(string time, string text)
        {
            Time = time ?? "";
            Text = text ?? "";
        }

        /// <summary>"HH:mm:ss".</summary>
        public string Time { get; private set; }
        public string Text { get; private set; }
        public volatile bool Dropped;

        public string Line
        {
            get { return Time.Length > 0 ? Time + "  " + Text : Text; }
        }

    }

    /// <summary>
    /// tts.py VoiceWorker의 비-LLM 경로 포팅 — 버스에서 이벤트를 꺼내
    /// 렌더러로 텍스트를 만들고 싱크로 보낸다. 전용 백그라운드 스레드.
    /// </summary>
    public sealed class VoiceWorker : IDisposable
    {
        private const int RecentKept = 8;

        private readonly EventBus _bus;
        private readonly VoiceRenderer _renderer;
        private readonly IVoiceSink _sink;
        private readonly Queue<RecentCall> _recent = new Queue<RecentCall>();
        private readonly object _recentGate = new object();
        private Thread _thread;
        private volatile bool _stop;

        public bool Enabled = true;
        /// <summary>새로 말을 걸 때 앞에 신호음 (RadioChirp).</summary>
        public bool Chirp;
        /// <summary>앞 말이 끝나고 이 시간 안이면 이어지는 말 — 신호음을 다시 내지 않는다.</summary>
        public const double ChirpGapSec = 4.0;
        private long _spokeAt;               // 마지막으로 소리를 낸 시각 (DateTime.UtcNow.Ticks)

        /// <summary>바로 들어야 하는 콜은 신호음 없이 — 급한 콜, 좌우 차, 앞 사고, 옐로, 박스, 블루.</summary>
        public static bool ChirpFor(RadioEvent ev, double sinceLastSec)
        {
            if (ev.Priority == Priority.Critical || sinceLastSec < ChirpGapSec)
                return false;
            switch (ev.Type)
            {
                case EventTypes.SideSpotter:
                case EventTypes.SideStill:
                case EventTypes.Spotter:
                case EventTypes.IncidentAhead:
                case EventTypes.TrafficApproach:
                case EventTypes.TrafficClose:
                case EventTypes.TrafficUpdate:
                case EventTypes.TrafficMulti:
                case EventTypes.BlueFlag:
                case EventTypes.SectorYellow:
                case EventTypes.LocalYellow:
                case EventTypes.Fcy:
                case EventTypes.GreenFlag:
                case EventTypes.OneToGreen:
                case EventTypes.RaceStart:
                case EventTypes.PitCall:
                case EventTypes.PitLimiter:
                case EventTypes.Answer:          // 내가 물은 답 — 이미 말을 건 쪽은 나다
                    return false;
                default:
                    return true;
            }
        }

        public VoiceWorker(EventBus bus, IVoiceSink sink, VoiceRenderer renderer = null)
        {
            _bus = bus;
            _sink = sink;
            _renderer = renderer ?? new VoiceRenderer();
        }

        public void Start()
        {
            if (_thread != null && _thread.IsAlive)
                return;
            _stop = false;
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "teamradio56-voice",
            };
            _thread.Start();
        }

        public string[] RecentCalls()
        {
            RecentCall[] items = RecentCallItems();
            var lines = new string[items.Length];
            for (int i = 0; i < items.Length; i++)
                lines[i] = items[i].Line;
            return lines;
        }

        public RecentCall[] RecentCallItems()
        {
            lock (_recentGate)
            {
                return _recent.ToArray();
            }
        }

        private void Loop()
        {
            while (!_stop)
            {
                RadioEvent ev;
                try
                {
                    ev = _bus.Pop(0.5);
                }
                catch (Exception ex)
                {
                    FileLog.Error("보이스 워커 pop 실패", ex);
                    continue;
                }
                if (ev == null)
                    continue;
                try
                {
                    Handle(ev);
                }
                catch (Exception ex)
                {
                    FileLog.Error("멘트 처리 중 오류 (" + ev.Type + ")", ex);
                }
            }
        }

        /// <summary>[조용히] 버튼이 말을 막는 시간.</summary>
        public const double HushSec = 30.0;
        private long _hushUntil;           // DateTime.UtcNow.Ticks
        private int _hushCount;
        private volatile RadioEvent _last;

        private bool Hushed
        {
            get { return DateTime.UtcNow.Ticks < Interlocked.Read(ref _hushUntil); }
        }

        /// <summary>지금 말을 끊고 30초 동안 좌우 콜과 급한 콜만 — 다시 누르면 풀린다.</summary>
        public bool ToggleHush()
        {
            bool on = !Hushed;
            Interlocked.Exchange(ref _hushUntil, on ? DateTime.UtcNow.AddSeconds(HushSec).Ticks : 0);
            if (on)
                Interlocked.Increment(ref _hushCount);
            FileLog.Info(on ? "[조용히] 30초" : "[조용히] 해제");
            return on;
        }

        /// <summary>마지막 말을 다시 (좌우 콜은 지나간 일이라 빼고).</summary>
        public void RepeatLast()
        {
            RadioEvent last = _last;
            if (last == null)
                return;
            _bus.Push(new RadioEvent
            {
                Type = EventTypes.Answer,
                Priority = Priority.High,
                Message = last.Message,
                Tone = last.Tone,
                Ttl = 10.0,
                DedupKey = "repeat",
            });
        }

        /// <summary>재생 중인 ev를 지금 끊어야 하는가 — 좌우 콜은 무엇이든, 급한 콜은 급하지 않은 말만.</summary>
        public static bool ShouldCut(RadioEvent ev, bool sidePending, bool urgentPending)
        {
            if (ev.Type == EventTypes.SideSpotter)
                return false;                       // 한 단어라 끝까지 — 다음 좌우 콜은 바로 뒤에
            return sidePending || (urgentPending && ev.Priority != Priority.Critical);
        }

        private void Handle(RadioEvent ev)
        {
            // 물은 답은 조용히 중이라도 말한다
            if (Hushed && ev.Priority != Priority.Critical && ev.Type != EventTypes.Answer)
                return;
            KeyValuePair<string, string> rendered = _renderer.TextFor(ev);
            string text = rendered.Key;
            if (string.IsNullOrEmpty(text))
                return;
            FileLog.Info("[무전] " + text);
            var call = new RecentCall(DateTime.Now.ToString("HH:mm:ss"), text);
            lock (_recentGate)
            {
                _recent.Enqueue(call);
                while (_recent.Count > RecentKept)
                    _recent.Dequeue();
            }
            if (!Enabled || _sink == null)
                return;
            string tone = ev.Tone ?? "casual";
            bool urgent = ev.Priority == Priority.Critical;
            if (ev.Type != EventTypes.SideSpotter && ev.Type != EventTypes.SideStill)
                _last = new RadioEvent { Message = text, Tone = tone };
            int hush = Volatile.Read(ref _hushCount);
            Func<bool> cut = () => _stop || ShouldCut(ev, _bus.SidePending, _bus.UrgentPending)
                                   || (!urgent && Volatile.Read(ref _hushCount) != hush);
            bool chirp = Chirp && ChirpFor(ev, (DateTime.UtcNow.Ticks - _spokeAt) / (double)TimeSpan.TicksPerSecond);
            SpeakResult r = _sink.Speak(text, tone, urgent, cut, chirp);
            if (r == SpeakResult.Dropped)
            {
                // 새 문장이 아직 팩에 없다 — 뜻이 같은 옛 문장으로
                string other = ev.FallbackPool != null
                    ? _renderer.Pool.Pick(ev.FallbackPool, new Dictionary<string, string>(), tone) : ev.Fallback;
                if (!string.IsNullOrEmpty(other))
                    r = _sink.Speak(other, tone, urgent, cut, chirp);
            }
            // 풀에 새 줄이 섞여 있고 팩은 아직 옛 것 — 같은 풀에서 다시 고른다
            for (int i = 0; i < 6 && r == SpeakResult.Dropped && string.IsNullOrEmpty(ev.Message); i++)
            {
                string again = _renderer.TextFor(ev).Key;
                if (!string.IsNullOrEmpty(again) && again != text)
                    r = _sink.Speak(again, tone, urgent, cut, chirp);
            }
            if (r == SpeakResult.Dropped)
                call.Dropped = true;
            else
                _spokeAt = DateTime.UtcNow.Ticks;
            // 중요한 말이 끊겼으면 한 번 더 (같은 문장으로) — 유효 시간이 지났으면 버스가 버린다
            if (r == SpeakResult.Cut && ev.Priority != Priority.Normal && !_stop
                && Volatile.Read(ref _hushCount) == hush && ev.Type != EventTypes.SideStill)
            {
                ev.Message = text;
                _bus.Requeue(ev);
            }
        }

        /// <summary>
        /// 워커를 멈춘다. 재생 중인 문장이 끝날 때까지 기다려야 새 엔진의 첫
        /// 콜과 겹치지 않는다 — 싱크를 먼저 Stop()하면 wav는 즉시 끊긴다.
        /// </summary>
        public void Dispose()
        {
            _stop = true;
            Thread t = _thread;
            if (t != null && t.IsAlive && !t.Join(10000))
                FileLog.Warn("보이스 워커가 10초 안에 멈추지 않음");
        }
    }
}
