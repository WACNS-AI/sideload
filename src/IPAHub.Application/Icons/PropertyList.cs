using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace IPAHub.Application.Icons;

/// <summary>
/// Reads an Apple property list, binary or XML, from an untrusted file. Dictionaries become
/// <see cref="Dictionary{TKey,TValue}"/>, arrays <see cref="List{T}"/> and strings <see cref="string"/>; every other
/// value is null, because only names are needed. Depth, object count and text are bounded (a binary list can refer to one
/// object many times); anything malformed is an <see cref="InvalidDataException"/>.
/// </summary>
public static class PropertyList
{
    private const int MaxDepth = 32;
    private const int MaxObjects = 50_000;
    /// <summary>Characters of all texts together, each counted as often as it is referred to.</summary>
    private const int MaxText = 2 * 1024 * 1024;

    public static object? Parse(byte[] data)
    {
        try
        {
            return data.AsSpan().StartsWith("bplist00"u8) ? new Binary(data).Root() : Xml(data);
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Unreadable property list.", ex);
        }
    }

    private static object? Xml(byte[] data)
    {
        // Apple's lists carry a DOCTYPE: it is skipped, never resolved.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersFromEntities = 0 };
        using var reader = XmlReader.Create(new MemoryStream(data), settings);
        var depth = 0;
        var doc = new XDocument();
        // XDocument.Load recurses per level when read back; refuse deep documents while reading.
        using (var writer = doc.CreateWriter())
        {
            while (reader.Read())
            {
                if (reader.Depth > MaxDepth * 2) throw new InvalidDataException("Property list is nested too deeply.");
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        writer.WriteStartElement(reader.LocalName);
                        if (reader.IsEmptyElement) writer.WriteEndElement(); else depth++;
                        break;
                    case XmlNodeType.EndElement:
                        writer.WriteEndElement();
                        depth--;
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        writer.WriteString(reader.Value);
                        break;
                }
            }
        }

        if (depth != 0) throw new InvalidDataException("Unbalanced property list.");
        return doc.Root?.Elements().FirstOrDefault() is { } root ? Value(root) : null;
    }

    private static object? Value(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "string":
                return e.Value;
            case "array":
                return e.Elements().Select(Value).ToList();
            case "dict":
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                string? key = null;
                foreach (var child in e.Elements())
                {
                    if (child.Name.LocalName == "key") key = child.Value;
                    else if (key is not null)
                    {
                        dict[key] = Value(child);
                        key = null;
                    }
                }

                return dict;
            default:
                return null;
        }
    }

    /// <summary>The bplist00 layout: objects, a table of their offsets, and a 32-byte trailer.</summary>
    private sealed class Binary
    {
        private readonly byte[] _data;
        private readonly int _offsetSize;
        private readonly int _refSize;
        private readonly long _count;
        private readonly long _top;
        private readonly long _table;
        private int _read;
        private long _text;

        public Binary(byte[] data)
        {
            if (data.Length < 40) throw new InvalidDataException("Truncated binary property list.");
            _data = data;
            var trailer = data.AsSpan(data.Length - 32);
            _offsetSize = trailer[6];
            _refSize = trailer[7];
            _count = BinaryPrimitives.ReadInt64BigEndian(trailer[8..]);
            _top = BinaryPrimitives.ReadInt64BigEndian(trailer[16..]);
            _table = BinaryPrimitives.ReadInt64BigEndian(trailer[24..]);
            if (_offsetSize is < 1 or > 8 || _refSize is < 1 or > 8 || _count < 1 || _table < 8 || _table > data.Length
                || _count > (data.Length - _table) / _offsetSize)
                throw new InvalidDataException("Bad binary property list trailer.");
        }

        public object? Root() => Object(_top, 0);

        private long Number(long at, int size)
        {
            long value = 0;
            foreach (var b in Slice(at, size)) value = value << 8 | b;
            return value;
        }

        private ReadOnlySpan<byte> Slice(long at, long length) =>
            at < 0 || length < 0 || length > _data.Length || at > _data.Length - length
                ? throw new InvalidDataException("Binary property list points outside the file.")
                : _data.AsSpan((int)at, (int)length);

        private object? Object(long index, int depth)
        {
            if (index < 0 || index >= _count || depth > MaxDepth || ++_read > MaxObjects)
                throw new InvalidDataException("Bad binary property list object.");
            var at = Number(_table + index * _offsetSize, _offsetSize);
            var marker = Slice(at++, 1)[0];
            var kind = marker >> 4;
            if (kind is not (0x5 or 0x6 or 0xA or 0xD)) return null;

            long length = marker & 0x0F;
            if (length == 0x0F)
            {
                var size = Slice(at++, 1)[0];
                if (size >> 4 != 1 || (size & 0x0F) > 3) throw new InvalidDataException("Bad binary property list length.");
                length = Number(at, 1 << (size & 0x0F));
                at += 1 << (size & 0x0F);
                if (length < 0 || length > _data.Length) throw new InvalidDataException("Bad binary property list length.");
            }

            if (kind is 0x5 or 0x6 && (_text += length) > MaxText) throw new InvalidDataException("Binary property list holds too much text.");
            switch (kind)
            {
                case 0x5:
                    return Encoding.ASCII.GetString(Slice(at, length));
                case 0x6:
                    return Encoding.BigEndianUnicode.GetString(Slice(at, length * 2));
                case 0xA:
                    var list = new List<object?>();
                    for (long i = 0; i < length; i++) list.Add(Object(Number(at + i * _refSize, _refSize), depth + 1));
                    return list;
                default:
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (long i = 0; i < length; i++)
                    {
                        var key = Object(Number(at + i * _refSize, _refSize), depth + 1) as string;
                        var value = Object(Number(at + (length + i) * _refSize, _refSize), depth + 1);
                        if (key is not null) dict[key] = value;
                    }

                    return dict;
            }
        }
    }
}
