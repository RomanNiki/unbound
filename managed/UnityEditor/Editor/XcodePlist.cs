using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UnityEditor.iOS.Xcode
{
    public partial class PlistElement
    {
        protected PlistElement() { }

        public string AsString() => ((PlistElementString)this).value;
        public int AsInteger() => ((PlistElementInteger)this).value;
        public bool AsBoolean() => ((PlistElementBoolean)this).value;
        public PlistElementArray AsArray() => (PlistElementArray)this;
        public PlistElementDict AsDict() => (PlistElementDict)this;
        public float AsReal() => ((PlistElementReal)this).value;
        public DateTime AsDate() => ((PlistElementDate)this).value;

        public PlistElement this[string key]
        {
            get => AsDict()[key];
            set => AsDict()[key] = value;
        }
    }

    public partial class PlistElementString : PlistElement
    {
        public string value;
        public PlistElementString(string v) { value = v; }
    }

    public partial class PlistElementInteger : PlistElement
    {
        public int value;
        public PlistElementInteger(int v) { value = v; }
    }

    public partial class PlistElementReal : PlistElement
    {
        public float value;
        public PlistElementReal(float v) { value = v; }
    }

    public partial class PlistElementBoolean : PlistElement
    {
        public bool value;
        public PlistElementBoolean(bool v) { value = v; }
    }

    public partial class PlistElementDate : PlistElement
    {
        public DateTime value;
        public PlistElementDate(DateTime date) { value = date; }
    }

    internal sealed class PlistElementData : PlistElement
    {
        internal string base64Value;
        internal PlistElementData(string base64) { base64Value = base64 ?? string.Empty; }
    }

    public partial class PlistElementArray : PlistElement
    {
        public List<PlistElement> values;

        public PlistElementArray()
        {
            values = new List<PlistElement>();
        }

        public void AddString(string val) => values.Add(new PlistElementString(val));
        public void AddInteger(int val) => values.Add(new PlistElementInteger(val));
        public void AddBoolean(bool val) => values.Add(new PlistElementBoolean(val));
        public void AddDate(DateTime val) => values.Add(new PlistElementDate(val));
        public void AddReal(float val) => values.Add(new PlistElementReal(val));

        public PlistElementArray AddArray()
        {
            var arr = new PlistElementArray();
            values.Add(arr);
            return arr;
        }

        public PlistElementDict AddDict()
        {
            var dict = new PlistElementDict();
            values.Add(dict);
            return dict;
        }
    }

    public partial class PlistElementDict : PlistElement
    {
        readonly SortedDictionary<string, PlistElement> m_PrivateValue = new SortedDictionary<string, PlistElement>(StringComparer.Ordinal);

        public PlistElementDict() { }

        public IDictionary<string, PlistElement> values => m_PrivateValue;

        public new PlistElement this[string key]
        {
            get => m_PrivateValue.TryGetValue(key, out var val) ? val : null;
            set => m_PrivateValue[key] = value;
        }

        public void SetInteger(string key, int val) => m_PrivateValue[key] = new PlistElementInteger(val);
        public void SetString(string key, string val) => m_PrivateValue[key] = new PlistElementString(val);
        public void SetBoolean(string key, bool val) => m_PrivateValue[key] = new PlistElementBoolean(val);
        public void SetDate(string key, DateTime val) => m_PrivateValue[key] = new PlistElementDate(val);
        public void SetReal(string key, float val) => m_PrivateValue[key] = new PlistElementReal(val);

        public PlistElementArray CreateArray(string key)
        {
            var arr = new PlistElementArray();
            m_PrivateValue[key] = arr;
            return arr;
        }

        public PlistElementDict CreateDict(string key)
        {
            var dict = new PlistElementDict();
            m_PrivateValue[key] = dict;
            return dict;
        }
    }

    public partial class PlistDocument
    {
        public PlistElementDict root;
        public string version;

        public PlistDocument()
        {
            root = new PlistElementDict();
            version = "1.0";
        }

        public void Create()
        {
            ReadFromString(
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
                "<plist version=\"1.0\">\n  <dict>\n  </dict>\n</plist>\n");
        }

        internal static XDocument ParseXmlNoDtd(string text)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreComments = true,
            };
            using var reader = XmlReader.Create(new StringReader(text ?? string.Empty), settings);
            return XDocument.Load(reader);
        }

        public void ReadFromFile(string path)
        {
            ReadFromString(File.ReadAllText(path));
        }

        public void ReadFromStream(TextReader tr)
        {
            ReadFromString(tr.ReadToEnd());
        }

        public void ReadFromString(string text)
        {
            var doc = ParseXmlNoDtd(text);
            var plistEl = doc.Root;
            if (plistEl == null || plistEl.Name.LocalName != "plist")
                throw new Exception("Invalid plist XML: missing <plist> root element.");

            version = (string)plistEl.Attribute("version") ?? "1.0";
            var dictEl = plistEl.Element("dict");
            root = dictEl != null ? ReadDict(dictEl) : new PlistElementDict();
        }

        public void WriteToFile(string path)
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(path, WriteToString(), utf8NoBom);
        }

        public void WriteToStream(TextWriter tw)
        {
            tw.Write(WriteToString());
        }

        public string WriteToString()
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
            sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
            sb.Append("<plist version=\"").Append(XmlEscape(string.IsNullOrEmpty(version) ? "1.0" : version)).Append("\">\n");
            WriteElement(sb, root ?? new PlistElementDict(), 1);
            sb.Append("</plist>\n");
            return sb.ToString();
        }

        static PlistElementDict ReadDict(XElement el)
        {
            var dict = new PlistElementDict();
            var children = new List<XElement>(el.Elements());
            for (int i = 0; i + 1 < children.Count; i += 2)
            {
                if (children[i].Name.LocalName != "key")
                    continue;
                string key = children[i].Value;
                var val = ReadElement(children[i + 1]);
                if (val != null)
                    dict[key] = val;
            }
            return dict;
        }

        static PlistElementArray ReadArray(XElement el)
        {
            var arr = new PlistElementArray();
            foreach (var child in el.Elements())
            {
                var item = ReadElement(child);
                if (item != null)
                    arr.values.Add(item);
            }
            return arr;
        }

        static PlistElement ReadElement(XElement el)
        {
            switch (el.Name.LocalName)
            {
                case "string":
                    return new PlistElementString(el.Value);
                case "integer":
                    return int.TryParse(el.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv)
                        ? new PlistElementInteger(iv)
                        : new PlistElementInteger(0);
                case "real":
                    return float.TryParse(el.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fv)
                        ? new PlistElementReal(fv)
                        : new PlistElementReal(0f);
                case "true":
                    return new PlistElementBoolean(true);
                case "false":
                    return new PlistElementBoolean(false);
                case "date":
                    return DateTime.TryParse(el.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
                        ? new PlistElementDate(dt)
                        : new PlistElementDate(DateTime.UnixEpoch);
                case "data":
                    return new PlistElementData(el.Value);
                case "dict":
                    return ReadDict(el);
                case "array":
                    return ReadArray(el);
                default:
                    return null;
            }
        }

        static void WriteIndent(StringBuilder sb, int depth)
        {
            for (int i = 0; i < depth; i++)
                sb.Append("  ");
        }

        static void WriteElement(StringBuilder sb, PlistElement el, int depth)
        {
            if (el is PlistElementDict dict)
            {
                WriteIndent(sb, depth);
                sb.Append("<dict>\n");
                foreach (var kv in dict.values)
                {
                    if (kv.Value == null) continue;
                    WriteIndent(sb, depth + 1);
                    sb.Append("<key>").Append(XmlEscape(kv.Key)).Append("</key>\n");
                    WriteElement(sb, kv.Value, depth + 1);
                }
                WriteIndent(sb, depth);
                sb.Append("</dict>\n");
            }
            else if (el is PlistElementArray arr)
            {
                WriteIndent(sb, depth);
                sb.Append("<array>\n");
                foreach (var item in arr.values)
                {
                    if (item == null) continue;
                    WriteElement(sb, item, depth + 1);
                }
                WriteIndent(sb, depth);
                sb.Append("</array>\n");
            }
            else if (el is PlistElementString s)
            {
                WriteIndent(sb, depth);
                sb.Append("<string>").Append(XmlEscape(s.value ?? string.Empty)).Append("</string>\n");
            }
            else if (el is PlistElementInteger iv)
            {
                WriteIndent(sb, depth);
                sb.Append("<integer>").Append(iv.value.ToString(CultureInfo.InvariantCulture)).Append("</integer>\n");
            }
            else if (el is PlistElementReal rv)
            {
                WriteIndent(sb, depth);
                sb.Append("<real>").Append(rv.value.ToString("R", CultureInfo.InvariantCulture)).Append("</real>\n");
            }
            else if (el is PlistElementBoolean bv)
            {
                WriteIndent(sb, depth);
                sb.Append(bv.value ? "<true />\n" : "<false />\n");
            }
            else if (el is PlistElementDate dv)
            {
                WriteIndent(sb, depth);
                sb.Append("<date>").Append(dv.value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append("</date>\n");
            }
            else if (el is PlistElementData data)
            {
                WriteIndent(sb, depth);
                sb.Append("<data>").Append(XmlEscape(data.base64Value)).Append("</data>\n");
            }
        }

        static string XmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("&", "&amp;")
                    .Replace("<", "&lt;")
                    .Replace(">", "&gt;")
                    .Replace("\"", "&quot;")
                    .Replace("'", "&apos;");
        }
    }
}
