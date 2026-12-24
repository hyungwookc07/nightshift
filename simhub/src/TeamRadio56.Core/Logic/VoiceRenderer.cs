using System;
using System.Collections.Generic;
using System.Globalization;
using TeamRadio56.Core.Telemetry;

namespace TeamRadio56.Core.Logic
{
    /// <summary>
    /// voice.py VoiceGenerator의 비-LLM 경로 포팅 — 이벤트 → 멘트 텍스트.
    ///
    /// 긴급 콜은 변형 풀에서 즉시, 비긴급은 템플릿 폴백을 쓴다.
    /// (LLM 멘트/브리지는 파이썬 단독 앱 전용 — 플러그인에는 없다.)
    /// </summary>
    public sealed class VoiceRenderer
    {
        private readonly PhrasePool _pool;

        public VoiceRenderer(PhrasePool pool = null)
        {
            _pool = pool ?? new PhrasePool();
        }

        public PhrasePool Pool
        {
            get { return _pool; }
        }

        /// <summary>(멘트 텍스트, 소스). 텍스트 null이면 침묵.</summary>
        public KeyValuePair<string, string> TextFor(RadioEvent ev)
        {
            if (!string.IsNullOrEmpty(ev.Message))
            {
                string src = ev.Type == EventTypes.BridgeFollowup ? "llm" : "composed";
                return new KeyValuePair<string, string>(ev.Message, src);
            }
            string text = Render(ev);
            return new KeyValuePair<string, string>(text, text != null ? "cache" : "none");
        }

        /// <summary>
        /// 변형 풀(랜덤)을 안 쓰는 렌더러 — voice.py DETERMINISTIC_TYPES와 같은 집합.
        /// </summary>
        public static readonly string[] DeterministicTypes =
        {
            EventTypes.GapComment, EventTypes.PaceComment, EventTypes.LapAnalysis,
            EventTypes.StintBriefing, EventTypes.RivalPit, EventTypes.RivalPace,
            EventTypes.TyreWarning, EventTypes.RaceMilestone,
        };

        /// <summary>
        /// voice.render_deterministic 대응 — 리플레이 'say' 대조용. 조립 멘트
        /// (Message 있음)나 대상 밖 타입은 null.
        /// </summary>
        public string RenderDeterministic(RadioEvent ev)
        {
            if (!string.IsNullOrEmpty(ev.Message)
                || Array.IndexOf(DeterministicTypes, ev.Type) < 0)
                return null;
            // 마지막 랩은 변형 풀 (랜덤) — 'say' 대조 대상이 아니다 (voice.render_deterministic)
            if (ev.Type == EventTypes.RaceMilestone && GetStr(ev.Data, "pool").Length > 0)
                return null;
            return Render(ev);
        }

        private string Render(RadioEvent ev)
        {
            Dictionary<string, object> d = ev.Data;
            string tone = ev.Tone ?? "casual";
            string poolKey;
            Dictionary<string, string> slots;
            if (PoolCall(ev, out poolKey, out slots))
                return _pool.Pick(poolKey, slots, tone);
            switch (ev.Type)
            {
                case EventTypes.RaceMilestone:
                {
                    object rm;
                    if (d == null || !d.TryGetValue("remaining_min", out rm) || rm == null)
                        return null;
                    int m = GetInt(d, "remaining_min", 0);
                    if (m >= 60)
                    {
                        int h = m / 60;
                        return Messages.Get("milestone_hours", "h", h,
                            "s", (h > 1 && !Messages.IsKo) ? "s" : "");
                    }
                    return Messages.Get("milestone_minutes", "m", m);
                }
                case EventTypes.LapAnalysis:
                {
                    // 연료 상태를 통째로 실어 피트 불필요면 키가 있고 값이 null —
                    // 파이썬 d.get(...) is not None과 같게 null도 침묵
                    object pw;
                    // 100랩 이상 창은 무의미한 값 — 침묵
                    if (d != null && d.TryGetValue("pit_window_laps", out pw) && pw != null
                        && SpeechDomain.PitWindowOk(GetInt(d, "pit_window_laps", 0)))
                    {
                        return Messages.Get("pit_window",
                            "n", Messages.LapsText(GetInt(d, "pit_window_laps", 0)));
                    }
                    return null;
                }
                case EventTypes.StintBriefing:
                    return Messages.Get("stint_brief");
                case EventTypes.RivalPit:
                {
                    string rel = Messages.Get(GetStr(d, "rel") == "앞"
                        ? "rival_rel_ahead" : "rival_rel_behind");
                    string baseText = Messages.Get("rival_pit_base",
                        "rel", rel, "p", GetInt(d, "their_class_place", 0));
                    if (GetBool(d, "undercut_risk"))
                        return baseText + Messages.Get("rival_pit_undercut");
                    return baseText + Messages.Get("rival_pit_gap");
                }
                case EventTypes.RivalPace:
                {
                    double diff = GetDouble(d, "diff", 0);
                    int laps = GetInt(d, "laps", 0);
                    if (GetStr(d, "mode") == "catch")
                    {
                        return Messages.Get("rival_catch",
                            "diff", diff, "laps", Messages.LapsText(laps));
                    }
                    return Messages.Get("rival_defend",
                        "diff", diff, "laps", Messages.LapsText(laps));
                }
                case EventTypes.TyreWarning:
                {
                    string kind = GetStr(d, "kind");
                    if (kind == "temp_imbalance")
                    {
                        return Messages.Get("tyre_hot",
                            "wheel", Messages.WheelDisplay(GetStr(d, "hot_wheel")),
                            "delta", GetDouble(d, "delta", 0));
                    }
                    if (kind == "wear")
                    {
                        return Messages.Get("tyre_wear",
                            "wheel", Messages.WheelDisplay(GetStr(d, "wheel")),
                            "laps", Messages.LapsText(GetDouble(d, "laps_left", 0)));
                    }
                    return null;
                }
                case EventTypes.PaceComment:
                {
                    double delta = Math.Abs(GetDouble(d, "delta", 0));
                    if (GetStr(d, "direction") == "slower")
                        return Messages.Get("pace_lost", "delta", delta);
                    return Messages.Get("pace_quick", "delta", delta);
                }
                case EventTypes.GapComment:
                {
                    double rate = GetDouble(d, "rate", 0);
                    double gap = GetDouble(d, "gap", 0);
                    string gapS = Messages.SecondsText(gap);   // 단위 포함
                    if (GetStr(d, "who") == "behind")
                    {
                        if (rate <= -0.15)
                        {
                            return Messages.Get("gap_behind_closing",
                                "rate", Math.Abs(rate), "gap", gapS);
                        }
                        if (rate >= 0.15)
                            return Messages.Get("gap_behind_opening", "gap", gapS);
                        return Messages.Get("gap_behind_holding", "gap", gapS);
                    }
                    if (rate <= -0.15)
                    {
                        return Messages.Get("gap_ahead_closing",
                            "rate", Math.Abs(rate), "gap", gapS);
                    }
                    if (rate >= 0.15)
                        return Messages.Get("gap_ahead_opening", "gap", gapS);
                    return Messages.Get("gap_ahead_holding", "gap", gapS);
                }
                default:
                    return null;    // 렌더러 없는 이벤트 (LLM 전용 등) — 침묵
            }
        }

        /// <summary>
        /// 변형 풀 콜의 (풀 키, 슬롯) — 클램프·이산화까지. 풀 콜이 아니거나 풀 지정이
        /// 없으면 false. 렌더러와 커버리지 퍼즈가 같이 쓴다 (voice.py VoiceGenerator.pool_call).
        /// </summary>
        public static bool PoolCall(RadioEvent ev, out string key,
                                    out Dictionary<string, string> slots)
        {
            Dictionary<string, object> d = ev.Data;
            key = null;
            slots = null;
            switch (ev.Type)
            {
                case EventTypes.TrafficApproach:
                {
                    int g = Clamp(GetInt(d, "gap_sec", 4), 1, 6);
                    string cls = Messages.ClassDisplay(GetStr(d, "cls"));
                    if (cls.Length == 0)
                    {
                        // 클래스를 모르는 빠른 차(관측 페이스로 판정) — 클래스 이름 없는 풀
                        key = "traffic_approach_any";
                        slots = new Dictionary<string, string> { { "gap", Messages.GapSlot(g) } };
                        return true;
                    }
                    key = "traffic_approach";
                    slots = new Dictionary<string, string>
                    {
                        { "cls", cls },
                        { "gap", Messages.GapSlot(g) },
                    };
                    return true;
                }
                case EventTypes.TrafficClose:
                case EventTypes.TrafficUpdate:
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>
                    {
                        { "cls", Messages.ClassDisplay(GetStr(d, "cls")) },
                    };
                    return key.Length > 0;
                case EventTypes.FuelCritical:
                case EventTypes.FuelWarning:
                {
                    // 파이썬 int()는 절사 — 반올림하면 슬롯이 어긋난다.
                    // 슬롯 값이 단위를 품는다 ("1 lap"/"3 laps") — 복수형 실수 방지
                    int laps = (int)Math.Min(Math.Max(GetDouble(d, "fuel_laps", 2), 1), 4);
                    key = ev.Type;
                    slots = new Dictionary<string, string>
                    {
                        { "fuel_laps", Messages.FuelSlot(laps) },
                    };
                    return true;
                }
                case EventTypes.PitCall:
                case EventTypes.Damage:
                case EventTypes.Penalty:
                    key = ev.Type;
                    slots = new Dictionary<string, string>();
                    return true;
                case EventTypes.RaceStart:
                case EventTypes.Fcy:
                case EventTypes.FcyPitOpen:
                case EventTypes.GreenFlag:
                case EventTypes.PitLimiter:
                case EventTypes.BlueFlag:
                case EventTypes.LocalYellow:
                case EventTypes.RepairFlag:
                case EventTypes.OneToGreen:
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>();
                    return key.Length > 0;
                case EventTypes.Spotter:
                case EventTypes.SideSpotter:
                case EventTypes.SideStill:
                case EventTypes.IncidentAhead:
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>
                    {
                        { "side", Messages.SideSlot(GetStr(d, "side")) },
                    };
                    return key.Length > 0;
                case EventTypes.RaceEnd:
                {
                    // 실제 클래스 순위 그대로 (예전엔 8로 잘려 P12가 "P8"로 나갔다) — 등급 풀은
                    // RaceEnd.FinishCall이 정하고, 범위 밖 순위는 숫자 없는 race_end_plain
                    key = GetStr(d, "pool");
                    if (key.Length == 0)
                        key = "race_end_plain";
                    slots = new Dictionary<string, string>
                    {
                        { "place", Math.Max(GetInt(d, "class_place", 1), 1)
                            .ToString(CultureInfo.InvariantCulture) },
                        { "gained", GetInt(d, "gained", 0).ToString(CultureInfo.InvariantCulture) },
                    };
                    return true;
                }
                case EventTypes.PositionChange:
                {
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>
                    {
                        { "place", Math.Max(GetInt(d, "class_place", 1), 1)
                            .ToString(CultureInfo.InvariantCulture) },
                    };
                    return key.Length > 0;
                }
                case EventTypes.RaceMilestone:
                case EventTypes.CooldownLap:
                case EventTypes.PostRacePit:
                    // 마지막 랩(final_lap/final_lap_lead)과 체커 뒤 콜 — 분석기가 풀 지정
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>();
                    return key.Length > 0;
                case EventTypes.RaceSummary:
                    key = GetStr(d, "pool");
                    slots = new Dictionary<string, string>
                    {
                        { "nth", Messages.OrdinalWord(GetInt(d, "rank", 0)) },
                    };
                    return key.Length > 0;
                default:
                    return false;
            }
        }

        // -- 데이터 헬퍼 ------------------------------------------------------

        private static string F1(double v)
        {
            return Messages.PyFixed(v, 1);
        }

        private static string F0(double v)
        {
            return Messages.PyFixed(v, 0);
        }

        /// <summary>Messages.SecondsText 위임 (기존 호출부 호환).</summary>
        internal static string SecondsText(double sec)
        {
            return Messages.SecondsText(sec);
        }

        /// <summary>Messages.LapsText 위임 (기존 호출부 호환).</summary>
        internal static string LapsText(double n)
        {
            return Messages.LapsText(n);
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null
                ? v.ToString() : "";
        }

        private static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null)
                return def;
            try
            {
                return Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return def;
            }
        }

        private static double GetDouble(Dictionary<string, object> d, string key, double def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null)
                return def;
            try
            {
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return def;
            }
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null)
                return false;
            if (v is bool b)
                return b;
            try
            {
                return Convert.ToBoolean(v, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// voice.py iter_pregen_texts 포팅 — 사전 캐시 대상 (톤, 텍스트) 전체 열거.
    /// 런타임 렌더러와 동일한 슬롯 조합이어야 캐시가 히트한다.
    /// 파이썬과의 집합 비교로 멘트 데이터/슬롯 포매팅 포팅을 검증한다.
    /// </summary>
    public static class PregenTexts
    {
        public static IEnumerable<KeyValuePair<string, string>> Enumerate(PhrasePool pool)
        {
            // 클래스 호칭 전부 — 모르는 클래스는 {cls} 없는 변형만 말하므로(LinesFor) 빈 호칭
            // 조합은 만들지 않는다 (voice.iter_pregen_texts)
            string[] classes = Messages.AllClassDisplays();

            var slotValues = new List<KeyValuePair<string, List<Dictionary<string, string>>>>();

            var approach = new List<Dictionary<string, string>>();
            foreach (string c in classes)
            {
                if (c.Length == 0)
                    continue;
                for (int g = 1; g <= 6; g++)
                {
                    approach.Add(new Dictionary<string, string>
                    {
                        { "cls", c },
                        { "gap", Messages.GapSlot(g) },
                    });
                }
            }
            Add(slotValues, "traffic_approach", approach);
            var approachAny = new List<Dictionary<string, string>>();
            for (int g = 1; g <= 6; g++)
                approachAny.Add(new Dictionary<string, string> { { "gap", Messages.GapSlot(g) } });
            Add(slotValues, "traffic_approach_any", approachAny);
            Add(slotValues, "alongside", Empty());
            Add(slotValues, "alongside_left", Empty());
            Add(slotValues, "alongside_right", Empty());
            Add(slotValues, "nearby_behind", PerClass(classes));
            Add(slotValues, "pass_complete", PerClass(classes));
            Add(slotValues, "dropped", PerClass(classes));
            Add(slotValues, "backmarker_ahead", PerClass(classes));
            Add(slotValues, "blue_flag", Empty());
            Add(slotValues, "alongside_both", Empty());
            Add(slotValues, "side_clear", Sides());
            Add(slotValues, "fuel_warning", FuelSlots());
            Add(slotValues, "fuel_critical", FuelSlots());
            Add(slotValues, "pit_call", Empty());
            Add(slotValues, "damage", Empty());
            Add(slotValues, "penalty", Empty());
            Add(slotValues, "race_start", Empty());
            Add(slotValues, "fcy_start", Empty());
            Add(slotValues, "fcy_pit_open", Empty());
            Add(slotValues, "green_flag", Empty());
            Add(slotValues, "pit_limiter", Empty());
            // iRacing 전용 — RaceControlAnalyzer가 iRacing 스냅샷에서만 낸다
            Add(slotValues, "caution_start", Empty());
            Add(slotValues, "caution_pits_open", Empty());
            Add(slotValues, "local_yellow", Empty());
            Add(slotValues, "repair_flag", Empty());
            Add(slotValues, "one_to_green", Empty());
            Add(slotValues, "spot_left", Empty());
            Add(slotValues, "spot_right", Empty());
            Add(slotValues, "spot_two_left", Empty());
            Add(slotValues, "spot_two_right", Empty());
            Add(slotValues, "spot_still_left", Empty());
            Add(slotValues, "spot_still_right", Empty());
            Add(slotValues, "spot_still_both", Empty());
            Add(slotValues, "spot_clear_all", Empty());
            Add(slotValues, "incident_ahead", Empty());
            Add(slotValues, "incident_ahead_multi", Empty());
            // 마지막 랩 · 체커 · 체커 뒤 — 숫자 없는(또는 몇 개뿐인) 풀은 통문장.
            // 순위·계단 수가 들어가는 등급과 순위 변동은 문장 조립 (PregenSentences.SegmentPoolSlots)
            Add(slotValues, "final_lap", Empty());
            Add(slotValues, "final_lap_lead", Empty());
            Add(slotValues, "race_end_win", Empty());
            Add(slotValues, "race_end_class_win", Empty());
            Add(slotValues, "race_end_podium", Range("place", 2, 3));
            Add(slotValues, "race_end_plain", Empty());
            Add(slotValues, "cooldown_lap", Empty());
            Add(slotValues, "cooldown_lap_traffic", Empty());
            Add(slotValues, "cooldown_lap_faster", Empty());
            Add(slotValues, "race_summary_fastest", Empty());
            Add(slotValues, "race_summary_fastest_class", Empty());
            Add(slotValues, "race_summary_pace", Nth());
            Add(slotValues, "race_summary_pace_class", Nth());
            Add(slotValues, "race_summary_debrief", Empty());
            Add(slotValues, "post_race_pit", Empty());

            foreach (KeyValuePair<string, List<Dictionary<string, string>>> entry in slotValues)
            {
                string[] tones = Array.IndexOf(CasualOnlyPools, entry.Key) >= 0
                    ? new[] { "casual" } : new[] { "casual", "urgent" };
                foreach (string tone in tones)
                {
                    foreach (string phrase in pool.Lines(entry.Key, tone))
                    {
                        foreach (Dictionary<string, string> slots in entry.Value)
                        {
                            string text = PhrasePool.Format(phrase, slots);
                            if (text != null)
                            {
                                yield return
                                    new KeyValuePair<string, string>(tone, text);
                            }
                        }
                    }
                }
            }
            foreach (KeyValuePair<string, string> item in ComposedWhole())
                yield return item;
        }

        /// <summary>
        /// 분석기가 늘 casual 톤으로 내는 풀 — urgent 폴백 클립을 만들지 않는다
        /// (voice.CASUAL_ONLY_POOLS).
        /// </summary>
        internal static readonly string[] CasualOnlyPools =
        {
            "final_lap", "final_lap_lead", "race_end_win", "race_end_class_win", "race_end_podium",
            "race_end_plain", "cooldown_lap", "cooldown_lap_traffic", "cooldown_lap_faster",
            "race_summary_fastest", "race_summary_fastest_class", "race_summary_pace",
            "race_summary_pace_class", "race_summary_debrief", "post_race_pit",
            "spot_still_left", "spot_still_right", "spot_still_both", "spot_clear_all",
        };

        private static List<Dictionary<string, string>> Nth()
        {
            return new List<Dictionary<string, string>>
            {
                new Dictionary<string, string> { { "nth", Messages.OrdinalWord(2) } },
                new Dictionary<string, string> { { "nth", Messages.OrdinalWord(3) } },
            };
        }

        // 페널티 콜 열거 — RaceControlAnalyzer.ParsePenalty가 내는 값 전체
        // (reason ""은 사유 미상). voice.py PEN_KINDS/PEN_REASONS와 일치.
        internal static readonly string[] PenaltyKinds =
            { "drive-through", "stop-and-go", "time penalty", "penalty" };
        internal static readonly string[] PenaltyReasons =
        {
            "", "pit lane speeding", "track limits", "yellow flag infringement",
            "start infringement", "contact", "blocking", "unsafe rejoin",
        };

        /// <summary>
        /// voice.py iter_composed_whole_texts 미러 — 분석기가 조립하는 문장 중
        /// 경우의 수가 작은 것을 통째로 사전 생성.
        /// </summary>
        public static IEnumerable<KeyValuePair<string, string>> ComposedWhole()
        {
            for (int n = 0; n <= 40; n++)
                yield return Casual(Messages.Get("pit_window", "n", Messages.LapsText(n)));
            foreach (string rel in new[] { "ahead", "behind" })
            {
                // RivalAnalyzer: undercut_risk == (뒤차가 먼저 피트)
                string tail = Messages.Get(rel == "behind"
                    ? "rival_pit_undercut" : "rival_pit_gap");
                for (int p = 1; p <= 30; p++)
                {
                    yield return Casual(Messages.Get("rival_pit_base",
                        "rel", Messages.Get("rival_rel_" + rel), "p", p) + tail);
                }
            }
            var renderer = new VoiceRenderer(new PhrasePool(new Random(0)));
            foreach (int m in RaceControlAnalyzer.MilestonesMin)
            {
                yield return Casual(renderer.RenderDeterministic(new RadioEvent
                {
                    Type = EventTypes.RaceMilestone,
                    Data = new Dictionary<string, object> { { "remaining_min", m } },
                }));
            }
            foreach (string key in new[] { "stint_brief", "pen_clear",
                                           "dmg_no_effect", "report_marks",
                                           "report_clean", "align_mild" })
                yield return Casual(Messages.Get(key));
            for (int i = 0; i < 4; i++)
            {
                yield return Casual(Messages.Get("slow_puncture", "wheel", Messages.WheelName(i)));
                yield return Casual(Messages.Get("puncture_now", "wheel", Messages.WheelName(i)));
            }
            foreach (string what in new[] { "engine_what_water", "engine_what_oil",
                                            "engine_what_engine" })
                yield return Casual(Messages.Get("engine_warn", "what", Messages.Get(what)));

            for (int n = 1; n <= 3; n++)
                yield return Urgent(Messages.Get("sector_yellow", "n", n));
            yield return Urgent(Messages.Get("stopped_hazard"));
            for (int i = 0; i < 4; i++)
                yield return Urgent(Messages.Get("wheel_gone", "wheel", Messages.WheelName(i)));
            foreach (string key in new[] { "part_detached_rear", "part_detached",
                                           "align_severe", "rear_instab" })
                yield return Urgent(Messages.Get(key));
            foreach (string kind in PenaltyKinds)
            {
                foreach (string reason in PenaltyReasons)
                    yield return Urgent(Messages.PenaltyText(kind, reason));
            }
        }

        private static KeyValuePair<string, string> Casual(string text)
        {
            return new KeyValuePair<string, string>("casual", text);
        }

        private static KeyValuePair<string, string> Urgent(string text)
        {
            return new KeyValuePair<string, string>("urgent", text);
        }

        private static void Add(
            List<KeyValuePair<string, List<Dictionary<string, string>>>> list,
            string key, List<Dictionary<string, string>> combos)
        {
            list.Add(new KeyValuePair<string, List<Dictionary<string, string>>>(key, combos));
        }

        private static List<Dictionary<string, string>> Empty()
        {
            return new List<Dictionary<string, string>>
            {
                new Dictionary<string, string>(),
            };
        }

        private static List<Dictionary<string, string>> PerClass(string[] classes)
        {
            var list = new List<Dictionary<string, string>>();
            foreach (string c in classes)
                list.Add(new Dictionary<string, string> { { "cls", c } });
            return list;
        }

        private static List<Dictionary<string, string>> Sides()
        {
            return new List<Dictionary<string, string>>
            {
                new Dictionary<string, string> { { "side", Messages.SideSlot("left") } },
                new Dictionary<string, string> { { "side", Messages.SideSlot("right") } },
            };
        }

        private static List<Dictionary<string, string>> FuelSlots()
        {
            var list = new List<Dictionary<string, string>>();
            for (int n = 1; n <= 4; n++)
            {
                list.Add(new Dictionary<string, string>
                {
                    { "fuel_laps", Messages.FuelSlot(n) },
                });
            }
            return list;
        }

        private static List<Dictionary<string, string>> Range(string key, int lo, int hi)
        {
            var list = new List<Dictionary<string, string>>();
            for (int n = lo; n <= hi; n++)
            {
                list.Add(new Dictionary<string, string>
                {
                    { key, n.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                });
            }
            return list;
        }
    }

    /// <summary>
    /// voice.py iter_pregen_sentences 미러 — 문장 단위 사전 생성 대상 (톤, 문장).
    /// 실제 멘트를 슬롯 도메인 전체에 대해 렌더한 뒤 SplitSentences로 쪼갠다
    /// (중복 제거). en 전용. 도메인 상수는 파이썬 SEG_*와 값이 같아야 한다 —
    /// replay-check가 집합을 diff한다.
    /// </summary>
    public static class PregenSentences
    {
        // 도메인 상수는 SpeechDomain이 단일 출처 — 옛 이름은 별칭
        public static readonly double[] SegGaps = SpeechDomain.SegGaps;
        public static readonly double[] SegRates = SpeechDomain.SegRates;
        public static readonly double[] SegPace = SpeechDomain.SegPace;
        public static readonly double[] SegRivalDiff = SpeechDomain.SegRivalDiff;
        public const int SegRivalLapsMin = SpeechDomain.RivalLapsMin, SegRivalLapsMax = SpeechDomain.RivalLapsMax;
        public const int SegTyreHotMin = SpeechDomain.SegTyreHotMin, SegTyreHotMax = SpeechDomain.SegTyreHotMax;
        public const int SegTyreLapsMin = SpeechDomain.SegTyreLapsMin, SegTyreLapsMax = SpeechDomain.SegTyreLapsMax;
        public static readonly string[] SegMultiClasses = SpeechDomain.MultiClasses;

        /// <summary>
        /// 다중 차량 종합의 차 이름 전부 — 클래스 호칭(지금 언어) + 모르는 클래스의 중립어
        /// (voice._multi_class_names). en은 SegMultiClasses와 같은 값·순서.
        /// </summary>
        public static string[] MultiClassNames()
        {
            var names = new List<string>(Messages.AllClassDisplays());
            names.Add(Messages.Get("multi_car"));
            return names.ToArray();
        }
        public const int SegMultiMaxCars = SpeechDomain.MultiMaxCars;
        public const int SegDentMaxZones = SpeechDomain.DentMaxZones;
        // 2단계 — 차량 상태/연료 세이브/세션 브리핑
        public const int SegWingMmMin = SpeechDomain.SegWingMmMin, SegWingMmMax = SpeechDomain.SegWingMmMax;
        public const int SegBrakeTMin = SpeechDomain.SegBrakeTMin, SegBrakeTMax = SpeechDomain.SegBrakeTMax,
                         SegBrakeTStep = SpeechDomain.SegBrakeTStep;
        public static readonly double[] SegRepair = SpeechDomain.SegRepair;
        public static readonly double[] SegFuelTarget = SpeechDomain.SegFuelTarget;
        public static readonly double[] SegFuelSave = SpeechDomain.SegFuelSave;
        public const int SegBriefMinutesMax = SpeechDomain.BriefMinutesMax;   // BriefLengthText가 126개 값으로 묶는다
        public const int SegBriefLapsMax = SpeechDomain.BriefLapsMax;
        public const int SegBriefCarsMin = SpeechDomain.BriefCarsMin, SegBriefCarsMax = SpeechDomain.BriefCarsMax;
        public const int SegBriefPosMax = SpeechDomain.BriefPosMax;
        public const int SegBriefTempMax = SpeechDomain.BriefTempMax;
        public const int SegBriefFuelMax = SpeechDomain.BriefFuelMax;

        /// <summary>음성 팩에 들어가는 문장 단계 (voice.PACK_TIERS) — 덤프·CountMissing 기본값.</summary>
        public const int PackMaxTier = 3;

        /// <summary>
        /// maxTier 이하 단계의 (톤, 문장). 3단계는 HUD 대체 리포트(랩타임·상황).
        /// </summary>
        public static IEnumerable<KeyValuePair<string, string>> Enumerate(
            int maxTier = PackMaxTier)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (maxTier >= 1)
            {
                foreach (KeyValuePair<string, string> m in Tier1Messages())
                {
                    foreach (string s in Messages.SplitSentences(m.Value))
                    {
                        if (seen.Add(m.Key + "\t" + s))
                            yield return new KeyValuePair<string, string>(m.Key, s);
                    }
                }
            }
            if (maxTier >= 2)
            {
                foreach (KeyValuePair<string, string> m in Tier2Messages())
                {
                    foreach (string s in Messages.SplitSentences(m.Value))
                    {
                        if (seen.Add(m.Key + "\t" + s))
                            yield return new KeyValuePair<string, string>(m.Key, s);
                    }
                }
            }
            if (maxTier >= 3)
            {
                foreach (KeyValuePair<string, string> m in Tier3Messages())
                {
                    foreach (string s in Messages.SplitSentences(m.Value))
                    {
                        if (seen.Add(m.Key + "\t" + s))
                            yield return new KeyValuePair<string, string>(m.Key, s);
                    }
                }
            }
        }

        /// <summary>1단계 도메인의 전체 멘트 (분할 전).</summary>
        private static IEnumerable<KeyValuePair<string, string>> Tier1Messages()
        {
            // 갭 — VoiceRenderer GapComment
            foreach (double g in SegGaps)
            {
                string gs = Messages.SecondsText(g);
                foreach (string who in new[] { "behind", "ahead" })
                {
                    yield return C(Messages.Get("gap_" + who + "_opening", "gap", gs));
                    yield return C(Messages.Get("gap_" + who + "_holding", "gap", gs));
                    foreach (double r in SegRates)
                        yield return C(Messages.Get("gap_" + who + "_closing", "rate", r, "gap", gs));
                }
            }
            // 페이스 — PaceComment
            foreach (double d in SegPace)
            {
                yield return C(Messages.Get("pace_lost", "delta", d));
                yield return C(Messages.Get("pace_quick", "delta", d));
            }
            // 라이벌 페이스 — RivalPace
            foreach (double d in SegRivalDiff)
            {
                for (int n = SegRivalLapsMin; n <= SegRivalLapsMax; n++)
                {
                    yield return C(Messages.Get("rival_catch", "diff", d, "laps", Messages.LapsText(n)));
                    yield return C(Messages.Get("rival_defend", "diff", d, "laps", Messages.LapsText(n)));
                }
            }
            // 타이어 — TyreWarning
            for (int i = 0; i < 4; i++)
            {
                for (int d = SegTyreHotMin; d <= SegTyreHotMax; d++)
                    yield return C(Messages.Get("tyre_hot", "wheel", Messages.WheelName(i), "delta", d));
                for (int n = SegTyreLapsMin; n <= SegTyreLapsMax; n++)
                {
                    yield return C(Messages.Get("tyre_wear",
                        "wheel", Messages.WheelName(i), "laps", Messages.LapsText(n)));
                }
            }
            // 데미지 리포트 — HealthAnalyzer.DamageReport (문제 하나 = 한 문장)
            var wheels = new List<string>();
            for (int i = 0; i < 4; i++)
                wheels.Add(Messages.WheelName(i));
            var problems = new List<string>();
            for (int k = 1; k <= 4; k++)
            {
                foreach (List<string> sub in Combinations(wheels, k))
                {
                    problems.Add(Messages.Get("item_wheel_damage", "names", Messages.AndList(sub)));
                    problems.Add(Messages.Get("item_puncture", "names", Messages.AndList(sub)));
                }
            }
            foreach (string w in wheels)
                problems.Add(Messages.Get("item_losing_pressure", "name", w));
            var zones = new List<string>();
            foreach (string z in HealthAnalyzer.DentZones)
                zones.Add(Messages.ZoneDisplay(z));
            for (int k = 1; k <= SegDentMaxZones; k++)
            {
                foreach (List<string> sub in Combinations(zones, k))
                    problems.Add(Messages.Get("item_heavy_body", "zones", Messages.AndList(sub)));
            }
            problems.Add(Messages.Get("item_heavy_body_all"));
            foreach (string p in problems)
            {
                foreach (string adv in new[] { "report_advice_box", "report_advice_keep" })
                {
                    yield return C(Messages.Get("report_problems",
                        "problems", Messages.JoinProblems(new[] { p }),
                        "advice", Messages.Get(adv)));
                }
            }
            // 다중 차량 — TrafficAnalyzer.ComposeMulti (절 하나 = 한 문장)
            string[] multiClasses = MultiClassNames();
            foreach (string c in multiClasses)
            {
                foreach (string key in new[] { "multi_alongside_left", "multi_alongside_right",
                                               "multi_alongside" })
                    yield return U(Messages.Get(key, "cls", c) + ".");
            }
            yield return U(Messages.Get("multi_ahead_clear"));
            for (int k = 1; k <= SegMultiMaxCars; k++)
            {
                foreach (List<string> classes in Permutations(multiClasses, k))
                {
                    foreach (int[] counts in Counts(k, SegMultiMaxCars))
                    {
                        var pairs = new List<KeyValuePair<string, int>>();
                        for (int j = 0; j < k; j++)
                            pairs.Add(new KeyValuePair<string, int>(classes[j], counts[j]));
                        string names = Messages.MultiNames(pairs);
                        yield return U(Messages.Get("multi_behind", "names", names) + ".");
                        yield return U(Messages.Get("multi_closing", "names", names) + ".");
                    }
                }
            }
            yield return U(Messages.Get("multi_behind_many") + ".");
            yield return U(Messages.Get("multi_closing_many") + ".");
            // 피트 윈도우 41~99랩 / 라이벌 피트 P31~60 — 통문장 범위 밖은 문장 조립
            for (int n = SpeechDomain.SegPitWindowMin; n <= SpeechDomain.PitWindowMax; n++)
                yield return C(Messages.Get("pit_window", "n", Messages.LapsText(n)));
            foreach (string rel in new[] { "ahead", "behind" })
            {
                string tail = Messages.Get(rel == "behind" ? "rival_pit_undercut" : "rival_pit_gap");
                for (int p = SpeechDomain.SegRivalPitMin; p <= SpeechDomain.ClassPosMax; p++)
                {
                    yield return C(Messages.Get("rival_pit_base",
                        "rel", Messages.Get("rival_rel_" + rel), "p", p) + tail);
                }
            }
            // 체커 콜 등급·순위 변동 — 풀 줄 × 순위(·계단) 도메인 (톤 폴백 없이 그 톤의 줄만)
            var pool = new PhrasePool(new Random(0));
            foreach (KeyValuePair<string, List<Dictionary<string, string>>> entry in SegmentPoolSlots())
            {
                foreach (string tone in new[] { "casual", "urgent" })
                {
                    foreach (string phrase in pool.ExactLines(entry.Key, tone))
                    {
                        foreach (Dictionary<string, string> slots in entry.Value)
                            yield return new KeyValuePair<string, string>(tone, PhrasePool.Format(phrase, slots));
                    }
                }
            }
        }

        /// <summary>
        /// 문장 조립으로만 말하는 멘트 풀 × 슬롯 도메인 (voice._segment_pool_slots) — 체커 콜
        /// 등급은 4위~60위(1~3위는 통문장), 올라온 계단 2~56, 순위 변동은 1~60위.
        /// </summary>
        public static IEnumerable<KeyValuePair<string, List<Dictionary<string, string>>>> SegmentPoolSlots()
        {
            CultureInfo ic = CultureInfo.InvariantCulture;
            var gained = new List<Dictionary<string, string>>();
            for (int p = SpeechDomain.SegFinishPlaceMin; p <= SpeechDomain.SegFinishPlaceMax; p++)
            {
                for (int g = SpeechDomain.SegFinishGainedMin; g <= SpeechDomain.SegFinishGainedMax; g++)
                {
                    gained.Add(new Dictionary<string, string>
                    {
                        { "place", p.ToString(ic) }, { "gained", g.ToString(ic) },
                    });
                }
            }
            yield return Entry("race_end_gained", gained);
            foreach (string key in new[] { "race_end_held", "race_end_lost", "race_end_result" })
                yield return Entry(key, Places(SpeechDomain.SegFinishPlaceMin, SpeechDomain.SegFinishPlaceMax));
            foreach (string key in new[] { "position_up", "position_down" })
                yield return Entry(key, Places(1, SpeechDomain.ClassPosMax));
        }

        private static KeyValuePair<string, List<Dictionary<string, string>>> Entry(
            string key, List<Dictionary<string, string>> combos)
        {
            return new KeyValuePair<string, List<Dictionary<string, string>>>(key, combos);
        }

        private static List<Dictionary<string, string>> Places(int lo, int hi)
        {
            var list = new List<Dictionary<string, string>>();
            for (int p = lo; p <= hi; p++)
                list.Add(new Dictionary<string, string> { { "place", p.ToString(CultureInfo.InvariantCulture) } });
            return list;
        }

        /// <summary>2단계 도메인의 전체 멘트 (분할 전).</summary>
        private static IEnumerable<KeyValuePair<string, string>> Tier2Messages()
        {
            // 차량 상태 — HealthAnalyzer (윙/브레이크/수리 판단)
            for (int mm = SegWingMmMin; mm <= SegWingMmMax; mm++)
                yield return C(Messages.Get("wing_down", "mm", mm));
            for (int t = SegBrakeTMin; t <= SegBrakeTMax; t += SegBrakeTStep)
                yield return C(Messages.Get("brake_warn", "t", t));
            foreach (double d in SegRepair)
                yield return C(Messages.Get("repair_cost", "delta", d));
            yield return C(Messages.Get("repair_cost_big"));
            // 연료 세이브 — FuelAnalyzer SaveCoaching
            foreach (double target in SegFuelTarget)
            {
                foreach (double d in SegFuelSave)
                    yield return C(Messages.Get("fuel_save", "target", target, "delta", d));
            }
            // 세션 브리핑 — SessionBriefer.ComposeParts: 변형 그룹마다 모든 변형 × 슬롯 도메인
            // (슬롯은 그룹당 하나 — {length}/{cp}/{t:.0f}/{f:.0f}, 없으면 그대로)
            foreach (string key in Messages.VariantKeys())
            {
                foreach (string tpl in Messages.VariantTemplates(key))
                {
                    string name = SlotName(tpl);
                    if (name == null)
                    {
                        yield return C(tpl);
                        continue;
                    }
                    foreach (object x in BriefSlotDomain(name))
                        yield return C(Messages.Format(tpl, new[] { name, x }));
                }
            }
            for (int n = 1; n <= SegBriefLapsMax; n++)
                yield return C(n == 1 ? Messages.Get("brief_lap") : Messages.Get("brief_laps", "n", n));
            for (int n = SegBriefCarsMin; n <= SegBriefCarsMax; n++)
                yield return C(Messages.Get("brief_cars", "n", n));
            // 트레이닝 섹터 피드백 — 파이썬 training.LapCoach.feedback_text (C#엔 없는 기능이지만
            // 문장 집합은 같아야 팩 파일명 대조가 맞는다)
            foreach (int n in SpeechDomain.CoachSectors)
            {
                foreach (double d in SpeechDomain.SegCoach)
                {
                    yield return C(Messages.Get("coach_quicker_best", "n", n, "d", d));
                    yield return C(Messages.Get("coach_quicker", "n", n, "d", d));
                    yield return C(Messages.Get("coach_losing", "n", n, "d", d));
                }
            }
        }

        /// <summary>템플릿의 첫 슬롯 이름 ("{t:.0f}" → "t"), 없으면 null.</summary>
        private static string SlotName(string tpl)
        {
            int open = tpl.IndexOf('{');
            if (open < 0)
                return null;
            int close = tpl.IndexOf('}', open + 1);
            string field = tpl.Substring(open + 1, close - open - 1);
            int colon = field.IndexOf(':');
            return colon >= 0 ? field.Substring(0, colon) : field;
        }

        /// <summary>브리핑 변형 슬롯 → 사전 생성 도메인 (voice._brief_slot_domain).</summary>
        private static IEnumerable<object> BriefSlotDomain(string name)
        {
            switch (name)
            {
                case "length":
                    for (int m = 1; m <= SegBriefMinutesMax; m++)
                        yield return Messages.BriefLengthText(m);
                    break;
                case "cp":
                    for (int cp = 1; cp <= SegBriefPosMax; cp++)
                        yield return cp;
                    break;
                case "t":
                    for (int t = 1; t <= SegBriefTempMax; t++)
                        yield return t;
                    break;
                case "f":
                    for (int f = 1; f <= SegBriefFuelMax; f++)
                        yield return f;
                    break;
                case "eg":
                    for (int t10 = 1; t10 <= 99; t10++)
                        yield return Messages.GapCallText(t10 / 10.0);
                    for (int g = 10; g <= SpeechDomain.EngGapMax; g++)
                        yield return Messages.GapCallText(g);
                    break;
                case "et":
                    foreach (double d in SpeechDomain.SegEngTenths)
                        yield return Messages.TenthsText(d);
                    break;
                case "el":
                    for (int n = SegRivalLapsMin; n <= SegRivalLapsMax; n++)
                        yield return Messages.LapsText(n);
                    break;
                case "sf":
                    for (int n = SpeechDomain.EngSofMin; n <= SpeechDomain.EngSofMax; n += SpeechDomain.EngSofStep)
                        yield return n;
                    break;
                case "er":
                    foreach (int n in SpeechDomain.SegEngToGo)
                        yield return Messages.LapsText(n);
                    break;
                default:
                    throw new InvalidOperationException("브리핑 변형 슬롯 도메인 없음: " + name);
            }
        }

        /// <summary>3단계 — HUD 대체 리포트 (StatusReporter, 선택 기능).</summary>
        private static IEnumerable<KeyValuePair<string, string>> Tier3Messages()
        {
            for (int t10 = SpeechDomain.LaptimeT10Min; t10 <= SpeechDomain.LaptimeT10Max; t10++)
            {
                yield return C(Messages.Get("last_lap_report", "t", Messages.FmtLaptime(t10 / 10.0))
                               + Messages.Get("best_lap_suffix"));
            }
            for (int p = 1; p <= SpeechDomain.ClassPosMax; p++)
                yield return C(Messages.Get("status_pos", "p", p));
            for (int n = 0; n <= SpeechDomain.StatusFuelMax; n++)
                yield return C(Messages.Get("status_fuel", "n", Messages.LapsText(n)));
            for (int n = 0; n <= SpeechDomain.StatusTyreMax; n++)
                yield return C(Messages.Get("status_tyres", "n", Messages.LapsText(n)));
            yield return C(Messages.Get("status_tyres_good"));
            // iRacing 사고 포인트·베스트 랩, 버튼으로 묻는 답 (IRacingAnalyzer · RadioAnswers)
            foreach (string key in new[] { "inc_point", "fastest_class", "pb_plain", "ask_no_data", "fuel_to_end" })
                yield return C(Messages.Get(key));
            for (int n = 2; n <= SpeechDomain.IncDeltaMax; n++)
                yield return C(Messages.Get("inc_points", "n", n));
            for (int n = 1; n <= SpeechDomain.IncTotalMax; n++)
                yield return C(Messages.Get("inc_total", "n", n));
            for (int n = 1; n <= SpeechDomain.IncLeftMax; n++)
                yield return C(Messages.Get("inc_left", "n", n));
            for (int n = 1; n <= SpeechDomain.FuelAddMax; n++)
                yield return C(Messages.Get("fuel_add", "n", n));
        }

        private static KeyValuePair<string, string> C(string text)
        {
            return new KeyValuePair<string, string>("casual", text);
        }

        private static KeyValuePair<string, string> U(string text)
        {
            return new KeyValuePair<string, string>("urgent", text);
        }

        /// <summary>itertools.combinations — 인덱스 순서 유지.</summary>
        private static IEnumerable<List<string>> Combinations(IList<string> items, int k)
        {
            var idx = new int[k];
            for (int i = 0; i < k; i++)
                idx[i] = i;
            while (k <= items.Count)
            {
                var pick = new List<string>(k);
                foreach (int i in idx)
                    pick.Add(items[i]);
                yield return pick;
                int pos = k - 1;
                while (pos >= 0 && idx[pos] == items.Count - k + pos)
                    pos--;
                if (pos < 0)
                    yield break;
                idx[pos]++;
                for (int j = pos + 1; j < k; j++)
                    idx[j] = idx[j - 1] + 1;
            }
        }

        /// <summary>itertools.permutations — 서로 다른 k개의 순서 있는 나열.</summary>
        private static IEnumerable<List<string>> Permutations(IList<string> items, int k)
        {
            if (k == 0)
            {
                yield return new List<string>();
                yield break;
            }
            for (int i = 0; i < items.Count; i++)
            {
                var rest = new List<string>(items);
                rest.RemoveAt(i);
                foreach (List<string> tail in Permutations(rest, k - 1))
                {
                    tail.Insert(0, items[i]);
                    yield return tail;
                }
            }
        }

        /// <summary>k칸 각 1 이상, 합 max 이하인 대수 조합 (product + 합 필터).</summary>
        private static IEnumerable<int[]> Counts(int k, int max)
        {
            var c = new int[k];
            for (int i = 0; i < k; i++)
                c[i] = 1;
            while (true)
            {
                int sum = 0;
                foreach (int x in c)
                    sum += x;
                if (sum <= max)
                    yield return (int[])c.Clone();
                int pos = k - 1;
                while (pos >= 0 && c[pos] == max)
                {
                    c[pos] = 1;
                    pos--;
                }
                if (pos < 0)
                    yield break;
                c[pos]++;
            }
        }
    }
}
