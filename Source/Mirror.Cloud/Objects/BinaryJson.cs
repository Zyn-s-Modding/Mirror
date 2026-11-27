using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json.Linq;

namespace Mirror.Cloud.Objects;

/* Reflection Binary JSON.
 *
 * The same tree a json answer carries, written so the editor can take it apart without reading
 * text. Reflection's importers are written against json objects and stay that way; what changes is
 * only how the tree crosses the wire. Unreal's json reader takes a character at a time, builds every
 * key and string a character at a time, and parses every number out of text, which is most of what
 * an import of a few thousand assets spends its time doing. This is read a value at a time instead,
 * every key is sent once and named by number after that, and numbers arrive as numbers.
 *
 * Asked for, never assumed: a reader says it can take it in its Accept header, and anything that
 * does not gets json exactly as before.
 *
 * Layout, after the four byte header 'R' 'B' 'J' <version>:
 *
 *   Value := Tag Payload
 *     0x00 Null
 *     0x01 False
 *     0x02 True
 *     0x03 Integer     zigzag varint
 *     0x04 Double      8 bytes, little endian
 *     0x05 String      varint byte length, UTF-8
 *     0x06 StringDef   varint byte length, UTF-8, and appended to the string table
 *     0x07 StringRef   varint index into the string table
 *     0x08 Array       Value* then 0xFF
 *     0x09 Object      (Key Value)* then a key of 0
 *     0x0A NumberText  varint byte length, the number as json would have spelled it
 *
 *   Key := varint: 0 ends the object, 1 is a new key (varint byte length, UTF-8) appended to the
 *          key table, and n >= 2 is the key table's entry n - 2.
 *
 * Numbers come out as the double the editor would have parsed from the json text, not as whatever
 * is cheapest to write: a float is sent as the double its shortest spelling parses to, since that is
 * what the text carried. Values a json writer would have spelled as strings (NaN, dates, guids) are
 * sent as those same strings. */
internal static class BinaryJson
{
    public const string ContentType = "application/x-reflection-binary";
    public const byte Version = 1;

    private const byte TagNull = 0x00;
    private const byte TagFalse = 0x01;
    private const byte TagTrue = 0x02;
    private const byte TagInteger = 0x03;
    private const byte TagDouble = 0x04;
    private const byte TagString = 0x05;
    private const byte TagStringDef = 0x06;
    private const byte TagStringRef = 0x07;
    private const byte TagArray = 0x08;
    private const byte TagObject = 0x09;
    private const byte TagNumberText = 0x0A;
    private const byte TagEnd = 0xFF;

    /* Long strings rarely repeat, and a table full of them only costs both ends a lookup */
    private const int InternedStringLimit = 256;
    private const int StringTableLimit = 1 << 20;

    /* Whether whoever asked can take this rather than json */
    public static bool Accepts(HttpRequest request)
    {
        double binaryQuality = 0;
        double jsonQuality = 0;
        foreach (var accept in request.GetTypedHeaders().Accept)
        {
            var quality = accept.Quality ?? 1;
            if (string.Equals(accept.MediaType.Value, ContentType, StringComparison.OrdinalIgnoreCase))
            {
                binaryQuality = Math.Max(binaryQuality, quality);
            }
            else if (string.Equals(accept.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                jsonQuality = Math.Max(jsonQuality, quality);
            }
        }

        return binaryQuality > 0 && binaryQuality >= jsonQuality;
    }

    /* A tree built by Newtonsoft, written as it would have been as text */
    public static byte[] Encode(JToken token)
    {
        var writer = new Writer();
        writer.WriteToken(token);

        return writer.ToArray();
    }

    /* Json text, rewritten. False where it is not json after all, and the caller sends it as it came. */
    public static bool TryTranscode(ReadOnlySpan<byte> json, out byte[] encoded)
    {
        encoded = [];

        try
        {
            var writer = new Writer();

            if (!writer.TryWriteJson(json)) return false;

            encoded = writer.ToArray();

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class Writer
    {
        private byte[] Buffer = new byte[4 * 1024];
        private int Length;

        private readonly Dictionary<string, int> Keys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> Strings = new(StringComparer.Ordinal);

        public Writer()
        {
            Buffer[0] = (byte) 'R';
            Buffer[1] = (byte) 'B';
            Buffer[2] = (byte) 'J';
            Buffer[3] = Version;
            Length = 4;
        }

        public byte[] ToArray() => Buffer.AsSpan(0, Length).ToArray();

        /* Bytes ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Reserve(int count)
        {
            if (Length + count <= Buffer.Length) return;

            var grown = new byte[Math.Max(Buffer.Length * 2, Length + count)];
            Buffer.AsSpan(0, Length).CopyTo(grown);
            Buffer = grown;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Byte(byte value)
        {
            Reserve(1);
            Buffer[Length++] = value;
        }

        private void VarUInt(ulong value)
        {
            Reserve(10);

            while (value >= 0x80)
            {
                Buffer[Length++] = (byte) (value | 0x80);
                value >>= 7;
            }

            Buffer[Length++] = (byte) value;
        }

        private void Utf8(string value)
        {
            var count = Encoding.UTF8.GetByteCount(value);

            VarUInt((ulong) count);
            Reserve(count);
            Length += Encoding.UTF8.GetBytes(value, Buffer.AsSpan(Length, count));
        }

        private void Utf8(ReadOnlySpan<byte> value)
        {
            VarUInt((ulong) value.Length);
            Reserve(value.Length);
            value.CopyTo(Buffer.AsSpan(Length));
            Length += value.Length;
        }

        /* Values ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
        private void Integer(long value)
        {
            Byte(TagInteger);
            VarUInt((ulong) ((value << 1) ^ (value >> 63)));
        }

        private void Double(double value)
        {
            /* Spelled out as text by every json writer, and so read back as a string */
            if (double.IsNaN(value))
            {
                String("NaN");

                return;
            }

            if (double.IsInfinity(value))
            {
                String(value > 0 ? "Infinity" : "-Infinity");

                return;
            }

            Byte(TagDouble);
            Reserve(8);
            BinaryPrimitives.WriteDoubleLittleEndian(Buffer.AsSpan(Length, 8), value);
            Length += 8;
        }

        /* The double a float's json spelling parses to, which is not the float widened: 0.1f went
         * over as "0.1" and came back as 0.1, not as 0.100000001490116 */
        private void Single(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                Double(value);

                return;
            }

            double widened = value;

            /* Whole numbers inside a float's exact range spell the same either way */
            if (Math.Abs(widened) < 16777216.0 && widened == Math.Floor(widened))
            {
                Double(widened);

                return;
            }

            Span<char> text = stackalloc char[32];
            value.TryFormat(text, out var written, "R", CultureInfo.InvariantCulture);
            Double(double.Parse(text[..written], NumberStyles.Float, CultureInfo.InvariantCulture));
        }

        private void NumberText(string text)
        {
            Byte(TagNumberText);
            Utf8(text);
        }

        private void String(string value)
        {
            if (value.Length > InternedStringLimit)
            {
                Byte(TagString);
                Utf8(value);

                return;
            }

            if (Strings.TryGetValue(value, out var index))
            {
                Byte(TagStringRef);
                VarUInt((ulong) index);

                return;
            }

            if (Strings.Count >= StringTableLimit)
            {
                Byte(TagString);
                Utf8(value);

                return;
            }

            Strings.Add(value, Strings.Count);
            Byte(TagStringDef);
            Utf8(value);
        }

        private void Key(string key)
        {
            ref var index = ref CollectionsMarshal.GetValueRefOrAddDefault(Keys, key, out var exists);
            if (exists)
            {
                VarUInt((ulong) index + 2);

                return;
            }

            index = Keys.Count - 1;
            VarUInt(1);
            Utf8(key);
        }

        private void EndObject() => VarUInt(0);

        /* Newtonsoft ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
        public void WriteToken(JToken token)
        {
            switch (token)
            {
                case JObject jObject:
                {
                    Byte(TagObject);

                    foreach (var property in jObject.Properties())
                    {
                        Key(property.Name);
                        WriteToken(property.Value);
                    }

                    EndObject();

                    return;
                }

                case JArray jArray:
                {
                    Byte(TagArray);

                    foreach (var item in jArray)
                    {
                        /* A comment is not an element, json text leaves it out of the array */
                        if (item.Type == JTokenType.Comment) continue;

                        WriteToken(item);
                    }

                    Byte(TagEnd);

                    return;
                }

                case JProperty property:
                    WriteToken(property.Value);

                    return;

                case JRaw raw:
                    if (raw.Value is string text && !string.IsNullOrWhiteSpace(text))
                    {
                        WriteToken(JToken.Parse(text));
                    }
                    else
                    {
                        Byte(TagNull);
                    }

                    return;

                case JValue value:
                    WriteValue(value);

                    return;

                default:
                    Byte(TagNull);

                    return;
            }
        }

        private void WriteValue(JValue value)
        {
            switch (value.Value)
            {
                case null:
                    Byte(TagNull);

                    return;

                case bool boolean:
                    Byte(boolean ? TagTrue : TagFalse);

                    return;

                case string text:
                    String(text);

                    return;

                case long number:
                    Integer(number);

                    return;

                case int number:
                    Integer(number);

                    return;

                case ulong number:
                    if (number <= long.MaxValue) Integer((long) number);
                    else NumberText(number.ToString(CultureInfo.InvariantCulture));

                    return;

                case double number:
                    Double(number);

                    return;

                case float number:
                    Single(number);

                    return;

                case decimal number:
                    NumberText(number.ToString(CultureInfo.InvariantCulture));

                    return;

                case BigInteger number:
                    NumberText(number.ToString(CultureInfo.InvariantCulture));

                    return;

                case byte or sbyte or short or ushort or uint:
                    Integer(Convert.ToInt64(value.Value, CultureInfo.InvariantCulture));

                    return;

                /* Everything below is a string in json text, spelled the way Newtonsoft spells it */
                case char character:
                    String(character.ToString());

                    return;

                case Guid guid:
                    String(guid.ToString("D", CultureInfo.InvariantCulture));

                    return;

                case DateTime date:
                    String(date.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture));

                    return;

                case DateTimeOffset date:
                    String(date.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));

                    return;

                case TimeSpan span:
                    String(span.ToString(null, CultureInfo.InvariantCulture));

                    return;

                case byte[] bytes:
                    String(Convert.ToBase64String(bytes));

                    return;

                case Uri uri:
                    String(uri.OriginalString);

                    return;

                default:
                    String(Convert.ToString(value.Value, CultureInfo.InvariantCulture) ?? string.Empty);

                    return;
            }
        }

        /* Json text ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
        public bool TryWriteJson(ReadOnlySpan<byte> json)
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 4096
            });

            var wroteValue = false;

            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        Byte(TagObject);

                        break;

                    case JsonTokenType.EndObject:
                        EndObject();

                        break;

                    case JsonTokenType.StartArray:
                        Byte(TagArray);

                        break;

                    case JsonTokenType.EndArray:
                        Byte(TagEnd);

                        break;

                    case JsonTokenType.PropertyName:
                        Key(reader.GetString()!);

                        break;

                    case JsonTokenType.String:
                        String(reader.GetString()!);

                        break;

                    case JsonTokenType.Number:
                        Number(ref reader);

                        break;

                    case JsonTokenType.True:
                        Byte(TagTrue);

                        break;

                    case JsonTokenType.False:
                        Byte(TagFalse);

                        break;

                    case JsonTokenType.Null:
                        Byte(TagNull);

                        break;
                }

                if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
                {
                    wroteValue = true;
                }
            }

            return wroteValue && reader.IsFinalBlock;
        }

        private void Number(ref Utf8JsonReader reader)
        {
            /* Read out of one span, so a value never straddles segments */
            var span = reader.ValueSpan;

            if (span.IndexOfAny((byte) '.', (byte) 'e', (byte) 'E') < 0)
            {
                /* -0 is a double that remembers its sign, which a long cannot */
                if (reader.TryGetInt64(out var integer) && !(integer == 0 && span.Length > 0 && span[0] == (byte) '-'))
                {
                    Integer(integer);

                    return;
                }
            }

            if (reader.TryGetDouble(out var number) && double.IsFinite(number))
            {
                Double(number);

                return;
            }

            /* Too large for either, so it goes over as written and is read the way text is */
            Byte(TagNumberText);
            Utf8(span);
        }
    }
}
