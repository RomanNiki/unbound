using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Unbound.Runtime
{
    /// <summary>
    /// A Unity YAML file as text, parsed so it can be written back as the Editor writes it: every
    /// scalar keeps its text, every map and sequence its style (block, or flow as in
    /// <c>{x: 0, y: -9.81, z: 0}</c> and <c>[]</c>), so an unchanged file writes out byte for byte
    /// and an edited one differs only where the values did (as the Editor's own save of a settings
    /// asset does). The subset the Editor writes: block maps two spaces in, block sequences at their
    /// key's indentation, single-line flow maps and empty flow sequences.
    /// </summary>
    internal sealed class YText
    {
        internal YKind Kind;
        internal bool Flow;
        internal bool TagManagerQuote;
        internal bool QuoteEndsAtHeader;
        /// <summary>A scalar's text as written (quotes included, lines the Editor wrapped kept); empty
        /// for an empty scalar. A flow map's text as read, or null once it changed (it is then
        /// written from its entries).</summary>
        internal string Raw = "";
        internal readonly List<string> Keys = new List<string>();
        internal readonly List<YText> Values = new List<YText>();
        internal readonly List<YText> Items = new List<YText>();

        internal static YText Scalar(string raw) => new YText { Kind = YKind.Scalar, Raw = raw ?? "" };
        internal static YText Map(bool flow = false) => new YText { Kind = YKind.Map, Flow = flow };
        internal static YText Seq(bool flow = false) => new YText { Kind = YKind.Seq, Flow = flow };

        internal YText Get(string key)
        {
            for (int i = 0; i < Keys.Count; i++)
                if (Keys[i] == key) return Values[i];
            return null;
        }

        internal static string UnquoteKey(string key) =>
            key.Length >= 2 && ((key[0] == '\'' && key[key.Length - 1] == '\'')
                || (key[0] == '"' && key[key.Length - 1] == '"'))
            ? UnityYamlText.Unquote(key)
            : key;

        /// <summary>The raw key stored in this map matching <paramref name="key"/> (exact first,
        /// else a quoted key whose unquoted text equals <paramref name="key"/>), or null.</summary>
        internal string FindRawKey(string key, out YText value)
        {
            for (int i = 0; i < Keys.Count; i++)
                if (Keys[i] == key) { value = Values[i]; return Keys[i]; }
            for (int i = 0; i < Keys.Count; i++)
            {
                var k = Keys[i];
                if (k.Length >= 2 && ((k[0] == '\'' && k[k.Length - 1] == '\'')
                        || (k[0] == '"' && k[k.Length - 1] == '"'))
                    && UnityYamlText.Unquote(k) == key)
                {
                    value = Values[i];
                    return k;
                }
            }
            value = null;
            return null;
        }

        internal void Set(string key, YText value)
        {
            for (int i = 0; i < Keys.Count; i++)
                if (Keys[i] == key) { Values[i] = value; return; }
            Keys.Add(key);
            Values.Add(value);
        }

        internal void Add(string key, YText value)
        {
            Keys.Add(key);
            Values.Add(value);
        }

        internal bool Remove(string key)
        {
            int index = Keys.IndexOf(key);
            if (index < 0) return false;
            Keys.RemoveAt(index);
            Values.RemoveAt(index);
            return true;
        }

        /// <summary>Replaces <paramref name="key"/>'s value, or inserts the key where
        /// <paramref name="order"/> (the order the Editor writes this map's keys in) puts it: after
        /// the last key present that comes before it, else before the first that comes after it,
        /// else at the end.</summary>
        internal void SetInOrder(string key, YText value, IReadOnlyList<string> order)
        {
            int index = Keys.IndexOf(key);
            if (index >= 0)
            {
                Values[index] = value;
                return;
            }
            int rank = IndexOf(order, key);
            int at = -1;
            if (rank >= 0)
            {
                for (int i = 0; i < Keys.Count; i++)
                {
                    int other = IndexOf(order, Keys[i]);
                    if (other >= 0 && other < rank) at = i + 1;
                }
                if (at < 0)
                    for (int i = 0; i < Keys.Count && at < 0; i++)
                        if (IndexOf(order, Keys[i]) > rank) at = i;
            }
            if (at < 0) at = Keys.Count;
            Keys.Insert(at, key);
            Values.Insert(at, value);
        }

        static int IndexOf(IReadOnlyList<string> list, string item)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == item) return i;
            return -1;
        }

        /// <summary>A scalar's value (quotes and escapes resolved).</summary>
        internal string Text => Kind == YKind.Scalar ? UnityYamlText.Unquote(Raw, TagManagerQuote, QuoteEndsAtHeader) : "";

        internal YText Clone()
        {
            var copy = new YText { Kind = Kind, Flow = Flow, Raw = Raw, TagManagerQuote = TagManagerQuote, QuoteEndsAtHeader = QuoteEndsAtHeader };
            copy.Keys.AddRange(Keys);
            foreach (var v in Values) copy.Values.Add(v.Clone());
            foreach (var i in Items) copy.Items.Add(i.Clone());
            return copy;
        }

        /// <summary>The managed reader's form of the node.</summary>
        internal YNode ToNode()
        {
            switch (Kind)
            {
                case YKind.Scalar: return YNode.MakeScalar(Text);
                case YKind.Seq:
                {
                    var items = new YNode[Items.Count];
                    for (int i = 0; i < items.Length; i++) items[i] = Items[i].ToNode();
                    return new YNode { Kind = YKind.Seq, Items = items };
                }
                case YKind.Map:
                {
                    var keys = new string[Keys.Count];
                    for (int i = 0; i < keys.Length; i++)
                        keys[i] = UnquoteKey(Keys[i]);
                    var values = new YNode[Values.Count];
                    for (int i = 0; i < values.Length; i++) values[i] = Values[i].ToNode();
                    return new YNode { Kind = YKind.Map, Keys = keys, Values = values };
                }
                default: return YNode.Null;
            }
        }
    }

    /// <summary>A document of a Unity YAML file: its header line (<c>--- !u!13 &amp;1</c>), its class
    /// key and its body.</summary>
    internal sealed class YTextDocument
    {
        internal string Header;
        internal int ClassId;
        internal long FileId;
        internal string ClassName;
        internal YText Body;
    }

    internal static class UnityYamlText
    {
        internal const string Preamble = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";

        // ---------------------------------------------------------------- reading

        sealed class Line
        {
            internal int Indent;
            internal int EmptyLinesBefore;
            internal bool TrailingBlankLine;
            internal bool UnterminatedLine;
            internal string Text;
        }

        internal static List<YTextDocument> Parse(string text, bool tagManagerScalars = false)
        {
            // The Editor writes LF; a file saved with CRLF reads as the same YAML (and is written
            // back with LF, as the Editor writes it).
            text = text.Replace("\r\n", "\n");
            if (tagManagerScalars) return ParseTagManager(text);

            var docs = new List<YTextDocument>();
            var lines = new List<Line>();
            string header = null;
            void Flush()
            {
                if (header == null) return;
                int at = 0;
                docs.Add(ReadDocument(header, lines, ref at, false));
                lines.Clear();
            }
            char quote = '\0';
            foreach (var raw in text.Split('\n'))
            {
                if (Continues(lines, raw, ref quote)) continue;
                if (raw.StartsWith("%", StringComparison.Ordinal)) continue;
                if (raw.StartsWith("--- ", StringComparison.Ordinal))
                {
                    Flush();
                    header = raw;
                    continue;
                }
                if (header != null) Add(lines, raw, ref quote);
            }
            Flush();
            return docs;
        }

        static List<YTextDocument> ParseTagManager(string text)
        {
            var docs = new List<YTextDocument>();
            var lines = new List<Line>();
            int emptyLines = 0;
            foreach (var raw in text.Split('\n'))
            {
                if (raw.Length == 0) emptyLines++;
                else
                {
                    lines.Add(PhysicalLine(raw, emptyLines));
                    emptyLines = 0;
                }
            }
            if (lines.Count > 0)
            {
                lines[^1].TrailingBlankLine = emptyLines > 1;
                lines[^1].UnterminatedLine = !text.EndsWith('\n');
            }
            int at = 0;
            while (at < lines.Count)
            {
                var line = lines[at++];
                if (line.Indent != 0 || !TryTagManagerHeader(line.Text, out int classId, out long fileId) || classId != 78)
                    continue;
                while (at < lines.Count && (lines[at].Text.Length == 0 || lines[at].Text.StartsWith('#'))) at++;
                if (at < lines.Count && lines[at].Indent == 0 && lines[at].Text.AsSpan().TrimEnd(" \t").SequenceEqual("TagManager:"))
                    docs.Add(ReadDocument(line.Text, lines, ref at, true));
                else
                    docs.Add(new YTextDocument { Header = line.Text, ClassId = classId, FileId = fileId, ClassName = "TagManager", Body = YText.Map() });
            }
            return docs;
        }

        static YTextDocument ReadDocument(string header, List<Line> lines, ref int at, bool tagManagerScalars)
        {
            var doc = new YTextDocument { Header = header };
            if (!tagManagerScalars || !TryTagManagerHeader(header, out doc.ClassId, out doc.FileId))
                ParseHeader(header, doc);
            if (at < lines.Count && (!tagManagerScalars || !DocumentMarker(lines[at])))
            {
                var first = lines[at++];
                var classLine = tagManagerScalars ? first.Text.TrimEnd(' ', '\t') : first.Text;
                doc.ClassName = classLine.EndsWith(':') ? classLine[..^1] : classLine;
                if (at < lines.Count && (!tagManagerScalars || lines[at].Indent > first.Indent))
                    doc.Body = ParseBlock(lines, ref at, lines[at].Indent, tagManagerScalars);
            }
            doc.Body ??= YText.Map();
            if (tagManagerScalars && doc.Body.Kind == YKind.Map && doc.Body.Get("tags") == null)
                doc.Body.Add("tags", YText.Seq(flow: true));
            return doc;
        }

        static bool DocumentMarker(Line line) =>
            line.Indent == 0 && (line.Text == "---" || line.Text.StartsWith("--- ", StringComparison.Ordinal) ||
                line.Text.StartsWith("---\t", StringComparison.Ordinal) || TryTagManagerHeader(line.Text, out _, out _));

        static bool TryTagManagerHeader(string text, out int classId, out long fileId)
        {
            classId = 0;
            fileId = 0;
            if (!text.StartsWith("---", StringComparison.Ordinal)) return false;
            const string whitespace = " \t\r\v\f";
            var rest = text.AsSpan(3).TrimStart(whitespace);
            if (!rest.StartsWith("!u!", StringComparison.Ordinal)) return false;
            rest = rest.Slice(3).TrimStart(whitespace);
            var classNumber = DecimalPrefix(ref rest);
            rest = rest.TrimStart(whitespace);
            if (classNumber.IsEmpty || rest.IsEmpty || rest[0] != '&') return false;
            rest = rest.Slice(1).TrimStart(whitespace);
            var fileNumber = DecimalPrefix(ref rest);
            if (fileNumber.IsEmpty) return false;
            int.TryParse(classNumber, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out classId);
            long.TryParse(fileNumber, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fileId);
            return true;
        }

        static ReadOnlySpan<char> DecimalPrefix(ref ReadOnlySpan<char> text)
        {
            int sign = !text.IsEmpty && text[0] is '+' or '-' ? 1 : 0;
            int end = sign;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end == sign) return default;
            var number = text.Slice(0, end);
            text = text.Slice(end);
            return number;
        }

        internal static uint TagManagerSortingId(string text)
        {
            var rest = text.AsSpan().TrimStart(" \t\r\n\v\f");
            var number = DecimalPrefix(ref rest);
            return long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id)
                ? unchecked((uint)id) : 0;
        }

        /// <summary>Adds a line of a block (none for a blank one); <paramref name="quote"/> says
        /// whether it opens a quoted scalar the next lines continue.</summary>
        static void Add(List<Line> lines, string raw, ref char quote)
        {
            if (raw.Length == 0) return;
            var line = PhysicalLine(raw);
            lines.Add(line);
            quote = OpenQuote(line.Text);
        }

        static Line PhysicalLine(string raw, int emptyLinesBefore = 0)
        {
            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ') indent++;
            return new Line { Indent = indent, Text = raw.Substring(indent), EmptyLinesBefore = emptyLinesBefore };
        }

        /// <summary>Whether <paramref name="raw"/> continues an open quoted scalar: a quoted scalar
        /// over several lines (blank ones included) is one line's value.</summary>
        static bool Continues(List<Line> lines, string raw, ref char quote)
        {
            if (quote == '\0') return false;
            lines[lines.Count - 1].Text += "\n" + raw;
            if (Closes(raw, 0, quote)) quote = '\0';
            return true;
        }

        /// <summary>The quote of a quoted scalar the line's value starts and does not close
        /// (<c>'\0'</c>: none).</summary>
        static char OpenQuote(string text)
        {
            while (IsItem(text)) text = text.Length > 2 ? text.Substring(2) : "";
            int colon = KeyEnd(text);
            var value = colon < 0 ? text : colon + 2 <= text.Length ? text.Substring(colon + 2) : "";
            if (value.Length == 0 || (value[0] != '\'' && value[0] != '"')) return '\0';
            return Closes(value, 1, value[0]) ? '\0' : value[0];
        }

        /// <summary>Whether a closing <paramref name="quote"/> follows <paramref name="from"/>
        /// (<c>''</c> inside single quotes and <c>\"</c> inside double quotes are no ends).</summary>
        static bool Closes(string text, int from, char quote) => ClosingQuote(text, from, quote) >= 0;

        static int ClosingQuote(ReadOnlySpan<char> text, int from, char quote)
        {
            for (int i = from; i < text.Length; i++)
            {
                if (quote == '"' && text[i] == '\\') { i++; continue; }
                if (text[i] != quote) continue;
                if (quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'') { i++; continue; }
                return i;
            }
            return -1;
        }

        /// <summary>A file that is one block map at its top level (a <c>.meta</c> file).</summary>
        internal static YText ParseTopLevel(string text)
        {
            text = text.Replace("\r\n", "\n");
            var lines = new List<Line>();
            char quote = '\0';
            foreach (var raw in text.Split('\n'))
                if (!Continues(lines, raw, ref quote)) Add(lines, raw, ref quote);
            int at = 0;
            return ParseMap(lines, ref at, 0, null);
        }

        /// <summary><see cref="ParseTopLevel"/>'s map written back.</summary>
        internal static string WriteTopLevel(YText map)
        {
            var sb = new StringBuilder();
            WriteMap(sb, map, 0);
            return sb.ToString();
        }

        static void ParseHeader(string header, YTextDocument doc)
        {
            // --- !u!<class> &<file id>[ stripped]
            var parts = header.Split(' ');
            foreach (var p in parts)
            {
                if (p.StartsWith("!u!", StringComparison.Ordinal)) int.TryParse(p.AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out doc.ClassId);
                else if (p.StartsWith("&", StringComparison.Ordinal)) long.TryParse(p.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out doc.FileId);
            }
        }

        /// <summary>A block map or sequence whose lines start at <paramref name="indent"/>.</summary>
        static YText ParseBlock(List<Line> lines, ref int at, int indent, bool tagManagerScalars)
        {
            if (at < lines.Count && lines[at].Indent == indent && IsItem(lines[at].Text)) return ParseSeq(lines, ref at, indent, tagManagerScalars);
            return ParseMap(lines, ref at, indent, null, tagManagerScalars);
        }

        static bool IsItem(string text) => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

        enum TagManagerArray { None, Names, RenderingLayers, SortingLayers }

        /// <summary>A block map at <paramref name="indent"/>; <paramref name="first"/> is its first
        /// entry's text when it starts on a sequence item's line.</summary>
        static YText ParseMap(List<Line> lines, ref int at, int indent, string first, bool tagManagerScalars = false)
        {
            var map = YText.Map();
            if (first != null) Entry(map, first, lines, ref at, indent, tagManagerScalars);
            while (at < lines.Count && lines[at].Indent == indent && !IsItem(lines[at].Text))
            {
                var text = lines[at].Text;
                at++;
                Entry(map, text, lines, ref at, indent, tagManagerScalars);
            }
            return map;
        }

        static void Entry(YText map, string text, List<Line> lines, ref int at, int indent, bool tagManagerScalars)
        {
            if (tagManagerScalars) text = text.TrimStart(' ', '\t');
            int colon = KeyEnd(text, tagManagerScalars);
            if (colon < 0)
            {
                // Not an entry: the previous scalar's continuation.
                if (map.Values.Count > 0 && map.Values[map.Values.Count - 1].Kind == YKind.Scalar)
                    map.Values[map.Values.Count - 1].Raw += "\n" + new string(' ', indent) + text;
                return;
            }
            var key = text.Substring(0, colon);
            if (tagManagerScalars && key.Length > 0 && key[0] is '\'' or '"')
                key = Unquote(key.TrimEnd(), tagManagerQuote: true);
            var rest = text.AsSpan(colon + 1);
            bool typedList = tagManagerScalars && key is ("tags" or "layers" or "m_SortingLayers" or "m_RenderingLayers");
            bool sortingEntries = typedList && key == "m_SortingLayers";
            if (typedList && rest.StartsWith("\t"))
            {
                while (at < lines.Count && (lines[at].Indent > indent ||
                       lines[at].Indent == indent && IsItem(lines[at].Text)))
                    at++;
                map.Add(key, YText.Seq(flow: true));
                return;
            }
            if (tagManagerScalars) rest = rest.TrimStart(" \t");
            if (rest.IsEmpty || (rest.TrimEnd(' ').IsEmpty && at < lines.Count
                && ((lines[at].Indent >= indent && IsItem(lines[at].Text)) || lines[at].Indent > indent)))
            {
                // A block sequence may begin at the indentation of its key.
                if (at < lines.Count && lines[at].Indent >= indent && IsItem(lines[at].Text))
                {
                    var array = !typedList ? TagManagerArray.None : key switch
                    {
                        "m_RenderingLayers" => TagManagerArray.RenderingLayers,
                        "m_SortingLayers" => TagManagerArray.SortingLayers,
                        _ => TagManagerArray.Names
                    };
                    map.Add(key, ParseSeq(lines, ref at, lines[at].Indent, tagManagerScalars, array));
                }
                else if (at < lines.Count && lines[at].Indent > indent) map.Add(key, ParseBlock(lines, ref at, lines[at].Indent, tagManagerScalars));
                else map.Add(key, typedList ? YText.Seq(flow: true) : YText.Map());
                return;
            }
            var raw = (tagManagerScalars ? rest : rest[1..]).ToString();
            var flow = typedList
                ? ReadTagManagerFlow(raw, lines, ref at, indent, sortingEntries, arrayField: true)
                : null;
            var value = flow ?? ReadValue(raw, lines, ref at, indent, tagManagerScalars, out _);
            map.Add(key, value);
            Continuations(value, lines, ref at, indent, tagManagerScalars);
        }

        static YText ReadTagManagerFlow(string raw, List<Line> lines, ref int at, int indent, bool sortingEntries, bool arrayField)
        {
            bool mapping = raw[0] == '{';
            if (raw[0] != '[' && (!mapping || (arrayField && !sortingEntries))) return null;
            int next = at;
            while (true)
            {
                int cursor = 0;
                YText value;
                var boundary = FlowContinuation.Unquoted;
                if (arrayField)
                    value = mapping ? ReadTagManagerFlowMap(raw, ref cursor, sortingCollection: true)
                        : ReadTagManagerFlowList(raw, ref cursor, sortingEntries);
                else if (SkipTagManagerFlowCollection(raw, ref cursor, out boundary))
                {
                    if (mapping && sortingEntries)
                    {
                        cursor = 0;
                        value = ReadTagManagerFlowMap(raw, ref cursor);
                    }
                    else value = YText.Scalar("");
                }
                else if (boundary == FlowContinuation.EndsBlock)
                {
                    at = next;
                    while (at < lines.Count && lines[at].Indent > 0) at++;
                    return YText.Scalar("");
                }
                else value = null;
                SkipFlowSpace(raw, ref cursor);
                if (value != null && (cursor == raw.Length || raw[cursor] == '#'))
                {
                    at = next;
                    return value;
                }
                if (next >= lines.Count)
                {
                    if (arrayField) return null;
                    at = next;
                    return YText.Scalar("");
                }
                var continuation = lines[next];
                if (!arrayField && boundary != FlowContinuation.Quoted
                    && (continuation.Indent <= indent || continuation.EmptyLinesBefore > 0
                        || continuation.Text.AsSpan().Trim(" \t").IsEmpty))
                {
                    at = next;
                    DiscardTagManagerBody(lines, ref at);
                    return YText.Scalar("");
                }
                if (boundary == FlowContinuation.Quoted && continuation.Indent == 0 && TryTagManagerHeader(continuation.Text, out _, out _))
                {
                    at = next;
                    return YText.Scalar("");
                }
                if (arrayField && (continuation.Indent < indent ||
                    (continuation.Indent == indent && !continuation.Text.AsSpan().TrimStart(" \t").StartsWith(mapping ? "}" : "]"))))
                    return null;
                next++;
                raw += new string('\n', continuation.EmptyLinesBefore + 1)
                    + new string(' ', continuation.Indent) + continuation.Text;
            }
        }

        static YText ReadTagManagerFlowList(string raw, ref int at, bool sortingEntries)
        {
            if (!TakeFlowDelimiter(raw, ref at, '[')) return null;
            var list = YText.Seq(flow: true);
            bool implicitItems = false;
            while (!TakeFlowDelimiter(raw, ref at, ']'))
            {
                if (at < raw.Length && (raw[at] == '[' || (!sortingEntries && raw[at] == '{')))
                {
                    if (!SkipTagManagerFlowCollection(raw, ref at)) return null;
                    list.Items.Add(YText.Scalar(""));
                }
                else
                {
                    var item = sortingEntries && at < raw.Length && raw[at] == '{'
                        ? ReadTagManagerFlowMap(raw, ref at)
                        : ReadTagManagerFlowScalar(raw, ref at);
                    if (item == null) return null;
                    if (sortingEntries || item.TagManagerQuote) list.Items.Add(item);
                    else
                    {
                        bool terminal = at < raw.Length && raw[at] == ']';
                        int count = list.Items.Count;
                        AddTagManagerFlowNames(list, item.Raw, !(terminal && implicitItems));
                        implicitItems |= list.Items.Count - count > 1;
                    }
                }
                if (!TakeFlowDelimiter(raw, ref at, ','))
                {
                    if (!TakeFlowDelimiter(raw, ref at, ']')) return null;
                    break;
                }
            }
            return list;
        }

        // A collection in a string array occupies one empty slot. Skip its contents without
        // interpreting apostrophes inside plain scalars or delimiters inside quoted scalars.
        static bool SkipTagManagerFlowCollection(string raw, ref int at) =>
            SkipTagManagerFlowCollection(raw, ref at, out _);

        enum FlowContinuation { Unquoted, Quoted, EndsBlock }

        static bool SkipTagManagerFlowCollection(string raw, ref int at, out FlowContinuation continuation)
        {
            continuation = FlowContinuation.Unquoted;
            var entries = new Stack<(char Close, bool ReadingKey)>();
            bool scalarStart = true;
            while (at < raw.Length)
            {
                char c = raw[at++];
                switch (c)
                {
                    case '{':
                    case '[':
                        entries.Push(c == '{' ? ('}', true) : (']', false));
                        scalarStart = true;
                        break;
                    case '}':
                    case ']':
                        if (entries.Pop().Close != c) return false;
                        if (entries.Count == 0) return true;
                        scalarStart = false;
                        break;
                    case ',':
                    case ':' when entries.Peek().ReadingKey:
                        var entry = entries.Pop();
                        entries.Push((entry.Close, entry.Close == '}' && c == ','));
                        scalarStart = true;
                        break;
                    case '\'' or '"' when scalarStart:
                        int closing = ClosingQuote(raw, at, c);
                        if (closing < 0)
                        {
                            continuation = FlowContinuation.Quoted;
                            return false;
                        }
                        at = closing + 1;
                        scalarStart = false;
                        break;
                    case ' ' or '\t' or '\r' or '\n':
                        break;
                    default:
                        scalarStart = false;
                        break;
                }
            }
            // The contents of a block item stop at these physical breaks. Quoted values and
            // completed fields continue through the surrounding collection.
            var last = raw.AsSpan().TrimEnd(" \t\r\n")[^1];
            var frame = entries.Peek();
            if (last == '[' || (frame.Close == '}' && !frame.ReadingKey && last is not ('\'' or '"' or ']' or '}')))
                continuation = FlowContinuation.EndsBlock;
            return false;
        }

        static void AddTagManagerFlowNames(YText list, string plain, bool keepInvalidSlot)
        {
            var name = new StringBuilder();
            foreach (var raw in plain.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    if (name.Length > 0)
                    {
                        list.Items.Add(YText.Scalar(name.ToString()));
                        name.Clear();
                    }
                    list.Items.Add(YText.Scalar(line));
                    if (line.Length == 0) return;
                }
                else if (line.Contains(":\t", StringComparison.Ordinal) || line.Contains(": ", StringComparison.Ordinal))
                {
                    if (keepInvalidSlot) list.Items.Add(YText.Scalar(""));
                    return;
                }
                else
                {
                    if (name.Length > 0) name.Append(' ');
                    name.Append(line);
                }
            }
            if (name.Length > 0) list.Items.Add(YText.Scalar(name.ToString()));
        }

        static YText ReadTagManagerFlowMap(string raw, ref int at, bool sortingCollection = false)
        {
            if (!TakeFlowDelimiter(raw, ref at, '{')) return null;
            var map = YText.Map();
            while (!TakeFlowDelimiter(raw, ref at, '}'))
            {
                var key = ReadTagManagerFlowScalar(raw, ref at, key: true);
                if (key == null || !TakeFlowDelimiter(raw, ref at, ':')) return null;
                SkipFlowSpace(raw, ref at);
                YText value;
                if (sortingCollection && at < raw.Length && raw[at] == '{')
                    value = ReadTagManagerFlowMap(raw, ref at);
                else if (at < raw.Length && raw[at] is '{' or '[')
                {
                    if (!SkipTagManagerFlowCollection(raw, ref at)) return null;
                    value = YText.Scalar("");
                }
                else value = ReadTagManagerFlowScalar(raw, ref at, allowEmpty: true);
                if (value == null) return null;
                map.Add(key.Text, value);
                if (!TakeFlowDelimiter(raw, ref at, ','))
                {
                    if (!TakeFlowDelimiter(raw, ref at, '}')) return null;
                    break;
                }
            }
            return map;
        }

        static YText ReadTagManagerFlowScalar(string raw, ref int at, bool key = false, bool allowEmpty = false)
        {
            SkipFlowSpace(raw, ref at);
            int start = at;
            if (at == raw.Length) return null;
            bool quoted = raw[at] is '\'' or '"';
            if (quoted)
            {
                int closing = ClosingQuote(raw, at + 1, raw[at]);
                if (closing < 0) return null;
                at = closing + 1;
            }
            else
            {
                while (at < raw.Length && raw[at] is not (',' or ']' or '}') && (!key || raw[at] != ':'))
                {
                    if (raw[at] is '[' or '{') return null;
                    at++;
                }
                if (at == start && (!allowEmpty || raw[at] is not (',' or '}'))) return null;
            }
            var scalar = YText.Scalar(raw.AsSpan(start, at - start).TrimEnd(" \t\r\n").ToString());
            scalar.TagManagerQuote = quoted;
            return scalar;
        }

        static bool TakeFlowDelimiter(string raw, ref int at, char delimiter)
        {
            SkipFlowSpace(raw, ref at);
            if (at == raw.Length || raw[at] != delimiter) return false;
            at++;
            return true;
        }

        static void SkipFlowSpace(string raw, ref int at)
        {
            while (at < raw.Length && raw[at] is ' ' or '\t' or '\r' or '\n') at++;
        }

        /// <summary>Lines further in than <paramref name="indent"/> that are no entry: a multi-line
        /// scalar's.</summary>
        static void Continuations(YText value, List<Line> lines, ref int at, int indent, bool tagManagerScalars)
        {
            if (value.Kind != YKind.Scalar || value.TagManagerQuote) return;
            // The TagManager emitter can wrap a plain name immediately before a dash.
            bool allowDash = tagManagerScalars && value.Raw.Length > 0 && value.Raw[0] is not '\'' and not '"' and not '|' and not '>';
            while (at < lines.Count && lines[at].Indent > indent && KeyEnd(lines[at].Text, tagManagerScalars) < 0 && (allowDash || !IsItem(lines[at].Text)))
            {
                value.Raw += "\n" + new string(' ', lines[at].Indent) + lines[at].Text;
                at++;
            }
        }

        static YText ParseSeq(List<Line> lines, ref int at, int indent, bool tagManagerScalars, TagManagerArray array = TagManagerArray.None)
        {
            var seq = YText.Seq();
            int? resumedIndent = null;
            while (at < lines.Count && (lines[at].Indent == indent || lines[at].Indent == resumedIndent) && IsItem(lines[at].Text))
            {
                var line = lines[at++];
                if (line.Indent == indent) resumedIndent = null;
                var text = line.Text;
                var rest = text.Length > 2 ? text.Substring(2) : "";
                int itemIndent = line.Indent + 2;
                if (tagManagerScalars)
                {
                    var trimmed = rest.TrimStart(' ');
                    itemIndent += rest.Length - trimmed.Length;
                    rest = trimmed;
                }
                bool compactItem = IsItem(rest);
                if (compactItem && array != TagManagerArray.RenderingLayers)
                {
                    // Compact nested sequences, e.g. a Sprite's `- - {x: ..., y: ...}`.
                    lines.Insert(at, new Line { Indent = itemIndent, Text = rest });
                    seq.Items.Add(ParseSeq(lines, ref at, itemIndent, tagManagerScalars));
                    continue;
                }
                if (text == "-" || (tagManagerScalars && rest.Length == 0))
                {
                    if (text == "-" && array is (TagManagerArray.Names or TagManagerArray.RenderingLayers))
                    {
                        DiscardTagManagerBody(lines, ref at);
                        break;
                    }
                    seq.Items.Add(at < lines.Count && lines[at].Indent > line.Indent ? ParseBlock(lines, ref at, lines[at].Indent, tagManagerScalars) : YText.Scalar(null));
                    seq.Items[seq.Items.Count - 1].Flow = seq.Items[seq.Items.Count - 1].Flow;
                    continue;
                }
                bool sortingEntries = array == TagManagerArray.SortingLayers;
                if (array != TagManagerArray.None && rest.Length > 0 && rest[0] is '[' or '{')
                {
                    var item = ReadTagManagerFlow(rest, lines, ref at, line.Indent, sortingEntries, arrayField: false);
                    if (item != null)
                    {
                        seq.Items.Add(item);
                        continue;
                    }
                }
                if (tagManagerScalars && (rest[0] is '|' or '>') && TryReadTabbedBlockHeader(rest, out int slots, out bool terminal))
                {
                    if (terminal)
                        DiscardTagManagerBody(lines, ref at);
                    else
                    {
                        var boundary = DiscardTabbedBlockBody(lines, ref at, indent, itemIndent);
                        if (boundary == TabbedBlockEnd.EmptySlot) slots++;
                        if (boundary == TabbedBlockEnd.OutdentedItem) resumedIndent = lines[at].Indent;
                    }
                    for (int i = 0; i < slots; i++)
                        seq.Items.Add(YText.Scalar(""));
                    continue;
                }
                if (compactItem && array == TagManagerArray.RenderingLayers)
                {
                    ReadCompactRenderingName(rest, lines, ref at, indent, itemIndent, ref resumedIndent, seq.Items);
                    continue;
                }
                if (KeyEnd(rest, sortingEntries) >= 0)
                {
                    seq.Items.Add(ParseMap(lines, ref at, itemIndent, rest, tagManagerScalars));
                    continue;
                }
                if (tagManagerScalars && rest.Length > 0 && rest[0] is not '\'' and not '"' && rest.Contains(":\t", StringComparison.Ordinal))
                {
                    seq.Items.Add(YText.Scalar(""));
                    continue;
                }
                var value = ReadValue(rest, lines, ref at, line.Indent, tagManagerScalars, out var tail);
                seq.Items.Add(value);
                while (tail != null && tail[0] is '\'' or '"')
                    seq.Items.Add(ReadValue(tail, lines, ref at, line.Indent, tagManagerScalars, out tail));
                if (tail != null)
                {
                    var continued = YText.Scalar(tail.TrimEnd(' ', '\t'));
                    Continuations(continued, lines, ref at, line.Indent, tagManagerScalars);
                    seq.Items.Add(continued);
                }
                Continuations(value, lines, ref at, line.Indent, tagManagerScalars);
            }
            return seq;
        }

        static void ReadCompactRenderingName(string text, List<Line> lines, ref int at,
            int sequenceIndent, int itemIndent, ref int? resumedIndent, List<YText> items)
        {
            StringBuilder value;
            int flowEntries = CompactRenderingFlow(text, out var tail);
            if (flowEntries > 0)
            {
                int completedSlots = tail.IsEmpty ? flowEntries - 1 : flowEntries;
                for (int i = 0; i < completedSlots; i++) items.Add(YText.Scalar(""));
                value = tail.IsEmpty ? null : new StringBuilder().Append(tail);
            }
            else
            {
                var initial = CompactRenderingField(text, IsCompactRenderingChild(lines, at, itemIndent));
                if (initial == CompactField.EndsBody)
                {
                    DiscardTagManagerBody(lines, ref at);
                    items.Add(YText.Scalar(""));
                    return;
                }
                value = initial == CompactField.Literal ? new StringBuilder(text) : null;
            }
            bool afterBlank = false;
            bool extraSlot = false;
            while (true)
            {
                if (at == lines.Count)
                {
                    extraSlot = lines[^1].TrailingBlankLine;
                    break;
                }
                var next = lines[at];
                var token = next.Text.TrimStart(' ', '\t');
                if (next.EmptyLinesBefore > 0 || next.Text.Length == 0)
                {
                    if (next.EmptyLinesBefore == 0 && next.Indent >= itemIndent)
                    {
                        if (!next.UnterminatedLine) value?.Append('\n');
                        afterBlank = true;
                        at++;
                        continue;
                    }
                    extraSlot = next.EmptyLinesBefore > 0 || !next.UnterminatedLine;
                    DiscardTagManagerBody(lines, ref at);
                    break;
                }
                bool item = IsItem(next.Text);
                if (next.Indent >= itemIndent)
                {
                    var field = CompactRenderingField(token, IsCompactRenderingChild(lines, at + 1, next.Indent));
                    if (field == CompactField.EndsBody)
                    {
                        value = null;
                        DiscardTagManagerBody(lines, ref at);
                        break;
                    }
                    if (field == CompactField.Structured) value = null;
                    else if (value != null)
                    {
                        if (!afterBlank) value.Append(' ');
                        value.Append(next.Text);
                    }
                    afterBlank = false;
                    at++;
                    continue;
                }
                if (next.Indent > sequenceIndent && item)
                    resumedIndent = next.Indent;
                else if (!DocumentMarker(next) && !(next.Indent <= sequenceIndent &&
                    (item || (!token.StartsWith('#') && KeyEnd(token, tagManager: true) >= 0))))
                    DiscardTagManagerBody(lines, ref at);
                break;
            }
            var scalar = YText.Scalar(YamlScalars.Text(value?.ToString(), 0, 0, false));
            scalar.TagManagerQuote = scalar.Raw.StartsWith('"');
            items.Add(scalar);
            if (extraSlot && value != null) items.Add(YText.Scalar(""));
        }

        enum CompactField { Literal, Structured, EndsBody }

        static bool IsCompactRenderingChild(List<Line> lines, int at, int minimumIndent)
        {
            if (at >= lines.Count) return false;
            var child = lines[at];
            if (child.Indent < minimumIndent || child.EmptyLinesBefore != 0) return false;
            var token = child.Text.TrimStart(' ', '\t');
            return !token.StartsWith('#') && (IsItem(child.Text) ||
                CompactRenderingField(token, hasChild: true) == CompactField.Structured);
        }

        static CompactField CompactRenderingField(string text, bool hasChild)
        {
            int separator = PlainKeyEnd(text, true);
            if (separator < 0) return CompactField.Literal;
            CompactRenderingFlow(text, out var tail);
            if (!tail.IsEmpty) return CompactField.EndsBody;
            if (text[0] is '\'' or '"')
            {
                int close = ClosingQuote(text, 1, text[0]);
                separator = close + 1;
                if (close < 0 || separator >= text.Length || text[separator] != ':' ||
                    (text[0] == '"' && !ValidHeaderEscapes(text.AsSpan(1, close - 1), requireScalar: true)))
                    return CompactField.EndsBody;
            }
            var value = text.AsSpan(separator + 1).TrimStart(" \t");
            while (!value.IsEmpty && value[0] is not ('\'' or '"' or '[' or '{'))
            {
                int at = PlainKeyEnd(value, true);
                if (at < 0) break;
                value = value[(at + 1)..].TrimStart(" \t");
            }
            return value.IsEmpty && !hasChild ? CompactField.EndsBody : CompactField.Structured;
        }

        // The first physical line can leave one empty slot for each mapping entry and a
        // literal suffix after a final quote. A continuation only tests for that suffix.
        static int CompactRenderingFlow(string text, out ReadOnlySpan<char> quoteTail)
        {
            quoteTail = default;
            var flow = text.AsSpan();
            if (flow.StartsWith("- ")) flow = flow[2..];
            flow = flow.TrimStart(" \t");
            if (flow.IsEmpty || flow[0] is not ('[' or '{')) return 0;

            int depth = 0;
            bool scalarStart = true;
            bool mappingValue = false;
            int mappingCollectionDepth = 0;
            bool mappingEntry = false;
            int entries = 0;
            ReadOnlySpan<char> tail = default;
            bool nestedQuote = false;
            for (int at = 0; at < flow.Length; at++)
            {
                char c = flow[at];
                switch (c)
                {
                    case '[' or '{':
                        depth++;
                        if (mappingValue && mappingCollectionDepth == 0) mappingCollectionDepth = depth;
                        scalarStart = true;
                        mappingValue = false;
                        break;
                    case ']' or '}':
                        if (--depth == 0)
                        {
                            quoteTail = tail;
                            return mappingEntry ? entries + 1 : entries;
                        }
                        if (depth < mappingCollectionDepth) mappingCollectionDepth = 0;
                        if (depth == 1 && nestedQuote && !tail.IsEmpty)
                        {
                            tail = flow[(at + 1)..].TrimStart(" \t");
                            nestedQuote = false;
                        }
                        scalarStart = false;
                        mappingValue = false;
                        break;
                    case ',':
                        if (depth == 1)
                        {
                            if (mappingEntry) entries++;
                            mappingEntry = false;
                        }
                        scalarStart = true;
                        mappingValue = false;
                        break;
                    case ':':
                        mappingValue = at + 1 < flow.Length && flow[at + 1] is ' ' or '\t';
                        if (mappingValue)
                        {
                            mappingEntry = true;
                            tail = default;
                        }
                        scalarStart = true;
                        break;
                    case '\'' or '"' when scalarStart:
                        int close = ClosingQuote(flow, at + 1, c);
                        if (close < 0 || (c == '"' && !ValidHeaderEscapes(flow[(at + 1)..close])))
                            return 0;
                        if (mappingValue || mappingCollectionDepth != 0)
                        {
                            tail = flow[(close + 1)..].TrimStart(" \t");
                            nestedQuote = depth > 1;
                        }
                        at = close;
                        scalarStart = false;
                        mappingValue = false;
                        break;
                    case ' ' or '\t':
                        break;
                    default:
                        scalarStart = false;
                        mappingValue = false;
                        break;
                }
            }
            return 0;
        }

        // Count structural delimiters in a tabbed block header and detect an absent final value.
        static bool TryReadTabbedBlockHeader(string header, out int slots, out bool terminal)
        {
            slots = 0;
            terminal = false;
            if (!header.Contains(":\t", StringComparison.Ordinal)) return false;
            bool hasTab = false;
            int at = 0;
            while (at < header.Length)
            {
                if (header[at++] != ':' || (at < header.Length && header[at] is not (' ' or '\t'))) continue;
                slots++;
                hasTab |= at < header.Length && header[at] == '\t';
                while (at < header.Length && header[at] is ' ' or '\t') at++;
                if (at == header.Length)
                {
                    terminal = true;
                    break;
                }
                if (header[at] is '\'' or '"')
                {
                    int closing = ClosingQuote(header, at + 1, header[at]);
                    if (closing < 0 || (header[at] == '"' && !ValidHeaderEscapes(header.AsSpan(at + 1, closing - at - 1))))
                    {
                        terminal = true;
                        break;
                    }
                    at = closing + 1;
                }
            }
            terminal |= !hasTab;
            return true;
        }

        static bool ValidHeaderEscapes(ReadOnlySpan<char> text, bool requireScalar = false)
        {
            const string singleCharacterEscapes = "0abtnvfre \t\"\\/N_LP";
            for (int at = 0; at < text.Length; at++)
            {
                if (text[at] != '\\') continue;
                if (++at == text.Length) return false;
                int digits = text[at] switch
                {
                    'x' => 2,
                    'u' => 4,
                    'U' => 8,
                    var escape when singleCharacterEscapes.Contains(escape) => 0,
                    _ => -1
                };
                if (digits < 0 || digits >= text.Length - at) return false;
                int start = at + 1;
                for (int i = 0; i < digits; i++)
                    if (!char.IsAsciiHexDigit(text[++at])) return false;
                if (requireScalar && digits != 0 &&
                    (!uint.TryParse(text.Slice(start, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint scalar) ||
                     scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff))
                    return false;
            }
            return true;
        }

        static void DiscardTagManagerBody(List<Line> lines, ref int at)
        {
            while (at < lines.Count && !DocumentMarker(lines[at]))
                at++;
        }

        enum TabbedBlockEnd { NextLine, EmptySlot, OutdentedItem }

        static TabbedBlockEnd DiscardTabbedBlockBody(List<Line> lines, ref int at, int sequenceIndent, int itemIndent)
        {
            int? bodyIndent = null;
            while (at < lines.Count)
            {
                var line = lines[at];
                var text = line.Text.AsSpan().TrimStart(" \t");
                if (line.EmptyLinesBefore == 0)
                {
                    if (line.Indent >= (bodyIndent ?? itemIndent))
                    {
                        if (!text.IsEmpty) bodyIndent ??= line.Indent;
                        at++;
                        continue;
                    }
                    if (line.Indent > sequenceIndent && IsItem(line.Text))
                        return TabbedBlockEnd.OutdentedItem;
                    if (line.Indent <= sequenceIndent && !text.IsEmpty && text[0] != '#'
                        && (DocumentMarker(line) || IsItem(line.Text) || KeyEnd(line.Text, tagManager: true) >= 0))
                        return TabbedBlockEnd.NextLine;
                }
                bool blankSlot = line.EmptyLinesBefore > 0
                    || (!line.UnterminatedLine && line.Text.AsSpan().Trim(' ').IsEmpty);
                DiscardTagManagerBody(lines, ref at);
                return blankSlot ? TabbedBlockEnd.EmptySlot : TabbedBlockEnd.NextLine;
            }
            return lines[^1].TrailingBlankLine ? TabbedBlockEnd.EmptySlot : TabbedBlockEnd.NextLine;
        }

        static YText ReadValue(string raw, List<Line> lines, ref int at, int indent, bool tagManagerScalars, out string tail)
        {
            tail = null;
            // Parse a quote at the start of the value, after the map or sequence identifies it.
            if (!tagManagerScalars || raw.Length == 0 || raw[0] is not '\'' and not '"')
                return Value(FlowLines(raw, lines, ref at, indent));

            char quote = raw[0];
            bool endsAtHeader = false;
            if (!Closes(raw, 1, quote))
            {
                var quoted = new StringBuilder(raw);
                while (at < lines.Count)
                {
                    var next = lines[at];
                    if (next.Indent == 0 && TryTagManagerHeader(next.Text, out _, out _))
                    {
                        quoted.Append('\n', next.EmptyLinesBefore);
                        endsAtHeader = true;
                        break;
                    }
                    at++;
                    quoted.Append('\n', next.EmptyLinesBefore + 1).Append(' ', next.Indent).Append(next.Text);
                    if (Closes(next.Text, 0, quote)) break;
                }
                raw = quoted.ToString();
            }
            int closing = ClosingQuote(raw, 1, quote);
            if (closing >= 0)
            {
                // The settings sequence treats remaining content as another value.
                var suffix = raw.AsSpan(closing + 1).TrimStart(" \t");
                if (!suffix.IsEmpty) tail = suffix.ToString();
            }
            return new YText { Kind = YKind.Scalar, Raw = raw, TagManagerQuote = true, QuoteEndsAtHeader = endsAtHeader };
        }

        /// <summary>Where a map entry's key ends (its colon, followed by a space or the line's end);
        /// -1 when the text is no entry.</summary>
        static int KeyEnd(string text, bool tagManager = false)
        {
            if (text.Length == 0 || text[0] is '{' or '[') return -1;
            if (tagManager && text[0] is '\'' or '"')
            {
                int closing = ClosingQuote(text, 1, text[0]);
                if (closing < 0) return -1;
                int colon = closing + 1;
                while (colon < text.Length && text[colon] is ' ' or '\t') colon++;
                return colon < text.Length && text[colon] == ':' ? colon : -1;
            }
            if (text[0] is '\'' or '"')
            {
                int closing = ClosingQuote(text, 1, text[0]);
                if (closing < 0) return -1;
                int colon = closing + 1;
                return colon < text.Length && text[colon] == ':'
                    && (colon + 1 == text.Length || text[colon + 1] == ' ')
                    ? colon : -1;
            }
            return PlainKeyEnd(text, tagManager);
        }

        static int PlainKeyEnd(ReadOnlySpan<char> text, bool tagManager)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != ':') continue;
                if (i + 1 == text.Length || text[i + 1] == ' ' || tagManager && text[i + 1] == '\t') return i;
            }
            return -1;
        }

        /// <summary>A flow map the Editor wrapped over several lines, whole.</summary>
        static string FlowLines(string rest, List<Line> lines, ref int at, int indent)
        {
            if (!rest.StartsWith("{", StringComparison.Ordinal)) return rest;
            while (!Balanced(rest) && at < lines.Count && lines[at].Indent > indent)
            {
                rest += "\n" + new string(' ', lines[at].Indent) + lines[at].Text;
                at++;
            }
            return rest;
        }

        static bool Balanced(string text)
        {
            int depth = 0;
            bool single = false, dbl = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (single) { if (c == '\'') single = false; continue; }
                if (dbl) { if (c == '\\') i++; else if (c == '"') dbl = false; continue; }
                if (c == '\'') single = true;
                else if (c == '"') dbl = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') depth--;
            }
            return depth == 0;
        }

        static YText Value(string raw)
        {
            if (raw.StartsWith("{", StringComparison.Ordinal) && raw.EndsWith("}", StringComparison.Ordinal))
            {
                var map = ParseFlowMap(Unwrap(raw));
                map.Raw = raw;
                return map;
            }
            if (raw == "[]") return YText.Seq(flow: true);
            return YText.Scalar(raw);
        }

        /// <summary>A wrapped flow map's lines joined: each break and the indentation after it are one
        /// space.</summary>
        static string Unwrap(string raw)
        {
            if (raw.IndexOf('\n') < 0) return raw;
            var sb = new StringBuilder();
            foreach (var part in raw.Split('\n'))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(sb.Length > 0 ? part.TrimStart(' ') : part);
            }
            return sb.ToString();
        }

        static YText ParseFlowMap(string raw)
        {
            var map = YText.Map(flow: true);
            var inner = raw.Substring(1, raw.Length - 2).Trim();
            if (inner.Length == 0) return map;
            int depth = 0, start = 0;
            bool single = false, dbl = false;
            var parts = new List<string>();
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (single) { if (c == '\'') single = false; continue; }
                if (dbl) { if (c == '\\') i++; else if (c == '"') dbl = false; continue; }
                if (c == '\'') single = true;
                else if (c == '"') dbl = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') depth--;
                else if (c == ',' && depth == 0) { parts.Add(inner.Substring(start, i - start)); start = i + 1; }
            }
            parts.Add(inner.Substring(start));
            foreach (var part in parts)
            {
                var p = part.Trim();
                int colon = KeyEnd(p);
                if (colon < 0) { map.Add(p, YText.Scalar("")); continue; }
                map.Add(p.Substring(0, colon), Value(colon + 2 <= p.Length ? p.Substring(colon + 2) : ""));
            }
            return map;
        }

        // ---------------------------------------------------------------- writing

        internal static string Write(List<YTextDocument> docs)
        {
            var sb = new StringBuilder(Preamble);
            foreach (var doc in docs)
            {
                sb.Append(doc.Header).Append('\n');
                sb.Append(doc.ClassName).Append(":\n");
                WriteMap(sb, doc.Body, 2);
            }
            return sb.ToString();
        }

        static void Pad(StringBuilder sb, int indent) => sb.Append(' ', indent);

        static void WriteMap(StringBuilder sb, YText map, int indent, bool firstOnItemLine = false)
        {
            for (int i = 0; i < map.Keys.Count; i++)
            {
                if (!(firstOnItemLine && i == 0)) Pad(sb, indent);
                WriteEntry(sb, map.Keys[i], map.Values[i], indent);
            }
        }

        static int Column(StringBuilder sb)
        {
            int i = sb.Length;
            while (i > 0 && sb[i - 1] != '\n') i--;
            return sb.Length - i;
        }

        static void WriteEntry(StringBuilder sb, string key, YText value, int indent)
        {
            sb.Append(key).Append(':');
            switch (value.Kind)
            {
                case YKind.Scalar:
                    sb.Append(' ').Append(value.Raw).Append('\n');
                    break;
                case YKind.Map when value.Flow:
                    sb.Append(' ');
                    WriteFlow(sb, value, indent + 2);
                    sb.Append('\n');
                    break;
                case YKind.Seq when value.Flow || value.Items.Count == 0:
                    sb.Append(" []\n");
                    break;
                case YKind.Map:
                    sb.Append('\n');
                    if (value.Keys.Count == 0) break;
                    WriteMap(sb, value, indent + 2);
                    break;
                case YKind.Seq:
                    sb.Append('\n');
                    WriteSeq(sb, value, indent);
                    break;
                default:
                    sb.Append(" \n");
                    break;
            }
        }

        static void WriteSeq(StringBuilder sb, YText seq, int indent)
        {
            foreach (var item in seq.Items)
            {
                Pad(sb, indent);
                switch (item.Kind)
                {
                    case YKind.Scalar:
                        sb.Append("- ").Append(item.Raw).Append('\n');
                        break;
                    case YKind.Map when item.Flow:
                        sb.Append("- ");
                        WriteFlow(sb, item, indent + 2);
                        sb.Append('\n');
                        break;
                    case YKind.Map when item.Keys.Count > 0:
                        sb.Append("- ");
                        WriteMap(sb, item, indent + 2, firstOnItemLine: true);
                        break;
                    case YKind.Seq when item.Items.Count > 0 && !item.Flow:
                        sb.Append("-\n");
                        WriteSeq(sb, item, indent + 2);
                        break;
                    default:
                        sb.Append("- ").Append(item.Kind == YKind.Seq ? "[]" : "{}").Append('\n');
                        break;
                }
            }
        }

        /// <summary>The Editor's (libyaml's) width: a flow map or plain scalar continues on a new line
        /// once a line is past it.</summary>
        internal const int Width = 80;

        /// <summary>A flow map as read, or as the Editor writes it: after a comma, a line past the
        /// width continues on a new line at <paramref name="indent"/>.</summary>
        static void WriteFlow(StringBuilder sb, YText map, int indent)
        {
            if (map.Raw != null && map.Raw.Length > 0) { sb.Append(map.Raw); return; }
            sb.Append('{');
            for (int i = 0; i < map.Keys.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                    if (Column(sb) > Width) sb.Append('\n').Append(' ', indent);
                    else sb.Append(' ');
                }
                sb.Append(map.Keys[i]).Append(": ");
                var v = map.Values[i];
                if (v.Kind == YKind.Map) WriteFlow(sb, v, indent);
                else if (v.Kind == YKind.Seq) sb.Append("[]");
                else sb.Append(v.Raw);
            }
            sb.Append('}');
        }

        /// <summary>A plain scalar's text as the Editor wraps it: at a space once the line is past the
        /// width, the rest on a new line at <paramref name="indent"/>.</summary>
        internal static string WrapPlain(string text, int column, int indent)
        {
            if (text.IndexOf(' ') < 0) return text;
            var sb = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == ' ' && column > Width && i + 1 < text.Length && text[i + 1] != ' ' && (i == 0 || text[i - 1] != ' '))
                {
                    sb.Append('\n').Append(' ', indent);
                    column = indent;
                    continue;
                }
                sb.Append(c);
                column++;
            }
            return sb.ToString();
        }

        internal static string FlowText(YText map)
        {
            var sb = new StringBuilder("{");
            for (int i = 0; i < map.Keys.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(map.Keys[i]).Append(": ");
                var v = map.Values[i];
                if (v.Kind == YKind.Map) sb.Append(FlowText(v));
                else if (v.Kind == YKind.Seq) sb.Append("[]");
                else sb.Append(v.Raw);
            }
            return sb.Append('}').ToString();
        }

        // ---------------------------------------------------------------- scalars

        /// <summary>A scalar's text as written: quotes and escapes resolved, folded lines joined.</summary>
        internal static string Unquote(string raw, bool tagManagerQuote = false, bool endsAtHeader = false)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string QuotedBody()
            {
                int close = tagManagerQuote ? ClosingQuote(raw, 1, raw[0])
                    : raw.Length >= 2 && raw[raw.Length - 1] == raw[0] ? raw.Length - 1 : -1;
                if (close >= 0) return raw.Substring(1, close - 1);
                return endsAtHeader ? raw.Substring(1) + "\n" : raw.Substring(1);
            }
            if (raw[0] == '\'')
            {
                var body = QuotedBody();
                return (tagManagerQuote ? DecodeQuotedString(body, false, true) : Fold(body)).Replace("''", "'");
            }
            if (raw[0] == '"')
            {
                var body = QuotedBody();
                return DecodeQuotedString(tagManagerQuote ? body : Fold(body), true, tagManagerQuote);
            }
            return Fold(raw);
        }

        static string DecodeQuotedString(string body, bool decodeEscapes, bool physicalLines)
        {
            var sb = new StringBuilder();
            bool extendedEscapes = decodeEscapes && Compat.EditorYamlExtendedEscapesMeasured;
            int start = 0;
            for (int i = 0; i < body.Length; i++)
            {
                char c = body[i];
                if (physicalLines && c == '\n')
                {
                    sb.Append(body.AsSpan(start, i - start));
                    start = FoldQuotedBreak(body, i + 1, sb);
                    i = start - 1;
                    continue;
                }
                if (!decodeEscapes || c != '\\' || i + 1 >= body.Length) continue;
                sb.Append(body.AsSpan(start, i - start));
                char e = body[++i];
                switch (e)
                {
                    case '\n' when physicalLines:
                        // An escaped physical break adds no separator to the value.
                        while (i + 1 < body.Length && body[i + 1] is ' ' or '\t') i++;
                        break;
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case '0': sb.Append('\0'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case ' ': sb.Append(' '); break;
                    case 'a' when extendedEscapes: sb.Append('\a'); break;
                    case 'b' when extendedEscapes: sb.Append('\b'); break;
                    case 'v' when extendedEscapes: sb.Append('\v'); break;
                    case 'f' when extendedEscapes: sb.Append('\f'); break;
                    case 'e' when extendedEscapes: sb.Append('\x1b'); break;
                    case 'N' when extendedEscapes: sb.Append('\u0085'); break;
                    case '_' when extendedEscapes: sb.Append('\u00a0'); break;
                    case 'L' when extendedEscapes: sb.Append('\u2028'); break;
                    case 'P' when extendedEscapes: sb.Append('\u2029'); break;
                    case 'U' when extendedEscapes && i + 8 < body.Length && int.TryParse(body.AsSpan(i + 1, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int scalar) && Rune.IsValid(scalar):
                        sb.Append(char.ConvertFromUtf32(scalar));
                        i += 8;
                        break;
                    case 'x' when i + 2 < body.Length:
                        sb.Append((char)int.Parse(body.Substring(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 2;
                        break;
                    case 'u' when i + 4 < body.Length:
                        sb.Append((char)int.Parse(body.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
                start = i + 1;
            }
            sb.Append(body.AsSpan(start));
            return sb.ToString();
        }

        static int FoldQuotedBreak(string body, int next, StringBuilder sb)
        {
            int blanks = 0;
            while (true)
            {
                while (next < body.Length && body[next] is ' ' or '\t') next++;
                if (next == body.Length || body[next] != '\n') break;
                blanks++;
                next++;
            }
            if (blanks == 0) sb.Append(' ');
            else sb.Append('\n', blanks);
            return next;
        }

        /// <summary>Joins a multi-line scalar's lines as YAML folds them (one line break becomes a
        /// space, an empty line a line break).</summary>
        static string Fold(string s)
        {
            if (s.IndexOf('\n') < 0) return s;
            var lines = s.Split('\n');
            var sb = new StringBuilder(lines[0].TrimEnd());
            int i = 1;
            while (i < lines.Length)
            {
                // The empty lines after a break (the last line, before the closing quote, is none).
                int blank = 0;
                while (i < lines.Length - 1 && lines[i].Trim().Length == 0) { blank++; i++; }
                if (blank == 0) sb.Append(' ');
                else sb.Append('\n', blank);
                sb.Append(i == lines.Length - 1 ? lines[i].TrimStart() : lines[i].Trim());
                i++;
            }
            return sb.ToString();
        }
    }
}
