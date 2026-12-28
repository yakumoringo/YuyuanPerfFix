using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PerfDoctor
{
    // 存档库存 JSON 文本的 LOC2 编解码。
    //
    // 来源：Save Optimizer（工坊 3849151829）v2.38.0-public 的 LocCodec.cs 与
    // InventoryText.cs（反编译库/SaveOptimizer/v2.38.0-public/SaveOptimizer/SaveOptimizer/）。
    // 只取「库存 JSON 文本 ↔ LOC1/LOC2 文本」这一条能力线，格式逐字节兼容：
    // 本类产出的文本能被原模组解开，原模组写下的压缩档也能被本类解开。
    //
    // 纯字符串变换：不读文件、不用 System.IO、不引用任何游戏类型。
    // 格式不合法时抛 FormatException，由调用方按「编码失败/解码失败」处理。
    internal static class SaveCodec
    {
        internal const string Magic = "LOC2";
        internal const string MagicV1 = "LOC1";

        const char Sep = '\u001f';
        const char CodeStart = '\u0003';
        const char CodeEnd = '\u0004';
        const int InlineLimit = 10;
        const int SmallText = 262144;
        const string Alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

        internal static bool IsCompact(string text)
        {
            if (text == null || text.Length <= 5) return false;
            if (text[0] != 'L' || text[1] != 'O' || text[2] != 'C') return false;
            if (text[3] != '1' && text[3] != '2') return false;
            return text[4] == '\n';
        }

        // P0-3：解包结果的合法性下限校验。
        // 只挡「结构明显不自洽」的文本：不是对象、括号/引号不平衡、串里夹裸控制字符。
        // 不校验业务字段名：库存字段名随游戏版本变化，绑死会误伤合法档。
        internal static bool IsValidInventoryJson(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int start = 0;
            int end = text.Length - 1;
            while (start <= end && (text[start] == ' ' || text[start] == '\n' || text[start] == '\r' || text[start] == '\t')) start++;
            while (end >= start && (text[end] == ' ' || text[end] == '\n' || text[end] == '\r' || text[end] == '\t')) end--;
            if (start > end || text[start] != '{' || text[end] != '}') return false;

            // 用显式栈区分 {} 与 []：只数总深度的话 `{]` 这类错配闭合会被放过。
            char[] open = new char[64];
            int top = 0;
            bool inString = false;
            bool escaped = false;
            for (int i = start; i <= end; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') { inString = false; continue; }
                    if (c < ' ') return false;   // JSON 字符串里不允许裸控制字符
                    continue;
                }
                if (c == '"') { inString = true; continue; }
                if (c == '{' || c == '[')
                {
                    if (top >= open.Length) return false;
                    open[top++] = c;
                    continue;
                }
                if (c == '}' || c == ']')
                {
                    if (top == 0) return false;
                    char matched = open[--top];
                    if ((c == '}' && matched != '{') || (c == ']' && matched != '[')) return false;
                    continue;
                }
                if (c < ' ') return false;
            }
            return !inString && top == 0;
        }

        static string Code(int index)
        {
            List<char> chars = new List<char>();
            for (index++; index > 0; index /= Alphabet.Length)
            {
                index--;
                chars.Add(Alphabet[index % Alphabet.Length]);
            }
            chars.Reverse();
            return new string(chars.ToArray());
        }

        static void AppendIndex(StringBuilder sb, int index, int width)
        {
            char[] chars = new char[width];
            for (int i = width - 1; i >= 0; i--)
            {
                chars[i] = Alphabet[index % Alphabet.Length];
                index /= Alphabet.Length;
            }
            sb.Append(chars);
        }

        static int WidthFor(int count)
        {
            int width = 1;
            for (long n = Alphabet.Length; n < count; n *= Alphabet.Length)
            {
                width++;
            }
            return width;
        }

        internal static string Encode(string json)
        {
            return Encode(json, true);
        }

        internal static string EncodeV1(string json)
        {
            return Encode(json, false);
        }

        static string Encode(string json, bool shareTagStates)
        {
            if (string.IsNullOrEmpty(json) || IsCompact(json))
            {
                return json;
            }
            try
            {
                string text = EncodeCore(json, shareTagStates);
                if (text == null)
                {
                    return json;
                }
                if (shareTagStates && json.Length < SmallText)
                {
                    string v1 = EncodeCore(json, false);
                    if (v1 != null && v1.Length <= text.Length)
                    {
                        text = v1;
                    }
                }
                return (Decode(text) == json) ? text : json;
            }
            catch (FormatException)
            {
                // 与 SaveOptimizer v3.4.0 LocCodec.Encode 同语义：格式解析失败就当本段不压缩。
                return json;
            }
        }

        static List<string> TagStates(string raw)
        {
            if (raw.Length < 5 || raw[0] != '[' || raw[1] != '{' || raw[raw.Length - 1] != ']')
            {
                return null;
            }
            List<string> list = new List<string>();
            int start = 1;
            int end;
            while (true)
            {
                end = EndOfValue(raw, start);
                if (end <= start || end >= raw.Length)
                {
                    return null;
                }
                string node = raw.Substring(start, end - start);
                if (node[0] != '{' || node[node.Length - 1] != '}')
                {
                    return null;
                }
                list.Add(node);
                if (raw[end] != ',')
                {
                    break;
                }
                start = end + 1;
            }
            if (raw[end] != ']' || end != raw.Length - 1)
            {
                return null;
            }
            if (list.Count < 2 || !("[" + string.Join(",", list.ToArray()) + "]" == raw))
            {
                return null;
            }
            return list;
        }

        static string EncodeCore(string json, bool shareTagStates)
        {
            int arrayClose;
            List<string> nodes = SplitNodes(json, out arrayClose);
            if (nodes.Count == 0 || arrayClose < 0)
            {
                return null;
            }
            int saveItemsAt = json.IndexOf("\"saveItems\"", StringComparison.Ordinal);
            int firstNodeAt = saveItemsAt < 0 ? -1 : json.IndexOf('{', saveItemsAt);
            if (firstNodeAt < 0)
            {
                return null;
            }
            string prefix = json.Substring(0, firstNodeAt);
            string suffix = json.Substring(arrayClose);
            if (prefix.IndexOf('\n') >= 0 || suffix.IndexOf('\n') >= 0)
            {
                return null;
            }

            List<string> keyLists = new List<string>();
            Dictionary<string, int> keyIndex = new Dictionary<string, int>();
            List<string> valueTexts = new List<string>();
            Dictionary<string, int> valueIndex = new Dictionary<string, int>();
            List<string> nodeBodies = new List<string>();

            foreach (string node in nodes)
            {
                List<KeyValuePair<string, string>> fields = Fields(node);
                if (fields == null)
                {
                    return null;
                }
                StringBuilder keys = new StringBuilder();
                StringBuilder values = new StringBuilder();
                foreach (KeyValuePair<string, string> field in fields)
                {
                    if (keys.Length > 0)
                    {
                        keys.Append(Sep);
                    }
                    keys.Append(field.Key);
                    values.Append(Sep);
                    string value = field.Value;
                    if (value.IndexOf('\n') >= 0 || value.IndexOf(Sep) >= 0
                        || value.IndexOf(CodeStart) >= 0 || value.IndexOf(CodeEnd) >= 0)
                    {
                        return null;
                    }
                    if (value.Length <= InlineLimit)
                    {
                        values.Append(value);
                        continue;
                    }
                    int index;
                    if (!valueIndex.TryGetValue(value, out index))
                    {
                        index = valueTexts.Count;
                        valueIndex[value] = index;
                        valueTexts.Add(value);
                    }
                    values.Append('#').Append(index.ToString(CultureInfo.InvariantCulture));
                }
                string keysText = keys.ToString();
                if (keysText.IndexOf('\n') >= 0)
                {
                    return null;
                }
                int listIndex;
                if (!keyIndex.TryGetValue(keysText, out listIndex))
                {
                    listIndex = keyLists.Count;
                    keyIndex[keysText] = listIndex;
                    keyLists.Add(keysText);
                }
                nodeBodies.Add("N" + listIndex.ToString(CultureInfo.InvariantCulture) + values.ToString());
            }

            List<string> sharedNodes = new List<string>();
            Dictionary<string, int> sharedIndex = new Dictionary<string, int>();
            List<int[]> tagRefs = new List<int[]>(new int[valueTexts.Count][]);
            if (shareTagStates)
            {
                for (int i = 0; i < valueTexts.Count; i++)
                {
                    List<string> states = TagStates(valueTexts[i]);
                    if (states == null)
                    {
                        continue;
                    }
                    int[] refs = new int[states.Count];
                    for (int j = 0; j < states.Count; j++)
                    {
                        int index;
                        if (!sharedIndex.TryGetValue(states[j], out index))
                        {
                            index = sharedNodes.Count;
                            sharedIndex[states[j]] = index;
                            sharedNodes.Add(states[j]);
                        }
                        refs[j] = index;
                    }
                    tagRefs[i] = refs;
                }
            }

            int width = WidthFor(sharedNodes.Count);

            Dictionary<string, int> literalCount = new Dictionary<string, int>();
            for (int i = 0; i < valueTexts.Count; i++)
            {
                if (tagRefs[i] != null)
                {
                    continue;
                }
                foreach (string literal in Literals(valueTexts[i]))
                {
                    int n;
                    literalCount.TryGetValue(literal, out n);
                    literalCount[literal] = n + 1;
                }
            }
            foreach (string node in sharedNodes)
            {
                foreach (string literal in Literals(node))
                {
                    int n;
                    literalCount.TryGetValue(literal, out n);
                    literalCount[literal] = n + 1;
                }
            }

            List<KeyValuePair<string, int>> ranked = new List<KeyValuePair<string, int>>(literalCount);
            ranked.Sort((a, b) =>
            {
                int byGain = (b.Value * b.Key.Length).CompareTo(a.Value * a.Key.Length);
                return byGain == 0 ? string.CompareOrdinal(a.Key, b.Key) : byGain;
            });

            Dictionary<string, string> codeOfLiteral = new Dictionary<string, string>();
            List<string> codes = new List<string>();
            foreach (KeyValuePair<string, int> pair in ranked)
            {
                string code = Code(codes.Count);
                if (pair.Value >= 2 && pair.Key.Length > code.Length + 2)
                {
                    codeOfLiteral[pair.Key] = code;
                    codes.Add(pair.Key);
                }
            }

            StringBuilder sb = new StringBuilder();
            sb.Append(shareTagStates ? Magic : MagicV1).Append('\n');
            sb.Append('P').Append(prefix).Append('\n');
            sb.Append('X').Append(suffix).Append('\n');
            for (int i = 0; i < codes.Count; i++)
            {
                sb.Append('K').Append(Code(i)).Append(Sep).Append(codes[i]).Append('\n');
            }
            foreach (string keyList in keyLists)
            {
                sb.Append('S').Append(keyList).Append('\n');
            }
            foreach (string node in sharedNodes)
            {
                sb.Append('E').Append(Substitute(node, codeOfLiteral)).Append('\n');
            }
            for (int i = 0; i < valueTexts.Count; i++)
            {
                if (tagRefs[i] == null)
                {
                    sb.Append('V').Append(Substitute(valueTexts[i], codeOfLiteral)).Append('\n');
                    continue;
                }
                sb.Append('A').Append(width.ToString(CultureInfo.InvariantCulture));
                int[] refs = tagRefs[i];
                for (int j = 0; j < refs.Length; j++)
                {
                    AppendIndex(sb, refs[j], width);
                }
                sb.Append('\n');
            }
            foreach (string body in nodeBodies)
            {
                sb.Append(body).Append('\n');
            }
            return sb.ToString();
        }

        static IEnumerable<string> Literals(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '"')
                {
                    continue;
                }
                int end = EndOfString(text, i);
                yield return text.Substring(i, end - i);
                i = end - 1;
            }
        }

        static string Substitute(string text, Dictionary<string, string> codeOfLiteral)
        {
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '"')
                {
                    sb.Append(text[i]);
                    continue;
                }
                int end = EndOfString(text, i);
                string literal = text.Substring(i, end - i);
                string code;
                if (codeOfLiteral.TryGetValue(literal, out code))
                {
                    sb.Append(CodeStart).Append(code).Append(CodeEnd);
                }
                else
                {
                    sb.Append(literal);
                }
                i = end - 1;
            }
            return sb.ToString();
        }

        static string Expand(string text, Dictionary<string, string> literalOf)
        {
            if (text.IndexOf(CodeStart) < 0)
            {
                return text;
            }
            StringBuilder sb = new StringBuilder(text.Length * 2);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != CodeStart)
                {
                    sb.Append(text[i]);
                    continue;
                }
                int end = text.IndexOf(CodeEnd, i);
                if (end < 0)
                {
                    throw new FormatException("unterminated code");
                }
                string literal;
                if (!literalOf.TryGetValue(text.Substring(i + 1, end - i - 1), out literal))
                {
                    throw new FormatException("unknown code");
                }
                sb.Append(literal);
                i = end;
            }
            return sb.ToString();
        }

        static string ExpandList(string body, List<string> elements)
        {
            if (body.Length < 1)
            {
                throw new FormatException("empty list");
            }
            int width = body[0] - 48;
            if (width < 1 || width > 6 || (body.Length - 1) % width != 0)
            {
                throw new FormatException("list width");
            }
            StringBuilder sb = new StringBuilder();
            sb.Append('[');
            for (int i = 1; i < body.Length; i += width)
            {
                int index = 0;
                for (int j = 0; j < width; j++)
                {
                    int digit = Alphabet.IndexOf(body[i + j]);
                    if (digit < 0)
                    {
                        throw new FormatException("list reference");
                    }
                    index = checked(index * Alphabet.Length + digit);
                }
                if (index >= elements.Count)
                {
                    throw new FormatException("list reference range");
                }
                if (i > 1)
                {
                    sb.Append(',');
                }
                sb.Append(elements[index]);
            }
            return sb.Append(']').ToString();
        }

        internal static string Decode(string text)
        {
            if (!IsCompact(text))
            {
                return text;
            }
            string prefix = null;
            string suffix = null;
            Dictionary<string, string> literalOf = new Dictionary<string, string>();
            List<string[]> keyLists = new List<string[]>();
            List<string> sharedNodes = new List<string>();
            List<string> values = new List<string>();
            List<string> nodeBodies = new List<string>();
            List<KeyValuePair<char, string>> refs = new List<KeyValuePair<char, string>>();
            List<string> encodedValues = new List<string>();
            int pos = Magic.Length + 1;
            while (pos < text.Length)
            {
                int lineEnd = text.IndexOf('\n', pos);
                if (lineEnd < 0)
                {
                    throw new FormatException("missing line end");
                }
                char tag = text[pos];
                string body = text.Substring(pos + 1, lineEnd - pos - 1);
                pos = lineEnd + 1;
                switch (tag)
                {
                    case 'P':
                        prefix = body;
                        break;
                    case 'X':
                        suffix = body;
                        break;
                    case 'K':
                    {
                        int sep = body.IndexOf(Sep);
                        if (sep < 0)
                        {
                            throw new FormatException("bad K line");
                        }
                        literalOf[body.Substring(0, sep)] = body.Substring(sep + 1);
                        break;
                    }
                    case 'S':
                        keyLists.Add(body.Split(Sep));
                        break;
                    case 'V':
                        refs.Add(new KeyValuePair<char, string>('V', body));
                        break;
                    case 'A':
                        refs.Add(new KeyValuePair<char, string>('A', body));
                        break;
                    case 'E':
                        encodedValues.Add(body);
                        break;
                    case 'N':
                        nodeBodies.Add(body);
                        break;
                    default:
                        throw new FormatException("unknown line");
                }
            }
            if (prefix == null || suffix == null)
            {
                throw new FormatException("missing P/X line");
            }
            List<string> expandedNodes = new List<string>(encodedValues.Count);
            foreach (string item in encodedValues)
            {
                expandedNodes.Add(Expand(item, literalOf));
            }
            foreach (KeyValuePair<char, string> item in refs)
            {
                values.Add(item.Key == 'A' ? ExpandList(item.Value, expandedNodes) : Expand(item.Value, literalOf));
            }
            StringBuilder sb = new StringBuilder(text.Length * 4);
            sb.Append(prefix);
            for (int i = 0; i < nodeBodies.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                string body = nodeBodies[i];
                int sep = body.IndexOf(Sep);
                int listIndex = int.Parse(sep < 0 ? body : body.Substring(0, sep), CultureInfo.InvariantCulture);
                if (listIndex < 0 || listIndex >= keyLists.Count)
                {
                    throw new FormatException("bad S index");
                }
                string[] keys = keyLists[listIndex];
                string[] fields = sep < 0 ? new string[0] : body.Substring(sep + 1).Split(Sep);
                if (fields.Length != keys.Length)
                {
                    throw new FormatException("field count");
                }
                sb.Append('{');
                for (int j = 0; j < keys.Length; j++)
                {
                    if (j > 0)
                    {
                        sb.Append(',');
                    }
                    string value = fields[j];
                    sb.Append('"').Append(keys[j]).Append("\":");
                    if (value.Length > 0 && value[0] == '#')
                    {
                        sb.Append(values[int.Parse(value.Substring(1), CultureInfo.InvariantCulture)]);
                    }
                    else
                    {
                        sb.Append(value);
                    }
                }
                sb.Append('}');
            }
            sb.Append(suffix);
            return sb.ToString();
        }

        // ---- InventoryText 的最小可用子集（只保留编解码用得到的那几个） ----

        static int EndOfString(string s, int start)
        {
            for (int i = start + 1; i < s.Length; i++)
            {
                if (s[i] == '\\')
                {
                    i++;
                }
                else if (s[i] == '"')
                {
                    return i + 1;
                }
            }
            throw new FormatException("unterminated string");
        }

        static int EndOfValue(string s, int start)
        {
            int depth = 0;
            for (int i = start; i < s.Length; i++)
            {
                switch (s[i])
                {
                    case '"':
                        i = EndOfString(s, i) - 1;
                        break;
                    case '[':
                    case '{':
                        depth++;
                        break;
                    case ']':
                    case '}':
                        if (depth == 0)
                        {
                            return i;
                        }
                        depth--;
                        break;
                    case ',':
                        if (depth == 0)
                        {
                            return i;
                        }
                        break;
                }
            }
            return s.Length;
        }

        static List<KeyValuePair<string, string>> Fields(string obj)
        {
            List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
            if (obj.Length < 2 || obj[0] != '{' || obj[obj.Length - 1] != '}')
            {
                return null;
            }
            int pos = 1;
            if (obj.Length == 2)
            {
                return fields;
            }
            while (pos < obj.Length - 1)
            {
                if (obj[pos] != '"')
                {
                    return null;
                }
                int keyEnd = EndOfString(obj, pos);
                if (keyEnd >= obj.Length || obj[keyEnd] != ':')
                {
                    return null;
                }
                string key = obj.Substring(pos + 1, keyEnd - pos - 2);
                int valueStart = keyEnd + 1;
                int valueEnd = EndOfValue(obj, valueStart);
                fields.Add(new KeyValuePair<string, string>(key, obj.Substring(valueStart, valueEnd - valueStart)));
                pos = valueEnd;
                if (pos < obj.Length - 1)
                {
                    if (obj[pos] != ',')
                    {
                        return null;
                    }
                    pos++;
                }
            }
            return fields;
        }

        static List<string> SplitNodes(string json, out int arrayClose)
        {
            arrayClose = -1;
            List<string> nodes = new List<string>();
            int saveItemsAt = json.IndexOf("\"saveItems\"", StringComparison.Ordinal);
            if (saveItemsAt < 0)
            {
                return nodes;
            }
            int open = json.IndexOf('[', saveItemsAt);
            if (open < 0)
            {
                return nodes;
            }
            int depth = 0;
            int nodeStart = -1;
            bool inString = false;
            bool escaped = false;
            for (int i = open + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }
                if (c == '"')
                {
                    inString = true;
                    continue;
                }
                if (c == '{')
                {
                    if (depth == 0)
                    {
                        nodeStart = i;
                    }
                    depth++;
                    continue;
                }
                if (c == '}')
                {
                    depth--;
                    if (depth == 0 && nodeStart >= 0)
                    {
                        nodes.Add(json.Substring(nodeStart, i - nodeStart + 1));
                        nodeStart = -1;
                    }
                    continue;
                }
                if (c != ']' || depth != 0)
                {
                    continue;
                }
                arrayClose = i;
                break;
            }
            return nodes;
        }
    }
}
