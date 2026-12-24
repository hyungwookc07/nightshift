using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using TeamRadio56.Core.Dashboards;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Replay
{
    /// <summary>
    /// --dash-selftest [사이트 목록 사본]: Dashboards 모듈 — 사이트 목록(catalog.json) 읽기, DashTemplates 에
    /// 설치(바뀐 파일만, 실패하면 되돌리기), 설치 기록과 상태, 컨트롤러 흐름, MOZA 판 받아 저장하기. 네트워크는 가짜 다운로더,
    /// 잠긴 파일은 FaultyFileOps 로 흉내 낸다. 목록 사본(simhub/tests/fixtures/dash_catalog_sample.json)은 simrut 이 실제로
    /// 내는 파일을 그대로 복사한 것이라, 사이트와 플러그인이 같은 형식을 읽는지 본다.
    /// </summary>
    internal static class DashSelfTest
    {
        private static int _pass;
        private static readonly List<string> Failures = new List<string>();
        private static string _root;
        private static readonly Uri CatalogUrl = new Uri("https://simracing-utils.pages.dev/dashboards/catalog.json");

        public static int Run(string samplePath)
        {
            _root = Path.Combine(Path.GetTempPath(), "nightshift-dash-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            try
            {
                Section("목록 읽기", Catalog);
                Section("MOZA 목록과 짝", MozaCatalog);
                Section("LED 프로파일 목록", LedsCatalog);
                Section("기기별 판 (variants)", Variants);
                Section("자유 칸 (slots) — 목록과 고른 것", Slots);
                if (samplePath != null)
                    Section("사이트가 내는 목록 사본 (" + Path.GetFileName(samplePath) + ")", () => Sample(samplePath));
                Section("설치 — 새로, 같은 것 다시, 바뀐 파일만", Install);
                Section("설치 — 이상한 zip 은 아무것도 쓰지 않음", BadZips);
                Section("설치 — 바꾸다 실패하면 되돌림", Rollback);
                Section("임시 파일 정리", Cleanup);
                Section("설치 기록·상태", RecordsAndStatus);
                Section("컨트롤러 (가짜 다운로더)", Controller);
                Section("MOZA 판 받아 저장", MozaSave);
                Section("기기별 판 설치 (컨트롤러)", VariantController);
                Section("카드 그림 — 목록, 받기·확인·캐시", Shots);
            }
            finally
            {
                try { Directory.Delete(_root, true); } catch (Exception) { }
            }

            Console.WriteLine();
            if (Failures.Count > 0)
            {
                Console.WriteLine($"❌ 대시보드 셀프테스트 실패 {Failures.Count}건 (통과 {_pass}건)");
                foreach (string f in Failures)
                    Console.WriteLine("   - " + f);
                return 1;
            }
            Console.WriteLine($"✅ 대시보드 셀프테스트 {_pass}건 통과");
            return 0;
        }

        // -- 목록 ----------------------------------------------------------------

        private static string Entry(string slug, string folder, string sha, long size = 100, string url = null,
                                    string extra = "")
        {
            return "{\"slug\":\"" + slug + "\",\"name\":\"" + slug + " dash\",\"summary\":{\"ko\":\"한국어\",\"en\":\"English\"},"
                   + "\"url\":\"" + (url ?? "/dashboards/" + slug + "/" + folder + ".simhubdash") + "\","
                   + "\"page\":{\"ko\":\"/ko/dashboards/" + slug + "/\",\"en\":\"/dashboards/" + slug + "/\"},"
                   + "\"folder\":\"" + folder + "\",\"sha256\":\"" + sha + "\",\"size\":" + size + extra + "}";
        }

        private static string Cat(params string[] entries) =>
            "{\"format\":1,\"series\":\"모르는 필드\",\"dashboards\":[" + string.Join(",", entries) + "]}";

        private static string Moza(string slug, string file, string sha, long size = 100, string url = null,
                                   string extra = "")
        {
            return "{\"slug\":\"" + slug + "\",\"name\":\"" + slug + " moza\",\"summary\":{\"ko\":\"한국어\",\"en\":\"English\"},"
                   + "\"url\":\"" + (url ?? "/dashboards/" + slug + "/" + file) + "\","
                   + "\"page\":{\"ko\":\"/ko/dashboards/" + slug + "/\",\"en\":\"/dashboards/" + slug + "/\"},"
                   + "\"file\":\"" + file + "\",\"sha256\":\"" + sha + "\",\"size\":" + size + extra + "}";
        }

        private static string CatWithMoza(string[] dashboards, params string[] moza) =>
            "{\"format\":1,\"dashboards\":[" + string.Join(",", dashboards) + "],\"moza\":[" + string.Join(",", moza) + "]}";

        private static readonly string ShaA = new string('a', 64);
        private static readonly string ShaB = new string('b', 64);

        private static void Catalog()
        {
            DashCatalog c = DashCatalog.Parse(Cat(
                Entry("one", "One_Dash", ShaA, extra: ",\"min_plugin\":\"0.21.0\",\"future\":[{\"w\":1}]"),
                Entry("two", "Two Dash", ShaB.ToUpperInvariant())), CatalogUrl);
            Check(c.Entries.Count == 2 && c.Skipped.Count == 0, "항목 2개 (모르는 필드는 무시)");
            DashEntry one = c.Entries[0];
            Check(one.Url.AbsoluteUri == "https://simracing-utils.pages.dev/dashboards/one/One_Dash.simhubdash",
                  "파일 주소를 목록 주소 기준으로 품: " + one.Url);
            Check(one.Page("ko").AbsoluteUri.EndsWith("/ko/dashboards/one/") && one.Page("en").AbsoluteUri.EndsWith("/dashboards/one/"),
                  "페이지 주소 ko/en");
            Check(one.Summary("ko") == "한국어" && one.Summary("en") == "English", "소개 ko/en");
            Check(one.MinPlugin == "0.21.0" && c.Entries[1].MinPlugin == null, "min_plugin");
            Check(c.Entries[1].Sha256 == ShaB && c.Entries[1].Folder == "Two Dash", "sha256 소문자로, 공백 있는 폴더 이름");

            // 시리즈 — 묶어 보이는 데만 쓰므로 이상한 값은 항목을 빼지 않고 시리즈 없음으로
            c = DashCatalog.Parse(Cat(
                Entry("ns", "Ns", ShaA, extra: ",\"series\":\"nightshift\""),
                Entry("odd", "Odd", ShaA, extra: ",\"series\":\"Night Shift!\""),
                Entry("plain", "Plain", ShaA)), CatalogUrl);
            Check(c.Entries.Count == 3 && c.Skipped.Count == 0, "series 가 이상해도 항목은 남음");
            Check(c.Entries[0].IsNightshift && c.Entries[0].Series == "nightshift", "series nightshift → Nightshift 시리즈");
            Check(c.Entries[1].Series == null && !c.Entries[1].IsNightshift, "이상한 series → 시리즈 없음");
            Check(c.Entries[2].Series == null && !c.Entries[2].IsNightshift, "series 없음 → 그 밖의 대시");

            Throws(UpdateErrorKind.UnsupportedFormat,
                () => DashCatalog.Parse("{\"format\":2,\"dashboards\":[]}", CatalogUrl), "형식 2는 읽지 않음");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse("{\"format\":1,", CatalogUrl), "깨진 JSON");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse("", CatalogUrl), "빈 응답");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse(Cat(Entry("cut", "Cut", ShaA)).Substring(0, 60), CatalogUrl),
                   "받다 끊긴 목록");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse(Cat() + " {}", CatalogUrl), "닫힌 뒤 더 있음");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse("[" + Cat() + "]", CatalogUrl), "배열은 목록이 아님");
            Throws(UpdateErrorKind.BadManifest, () => DashCatalog.Parse("<html>오류</html>", CatalogUrl), "HTML 오류 화면");
            c = DashCatalog.Parse("\uFEFF " + Cat(Entry("brace", "Brace", ShaA).Replace("English", "a } \\\" ] {"))
                                  + "\n", CatalogUrl);
            Check(c.Entries.Count == 1 && c.Entries[0].Summary("en") == "a } \" ] {",
                  "문자열 안의 괄호·따옴표, 앞의 BOM, 끝 줄바꿈은 괜찮음");

            c = DashCatalog.Parse(Cat(
                Entry("ok", "Ok", ShaA),
                Entry("other-host", "Other", ShaA, url: "https://evil.example/x.simhubdash"),
                Entry("http", "Http", ShaA, url: "http://simracing-utils.pages.dev/dashboards/x.simhubdash"),
                Entry("bad-sha", "BadSha", "1234"),
                Entry("dotdot", "..", ShaA),
                Entry("slash", "a/b", ShaA),
                Entry("hidden", ".nightshift", ShaA),
                Entry("reserved", "CON", ShaA),
                Entry("trailing", "Dash.", ShaA),
                Entry("zero", "Zero", ShaA, size: 0),
                Entry("huge", "Huge", ShaA, size: DashCatalog.MaxDashBytes + 1),
                Entry("BadSlug", "Slug", ShaA),
                Entry("dup", "ok", ShaA),
                Entry("oldver", "OldVer", ShaA, extra: ",\"min_plugin\":\"0.21\"")), CatalogUrl);
            Check(c.Entries.Count == 1 && c.Entries[0].Slug == "ok", "이상한 항목은 그것만 빠짐 (남은 것: "
                  + string.Join(",", c.Entries.Select(e => e.Slug)) + ")");
            Check(c.Skipped.Count == 13, "빠진 이유 13개 (실제 " + c.Skipped.Count + ")");
            Check(c.Skipped.Any(s => s.StartsWith("other-host:")) && c.Skipped.Any(s => s.StartsWith("http:")),
                  "다른 호스트·다른 scheme 의 파일 주소는 뺌");
            Check(c.Skipped.Any(s => s.StartsWith("dup:") && s.Contains("겹침")), "폴더가 겹치면(대소문자 무시) 뒤의 것을 뺌");
        }

        private static void Slots()
        {
            string slots = ",\"slots\":{\"items\":[{\"key\":\"tc\",\"name\":{\"ko\":\"TC 단계\",\"en\":\"TC level\"}},"
                + "{\"key\":\"fuel\",\"name\":{\"ko\":\"연료\",\"en\":\"Fuel\"}},{\"key\":\"BAD\"},{\"key\":\"clock\"}],"
                + "\"groups\":[{\"id\":\"g\",\"slots\":[{\"name\":{\"ko\":\"아래 1\",\"en\":\"Bottom 1\"},\"default\":\"tc\"},"
                + "{\"name\":{\"ko\":\"아래 2\"},\"default\":\"fuel\",\"items\":[\"fuel\",\"nope\"]}],"
                + "\"items\":[\"tc\",\"fuel\",\"clock\",\"nope\"]},"
                + "{\"id\":\"bad\",\"slots\":[{\"default\":\"nope\"}],\"items\":[\"tc\"]}]}";
            string json = "{\"format\":1,\"dashboards\":[" + Entry("a", "A", ShaA, extra: ",\"slots\":\"g\"") + ","
                          + Entry("b", "B", ShaB, extra: ",\"slots\":\"bad\"") + "]" + slots + "}";
            DashCatalog c = DashCatalog.Parse(json, CatalogUrl);
            Check(c.Entries.Count == 2, "자유 칸이 이상해도 대시는 남음");
            SlotGroup g = c.Entries[0].Slots;
            Check(g != null && g.Id == "g" && g.Slots.Count == 2, "묶음 g: 칸 둘");
            if (g != null)
            {
                Check(g.Slots[0].Number == 1 && g.Slots[0].Default.Key == "tc" && g.Slots[0].Items.Select(i => i.Key).SequenceEqual(new[] { "tc", "fuel", "clock" }),
                      "칸 1: 기본값 tc, 모르는 항목(nope)은 빼고 목록 순서대로 (key 이상한 항목도 뺌)");
                Check(g.Slots[1].Items.Count == 1 && g.Slots[1].Items[0].Key == "fuel" && g.Slots[1].Name("en") == "아래 2",
                      "칸 2: 칸 자신의 items 만, en 이름이 없으면 ko");
                Check(g.Slots[0].Items[2].Name("ko") == "clock", "이름 없는 항목은 key 로");
            }
            Check(c.Entries[1].Slots == null && c.Skipped.Any(x => x.Contains("bad")), "기본값이 이상한 묶음은 빼고, 그 묶음을 적은 대시는 자유 칸 없이");
            Check(DashCatalog.Parse(Cat(Entry("a", "A", ShaA, extra: ",\"slots\":\"g\"")), CatalogUrl).Entries[0].Slots == null,
                  "목록에 slots 가 없으면 자유 칸 없음");

            Check(SlotPicks.Get("", "wheel", 1) == null && SlotPicks.Get(null, "wheel", 1) == null, "빈 값 → 기본값");
            string p = SlotPicks.Set("", "wheel", 2, "fuel");
            p = SlotPicks.Set(p, "wheel-mini", 1, "bb");
            Check(p == "wheel.2=fuel;wheel-mini.1=bb", "적은 순서대로 (" + p + ")");
            Check(SlotPicks.Get(p, "wheel", 2) == "fuel" && SlotPicks.Get(p, "wheel-mini", 1) == "bb" && SlotPicks.Get(p, "wheel", 1) == null,
                  "칸별로 읽음 (wheel.1 과 wheel-mini.1 은 다른 칸)");
            p = SlotPicks.Set(p, "wheel", 2, "tyref");
            Check(p == "wheel-mini.1=bb;wheel.2=tyref", "같은 칸을 다시 고르면 바꿈 (" + p + ")");
            Check(SlotPicks.Set(p, "wheel-mini", 1, null) == "wheel.2=tyref", "null → 그 칸을 지움 (기본값)");
            Check(SlotPicks.Set("junk;wheel.1=fuel;x.y=z;duo.2=BAD", "duo", 1, "pos") == "wheel.1=fuel;duo.1=pos",
                  "이상한 조각은 버림");
            bool threw = false;
            try { SlotPicks.Set("", "wheel", 1, "a=b"); } catch (ArgumentException) { threw = true; }
            Check(threw, "이상한 항목 key 는 거부");

            // 칸 자리 (slot_rects) — 칸 수와 같고 0~1 안일 때만
            string rectsOk = ",\"slot_rects\":[[0,0.5,0.25,0.25],[0.5,0.5,0.25,0.25]]";
            string rectsShort = ",\"slot_rects\":[[0,0.5,0.25,0.25]]";
            string rectsOut = ",\"slot_rects\":[[0,0.5,0.25,0.25],[0.9,0.5,0.25,0.25]]";
            string j2 = "{\"format\":1,\"dashboards\":[" + Entry("a", "A", ShaA, extra: ",\"slots\":\"g\"" + rectsOk) + ","
                        + Entry("b", "B", ShaB, extra: ",\"slots\":\"g\"" + rectsShort) + ","
                        + Entry("c", "C", ShaA, extra: ",\"slots\":\"g\"" + rectsOut) + "]" + slots + "}";
            DashCatalog c2 = DashCatalog.Parse(j2, CatalogUrl);
            Check(c2.Entries.Count == 3 && c2.Entries.All(e => e.Slots != null), "칸 자리가 이상해도 자유 칸은 남음");
            Check(c2.Entries[0].SlotRects != null && c2.Entries[0].SlotRects.Count == 2 && c2.Entries[0].SlotRects[1].X == 0.5,
                  "칸 자리 둘 읽음");
            Check(c2.Entries[1].SlotRects == null && c2.Entries[2].SlotRects == null, "개수가 다르거나 그림 밖이면 칸 자리 없음 (목록으로)");
        }

        private static void LedsCatalog()
        {
            DashCatalog c = DashCatalog.Parse(Cat(Entry("one", "One", ShaA)), CatalogUrl);
            Check(c.Leds != null && c.Leds.Count == 0, "leds 칸이 없는 목록 → LED 프로파일 없음 (null 아님)");
            string leds = ",\"leds\":["
                + Moza("ns-310apex", "Nightshift_Conspit_310_Apex.ledsprofile", ShaA, extra: ",\"series\":\"nightshift\"") + ","
                + Moza("wrong-ext", "Wrong.mzdash", ShaA) + ","
                + Moza("one", "Dup.ledsprofile", ShaA) + "]";
            string json = Cat(Entry("one", "One", ShaA));
            c = DashCatalog.Parse(json.Substring(0, json.Length - 1) + leds + "}", CatalogUrl);
            Check(c.Leds.Count == 1 && c.Leds[0].Slug == "ns-310apex" && c.Leds[0].IsLeds && c.Leds[0].IsNightshift
                  && c.Moza.Count == 0, "LED 프로파일은 leds 에서만, IsLeds");
            Check(c.Skipped.Count == 2 && c.Skipped.All(x => x.StartsWith("leds ")), "확장자가 틀리거나 slug 가 겹치면 뺌 ("
                  + string.Join(" / ", c.Skipped) + ")");
            Check(DashCatalog.IsSafeLedsFileName("A_B.ledsprofile") && !DashCatalog.IsSafeLedsFileName("A.mzdash")
                  && !DashCatalog.IsSafeFileName("A.ledsprofile"), "LED 파일 이름 검사");
        }

        private static void MozaCatalog()
        {
            DashCatalog c = DashCatalog.Parse(Cat(Entry("one", "One", ShaA)), CatalogUrl);
            Check(c.Moza != null && c.Moza.Count == 0 && c.Entries[0].Moza == null, "moza 칸이 없는 목록 → MOZA 없음 (null 아님)");

            c = DashCatalog.Parse(CatWithMoza(
                new[]
                {
                    Entry("wheel", "Wheel", ShaA, extra: ",\"series\":\"nightshift\",\"moza\":\"fsr2\""),
                    Entry("half", "Half", ShaA, extra: ",\"moza\":\"lone\""),
                    Entry("ghost", "Ghost", ShaA, extra: ",\"moza\":\"nowhere\""),
                },
                Moza("fsr2", "Nightshift_FSR2.mzdash", ShaB.ToUpperInvariant(), 4321,
                     extra: ",\"series\":\"nightshift\",\"simhub\":\"wheel\",\"variants\":[1]"),
                Moza("lone", "Lone (v2).zip", ShaA),
                Moza("plain", "Plain.mzdash", ShaA, extra: ",\"simhub\":\"half\"")), CatalogUrl);
            Check(c.Entries.Count == 3 && c.Moza.Count == 3 && c.Skipped.Count == 0,
                  "SimHub 3개, MOZA 3개 (뺀 것 " + string.Join("; ", c.Skipped) + ")");
            DashEntry wheel = c.Entries[0];
            MozaEntry fsr2 = c.Moza[0];
            Check(wheel.Moza == fsr2 && fsr2.Simhub == wheel, "서로를 가리키는 두 판은 짝");
            Check(fsr2.Url.AbsoluteUri == "https://simracing-utils.pages.dev/dashboards/fsr2/Nightshift_FSR2.mzdash"
                  && fsr2.FileName == "Nightshift_FSR2.mzdash" && fsr2.Size == 4321 && fsr2.Sha256 == ShaB,
                  "MOZA 주소·파일 이름·크기·sha256(소문자로)");
            Check(fsr2.IsNightshift && fsr2.Page("ko").AbsoluteUri.EndsWith("/ko/dashboards/fsr2/")
                  && fsr2.Summary("en") == "English", "MOZA 시리즈·페이지·소개");
            Check(c.Entries[1].Moza == null && c.Moza[1].Simhub == null && c.Moza[2].Simhub == null,
                  "한쪽만 가리키면 짝이 아님 (half→lone, plain→half)");
            Check(c.Entries[2].Moza == null, "목록에 없는 MOZA 를 가리키면 짝 없음");
            Check(c.Moza[1].FileName == "Lone (v2).zip" && !c.Moza[1].IsNightshift, "괄호·공백 있는 zip 이름, 시리즈 없음");

            c = DashCatalog.Parse(CatWithMoza(
                new[] { Entry("wheel", "Wheel", ShaA) },
                Moza("ok", "Ok.mzdash", ShaA),
                Moza("other-host", "Other.mzdash", ShaA, url: "https://evil.example/Other.mzdash"),
                Moza("folder", "a/b.mzdash", ShaA),
                Moza("back", "a\\\\b.mzdash", ShaA),
                Moza("exe", "Run.exe", ShaA),
                Moza("noext", "Plain", ShaA),
                Moza("reserved", "CON.mzdash", ShaA),
                Moza("hidden", ".x.mzdash", ShaA),
                Moza("bad-sha", "Sha.mzdash", "1234"),
                Moza("zero", "Zero.mzdash", ShaA, size: 0),
                Moza("huge", "Huge.mzdash", ShaA, size: DashCatalog.MaxDashBytes + 1),
                Moza("wheel", "Wheel.mzdash", ShaA),
                Moza("ok", "Ok2.mzdash", ShaA)), CatalogUrl);
            Check(c.Moza.Count == 1 && c.Moza[0].Slug == "ok" && c.Entries.Count == 1,
                  "이상한 MOZA 항목은 그것만 빠짐 (남은 것: " + string.Join(",", c.Moza.Select(m => m.Slug)) + ")");
            Check(c.Skipped.Count == 12 && c.Skipped.All(x => x.StartsWith("moza ")), "빠진 이유 12개 (실제 " + c.Skipped.Count + ")");
            Check(c.Skipped.Any(x => x.StartsWith("moza wheel:") && x.Contains("겹침")), "SimHub 대시와 같은 slug 는 뺌");
            Check(DashCatalog.IsSafeFileName("Peugeot_9X8_FSR2.mzdash") && !DashCatalog.IsSafeFileName("nul.zip")
                  && !DashCatalog.IsSafeFileName("x.mzdash ") && !DashCatalog.IsSafeFileName(null), "파일 이름 검사");
        }

        private static string Variant(string id, string format, string extra) =>
            "{\"id\":\"" + id + "\",\"device\":{\"ko\":\"" + id + " 기기\",\"en\":\"" + id + " device\"},"
            + "\"format\":\"" + format + "\",\"width\":1024,\"height\":600" + extra + "}";

        private static string SimhubVariant(string id, string folder, string sha, bool def = false, long size = 100) =>
            Variant(id, "simhub", ",\"url\":\"/dashboards/wheel/variants/" + folder + ".simhubdash\",\"folder\":\"" + folder
                    + "\",\"sha256\":\"" + sha + "\",\"size\":" + size + (def ? ",\"default\":true" : ""));

        private static void Variants()
        {
            string ShaC = new string('c', 64);
            string vs(params string[] v) => ",\"series\":\"nightshift\",\"moza\":\"fsr2\",\"variants\":[" + string.Join(",", v) + "]";
            string fsr2 = Moza("fsr2", "Nightshift_FSR2.mzdash", ShaB, extra: ",\"simhub\":\"wheel\"");
            string mozaV = Variant("fsr2", "moza", ",\"slug\":\"fsr2\",\"sha256\":\"" + ShaB + "\",\"file\":\"Nightshift_FSR2.mzdash\"");

            DashCatalog c = DashCatalog.Parse(CatWithMoza(new[]
            {
                Entry("wheel", "Wheel", ShaA, extra: vs(SimhubVariant("small", "Wheel", ShaA, def: true),
                                                         SimhubVariant("big", "Wheel_Big", ShaC), mozaV)),
                Entry("ipad", "Ipad", ShaA),
            }, fsr2), CatalogUrl);
            Check(c.Skipped.Count == 0, "뺀 것 없음 (" + string.Join("; ", c.Skipped) + ")");
            DashEntry wheel = c.Entries[0];
            Check(c.Entries.Count == 2, "카드는 항목 수 그대로 (판은 카드가 아님)");
            Check(wheel.Variants.Count == 3 && wheel.VariantId == "small", "판 3개, 이 항목은 기본 판");
            DashVariant small = wheel.Variants[0], big = wheel.Variants[1], moza = wheel.Variants[2];
            Check(small.IsDefault && small.Simhub == wheel, "기본 판 = 항목 자신");
            Check(big.Simhub != null && big.Simhub.Slug == "wheel@big" && big.Simhub.Folder == "Wheel_Big"
                  && big.Simhub.Parent == wheel && big.Simhub.Sha256 == ShaC
                  && big.Simhub.Url.AbsoluteUri.EndsWith("/dashboards/wheel/variants/Wheel_Big.simhubdash"),
                  "SimHub 판은 따로 항목 (slug wheel@big, 자기 폴더)");
            Check(big.Simhub.IsNightshift && big.Simhub.Name == wheel.Name && big.Simhub.Summary("en") == "English",
                  "판 항목은 카드의 이름·시리즈·소개");
            Check(moza.Moza == c.Moza[0] && moza.Simhub == null && moza.Device("en") == "fsr2 device"
                  && moza.Width == 1024, "MOZA 판은 목록의 MOZA 항목");
            Check(c.AllEntries.Count == 3 && c.AllEntries.Any(e => e.Slug == "wheel@big"), "AllEntries 에 판 항목이 더해짐");
            Check(c.Entries[1].Variants.Count == 0, "판 없는 항목은 빈 목록");

            // 판 하나가 이상하면 그 판만 뺀다
            c = DashCatalog.Parse(CatWithMoza(new[]
            {
                Entry("wheel", "Wheel", ShaA, extra: vs(SimhubVariant("small", "Wheel", ShaA, def: true),
                    SimhubVariant("big", "Wheel_Big", ShaC),
                    SimhubVariant("clash", "Ipad", ShaC),                         // 다른 항목의 폴더
                    SimhubVariant("big", "Wheel_Big2", ShaC),                     // id 겹침
                    SimhubVariant("bad", "../x", ShaC),                           // 폴더 이름
                    Variant("far", "simhub", ",\"url\":\"https://evil.example/x.simhubdash\",\"folder\":\"Far\",\"sha256\":\"" + ShaC + "\",\"size\":1"),
                    Variant("ghost", "moza", ",\"slug\":\"nowhere\",\"sha256\":\"" + ShaB + "\""),
                    Variant("swap", "moza", ",\"slug\":\"fsr2\",\"sha256\":\"" + ShaC + "\""))),
                Entry("ipad", "Ipad", ShaA),
            }, fsr2), CatalogUrl);
            Check(c.Entries[0].Variants.Count == 2 && c.Skipped.Count == 6,
                  "이상한 판 6개만 빠짐 (남은 " + c.Entries[0].Variants.Count + ", 뺀 것 " + string.Join("; ", c.Skipped) + ")");

            // 기본 판이 없거나 판이 하나뿐이면 판 없이 (예전 카드)
            c = DashCatalog.Parse(CatWithMoza(new[]
            {
                Entry("wheel", "Wheel", ShaA, extra: vs(SimhubVariant("big", "Wheel_Big", ShaC), mozaV)),
                Entry("solo", "Solo", ShaA, extra: ",\"variants\":[" + SimhubVariant("only", "Solo", ShaA, def: true) + "]"),
                Entry("liar", "Liar", ShaA, extra: ",\"variants\":[" + SimhubVariant("x", "Liar", ShaC, def: true) + "," + SimhubVariant("y", "Liar_Y", ShaC) + "]"),
            }, fsr2), CatalogUrl);
            Check(c.Entries.All(e => e.Variants.Count == 0) && c.AllEntries.Count == 3, "기본 판 없음·판 하나·기본 판이 항목과 다름 → 판 없이");
            Check(c.Entries.Count == 3 && c.Entries[0].Moza != null, "항목과 짝은 그대로");
        }

        private static void Sample(string path)
        {
            DashCatalog c = DashCatalog.Parse(File.ReadAllText(path, Encoding.UTF8), CatalogUrl);
            Check(c.Entries.Count > 0 && c.Skipped.Count == 0,
                  "사본의 항목이 다 읽힘 (" + c.Entries.Count + "개, 뺀 것 " + string.Join("; ", c.Skipped) + ")");
            foreach (DashEntry e in c.Entries)
            {
                Check(e.Url.Host == CatalogUrl.Host && e.Url.AbsolutePath.EndsWith(".simhubdash"),
                      e.Slug + ": .simhubdash 주소 " + e.Url);
                Check(e.Page("ko") != null && e.Page("en") != null && e.Summary("ko").Length > 0 && e.Summary("en").Length > 0,
                      e.Slug + ": 페이지·소개 ko/en");
            }
            // 사이트가 Nightshift 시리즈에 series 를 붙인다 (meta.json "series": "nightshift")
            Check(c.Entries.Any(e => e.IsNightshift) && c.Entries.Any(e => !e.IsNightshift),
                  "사본에 Nightshift 시리즈와 그 밖의 대시가 둘 다 있음");
            // MOZA 판은 따로 moza 목록에 — 짝(meta.json "pair")은 서로를 가리킨다
            Check(c.Moza.Count > 0, "사본에 MOZA 목록이 있음 (" + c.Moza.Count + "개)");
            foreach (MozaEntry m in c.Moza)
            {
                Check(m.Url.Host == CatalogUrl.Host && DashCatalog.IsSafeFileName(m.FileName)
                      && m.Url.AbsolutePath.EndsWith("/" + m.FileName), m.Slug + ": MOZA 주소와 파일 이름 " + m.Url);
                Check(m.Page("ko") != null && m.Page("en") != null && m.Summary("ko").Length > 0, m.Slug + ": MOZA 페이지·소개");
            }
            Check(c.Moza.Any(m => m.IsNightshift), "사본에 Nightshift 시리즈 MOZA 대시가 있음 (대시보드 탭의 Nightshift 쪽에 받기 카드로)");
            foreach (DashEntry e in c.Entries.Where(x => x.Moza != null))
                Check(e.Moza.Simhub == e, e.Slug + ": 짝인 MOZA 판이 이 대시를 가리킴");
            // 카드 그림 (meta.json screenshot) — 사이트의 대시는 모두 그림이 있다
            foreach (DashEntry e in c.Entries)
                Check(e.Shot != null && e.Shot.Url.Host == CatalogUrl.Host && e.Shot.Url.AbsolutePath.EndsWith(".png"),
                      e.Slug + ": 카드 그림 " + e.Shot?.Url);
            foreach (MozaEntry m in c.Moza)
                Check(m.Shot != null && m.Shot.Url.AbsolutePath.EndsWith(".png"), m.Slug + ": MOZA 카드 그림 " + m.Shot?.Url);
            // 자유 칸 (data/slots.json) — 사본의 Nightshift Wheel 은 크기별 판이 wheel, 310 Apex 판이 wheel-mini
            Check(c.SlotGroups.Count >= 3 && c.Skipped.Count == 0, "사본에 자유 칸 묶음 셋 이상 (" + c.SlotGroups.Count + ")");
            DashEntry wheelSlots = c.Entries.FirstOrDefault(e => e.Slots != null && e.Slots.Id == "wheel");
            Check(wheelSlots != null && wheelSlots.Slots.Slots.Count == 5 && wheelSlots.Slots.Slots[0].Default.Key == "tc",
                  "사본의 Wheel: 아래 다섯 칸, 첫 칸 기본값 TC");
            Check(c.AllEntries.Any(e => e.Slots != null && e.Slots.Id == "wheel-mini" && e.VariantId == "800x268"),
                  "사본의 310 Apex 판: 자기 칸 묶음 wheel-mini");
            Check(c.AllEntries.Where(e => e.Slots != null).All(e => e.SlotRects != null && e.SlotRects.Count == e.Slots.Slots.Count),
                  "사본의 자유 칸 대시는 모두 칸 자리가 있음");
            // 기기별 판 (meta.json variants) — 사본의 Nightshift Wheel 은 크기별 SimHub 판과 MOZA FSR2 판을 싣는다
            DashEntry multi = c.Entries.FirstOrDefault(e => e.Variants.Count > 0);
            Check(multi != null, "사본에 기기별 판이 있는 항목이 있음");
            if (multi != null)
            {
                Check(multi.Variants.Count(v => v.IsDefault) == 1 && multi.Variants.Any(v => v.Moza != null)
                      && multi.Variants.Count(v => v.Simhub != null) >= 2, multi.Slug + ": 기본 판 하나, SimHub 판 둘 이상, MOZA 판");
                foreach (DashVariant v in multi.Variants)
                    Check(v.Shot != null && v.Device("ko").Length > 0 && v.Device("en").Length > 0 && v.Width > 0,
                          multi.Slug + "/" + v.Id + ": 그림·기기 이름·해상도");
            }
        }

        // -- 설치 ----------------------------------------------------------------

        private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

        private static string Zip(params (string name, string text)[] entries)
        {
            string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".simhubdash");
            using (var fs = new FileStream(path, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                foreach (var (name, text) in entries)
                {
                    if (name.EndsWith("/"))
                    {
                        zip.CreateEntry(name);
                        continue;
                    }
                    byte[] data = B(text);
                    using (Stream s = zip.CreateEntry(name).Open())
                        s.Write(data, 0, data.Length);
                }
            return path;
        }

        private static string NewDir(string name)
        {
            string d = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            return d;
        }

        private static string Text(string path) => File.ReadAllText(path, Encoding.UTF8);

        private static string[] Leftovers(string dir) =>
            Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(DashInstaller.NewSuffix) || f.Contains(DashInstaller.OldSuffix)).ToArray();

        private static void Install()
        {
            string templates = NewDir("templates");
            string v1 = Zip(("Dash/", ""), ("Dash/Dash.djson", "{\"v\":1}"), ("Dash/Dash.djson.metadata", "{}"),
                            ("Dash/_SHFonts/", ""), ("Dash/_SHFonts/Font.ttf", "font-1"), ("Dash/Dash.djson.png", "png-1"));
            DashInstaller.Result r = DashInstaller.Install(v1, templates, "Dash");
            string dir = Path.Combine(templates, "Dash");
            Check(r.Changed == 4 && r.Total == 4, "새 설치: 파일 4개 (실제 " + r.Changed + "/" + r.Total + ")");
            Check(Text(Path.Combine(dir, "Dash.djson")) == "{\"v\":1}" && Text(Path.Combine(dir, "_SHFonts", "Font.ttf")) == "font-1",
                  "폴더 구조 그대로 (DashTemplates/Dash/_SHFonts/…)");
            Check(r.DjsonSha256 == Sha256Util.OfBytes(B("{\"v\":1}")), "djson sha256 을 돌려줌");
            Check(Leftovers(templates).Length == 0, "임시 파일 없음");

            r = DashInstaller.Install(v1, templates, "Dash");
            Check(r.Changed == 0 && r.Total == 4, "같은 것을 다시: 바뀐 파일 0");

            File.WriteAllText(Path.Combine(dir, "user-notes.txt"), "사용자가 넣은 것");
            string v2 = Zip(("Dash/Dash.djson", "{\"v\":2}"), ("Dash/Dash.djson.metadata", "{}"),
                            ("Dash/_SHFonts/Font.ttf", "font-1"), ("Dash/Dash.djson.png", "png-2"));
            var ops = new FaultyFileOps();
            ops.Locked.Add(Path.Combine(dir, "_SHFonts", "Font.ttf"));   // SimHub 이 쥔 글꼴 — 같은 내용이라 안 건드림
            r = DashInstaller.Install(v2, templates, "Dash", ops);
            Check(r.Changed == 2, "업데이트: 바뀐 djson·png 만 (실제 " + r.Changed + ")");
            Check(Text(Path.Combine(dir, "Dash.djson")) == "{\"v\":2}" && Text(Path.Combine(dir, "Dash.djson.png")) == "png-2",
                  "새 내용");
            Check(File.Exists(Path.Combine(dir, "user-notes.txt")), "zip 에 없는 파일은 지우지 않음");
            Check(Leftovers(templates).Length == 0, "비킨 .nsold 를 지움");

            // 폴더 이름의 대소문자가 zip 과 달라도 같은 폴더
            string v3 = Zip(("dash/Dash.djson", "{\"v\":3}"));
            Check(DashInstaller.Install(v3, templates, "Dash").Changed == 1 && Text(Path.Combine(dir, "Dash.djson")) == "{\"v\":3}",
                  "zip 폴더 이름 대소문자 무시");
        }

        private static void BadZips()
        {
            string templates = NewDir("bad");
            (string, string)[][] cases =
            {
                new[] { ("Dash/Dash.djson", "{}"), ("Other/x.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("loose.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("Dash/../evil.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("Dash/sub/../../evil.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("/Dash/abs.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("Dash/a:b.txt", "x") },
                new[] { ("Dash/Dash.djson", "{}"), ("Dash/x.ttf.nsnew", "x") },
                new[] { ("Dash/Other.djson", "{}") },
            };
            int i = 0;
            foreach (var c in cases)
            {
                string z = Zip(c);
                Throws(UpdateErrorKind.BadPackage, () => DashInstaller.Install(z, templates, "Dash"), "이상한 zip " + (++i));
            }
            Check(!Directory.Exists(Path.Combine(templates, "Dash")) && !File.Exists(Path.Combine(_root, "evil.txt")),
                  "아무것도 쓰지 않았고 새로 만든 폴더도 남지 않음");
            string notZip = Path.Combine(_root, "notzip.simhubdash");
            File.WriteAllText(notZip, "이건 zip 이 아님");
            Throws(UpdateErrorKind.BadPackage, () => DashInstaller.Install(notZip, templates, "Dash"), "zip 이 아닌 파일");
            string ok = Zip(("Dash/Dash.djson", "{}"));
            Throws(UpdateErrorKind.Io, () => DashInstaller.Install(ok, Path.Combine(templates, "nope"), "Dash"),
                   "DashTemplates 가 없으면 만들지 않고 실패");
            Throws(UpdateErrorKind.BadPackage, () => DashInstaller.Install(ok, templates, ".."), "폴더 이름 검사");
        }

        private static void Rollback()
        {
            string templates = NewDir("rollback");
            string dir = Path.Combine(templates, "Dash");
            string v1 = Zip(("Dash/Dash.djson", "old-djson"), ("Dash/Dash.djson.png", "old-png"), ("Dash/_SHFonts/F.ttf", "old-font"));
            DashInstaller.Install(v1, templates, "Dash");
            string v2 = Zip(("Dash/Dash.djson", "new-djson"), ("Dash/Dash.djson.png", "new-png"),
                            ("Dash/_SHFonts/F.ttf", "new-font"), ("Dash/New.txt", "new-file"));

            bool Intact() => Text(Path.Combine(dir, "Dash.djson")) == "old-djson"
                             && Text(Path.Combine(dir, "Dash.djson.png")) == "old-png"
                             && Text(Path.Combine(dir, "_SHFonts", "F.ttf")) == "old-font"
                             && !File.Exists(Path.Combine(dir, "New.txt"));

            // 바뀐 글꼴을 SimHub 이 쥐고 있다 — 비키기 실패 → 앞서 바꾼 것까지 되돌림
            var ops = new FaultyFileOps();
            ops.Locked.Add(Path.Combine(dir, "_SHFonts", "F.ttf"));
            Throws(UpdateErrorKind.Io, () => DashInstaller.Install(v2, templates, "Dash", ops), "잠긴 글꼴이 바뀌면 실패");
            Check(Intact(), "잠긴 파일 실패 → 원래 대시 그대로");
            Check(Leftovers(templates).Length == 0, "되돌린 뒤 임시 파일 없음: " + string.Join(", ", Leftovers(templates)));

            // 마지막 파일(새 파일) 자리에 넣기 실패
            ops = new FaultyFileOps { FailMoveTo = d => d.EndsWith("New.txt") };
            Throws(UpdateErrorKind.Io, () => DashInstaller.Install(v2, templates, "Dash", ops), "넣기 실패");
            Check(Intact() && Leftovers(templates).Length == 0, "넣기 실패 → 그대로, 임시 파일 없음");

            // 권한 없음
            ops = new FaultyFileOps { FailMoveTo = d => d.EndsWith(".nsold"), Denied = true };
            Throws(UpdateErrorKind.AccessDenied, () => DashInstaller.Install(v2, templates, "Dash", ops), "쓰기 권한 없음");
            Check(Intact(), "권한 없음 → 그대로");

            // 지난번에 지우지 못한 .nsold 가 잠겨 있으면 .nsold1 로 비킨다
            string stale = Path.Combine(dir, "Dash.djson" + DashInstaller.OldSuffix);
            File.WriteAllText(stale, "묵은 것");
            ops = new FaultyFileOps();
            ops.Locked.Add(stale);
            DashInstaller.Result r = DashInstaller.Install(v2, templates, "Dash", ops);
            Check(r.Changed == 4 && Text(Path.Combine(dir, "Dash.djson")) == "new-djson" && Text(Path.Combine(dir, "New.txt")) == "new-file",
                  "잠긴 묵은 .nsold 를 피해 설치");
            Check(File.Exists(stale) && !File.Exists(stale + "1"), "묵은 .nsold 는 남고(잠김), .nsold1 은 지워짐");

            // 새로 설치하다 실패하면 만든 폴더도 치운다
            string fresh = NewDir("fresh");
            ops = new FaultyFileOps { FailMoveTo = d => d.EndsWith("Dash.djson") };
            Throws(UpdateErrorKind.Io, () => DashInstaller.Install(v2, fresh, "Dash", ops), "새 설치 실패");
            Check(!Directory.Exists(Path.Combine(fresh, "Dash")), "새 설치 실패 → 폴더 없음");
        }

        private static void Cleanup()
        {
            string templates = NewDir("cleanup");
            string dir = Path.Combine(templates, "Dash");
            Directory.CreateDirectory(Path.Combine(dir, "_SHFonts"));
            foreach (string f in new[] { "Dash.djson", "Dash.djson.nsold", "Dash.djson.png.nsnew", "_SHFonts/F.ttf.nsold3",
                                         "keep.nsoldx", "keep.txt" })
                File.WriteAllText(Path.Combine(dir, f.Replace('/', Path.DirectorySeparatorChar)), f);
            File.WriteAllText(Path.Combine(templates, "Other.djson.nsold"), "목록 밖");
            int n = DashInstaller.CleanupLeftovers(templates, new[] { "Dash", "Missing", ".." });
            Check(n == 3, "정리 3개 (실제 " + n + ")");
            Check(File.Exists(Path.Combine(dir, "Dash.djson")) && File.Exists(Path.Combine(dir, "keep.nsoldx"))
                  && File.Exists(Path.Combine(dir, "keep.txt")) && File.Exists(Path.Combine(templates, "Other.djson.nsold")),
                  "대시 파일·비슷한 이름·목록 밖은 그대로");
        }

        // -- 기록·상태 -------------------------------------------------------------

        private static DashEntry OneEntry(string folder, string zipSha)
        {
            return DashCatalog.Parse(Cat(Entry("one", folder, zipSha)), CatalogUrl).Entries[0];
        }

        private static void RecordsAndStatus()
        {
            string dir = NewDir("records");
            string path = Path.Combine(dir, DashRecords.FileName);
            Check(DashRecords.Load(path).Count == 0, "기록 파일이 없으면 빈 기록");
            DashRecords.Save(path, new[]
            {
                new DashRecord { Folder = "Zed", Slug = "z", ZipSha256 = ShaA, DjsonSha256 = ShaB },
                new DashRecord { Folder = "Alpha Dash", Slug = "a", ZipSha256 = ShaB, DjsonSha256 = ShaA },
            });
            File.AppendAllText(path, "깨진 줄\n..\tx\t" + ShaA + "\t" + ShaA + "\nOk\tx\tshort\t" + ShaA + "\n");
            Dictionary<string, DashRecord> rec = DashRecords.Load(path);
            Check(rec.Count == 2 && rec["alpha dash"].Slug == "a" && rec["Zed"].DjsonSha256 == ShaB,
                  "저장·읽기 왕복, 깨진 줄은 무시, 폴더는 대소문자 무시");
            Check(File.ReadAllLines(path)[1].StartsWith("Alpha Dash\t"), "폴더 이름 순으로 저장");
            Check(!File.Exists(path + ".tmp"), "임시 파일 없음");

            string templates = NewDir("status");
            string zip = Zip(("Dash/Dash.djson", "{\"v\":1}"));
            DashEntry e = OneEntry("Dash", ShaA);
            Check(DashRecords.StatusOf(e, templates, null) == DashStatus.NotInstalled, "없으면 NotInstalled");
            DashInstaller.Result r = DashInstaller.Install(zip, templates, "Dash");
            var mine = new DashRecord { Folder = "Dash", Slug = "one", ZipSha256 = ShaA, DjsonSha256 = r.DjsonSha256 };
            Check(DashRecords.StatusOf(e, templates, null) == DashStatus.Foreign, "기록 없이 있으면 Foreign (직접 넣은 것)");
            Check(DashRecords.StatusOf(e, templates, mine) == DashStatus.Installed, "기록과 같으면 Installed");
            Check(DashRecords.StatusOf(OneEntry("Dash", ShaB), templates, mine) == DashStatus.UpdateAvailable,
                  "목록의 sha256 이 바뀌면 UpdateAvailable");
            File.WriteAllText(DashInstaller.DjsonPath(templates, "Dash"), "{\"v\":1,\"edited\":true}");
            Check(DashRecords.StatusOf(OneEntry("Dash", ShaB), templates, mine) == DashStatus.Modified,
                  "djson 이 바뀌었으면 업데이트가 있어도 Modified (덮기 전에 묻게)");
        }

        // -- 컨트롤러 --------------------------------------------------------------

        private static void Controller()
        {
            string templates = NewDir("ctl-templates");
            string pluginDir = NewDir("ctl-plugin");
            string work = Path.Combine(_root, "ctl-work");
            string recordPath = Path.Combine(pluginDir, DashRecords.FileName);
            var dl = new FakeDownloader();
            string v1 = Zip(("Night/Night.djson", "{\"v\":1}"), ("Night/_SHFonts/F.ttf", "font"));
            byte[] v1b = File.ReadAllBytes(v1);
            string fileUrl = "https://simracing-utils.pages.dev/dashboards/night/Night.simhubdash";
            void Publish(byte[] bytes, string extra = "")
            {
                dl.Files[CatalogUrl.AbsoluteUri] = B(Cat(Entry("night", "Night", Sha256Util.OfBytes(bytes), bytes.Length, extra: extra)));
                dl.Files[fileUrl] = bytes;
            }
            Publish(v1b);
            var ctl = new DashController(templates, recordPath, work, dl, CatalogUrl, "0.20.1-lite");
            Check(ctl.State.Installed == 0, "기록 없으면 설치 0개");

            ctl.Install("night");
            Check(ctl.State.Error == UpdateErrorKind.NotFound, "목록 전엔 설치할 것이 없음 (NotFound)");

            ctl.Refresh();
            Check(ctl.State.Error == null && ctl.State.Catalog.Entries.Count == 1 && ctl.State.CheckedAt != null,
                  "목록 받기");
            Check(ctl.State.Status["night"] == DashStatus.NotInstalled, "처음엔 NotInstalled");

            ctl.Install("night");
            Check(ctl.State.Error == null && ctl.State.InstalledSlug == "night", "설치 성공 (" + ctl.State.Error + ")");
            Check(ctl.State.Status["night"] == DashStatus.Installed, "설치 뒤 Installed");
            Check(File.Exists(Path.Combine(templates, "Night", "Night.djson")), "DashTemplates/Night/Night.djson");
            Check(DashRecords.Load(recordPath).TryGetValue("Night", out DashRecord rec) && rec.Slug == "night"
                  && rec.ZipSha256 == Sha256Util.OfBytes(v1b), "설치 기록");
            Check(!Directory.Exists(work) || Directory.GetFiles(work).Length == 0, "받은 파일은 지움");
            Check(!ctl.State.Busy, "끝나면 Busy 아님");
            Check(ctl.State.Installed == 1, "설치 뒤 설치 1개 (실제 " + ctl.State.Installed + ")");
            Check(new DashController(templates, recordPath, work, dl, CatalogUrl, "0.20.1-lite").State.Installed == 1,
                  "다시 켜면 목록을 받지 않고도 설치 1개 (기록 + djson)");

            // 사이트가 대시를 고쳤다
            string v2 = Zip(("Night/Night.djson", "{\"v\":2}"), ("Night/_SHFonts/F.ttf", "font"));
            byte[] v2b = File.ReadAllBytes(v2);
            Publish(v2b);
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.UpdateAvailable, "사이트가 바꾸면 UpdateAvailable");
            ctl.Install("night");
            Check(ctl.State.Status["night"] == DashStatus.Installed
                  && Text(Path.Combine(templates, "Night", "Night.djson")) == "{\"v\":2}", "업데이트 설치");

            // 받은 파일이 목록과 다르면 설치하지 않는다
            Publish(v1b);
            dl.Files[fileUrl] = v2b;    // 목록은 v1 인데 v2 가 온다 (같은 크기가 아닐 수도)
            ctl.Refresh();
            ctl.Install("night");
            Check(ctl.State.Error == UpdateErrorKind.Integrity && ctl.State.ErrorSlug == "night", "해시·크기 불일치 → Integrity");
            Check(Text(Path.Combine(templates, "Night", "Night.djson")) == "{\"v\":2}", "불일치면 설치된 것 그대로");
            byte[] same = (byte[])v1b.Clone();
            same[same.Length - 30] ^= 0x55;    // 같은 크기, 다른 내용
            dl.Files[fileUrl] = same;
            ctl.Install("night");
            Check(ctl.State.Error == UpdateErrorKind.Integrity, "같은 크기 다른 내용 → Integrity");

            // 사용자가 Dash Studio 에서 고쳤다
            dl.Files[fileUrl] = v1b;
            File.WriteAllText(Path.Combine(templates, "Night", "Night.djson"), "{\"v\":2,\"mine\":1}");
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.Modified, "고친 대시는 Modified");

            // SimHub 이 다시 저장만 했다 (Metadata·$id·공백·숫자 쓰는 법·칸 순서·null) → 고친 것 아님
            string night = Path.Combine(templates, "Night", "Night.djson");
            File.WriteAllText(night, "\uFEFF{\r\n  \"$id\": \"7\",\r\n  \"v\": 2.0, \"z\": null,\r\n  \"Metadata\": {\"LastUsed\": 5}\r\n}");
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.UpdateAvailable, "SimHub 이 다시 저장만 한 대시는 Modified 아님 ("
                  + ctl.State.Status["night"] + ")");
            Check(DashFingerprint.OfBytes(Encoding.UTF8.GetBytes("{\"a\":[1,{\"b\":2}],\"c\":\"x\"}"))
                  == DashFingerprint.OfBytes(Encoding.UTF8.GetBytes("{\"c\":\"x\",\"$id\":\"1\",\"a\":[1.0,{\"$id\":\"2\",\"b\":2}]}"))
                  && DashFingerprint.OfBytes(Encoding.UTF8.GetBytes("{\"a\":[1,2]}")) != DashFingerprint.OfBytes(Encoding.UTF8.GetBytes("{\"a\":[2,1]}"))
                  && DashFingerprint.OfBytes(Encoding.UTF8.GetBytes("not json")) == null, "그림 지문: 꼴만 다른 건 같게, 순서 바뀐 배열은 다르게");

            // 예전 기록(지문 없음): 목록 받을 때 같은 판을 다시 받아 지문을 채운다
            Publish(v1b);
            dl.Files[fileUrl] = v1b;
            DashRecords.Save(recordPath, new[] { new DashRecord { Folder = "Night", Slug = "night", ZipSha256 = Sha256Util.OfBytes(v1b),
                DjsonSha256 = Sha256Util.OfBytes(Encoding.UTF8.GetBytes("{\"v\":1}")) } });
            File.WriteAllText(night, "{ \"v\": 1, \"Metadata\": {} }");
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.Installed
                  && DashRecords.Load(recordPath)["Night"].LayoutSha256 != null, "예전 기록도 다시 저장만 한 것이면 Installed (지문 채움)");
            File.WriteAllText(night, "{\"v\":3}");
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.Modified, "지문 채운 뒤에도 정말 고치면 Modified");
            File.WriteAllText(night, "{\"v\":2,\"mine\":1}");

            // 오프라인이면 목록 받기 실패 — 받아 둔 목록은 그대로
            dl.FailAll = true;
            ctl.Refresh();
            Check(ctl.State.Error == UpdateErrorKind.Network && ctl.State.Catalog != null
                  && ctl.State.Status["night"] == DashStatus.Modified, "오프라인: Network, 앞 목록 유지");
            dl.FailAll = false;

            // 다른 slug 의 기록이 같은 폴더에 있으면 그 대시의 것이 아니다
            DashRecords.Save(recordPath, new[] { new DashRecord { Folder = "Night", Slug = "someone-else", ZipSha256 = ShaA, DjsonSha256 = ShaA } });
            ctl.Refresh();
            Check(ctl.State.Status["night"] == DashStatus.Foreign, "다른 대시의 기록 → Foreign");

            // 플러그인 버전
            Publish(v1b, ",\"min_plugin\":\"0.21.0\"");
            ctl.Refresh();
            DashEntry e = ctl.State.Catalog.Entries[0];
            Check(ctl.NeedsNewerPlugin(e), "0.20.1-lite < 0.21.0 → 새 플러그인 필요");
            Check(!new DashController(templates, recordPath, work, dl, CatalogUrl, "0.21.0").NeedsNewerPlugin(e)
                  && !ctl.NeedsNewerPlugin(OneEntry("Dash", ShaA)), "같은 버전·min_plugin 없음 → 필요 없음");

            // 백그라운드: 하나가 도는 동안 다른 작업은 거절
            dl.Gate = new ManualResetEventSlim(false);
            int changed = 0;
            ctl.Changed += () => Interlocked.Increment(ref changed);
            Check(ctl.StartRefresh(), "StartRefresh 시작");
            Check(ctl.State.Busy && ctl.State.BusySlug == null, "도는 동안 Busy");
            Check(!ctl.StartInstall("night"), "도는 동안 다른 작업 거절");
            dl.Gate.Set();
            for (int i = 0; i < 200 && ctl.State.Busy; i++)
                Thread.Sleep(10);
            Check(!ctl.State.Busy && Volatile.Read(ref changed) >= 2, "끝나면 Busy 풀림, Changed 두 번 이상");
            dl.Gate = null;

            // 사용자가 DashTemplates 에서 폴더를 지웠다 — 기록만 남은 대시는 설치로 세지 않는다
            Directory.Delete(Path.Combine(templates, "Night"), true);
            Check(new DashController(templates, recordPath, work, dl, CatalogUrl, "0.20.1-lite").State.Installed == 0,
                  "폴더를 지우면 설치 0개 (기록만 남음)");
        }

        private static void VariantController()
        {
            string templates = NewDir("var-templates");
            string pluginDir = NewDir("var-plugin");
            string work = Path.Combine(_root, "var-work");
            string recordPath = Path.Combine(pluginDir, DashRecords.FileName);
            var dl = new FakeDownloader();
            byte[] small = File.ReadAllBytes(Zip(("Wheel/Wheel.djson", "{\"w\":800}")));
            byte[] big = File.ReadAllBytes(Zip(("Wheel_Big/Wheel_Big.djson", "{\"w\":1280}")));
            string smallSha = Sha256Util.OfBytes(small), bigSha = Sha256Util.OfBytes(big);
            dl.Files[CatalogUrl.AbsoluteUri] = B(Cat(Entry("wheel", "Wheel", smallSha, small.Length, extra:
                ",\"variants\":[" + SimhubVariant("small", "Wheel", smallSha, def: true, size: small.Length) + ","
                + SimhubVariant("big", "Wheel_Big", bigSha, size: big.Length) + "]")));
            dl.Files["https://simracing-utils.pages.dev/dashboards/wheel/Wheel.simhubdash"] = small;
            dl.Files["https://simracing-utils.pages.dev/dashboards/wheel/variants/Wheel_Big.simhubdash"] = big;
            var ctl = new DashController(templates, recordPath, work, dl, CatalogUrl, "0.22.0-lite");
            ctl.Refresh();
            Check(ctl.State.Error == null && ctl.State.Status["wheel"] == DashStatus.NotInstalled
                  && ctl.State.Status["wheel@big"] == DashStatus.NotInstalled, "판마다 상태 (wheel, wheel@big)");
            ctl.Install("wheel@big");
            Check(ctl.State.Error == null && ctl.State.InstalledSlug == "wheel@big", "큰 판 설치 (" + ctl.State.Error + ")");
            Check(File.Exists(Path.Combine(templates, "Wheel_Big", "Wheel_Big.djson")) && !Directory.Exists(Path.Combine(templates, "Wheel")),
                  "그 판의 폴더에만 설치");
            Check(ctl.State.Status["wheel@big"] == DashStatus.Installed && ctl.State.Status["wheel"] == DashStatus.NotInstalled,
                  "설치한 판만 Installed");
            ctl.Install("wheel");
            Check(ctl.State.Status["wheel"] == DashStatus.Installed && ctl.State.Status["wheel@big"] == DashStatus.Installed
                  && ctl.State.Installed == 2, "두 판을 나란히 설치할 수 있음");
            Check(DashRecords.Load(recordPath).TryGetValue("Wheel_Big", out DashRecord rec) && rec.Slug == "wheel@big",
                  "판의 설치 기록은 판 slug 로");
        }

        private static void MozaSave()
        {
            string templates = NewDir("moza-templates");
            string pluginDir = NewDir("moza-plugin");
            string work = Path.Combine(_root, "moza-work");
            string downloads = NewDir("moza-downloads");
            var dl = new FakeDownloader();
            byte[] simhub = File.ReadAllBytes(Zip(("Wheel/Wheel.djson", "{}")));
            byte[] mzdash = B("{\"name\":\"Nightshift FSR2\",\"v\":1}");
            string mozaUrl = "https://simracing-utils.pages.dev/dashboards/fsr2/Nightshift_FSR2.mzdash";
            void Publish(byte[] listed)
            {
                dl.Files[CatalogUrl.AbsoluteUri] = B(CatWithMoza(
                    new[] { Entry("wheel", "Wheel", Sha256Util.OfBytes(simhub), simhub.Length, extra: ",\"moza\":\"fsr2\"") },
                    Moza("fsr2", "Nightshift_FSR2.mzdash", Sha256Util.OfBytes(listed), listed.Length, extra: ",\"simhub\":\"wheel\"")));
            }
            Publish(mzdash);
            dl.Files[mozaUrl] = mzdash;
            var ctl = new DashController(templates, Path.Combine(pluginDir, DashRecords.FileName), work, dl, CatalogUrl, "0.21.0");
            string target = Path.Combine(downloads, "Nightshift_FSR2.mzdash");

            ctl.SaveMoza("fsr2", target);
            Check(ctl.State.Error == UpdateErrorKind.NotFound && ctl.State.ErrorSlug == "fsr2" && !File.Exists(target),
                  "목록 전엔 받을 것이 없음 (NotFound)");

            ctl.Refresh();
            ctl.SaveMoza("fsr2", target);
            Check(ctl.State.Error == null && ctl.State.SavedSlug == "fsr2" && ctl.State.SavedPath == target,
                  "저장 성공 (" + ctl.State.Error + ")");
            Check(File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(mzdash), "고른 곳에 받은 그대로");
            Check(Directory.GetFiles(downloads).Length == 1, "저장한 폴더에 임시 파일이 남지 않음");
            Check(!Directory.Exists(work) || Directory.GetFiles(work).Length == 0, "받은 파일은 지움");
            Check(!Directory.Exists(Path.Combine(templates, "Nightshift_FSR2")) && Directory.GetDirectories(templates).Length == 0,
                  "MOZA 판은 DashTemplates 에 설치하지 않음");

            // 사이트가 고쳤다 — 같은 곳에 다시 받으면 덮는다
            byte[] v2 = B("{\"name\":\"Nightshift FSR2\",\"v\":2,\"more\":true}");
            Publish(v2);
            dl.Files[mozaUrl] = v2;
            ctl.Refresh();
            ctl.SaveMoza("fsr2", target);
            Check(ctl.State.Error == null && File.ReadAllBytes(target).SequenceEqual(v2), "있던 파일을 새 판으로 덮음");

            // 받은 것이 목록과 다르면 고른 곳을 건드리지 않는다
            dl.Files[mozaUrl] = mzdash;
            ctl.SaveMoza("fsr2", target);
            Check(ctl.State.Error == UpdateErrorKind.Integrity && ctl.State.ErrorSlug == "fsr2" && ctl.State.SavedSlug == null,
                  "크기·해시 불일치 → Integrity");
            Check(File.ReadAllBytes(target).SequenceEqual(v2) && Directory.GetFiles(downloads).Length == 1,
                  "불일치면 있던 파일 그대로, 임시 파일 없음");
            dl.Files[mozaUrl] = v2;

            ctl.SaveMoza("fsr2", "relative.mzdash");
            Check(ctl.State.Error == UpdateErrorKind.Io, "상대 경로는 거절 (Io)");
            ctl.SaveMoza("fsr2", Path.Combine(downloads, "no-such-folder", "x.mzdash"));
            Check(ctl.State.Error == UpdateErrorKind.Io && Directory.GetFiles(downloads).Length == 1, "없는 폴더 → Io, 남는 것 없음");
            ctl.SaveMoza("wheel", target);
            Check(ctl.State.Error == UpdateErrorKind.NotFound, "SimHub 대시 slug 로는 MOZA 저장 없음");

            // 백그라운드 — 받는 동안 BusySlug 는 MOZA slug, 다른 작업은 거절
            string second = Path.Combine(downloads, "copy.mzdash");
            dl.Gate = new ManualResetEventSlim(false);
            Check(ctl.StartSaveMoza("fsr2", second), "StartSaveMoza 시작");
            Check(ctl.State.Busy && ctl.State.BusySlug == "fsr2" && ctl.State.SavedSlug == null, "도는 동안 Busy, BusySlug = MOZA slug");
            Check(!ctl.StartInstall("wheel"), "도는 동안 설치 거절");
            dl.Gate.Set();
            for (int i = 0; i < 200 && ctl.State.Busy; i++)
                Thread.Sleep(10);
            Check(!ctl.State.Busy && ctl.State.SavedSlug == "fsr2" && ctl.State.SavedPath == second
                  && File.ReadAllBytes(second).SequenceEqual(v2), "백그라운드 저장 끝");
            dl.Gate = null;

            // 다음 작업이 시작되면 "저장했습니다"는 지워진다
            dl.Files["https://simracing-utils.pages.dev/dashboards/wheel/Wheel.simhubdash"] = simhub;
            Check(ctl.StartInstall("wheel"), "StartInstall 시작");
            for (int i = 0; i < 200 && ctl.State.Busy; i++)
                Thread.Sleep(10);
            Check(ctl.State.SavedSlug == null && ctl.State.SavedPath == null && ctl.State.InstalledSlug == "wheel",
                  "설치하면 저장 표시는 지워짐 (" + ctl.State.Error + ")");
        }

        // -- 도우미 ----------------------------------------------------------------

        private static void Section(string name, Action body)
        {
            int before = Failures.Count;
            try
            {
                body();
            }
            catch (Exception ex)
            {
                Failures.Add(name + ": 예외 " + ex.GetType().Name + " — " + ex.Message
                             + (Environment.GetEnvironmentVariable("SELFTEST_TRACE") == "1" ? "\n" + ex.StackTrace : ""));
            }
            Console.WriteLine((Failures.Count == before ? "  ✓ " : "  ✗ ") + name);
        }

        private static void Check(bool cond, string what)
        {
            if (cond)
                _pass++;
            else
                Failures.Add(what);
        }

        private static void Throws(UpdateErrorKind kind, Action action, string what)
        {
            try
            {
                action();
                Failures.Add(what + ": 예외가 나야 하는데 성공함");
            }
            catch (UpdateException ex) when (ex.Kind == kind)
            {
                _pass++;
            }
            catch (Exception ex)
            {
                Failures.Add(what + ": " + kind + " 기대, 실제 "
                             + (ex is UpdateException ue ? ue.Kind.ToString() : ex.GetType().Name) + " — " + ex.Message);
            }
        }

        // -- 카드 그림 -----------------------------------------------------------

        private static string ShotFields(string url, string sha, long size) =>
            ",\"shot\":\"" + url + "\",\"shot_sha256\":\"" + sha + "\",\"shot_size\":" + size;

        private static void Shots()
        {
            // 목록 읽기 — 그림이 이상하면 항목은 남고 그림만 없다
            DashCatalog c = DashCatalog.Parse(CatWithMoza(new[]
                {
                    Entry("ok", "Ok", ShaA, extra: ShotFields("/dashboards/ok/shot.png", ShaB.ToUpperInvariant(), 500)),
                    Entry("far", "Far", ShaA, extra: ShotFields("https://evil.example/shot.png", ShaB, 500)),
                    Entry("badsha", "BadSha", ShaA, extra: ShotFields("/dashboards/badsha/shot.png", "xyz", 500)),
                    Entry("huge", "Huge", ShaA, extra: ShotFields("/dashboards/huge/shot.png", ShaB, DashCatalog.ShotMax + 1)),
                    Entry("empty", "Empty", ShaA, extra: ShotFields("/dashboards/empty/shot.png", ShaB, 0)),
                    Entry("none", "None", ShaA),
                },
                Moza("m", "M.mzdash", ShaA, extra: ShotFields("/dashboards/m/shot%20one.png", ShaA, 10))), CatalogUrl);
            Check(c.Entries.Count == 6 && c.Skipped.Count == 0, "그림이 이상해도 항목은 다 남음 (뺀 것 " + c.Skipped.Count + ")");
            DashShot ok = c.Entries[0].Shot;
            Check(ok != null && ok.Url.AbsoluteUri == "https://simracing-utils.pages.dev/dashboards/ok/shot.png"
                  && ok.Sha256 == ShaB && ok.Size == 500, "그림 주소는 목록 기준 절대 주소, sha256 소문자로");
            Check(c.Entries.Skip(1).All(e => e.Shot == null), "다른 호스트·이상한 해시·너무 큼·0 바이트·없음 → 그림 없음");
            Check(c.Moza[0].Shot != null && c.Moza[0].Shot.Url.AbsolutePath == "/dashboards/m/shot%20one.png", "MOZA 항목의 그림");

            // 받기 — 해시가 맞는 것만 남고, 다시 받을 때는 바뀐 것만 받는다
            string templates = NewDir("shot-templates");
            string work = Path.Combine(_root, "shot-work");
            var dl = new FakeDownloader();
            byte[] pngA = B("PNG-A"), pngM = B("PNG-M-1"), pngBad = B("PNG-BAD"), pngBig = B("PNG-BIG-TOO-LONG");
            string urlA = "https://simracing-utils.pages.dev/dashboards/a/shot.png";
            string urlM = "https://simracing-utils.pages.dev/dashboards/m/shot.png";
            string urlBad = "https://simracing-utils.pages.dev/dashboards/bad/shot.png";
            string urlBig = "https://simracing-utils.pages.dev/dashboards/big/shot.png";
            string urlGone = "https://simracing-utils.pages.dev/dashboards/gone/shot.png";
            void Publish(byte[] m)
            {
                dl.Files[CatalogUrl.AbsoluteUri] = B(CatWithMoza(new[]
                    {
                        Entry("a", "A", ShaA, extra: ShotFields(urlA, Sha256Util.OfBytes(pngA), pngA.Length)),
                        // 받은 것의 해시가 목록과 다름
                        Entry("bad", "Bad", ShaA, extra: ShotFields(urlBad, ShaB, pngBad.Length)),
                        // 목록이 적은 크기보다 길게 온다
                        Entry("big", "Big", ShaA, extra: ShotFields(urlBig, Sha256Util.OfBytes(pngBig), 5)),
                        // 서버에 없다
                        Entry("gone", "Gone", ShaA, extra: ShotFields(urlGone, ShaA, 5)),
                    },
                    Moza("m", "M.mzdash", ShaA, extra: ShotFields(urlM, Sha256Util.OfBytes(m), m.Length))));
                dl.Files[urlM] = m;
            }
            dl.Files[urlA] = pngA;
            dl.Files[urlBad] = pngBad;
            dl.Files[urlBig] = pngBig;
            Publish(pngM);
            string shotsDir = Path.Combine(work, "shots");
            Directory.CreateDirectory(shotsDir);
            File.WriteAllText(Path.Combine(shotsDir, "stray.png"), "지난 판의 남은 파일");
            File.WriteAllText(Path.Combine(shotsDir, ShaB + ".png.download.part"), "받다 끊긴 파일");
            var ctl = new DashController(templates, Path.Combine(templates, "rec.txt"), work, dl, CatalogUrl, "0.20.1-lite");
            int changes = 0;
            ctl.Changed += () => changes++;
            ctl.Refresh();
            DashCatalog cat = ctl.State.Catalog;
            DashEntry a = cat.Entries.First(e => e.Slug == "a");
            MozaEntry mz = cat.Moza[0];
            string pathA = ctl.ShotPath(a.Shot), pathM = ctl.ShotPath(mz.Shot);
            Check(pathA != null && File.ReadAllBytes(pathA).SequenceEqual(pngA), "SimHub 대시의 그림을 받아 둠");
            Check(pathM != null && File.ReadAllBytes(pathM).SequenceEqual(pngM), "MOZA 대시의 그림을 받아 둠");
            Check(ctl.State.Shots.Count == 2, "해시가 틀린 것·너무 큰 것·없는 것은 남기지 않음 (실제 " + ctl.State.Shots.Count + ")");
            Check(ctl.ShotPath(cat.Entries.First(e => e.Slug == "bad").Shot) == null
                  && ctl.ShotPath(cat.Entries.First(e => e.Slug == "big").Shot) == null, "실패한 그림은 경로 없음");
            Check(Directory.GetFiles(shotsDir).Length == 2, "그림 폴더엔 확인한 두 장만 (남은 파일·받다 만 파일은 지움, 실제 "
                  + string.Join(", ", Directory.GetFiles(shotsDir).Select(Path.GetFileName)) + ")");
            Check(changes >= 3, "한 장 늘 때마다 Changed (실제 " + changes + "번)");
            Check(!ctl.State.Busy && ctl.State.Error == null, "그림 실패는 목록 상태에 오류를 남기지 않음");

            // 다시 받기: 바뀐 MOZA 그림만 새로 받고, 옛 그림 파일은 지운다
            byte[] pngM2 = B("PNG-M-2");
            Publish(pngM2);
            int before = dl.Requests.Count(u => u == urlA);
            ctl.Refresh();
            string pathM2 = ctl.ShotPath(ctl.State.Catalog.Moza[0].Shot);
            Check(dl.Requests.Count(u => u == urlA) == before, "그대로인 그림은 다시 받지 않음");
            Check(pathM2 != null && pathM2 != pathM && File.ReadAllBytes(pathM2).SequenceEqual(pngM2), "바뀐 그림은 새로 받음");
            Check(!File.Exists(pathM), "옛 그림 파일은 지움");

            // 캐시가 깨졌으면 다시 받는다
            File.WriteAllText(pathA, "깨진 파일");
            ctl.Refresh();
            Check(File.ReadAllBytes(ctl.ShotPath(a.Shot)).SequenceEqual(pngA), "해시가 안 맞는 캐시는 다시 받음");

            // 오프라인이면 받아 둔 그림은 남고 (목록을 못 받으니 그림도 그대로)
            dl.FailAll = true;
            ctl.Refresh();
            Check(ctl.State.Error == UpdateErrorKind.Network && ctl.ShotPath(a.Shot) != null, "오프라인이어도 받아 둔 그림 경로는 그대로");
        }
    }
}
