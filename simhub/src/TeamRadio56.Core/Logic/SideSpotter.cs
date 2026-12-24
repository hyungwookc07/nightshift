using System;
using System.Collections.Generic;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// 게임이 좌우 신호를 직접 주는 경우(iRacing CarLeftRight)의 스포터 — 연습·퀄리·레이스 모두.
    ///
    /// 상태(왼쪽/오른쪽에 차가 있다고 말했는가)를 들고, 바뀔 때만 말한다: 차가 붙음 → 두 대 → 양쪽 →
    /// 한쪽 비었음 → 다 비었음. 계속 옆에 있으면 가끔 "아직 있음". 콜은 SideSpotter 종류라 재생 중인
    /// 말을 끊고 나가고(VoiceWorker), 꺼내는 순간 상황이 바뀌었으면 버린다.
    ///
    /// Tick은 갱신 스레드, ValidFn은 보이스 스레드에서 돈다 — 상태는 모두 _gate 아래.
    /// </summary>
    public sealed class SideSpotter
    {
        /// <summary>비었다고 말하기 전에 비어 있어야 하는 시간 — 범퍼 끝에서 깜빡이는 신호를 거른다.</summary>
        public const double ClearHoldSec = 0.4;
        /// <summary>붙은 뒤 첫 "아직 있음"과 그다음 간격.</summary>
        public const double StillFirstSec = 4.0, StillEverySec = 7.0;

        private readonly object _gate = new object();
        private bool _left, _right;             // 지금 신호
        private bool _saidLeft, _saidRight;     // 있다고 말한(말하려고 넣은) 쪽
        private bool _heardLeft, _heardRight;   // 실제로 소리로 나간 쪽 — 안 들린 차를 "비었어"라고 하지 않는다
        private bool _saidTwoLeft, _saidTwoRight;
        private double? _clearLeft, _clearRight;
        private double _lastCall;
        private bool _stillSaid;

        /// <summary>옆에 차가 있거나 아직 비었다고 말하기 전 — 급하지 않은 말은 기다린다.</summary>
        public bool Busy
        {
            get { lock (_gate) return _saidLeft || _saidRight; }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _left = _right = _saidLeft = _saidRight = _heardLeft = _heardRight = false;
                _saidTwoLeft = _saidTwoRight = _stillSaid = false;
                _clearLeft = _clearRight = null;
            }
        }

        /// <param name="left">왼쪽 차 수 (0..2)</param>
        /// <param name="right">오른쪽 차 수 (0..2)</param>
        public void Tick(double now, int left, int right, EventBus bus)
        {
            string pool = null, side = null;
            bool still = false;
            lock (_gate)
            {
                _left = left > 0;
                _right = right > 0;
                if (left < 2)
                    _saidTwoLeft = false;
                if (right < 2)
                    _saidTwoRight = false;
                if (_left)
                    _clearLeft = null;
                if (_right)
                    _clearRight = null;

                if ((_left && !_saidLeft) || (_right && !_saidRight))
                {
                    if (_left && _right)
                        pool = "alongside_both";
                    else if (_left)
                        pool = left >= 2 ? "spot_two_left" : "spot_left";
                    else
                        pool = right >= 2 ? "spot_two_right" : "spot_right";
                    _saidLeft |= _left;
                    _saidRight |= _right;
                    _saidTwoLeft = left >= 2;
                    _saidTwoRight = right >= 2;
                    _stillSaid = false;
                }
                else if (left >= 2 && !_saidTwoLeft && !_right)
                {
                    _saidTwoLeft = true;
                    pool = "spot_two_left";
                }
                else if (right >= 2 && !_saidTwoRight && !_left)
                {
                    _saidTwoRight = true;
                    pool = "spot_two_right";
                }
                else
                {
                    bool goneLeft = Gone(now, _saidLeft, _left, ref _clearLeft);
                    bool goneRight = Gone(now, _saidRight, _right, ref _clearRight);
                    // 양쪽이 거의 같이 비면 한 번에 — 나머지 한쪽이 곧 확정되니 기다린다
                    bool waitOther = (goneLeft && _saidRight && !_right && !goneRight)
                                     || (goneRight && _saidLeft && !_left && !goneLeft);
                    if ((goneLeft || goneRight) && !waitOther)
                    {
                        bool say = (goneLeft && _heardLeft) || (goneRight && _heardRight);
                        if (goneLeft && goneRight)
                            pool = "spot_clear_all";
                        else
                        {
                            pool = "side_clear";
                            side = goneLeft ? "left" : "right";
                        }
                        if (goneLeft)
                        {
                            _saidLeft = _heardLeft = false;
                            _clearLeft = null;
                        }
                        if (goneRight)
                        {
                            _saidRight = _heardRight = false;
                            _clearRight = null;
                        }
                        _stillSaid = false;
                        if (!say)
                            pool = null;
                    }
                    else if ((_left || _right)
                             && now - _lastCall >= (_stillSaid ? StillEverySec : StillFirstSec))
                    {
                        still = true;
                        _stillSaid = true;
                        pool = _left && _right ? "spot_still_both" : _left ? "spot_still_left" : "spot_still_right";
                    }
                }
                if (pool == null)
                    return;
                _lastCall = now;
            }
            Push(bus, pool, side, still);
        }

        private static bool Gone(double now, bool said, bool occupied, ref double? since)
        {
            if (!said || occupied)
                return false;
            if (!since.HasValue)
                since = now;
            return now - since.Value >= ClearHoldSec;
        }

        private void Push(EventBus bus, string pool, string side, bool still)
        {
            bool clear = pool == "side_clear" || pool == "spot_clear_all";
            bool wantLeft = pool == "alongside_both" || pool.EndsWith("left", StringComparison.Ordinal)
                            || pool.EndsWith("both", StringComparison.Ordinal);
            bool wantRight = pool == "alongside_both" || pool.EndsWith("right", StringComparison.Ordinal)
                             || pool.EndsWith("both", StringComparison.Ordinal);
            var ev = new RadioEvent
            {
                Type = still ? EventTypes.SideStill : EventTypes.SideSpotter,
                Priority = still ? Priority.High : Priority.Critical,
                DedupKey = "side_" + pool + side,
                Tone = clear || still ? "casual" : "urgent",
                Ttl = still ? 1.0 : 2.5,
            };
            ev.Data["pool"] = pool;
            ev.FallbackPool = pool == "spot_two_left" ? "spot_left" : pool == "spot_two_right" ? "spot_right"
                : pool == "spot_clear_all" ? "pass_complete" : null;
            if (side != null)
                ev.Data["side"] = side;
            ev.ValidFn = () =>
            {
                lock (_gate)
                {
                    if (clear)
                    {
                        // 그새 다시 붙었으면 틀린 말 — 붙음 콜이 따로 나간다
                        return side == "left" ? !_left : side == "right" ? !_right : !_left && !_right;
                    }
                    bool ok = _left == wantLeft && _right == wantRight;
                    if (ok)
                    {
                        _heardLeft |= wantLeft;
                        _heardRight |= wantRight;
                    }
                    else if (!still)
                    {
                        // 말하기 전에 바뀌었다 — 안 들린 쪽은 말하지 않은 것으로 되돌려 지금 상태로 다시 부른다
                        if (!_heardLeft)
                            _saidLeft = false;
                        if (!_heardRight)
                            _saidRight = false;
                    }
                    return ok;
                }
            };
            bus.Push(ev);
        }
    }
}
