// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.Text;

namespace Prowl.Echo;

/// <summary>
/// XML file format for EchoObject serialization. Zero external dependencies.
/// Uses type attributes to preserve all EchoObject types during roundtrip.
/// Also supports reading generic XML without type attributes (types are inferred).
/// </summary>
public sealed class XmlFileFormat : IFileFormat
{
    public static readonly XmlFileFormat Instance = new();

    public void WriteTo(EchoObject tag, Stream stream)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true);
        writer.WriteLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        WriteElement(writer, tag, "echo", 0);
    }

    public EchoObject ReadFrom(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true);
        string xml = reader.ReadToEnd();
        int index = 0;

        // Skip XML declaration if present
        SkipWhitespace(xml, ref index);
        if (index < xml.Length && xml[index] == '<' && index + 1 < xml.Length && xml[index + 1] == '?')
        {
            int end = xml.IndexOf("?>", index, StringComparison.Ordinal);
            if (end >= 0) index = end + 2;
        }

        SkipWhitespace(xml, ref index);
        if (index >= xml.Length)
            return new EchoObject(EchoType.Null, null);

        return ReadElementFull(xml, ref index).Value;
    }

    #region Writing

    private static void WriteElement(TextWriter writer, EchoObject tag, string name, int indent)
    {
        string sanitized = SanitizeElementName(name);
        WriteIndent(writer, indent);
        writer.Write('<');
        writer.Write(sanitized);

        // Store original key if sanitized
        if (sanitized != name)
        {
            writer.Write(" key=\"");
            WriteAttrValue(writer, name);
            writer.Write('"');
        }

        switch (tag.TagType)
        {
            case EchoType.Null:
                writer.Write(" type=\"null\"");
                writer.WriteLine(" />");
                break;

            case EchoType.Bool:
                writer.Write(" type=\"bool\">");
                writer.Write(tag.BoolValue ? "true" : "false");
                writer.Write("</");
                writer.Write(sanitized);
                writer.WriteLine('>');
                break;

            case EchoType.Byte:
            case EchoType.SByte:
            case EchoType.Short:
            case EchoType.Int:
            case EchoType.Long:
            case EchoType.UShort:
            case EchoType.UInt:
                WriteTypeAttribute(writer, IntegerTypeName(tag.TagType));
                TextFormatting.WriteNumber(writer, tag.IntegerBits, CultureInfo.InvariantCulture);
                WriteEndTag(writer, sanitized);
                break;
            case EchoType.ULong:
                WriteTypeAttribute(writer, "ulong");
                TextFormatting.WriteNumber(writer, tag.ULongValue, CultureInfo.InvariantCulture);
                WriteEndTag(writer, sanitized);
                break;
            case EchoType.Float:
                Span<char> floatBuffer = stackalloc char[32];
                WriteTypeAttribute(writer, "float");
                TextFormatting.WriteNumber(writer, tag.FloatValue, floatBuffer, null, CultureInfo.InvariantCulture);
                WriteEndTag(writer, sanitized);
                break;
            case EchoType.Double:
                Span<char> doubleBuffer = stackalloc char[32];
                WriteTypeAttribute(writer, "double");
                TextFormatting.WriteNumber(writer, tag.DoubleValue, doubleBuffer, null, CultureInfo.InvariantCulture);
                WriteEndTag(writer, sanitized);
                break;
            case EchoType.Decimal:
                WriteSimpleElement(writer, sanitized, "decimal", tag.DecimalValue.ToString(CultureInfo.InvariantCulture));
                break;

            case EchoType.String:
                writer.Write(" type=\"string\">");
                WriteTextContent(writer, tag.StringValue);
                writer.Write("</");
                writer.Write(sanitized);
                writer.WriteLine('>');
                break;

            case EchoType.ByteArray:
                WriteSimpleElement(writer, sanitized, "bytearray", Convert.ToBase64String(tag.ByteArrayValue));
                break;

            case EchoType.List:
                writer.Write(" type=\"list\">");
                writer.WriteLine();
                foreach (EchoObject item in tag.List)
                    WriteElement(writer, item, "item", indent + 1);
                WriteIndent(writer, indent);
                writer.Write("</");
                writer.Write(sanitized);
                writer.WriteLine('>');
                break;

            case EchoType.Compound:
                writer.Write(" type=\"compound\">");
                writer.WriteLine();
                foreach (KeyValuePair<string, EchoObject> kvp in tag.Tags)
                    WriteElement(writer, kvp.Value, kvp.Key, indent + 1);
                WriteIndent(writer, indent);
                writer.Write("</");
                writer.Write(sanitized);
                writer.WriteLine('>');
                break;
        }
    }

    private static void WriteSimpleElement(TextWriter writer, string sanitized, string type, string value)
    {
        WriteTypeAttribute(writer, type);
        writer.Write(value);
        WriteEndTag(writer, sanitized);
    }

    private static void WriteTypeAttribute(TextWriter writer, string type)
    {
        writer.Write(" type=\"");
        writer.Write(type);
        writer.Write("\">");
    }

    private static void WriteEndTag(TextWriter writer, string sanitized)
    {
        writer.Write("</");
        writer.Write(sanitized);
        writer.WriteLine('>');
    }

    private static string IntegerTypeName(EchoType type) => type switch
    {
        EchoType.Byte => "byte",
        EchoType.SByte => "sbyte",
        EchoType.Short => "short",
        EchoType.Int => "int",
        EchoType.Long => "long",
        EchoType.UShort => "ushort",
        _ => "uint"
    };

    private static void WriteIndent(TextWriter writer, int level)
    {
        writer.Write(TextFormatting.Spaces(level * 2));
    }

    private static bool IsForbiddenXmlChar(char c) =>
        c is (>= '\u0001' and <= '\u0008') or '\u000B' or '\u000C' or (>= '\u000E' and <= '\u001F');

    private static void WriteTextContent(TextWriter writer, string value)
    {
        int start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            string? replacement = c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '\r' => "&#xD;",
                _ => null
            };
            bool forbidden = IsForbiddenXmlChar(c); // forbidden XML 1.0 control chars are stripped
            if (replacement == null && !forbidden)
                continue;

            writer.Write(value.AsSpan(start, i - start));
            if (replacement != null)
                writer.Write(replacement);
            start = i + 1;
        }
        writer.Write(value.AsSpan(start));
    }

    private static void WriteAttrValue(TextWriter writer, string value)
    {
        foreach (char c in value)
        {
            if (IsForbiddenXmlChar(c)) continue; // strip forbidden XML 1.0 control chars
            switch (c)
            {
                case '&': writer.Write("&amp;"); break;
                case '<': writer.Write("&lt;"); break;
                case '>': writer.Write("&gt;"); break;
                case '"': writer.Write("&quot;"); break;
                case '\r': writer.Write("&#xD;"); break;
                case '\n': writer.Write("&#xA;"); break;
                case '\t': writer.Write("&#x9;"); break;
                default: writer.Write(c); break;
            }
        }
    }

    #endregion

    #region Reading

    private static void SkipWhitespace(string xml, ref int index)
    {
        while (index < xml.Length && char.IsWhiteSpace(xml[index]))
            index++;
    }

    // Only the attributes Echo reads back, the last one wins like any repeated attribute.
    private struct XmlAttributes
    {
        public string? Type;
        public string? Key;
    }

    private struct ParsedElement
    {
        public string Name;
        public XmlAttributes Attrs;
        public EchoObject Value;
    }

    // Element text, kept as a plain string until a second piece arrives.
    private struct TextAccumulator
    {
        private string? _single;
        private StringBuilder? _builder;

        public void Append(string piece)
        {
            if (_builder != null)
                _builder.Append(piece);
            else if (_single == null)
                _single = piece;
            else
                _builder = new StringBuilder(_single).Append(piece);
        }

        public void Append(string source, int start, int length) => Append(source.Substring(start, length));

        public override string ToString() => _builder?.ToString() ?? _single ?? "";
    }

    private static ParsedElement ReadElementFull(string xml, ref int index)
    {
        SkipWhitespace(xml, ref index);

        if (index >= xml.Length || xml[index] != '<')
            throw new InvalidDataException($"Expected '<' at position {index}");
        index++;

        string elemName = ReadName(xml, ref index);
        XmlAttributes attrs = ReadAttributes(xml, ref index);

        SkipWhitespace(xml, ref index);

        // Self-closing
        if (index < xml.Length && xml[index] == '/')
        {
            index++;
            if (index >= xml.Length || xml[index] != '>')
                throw new InvalidDataException($"Expected '>' at position {index}");
            index++;

            return new ParsedElement
            {
                Name = elemName,
                Attrs = attrs,
                Value = ConvertFromAttributes(attrs, "", elemName)
            };
        }

        if (index >= xml.Length || xml[index] != '>')
            throw new InvalidDataException($"Expected '>' at position {index}");
        index++;

        List<ParsedElement>? children = null;
        var textContent = new TextAccumulator();

        while (index < xml.Length)
        {
            // Capture whitespace rather than discarding it — it may be part of text content
            int wsStart = index;
            SkipWhitespace(xml, ref index);
            if (index >= xml.Length) break;

            if (xml[index] == '<')
            {
                if (index + 1 < xml.Length && xml[index + 1] == '/')
                {
                    // Whitespace-only content (no child elements, no other text) is real text, e.g. a
                    // value of "   " or "\t"; the whitespace we just skipped is that content.
                    if (children == null && wsStart < index)
                        textContent.Append(xml, wsStart, index - wsStart);

                    index += 2;
                    SkipName(xml, ref index); // skip closing tag name
                    SkipWhitespace(xml, ref index);
                    if (index < xml.Length && xml[index] == '>') index++;

                    if (children != null)
                    {
                        return new ParsedElement
                        {
                            Name = elemName,
                            Attrs = attrs,
                            Value = ConvertFromChildElements(attrs, children)
                        };
                    }

                    return new ParsedElement
                    {
                        Name = elemName,
                        Attrs = attrs,
                        Value = ConvertFromAttributes(attrs, textContent.ToString(), elemName)
                    };
                }

                // Skip comments
                if (index + 3 < xml.Length && xml[index + 1] == '!' && xml[index + 2] == '-' && xml[index + 3] == '-')
                {
                    int endComment = xml.IndexOf("-->", index + 4, StringComparison.Ordinal);
                    if (endComment < 0) throw new InvalidDataException("Unterminated comment");
                    index = endComment + 3;
                    continue;
                }

                // CDATA
                if (index + 8 < xml.Length && string.CompareOrdinal(xml, index, "<![CDATA[", 0, 9) == 0)
                {
                    int endCdata = xml.IndexOf("]]>", index + 9, StringComparison.Ordinal);
                    if (endCdata < 0) throw new InvalidDataException("Unterminated CDATA");
                    textContent.Append(xml, index + 9, endCdata - index - 9);
                    index = endCdata + 3;
                    continue;
                }

                (children ??= []).Add(ReadElementFull(xml, ref index));
            }
            else
            {
                // The whitespace we skipped is actually part of the text content
                if (wsStart < index)
                    textContent.Append(xml, wsStart, index - wsStart);
                textContent.Append(ReadTextContent(xml, ref index));
            }
        }

        throw new InvalidDataException($"Unterminated element '{elemName}'");
    }

    private static string ReadName(string xml, ref int index)
    {
        int start = SkipName(xml, ref index);
        ReadOnlySpan<char> name = xml.AsSpan(start, index - start);
        if (name.SequenceEqual("item")) return "item";
        if (name.SequenceEqual("type")) return "type";
        if (name.SequenceEqual("key")) return "key";
        return name.ToString();
    }

    // Returns where the name starts.
    private static int SkipName(string xml, ref int index)
    {
        SkipWhitespace(xml, ref index);
        int start = index;
        while (index < xml.Length && !char.IsWhiteSpace(xml[index]) && xml[index] != '>' && xml[index] != '/' && xml[index] != '=')
            index++;
        if (index == start)
            throw new InvalidDataException($"Expected element/attribute name at position {index}");
        return start;
    }

    private static XmlAttributes ReadAttributes(string xml, ref int index)
    {
        var attrs = new XmlAttributes();

        while (index < xml.Length)
        {
            SkipWhitespace(xml, ref index);
            if (index >= xml.Length || xml[index] == '>' || xml[index] == '/')
                break;

            string attrName = ReadName(xml, ref index);
            SkipWhitespace(xml, ref index);

            if (index >= xml.Length || xml[index] != '=')
                throw new InvalidDataException($"Expected '=' after attribute name at position {index}");
            index++;

            SkipWhitespace(xml, ref index);
            if (index >= xml.Length || (xml[index] != '"' && xml[index] != '\''))
                throw new InvalidDataException($"Expected '\"' or \"'\" for attribute value at position {index}");
            char quote = xml[index];
            index++;

            int valueStart = index;
            while (index < xml.Length && xml[index] != quote && xml[index] != '&')
                index++;

            string value;
            if (index < xml.Length && xml[index] == quote)
            {
                value = xml.Substring(valueStart, index - valueStart);
            }
            else
            {
                var sb = new StringBuilder();
                sb.Append(xml, valueStart, index - valueStart);
                while (index < xml.Length && xml[index] != quote)
                {
                    if (xml[index] == '&')
                        sb.Append(ReadEntityRef(xml, ref index));
                    else
                        sb.Append(xml[index++]);
                }
                value = sb.ToString();
            }

            if (index >= xml.Length)
                throw new InvalidDataException("Unterminated attribute value");
            index++; // skip closing quote

            if (attrName == "type") attrs.Type = value;
            else if (attrName == "key") attrs.Key = value;
        }

        return attrs;
    }

    private static string ReadTextContent(string xml, ref int index)
    {
        int start = index;
        while (index < xml.Length && xml[index] != '<' && xml[index] != '&')
            index++;
        if (index >= xml.Length || xml[index] == '<')
            return xml.Substring(start, index - start);

        var sb = new StringBuilder();
        sb.Append(xml, start, index - start);
        while (index < xml.Length && xml[index] != '<')
        {
            if (xml[index] == '&')
                sb.Append(ReadEntityRef(xml, ref index));
            else
                sb.Append(xml[index++]);
        }
        return sb.ToString();
    }

    private static string ReadEntityRef(string xml, ref int index)
    {
        index++; // skip '&'
        int start = index;
        while (index < xml.Length && xml[index] != ';')
            index++;
        if (index >= xml.Length)
            throw new InvalidDataException("Unterminated entity reference");
        string entity = xml.Substring(start, index - start);
        index++; // skip ';'

        if (entity == "amp") return "&";
        if (entity == "lt") return "<";
        if (entity == "gt") return ">";
        if (entity == "quot") return "\"";
        if (entity == "apos") return "'";

        if (entity.StartsWith('#'))
        {
            int codePoint = entity.Length > 1 && (entity[1] == 'x' || entity[1] == 'X')
                ? int.Parse(entity.Substring(2), System.Globalization.NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(entity.Substring(1), CultureInfo.InvariantCulture);
            return char.ConvertFromUtf32(codePoint);
        }

        return "?";
    }

    private static EchoObject ConvertFromAttributes(XmlAttributes attrs, string textContent, string elemName)
    {
        string? typeAttr = attrs.Type;

        if (typeAttr != null)
        {
            return typeAttr switch
            {
                "null" => new EchoObject(EchoType.Null, null),
                "bool" => new EchoObject(bool.Parse(textContent)),
                "byte" => new EchoObject(byte.Parse(textContent, CultureInfo.InvariantCulture)),
                "sbyte" => new EchoObject(sbyte.Parse(textContent, CultureInfo.InvariantCulture)),
                "short" => new EchoObject(short.Parse(textContent, CultureInfo.InvariantCulture)),
                "int" => new EchoObject(int.Parse(textContent, CultureInfo.InvariantCulture)),
                "long" => new EchoObject(long.Parse(textContent, CultureInfo.InvariantCulture)),
                "ushort" => new EchoObject(ushort.Parse(textContent, CultureInfo.InvariantCulture)),
                "uint" => new EchoObject(uint.Parse(textContent, CultureInfo.InvariantCulture)),
                "ulong" => new EchoObject(ulong.Parse(textContent, CultureInfo.InvariantCulture)),
                "float" => new EchoObject(float.Parse(textContent, CultureInfo.InvariantCulture)),
                "double" => new EchoObject(double.Parse(textContent, CultureInfo.InvariantCulture)),
                "decimal" => new EchoObject(decimal.Parse(textContent, CultureInfo.InvariantCulture)),
                "string" => new EchoObject(textContent),
                "bytearray" => new EchoObject(Convert.FromBase64String(textContent)),
                "list" => EchoObject.NewList(),     // children handled separately
                "compound" => EchoObject.NewCompound(), // children handled separately
                _ => InferScalar(textContent)
            };
        }

        // No type attribute: infer from text content
        return InferScalar(textContent);
    }

    private static EchoObject ConvertFromChildElements(XmlAttributes attrs, List<ParsedElement> children)
    {
        string? typeAttr = attrs.Type;

        if (typeAttr == "list")
        {
            var list = EchoObject.NewList();
            foreach (ParsedElement child in children)
                list.ListAdd(child.Value);
            return list;
        }

        if (typeAttr == "compound")
        {
            var compound = EchoObject.NewCompound();
            foreach (ParsedElement child in children)
            {
                string key = child.Attrs.Key ?? child.Name;
                compound.Add(key, child.Value);
            }
            return compound;
        }

        // No type: infer. If all children are "item", treat as list.
        if (children.All(c => c.Name == "item"))
        {
            var list = EchoObject.NewList();
            foreach (ParsedElement child in children)
                list.ListAdd(child.Value);
            return list;
        }

        // Otherwise compound
        var comp = EchoObject.NewCompound();
        foreach (ParsedElement child in children)
        {
            string key = child.Attrs.Key ?? child.Name;
            comp.Add(key, child.Value);
        }
        return comp;
    }

    private static EchoObject InferScalar(string value)
    {
        if (string.IsNullOrEmpty(value))
            return new EchoObject(EchoType.Null, null);

        if (value is "true" or "false")
            return new EchoObject(bool.Parse(value));

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            return new EchoObject(intVal);

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longVal))
            return new EchoObject(longVal);

        if (double.TryParse(value, NumberStyles.Float | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double doubleVal))
            return new EchoObject(doubleVal);

        return new EchoObject(value);
    }

    #endregion

    #region Helpers

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';

    private static string SanitizeElementName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "_empty";

        if (char.IsLetter(name[0]) || name[0] == '_')
        {
            int i = 1;
            while (i < name.Length && IsNameChar(name[i]))
                i++;
            if (i == name.Length)
                return name;
        }

        var sb = new StringBuilder(name.Length);

        if (!char.IsLetter(name[0]) && name[0] != '_')
            sb.Append('_');

        foreach (char c in name)
        {
            if (IsNameChar(c))
                sb.Append(c);
            else
                sb.Append('_');
        }

        return sb.ToString();
    }

    #endregion
}
