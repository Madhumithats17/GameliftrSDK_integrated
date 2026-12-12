using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GameLifter.SDK
{
    /// <summary>
    /// Lightweight, zero-dependency JSON parser and serializer for Protocol 1.0 envelopes.
    /// Supports nested objects, arrays, strings, numbers, booleans, and null values
    /// (capabilities that UnityEngine.JsonUtility lacks for dynamic flat parameters and nullable results).
    /// Compatible with Unity 2021.3+ (.NET Standard 2.0 / .NET Framework 4.x).
    /// </summary>
    public static class Protocol10Json
    {
        public static object Parse(string json)
        {
            if (json == null)
            {
                throw new FormatException("JSON input cannot be null.");
            }

            var parser = new Parser(json);
            object value = parser.ParseValue();
            parser.SkipWhitespace();
            if (!parser.IsAtEnd)
            {
                throw new FormatException("Unexpected trailing characters in JSON at index " + parser.Index + ".");
            }
            return value;
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            object parsed = Parse(json);
            Dictionary<string, object> obj = parsed as Dictionary<string, object>;
            if (obj == null)
            {
                throw new FormatException("Expected a JSON object.");
            }
            return obj;
        }

        public static string Serialize(object value)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            if (value is bool b)
            {
                sb.Append(b ? "true" : "false");
                return;
            }

            if (value is string s)
            {
                WriteString(sb, s);
                return;
            }

            if (value is int || value is long || value is short || value is byte ||
                value is uint || value is ulong || value is ushort || value is sbyte)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }

            if (value is float f)
            {
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    throw new ArgumentException("Cannot serialize NaN or Infinity to JSON.");
                }
                sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                return;
            }

            if (value is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    throw new ArgumentException("Cannot serialize NaN or Infinity to JSON.");
                }
                sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }

            if (value is decimal dec)
            {
                sb.Append(dec.ToString(CultureInfo.InvariantCulture));
                return;
            }

            if (value is IDictionary dict)
            {
                WriteDictionary(sb, dict);
                return;
            }

            if (value is IEnumerable list)
            {
                WriteArray(sb, list);
                return;
            }

            WriteString(sb, value.ToString());
        }

        private static void WriteDictionary(StringBuilder sb, IDictionary dict)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dict)
            {
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                sb.Append(':');
                WriteValue(sb, entry.Value);
            }
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable list)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in list)
            {
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                WriteValue(sb, item);
            }
            sb.Append(']');
        }

        private static void WriteString(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        private sealed class Parser
        {
            private readonly string _json;
            public int Index;

            public Parser(string json)
            {
                _json = json;
                Index = 0;
            }

            public bool IsAtEnd => Index >= _json.Length;

            public void SkipWhitespace()
            {
                while (Index < _json.Length && char.IsWhiteSpace(_json[Index]))
                {
                    Index++;
                }
            }

            public object ParseValue()
            {
                SkipWhitespace();
                if (IsAtEnd)
                {
                    throw new FormatException("Unexpected end of JSON input.");
                }

                char c = _json[Index];
                switch (c)
                {
                    case '{': return ParseObject();
                    case '[': return ParseArray();
                    case '"': return ParseString();
                    case 't': return ParseLiteral("true", true);
                    case 'f': return ParseLiteral("false", false);
                    case 'n': return ParseLiteral("null", null);
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                        {
                            return ParseNumber();
                        }
                        throw new FormatException("Unexpected character '" + c + "' at index " + Index + ".");
                }
            }

            private Dictionary<string, object> ParseObject()
            {
                var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                Index++; // consume '{'
                SkipWhitespace();

                if (!IsAtEnd && _json[Index] == '}')
                {
                    Index++;
                    return obj;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (IsAtEnd || _json[Index] != '"')
                    {
                        throw new FormatException("Expected property name string at index " + Index + ".");
                    }

                    string key = ParseString();
                    SkipWhitespace();
                    if (IsAtEnd || _json[Index] != ':')
                    {
                        throw new FormatException("Expected ':' after property name at index " + Index + ".");
                    }
                    Index++; // consume ':'

                    obj[key] = ParseValue();
                    SkipWhitespace();

                    if (IsAtEnd)
                    {
                        throw new FormatException("Unterminated JSON object.");
                    }

                    char sep = _json[Index];
                    if (sep == '}')
                    {
                        Index++;
                        return obj;
                    }
                    if (sep != ',')
                    {
                        throw new FormatException("Expected ',' or '}' in JSON object at index " + Index + ".");
                    }
                    Index++; // consume ','
                }
            }

            private List<object> ParseArray()
            {
                var list = new List<object>();
                Index++; // consume '['
                SkipWhitespace();

                if (!IsAtEnd && _json[Index] == ']')
                {
                    Index++;
                    return list;
                }

                while (true)
                {
                    list.Add(ParseValue());
                    SkipWhitespace();

                    if (IsAtEnd)
                    {
                        throw new FormatException("Unterminated JSON array.");
                    }

                    char sep = _json[Index];
                    if (sep == ']')
                    {
                        Index++;
                        return list;
                    }
                    if (sep != ',')
                    {
                        throw new FormatException("Expected ',' or ']' in JSON array at index " + Index + ".");
                    }
                    Index++; // consume ','
                }
            }

            private string ParseString()
            {
                Index++; // consume opening '"'
                var sb = new StringBuilder();
                while (Index < _json.Length)
                {
                    char c = _json[Index++];
                    if (c == '"')
                    {
                        return sb.ToString();
                    }
                    if (c == '\\')
                    {
                        if (Index >= _json.Length)
                        {
                            throw new FormatException("Unterminated escape sequence in JSON string.");
                        }
                        char esc = _json[Index++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (Index + 4 > _json.Length)
                                {
                                    throw new FormatException("Invalid unicode escape in JSON string.");
                                }
                                string hex = _json.Substring(Index, 4);
                                if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codePoint))
                                {
                                    throw new FormatException("Invalid unicode hex '" + hex + "' in JSON string.");
                                }
                                sb.Append((char)codePoint);
                                Index += 4;
                                break;
                            default:
                                throw new FormatException("Invalid escape '\\" + esc + "' in JSON string.");
                        }
                    }
                    else if (c < ' ')
                    {
                        throw new FormatException("Unescaped control character in JSON string.");
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                throw new FormatException("Unterminated JSON string.");
            }

            private object ParseLiteral(string literal, object result)
            {
                if (Index + literal.Length > _json.Length ||
                    string.Compare(_json, Index, literal, 0, literal.Length, StringComparison.Ordinal) != 0)
                {
                    throw new FormatException("Invalid literal at index " + Index + ".");
                }
                Index += literal.Length;
                return result;
            }

            private object ParseNumber()
            {
                int start = Index;
                if (_json[Index] == '-')
                {
                    Index++;
                }

                if (Index >= _json.Length || _json[Index] < '0' || _json[Index] > '9')
                {
                    throw new FormatException("Invalid number at index " + start + ".");
                }

                if (_json[Index] == '0')
                {
                    Index++;
                }
                else
                {
                    while (Index < _json.Length && _json[Index] >= '0' && _json[Index] <= '9')
                    {
                        Index++;
                    }
                }

                bool isFloat = false;
                if (Index < _json.Length && _json[Index] == '.')
                {
                    isFloat = true;
                    Index++;
                    if (Index >= _json.Length || _json[Index] < '0' || _json[Index] > '9')
                    {
                        throw new FormatException("Invalid fractional number at index " + start + ".");
                    }
                    while (Index < _json.Length && _json[Index] >= '0' && _json[Index] <= '9')
                    {
                        Index++;
                    }
                }

                if (Index < _json.Length && (_json[Index] == 'e' || _json[Index] == 'E'))
                {
                    isFloat = true;
                    Index++;
                    if (Index < _json.Length && (_json[Index] == '+' || _json[Index] == '-'))
                    {
                        Index++;
                    }
                    if (Index >= _json.Length || _json[Index] < '0' || _json[Index] > '9')
                    {
                        throw new FormatException("Invalid exponent in number at index " + start + ".");
                    }
                    while (Index < _json.Length && _json[Index] >= '0' && _json[Index] <= '9')
                    {
                        Index++;
                    }
                }

                string numStr = _json.Substring(start, Index - start);
                if (!isFloat && long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longVal))
                {
                    return longVal;
                }
                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleVal))
                {
                    return doubleVal;
                }
                throw new FormatException("Number out of range: " + numStr);
            }
        }
    }
}
