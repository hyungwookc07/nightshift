using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using TeamRadio56.Core.Update;

namespace TeamRadio56.Core.Dashboards
{
    /// <summary>
    /// .djson 의 "그림 내용" 지문. SimHub 은 대시를 고르거나 띄우기만 해도 .djson 을 자기 식으로 다시 저장한다
    /// (Metadata 칸, $id 번호, 칸 순서, 숫자 쓰는 법, 공백) — 파일 해시만 보면 손대지 않은 대시도 "고친 흔적"으로 보인다.
    /// 그래서 그런 것을 빼고 같은 꼴로 다시 쓴 글의 sha256 을 쓴다: 맨 위 Metadata 는 빼고, $id·$ref 번호와 null 값은 빼고,
    /// 칸은 이름순, 숫자는 double 로 읽어 다시 쓴다. 읽지 못하면 null (그때는 파일 해시로만 판단).
    /// </summary>
    public static class DashFingerprint
    {
        public static string OfFile(string path)
        {
            try
            {
                return OfBytes(File.ReadAllBytes(path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string OfBytes(byte[] data)
        {
            string c = Canonical(data);
            return c == null ? null : Sha256Util.OfBytes(Encoding.UTF8.GetBytes(c));
        }

        /// <summary>지문을 만드는 같은 꼴의 글 (진단 로그에서 처음 다른 곳을 찾을 때도 쓴다). 못 읽으면 null.</summary>
        public static string Canonical(byte[] data)
        {
            try
            {
                int skip = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
                XElement root;
                using (XmlDictionaryReader r = JsonReaderWriterFactory.CreateJsonReader(
                           data, skip, data.Length - skip, XmlDictionaryReaderQuotas.Max))
                    root = XElement.Load(r);
                var sb = new StringBuilder(data.Length / 2);
                Write(root, sb, true);
                return sb.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string NameOf(XElement e)
        {
            XAttribute item = e.Attribute("item");
            return item != null ? item.Value : e.Name.LocalName;
        }

        private static void Write(XElement e, StringBuilder sb, bool top)
        {
            string type = (string)e.Attribute("type") ?? "string";
            switch (type)
            {
                case "object":
                    var members = new List<KeyValuePair<string, XElement>>();
                    foreach (XElement c in e.Elements())
                    {
                        string n = NameOf(c);
                        if (n == "$id" || n == "$ref" || (top && n == "Metadata") || (string)c.Attribute("type") == "null")
                            continue;
                        members.Add(new KeyValuePair<string, XElement>(n, c));
                    }
                    members.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                    sb.Append('{');
                    foreach (var m in members)
                    {
                        Str(m.Key, sb);
                        sb.Append(':');
                        Write(m.Value, sb, false);
                        sb.Append(',');
                    }
                    sb.Append('}');
                    break;
                case "array":
                    sb.Append('[');
                    foreach (XElement c in e.Elements())
                    {
                        Write(c, sb, false);
                        sb.Append(',');
                    }
                    sb.Append(']');
                    break;
                case "number":
                    double d;
                    sb.Append(double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                        ? d.ToString("R", CultureInfo.InvariantCulture) : e.Value);
                    break;
                case "boolean":
                    sb.Append(e.Value);
                    break;
                case "null":
                    sb.Append("null");
                    break;
                default:
                    Str(e.Value, sb);
                    break;
            }
        }

        private static void Str(string s, StringBuilder sb)
        {
            sb.Append('"');
            foreach (char ch in s)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\');
                sb.Append(ch);
            }
            sb.Append('"');
        }

        /// <summary>두 글이 처음 다른 곳 앞뒤 조금 (로그용). 같으면 null.</summary>
        public static string FirstDifference(string a, string b, int around = 80)
        {
            if (a == null || b == null || a == b)
                return null;
            int i = 0, n = Math.Min(a.Length, b.Length);
            while (i < n && a[i] == b[i])
                i++;
            int from = Math.Max(0, i - around);
            Func<string, string> cut = s => s.Substring(from, Math.Min(s.Length - from, around * 2));
            return "@" + i + " 설치: …" + cut(a) + "… / 지금: …" + cut(b) + "…";
        }
    }
}
