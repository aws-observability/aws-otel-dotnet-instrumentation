// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;

/// <summary>
/// A minimal protobuf wire-format tree. Fields named by a <see cref="ProtoSchema"/> are parsed into nested
/// messages; every other field is kept as its original bytes. This lets a few string values of an encoded
/// message be replaced and the message re-encoded without a full protobuf object model.
/// </summary>
internal sealed class ProtoMessage
{
    private const int WireTypeVarint = 0;
    private const int WireTypeFixed64 = 1;
    private const int WireTypeLengthDelimited = 2;
    private const int WireTypeFixed32 = 5;

    private int size;

    internal ProtoMessage()
    {
        this.Fields = new List<ProtoField>();
    }

    internal List<ProtoField> Fields { get; }

    internal static ProtoMessage Parse(byte[] buffer, int offset, int length, ProtoSchema schema)
    {
        var message = new ProtoMessage();
        int position = offset;
        int end = offset + length;
        while (position < end)
        {
            int fieldStart = position;
            ulong tag = ReadVarint(buffer, ref position, end);
            int number = checked((int)(tag >> 3));
            int wireType = (int)(tag & 7);
            switch (wireType)
            {
                case WireTypeVarint:
                    ReadVarint(buffer, ref position, end);
                    break;
                case WireTypeFixed64:
                    position += 8;
                    break;
                case WireTypeFixed32:
                    position += 4;
                    break;
                case WireTypeLengthDelimited:
                    int valueLength = checked((int)ReadVarint(buffer, ref position, end));
                    if (valueLength < 0 || valueLength > end - position)
                    {
                        throw new FormatException("Truncated protobuf length-delimited field");
                    }

                    var field = new ProtoField(number, new ArraySegment<byte>(buffer, fieldStart, position + valueLength - fieldStart), new ArraySegment<byte>(buffer, position, valueLength));
                    if (schema.Children.TryGetValue(number, out ProtoSchema? childSchema))
                    {
                        field.Message = Parse(buffer, position, valueLength, childSchema);
                    }

                    message.Fields.Add(field);
                    position += valueLength;
                    continue;
                default:
                    throw new FormatException($"Unsupported protobuf wire type {wireType}");
            }

            if (position > end)
            {
                throw new FormatException("Truncated protobuf field");
            }

            message.Fields.Add(new ProtoField(number, new ArraySegment<byte>(buffer, fieldStart, position - fieldStart), default));
        }

        return message;
    }

    internal byte[] ToByteArray()
    {
        var buffer = new byte[this.ComputeSize()];
        int position = 0;
        this.WriteTo(buffer, ref position);
        return buffer;
    }

    /// <summary>
    /// Adds a length-delimited field holding raw bytes, such as a UTF-8 string.
    /// </summary>
    internal ProtoField AddBytes(int number, byte[] value)
    {
        var field = new ProtoField(number, default, default);
        field.SetValue(value);
        this.Fields.Add(field);
        return field;
    }

    /// <summary>
    /// Adds a nested message field.
    /// </summary>
    internal ProtoField AddMessage(int number, ProtoMessage value)
    {
        var field = new ProtoField(number, default, default) { Message = value };
        this.Fields.Add(field);
        return field;
    }

    private static ulong ReadVarint(byte[] buffer, ref int position, int end)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (position >= end)
            {
                throw new FormatException("Truncated protobuf varint");
            }

            byte current = buffer[position++];
            result |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return result;
            }
        }

        throw new FormatException("Malformed protobuf varint");
    }

    private static int VarintSize(ulong value)
    {
        int count = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            count++;
        }

        return count;
    }

    private static void WriteVarint(byte[] buffer, ref int position, ulong value)
    {
        while (value >= 0x80)
        {
            buffer[position++] = (byte)(value | 0x80);
            value >>= 7;
        }

        buffer[position++] = (byte)value;
    }

    private static int LengthDelimitedSize(int number, int valueLength)
    {
        return VarintSize(((ulong)number << 3) | WireTypeLengthDelimited) + VarintSize((ulong)valueLength) + valueLength;
    }

    private static void WriteLengthDelimitedHeader(byte[] buffer, ref int position, int number, int valueLength)
    {
        WriteVarint(buffer, ref position, ((ulong)number << 3) | WireTypeLengthDelimited);
        WriteVarint(buffer, ref position, (ulong)valueLength);
    }

    // Computes and caches the encoded size of this message and every parsed descendant, for WriteTo.
    private int ComputeSize()
    {
        int total = 0;
        foreach (ProtoField field in this.Fields)
        {
            if (field.Message != null)
            {
                total += LengthDelimitedSize(field.Number, field.Message.ComputeSize());
            }
            else if (field.Replacement != null)
            {
                total += LengthDelimitedSize(field.Number, field.Replacement.Length);
            }
            else
            {
                total += field.Raw.Count;
            }
        }

        this.size = total;
        return total;
    }

    private void WriteTo(byte[] buffer, ref int position)
    {
        foreach (ProtoField field in this.Fields)
        {
            if (field.Message != null)
            {
                WriteLengthDelimitedHeader(buffer, ref position, field.Number, field.Message.size);
                field.Message.WriteTo(buffer, ref position);
            }
            else if (field.Replacement != null)
            {
                WriteLengthDelimitedHeader(buffer, ref position, field.Number, field.Replacement.Length);
                Buffer.BlockCopy(field.Replacement, 0, buffer, position, field.Replacement.Length);
                position += field.Replacement.Length;
            }
            else
            {
                Buffer.BlockCopy(field.Raw.Array!, field.Raw.Offset, buffer, position, field.Raw.Count);
                position += field.Raw.Count;
            }
        }
    }
}

/// <summary>
/// A field of a <see cref="ProtoMessage"/>.
/// </summary>
internal sealed class ProtoField
{
    private readonly ArraySegment<byte> value;

    internal ProtoField(int number, ArraySegment<byte> raw, ArraySegment<byte> value)
    {
        this.Number = number;
        this.Raw = raw;
        this.value = value;
    }

    internal int Number { get; }

    /// <summary>
    /// Gets the original encoding of the field, including its tag.
    /// </summary>
    internal ArraySegment<byte> Raw { get; }

    /// <summary>
    /// Gets or sets the parsed nested message, if the schema names this field as one.
    /// </summary>
    internal ProtoMessage? Message { get; set; }

    internal byte[]? Replacement { get; private set; }

    /// <summary>
    /// Gets the payload the field was parsed with, before any <see cref="SetValue"/>.
    /// </summary>
    internal ArraySegment<byte> OriginalValue => this.value;

    /// <summary>
    /// Returns the current payload of a length-delimited field.
    /// </summary>
    internal byte[] GetValue()
    {
        if (this.Replacement != null)
        {
            return this.Replacement;
        }

        var copy = new byte[this.value.Count];
        Buffer.BlockCopy(this.value.Array!, this.value.Offset, copy, 0, this.value.Count);
        return copy;
    }

    /// <summary>
    /// Returns the current payload size of a length-delimited field without copying it.
    /// </summary>
    internal int GetValueLength()
    {
        return this.Replacement?.Length ?? this.value.Count;
    }

    internal void SetValue(byte[] newValue)
    {
        this.Replacement = newValue;
    }
}

/// <summary>
/// Names the length-delimited fields of a message that <see cref="ProtoMessage.Parse"/> parses as nested messages.
/// </summary>
internal sealed class ProtoSchema
{
    internal Dictionary<int, ProtoSchema> Children { get; } = new Dictionary<int, ProtoSchema>();
}
