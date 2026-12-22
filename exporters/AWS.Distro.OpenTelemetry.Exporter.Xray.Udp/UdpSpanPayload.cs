// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using AWS.Distro.OpenTelemetry.AutoInstrumentation.Logging;
using Microsoft.Extensions.Logging;

namespace AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;

/// <summary>
/// Size-aware payload builder for exporting spans over UDP.
/// A UDP datagram cannot exceed 65,507 bytes. Spans are split into as many datagrams as needed, and a
/// single span that is still too large has its longest string attribute values truncated so it fits.
/// Truncated values and spans are marked so users can tell what was cut.
/// </summary>
internal static class UdpSpanPayload
{
    /// <summary>
    /// Maximum UDP payload over IPv4: 65,535 - 8 byte UDP header - 20 byte IP header.
    /// </summary>
    internal const int MaxUdpDatagramSize = 65_507;

    internal const string TruncatedAttributeKey = "aws.otel.udp.truncated";

    /// <summary>
    /// Each truncated value keeps at least this many bytes so it stays readable.
    /// </summary>
    internal const int MinKeptValueSize = 256;

    internal const int MaxTruncationRounds = 3;

    // OTLP field numbers, see opentelemetry/proto/trace/v1/trace.proto and common/v1/common.proto
    private const int RequestResourceSpans = 1;
    private const int ResourceSpansScopeSpans = 2;
    private const int ScopeSpansSpans = 2;
    private const int SpanAttributes = 9;
    private const int SpanEvents = 11;
    private const int SpanLinks = 13;
    private const int EventAttributes = 3;
    private const int LinkAttributes = 4;
    private const int KeyValueKey = 1;
    private const int KeyValueValue = 2;
    private const int AnyValueString = 1;
    private const int AnyValueBytes = 7;
    private const int AnyValueArray = 5;
    private const int AnyValueKvList = 6;
    private const int ArrayValueValues = 1;
    private const int KeyValueListValues = 1;

    private static readonly ILoggerFactory Factory = LoggerFactory.Create(builder => builder.AddProvider(new ConsoleLoggerProvider()));
    private static readonly ILogger DefaultLogger = Factory.CreateLogger(typeof(UdpSpanPayload).FullName!);
    private static readonly ProtoSchema RequestSchema = BuildRequestSchema();
    private static readonly int TruncatedAttributeKeySize = Encoding.UTF8.GetByteCount(TruncatedAttributeKey);

    /// <summary>
    /// Largest protobuf payload whose base64 encoding plus overhead fits in one datagram.
    /// </summary>
    internal static int MaxPayloadSize(int messageOverhead)
    {
        return (MaxUdpDatagramSize - messageOverhead) / 4 * 3;
    }

    /// <summary>
    /// Yields (span count, payload) pairs, each payload fitting within maxSize.
    /// The common case encodes the batch once and yields it unchanged. Oversized batches are split into chunks
    /// sized from the encoded length, so each span is re-encoded about once rather than once per halving level;
    /// a chunk that is still too large is split again. A single oversized span is truncated, by default by
    /// <see cref="TruncateSpanPayload"/> on its encoded OTLP request. Payload is null if a span cannot be made to fit.
    /// encoded, if given, is the already encoded spans, so they are not encoded again.
    /// </summary>
    internal static IEnumerable<(int SpanCount, ArraySegment<byte>? Payload)> BuildPayloads<T>(
        IReadOnlyList<T> spans,
        Func<IReadOnlyList<T>, EncodedSpans> encode,
        int maxSize,
        Func<ArraySegment<byte>, int, byte[]?>? truncate = null,
        EncodedSpans? encoded = null)
    {
        if (spans.Count == 0)
        {
            yield break;
        }

        EncodedSpans data = encoded ?? encode(spans);
        if (data.Buffer != null && data.Length <= maxSize)
        {
            yield return (spans.Count, new ArraySegment<byte>(data.Buffer, 0, data.Length));
            yield break;
        }

        if (spans.Count == 1)
        {
            if (data.Buffer == null)
            {
                DefaultLogger.LogWarning("Dropping 1 span(s): more than {Size} bytes encoded exceeds the UDP limit", data.Length);
                yield return (1, null);
                yield break;
            }

            var segment = new ArraySegment<byte>(data.Buffer, 0, data.Length);
            byte[]? truncated = truncate != null ? truncate(segment, maxSize) : TruncateSpanPayload(segment, maxSize);
            yield return (1, truncated == null ? (ArraySegment<byte>?)null : new ArraySegment<byte>(truncated));
            yield break;
        }

        // Target 90% of the limit so chunks of unevenly sized spans usually fit on the first try
        long chunkCount = Math.Min(spans.Count, Math.Max(2, CeilingDivide((long)data.Length * 10, (long)maxSize * 9)));
        int chunkSize = (int)CeilingDivide(spans.Count, chunkCount);
        for (int start = 0; start < spans.Count; start += chunkSize)
        {
            var chunk = new T[Math.Min(chunkSize, spans.Count - start)];
            for (int i = 0; i < chunk.Length; i++)
            {
                chunk[i] = spans[start + i];
            }

            foreach (var payload in BuildPayloads(chunk, encode, maxSize, truncate))
            {
                yield return payload;
            }
        }
    }

    /// <summary>
    /// Shrinks an encoded ExportTraceServiceRequest to maxSize, see <see cref="TruncateToFit"/>.
    /// Only span, event and link attributes are truncated; resource and scope attributes are left as is.
    /// The input bytes are not modified.
    /// </summary>
    internal static byte[]? TruncateSpanPayload(ArraySegment<byte> data, int maxSize, ILogger? logger = null)
    {
        logger ??= DefaultLogger;
        List<ProtoMessage> spans;
        ProtoMessage request;
        try
        {
            request = ProtoMessage.Parse(data.Array!, data.Offset, data.Count, RequestSchema);
            spans = GetSpans(request);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            logger.LogWarning("Dropping span(s): the encoded OTLP request could not be parsed for truncation: {Message}", ex.Message);
            return null;
        }

        return TruncateToFit(
            () => StringValues(spans),
            request.ToByteArray,
            pathsBySpan => SetTruncatedMarkers(spans, pathsBySpan),
            maxSize,
            spans.Count,
            logger);
    }

    /// <summary>
    /// Cuts the longest string values down to a common size until serialize() fits in maxSize.
    /// collect returns (span index, attribute path, field) for every truncatable value. Each truncated value ends
    /// with a suffix giving its original and kept size, and setMarkers is given the truncated paths of each span
    /// so it can record them under <see cref="TruncatedAttributeKey"/>.
    /// Returns the serialized payload, or null if it still does not fit.
    /// </summary>
    internal static byte[]? TruncateToFit(
        Func<List<(int SpanIndex, string Path, ProtoField Value)>> collect,
        Func<byte[]> serialize,
        Action<Dictionary<int, List<string>>> setMarkers,
        int maxSize,
        int spanCount,
        ILogger logger)
    {
        // (span index, attribute path) -> original value, in truncation order
        var originals = new Dictionary<(int SpanIndex, string Path), ArraySegment<byte>>();
        var order = new List<(int SpanIndex, string Path)>();

        byte[] serialized;
        for (int round = 0; round < MaxTruncationRounds; round++)
        {
            serialized = serialize();
            long need = (long)serialized.Length - maxSize;
            if (need <= 0)
            {
                LogTruncated(logger, order);
                return serialized;
            }

            if (originals.Count == 0)
            {
                // The first truncation adds the marker attribute key
                need += TruncatedAttributeKeySize + 8;
            }

            var candidates = collect();
            var costs = new List<(long Size, long Overhead)>(candidates.Count);
            foreach (var candidate in candidates)
            {
                costs.Add(TruncationCost(candidate.SpanIndex, candidate.Path, candidate.Value, originals));
            }

            int keep = UniformKeepSize(costs, need);
            foreach (var candidate in candidates)
            {
                TruncateValue(candidate.SpanIndex, candidate.Path, candidate.Value, keep, originals, order);
            }

            var pathsBySpan = new Dictionary<int, List<string>>();
            foreach (var (spanIndex, path) in order)
            {
                if (!pathsBySpan.TryGetValue(spanIndex, out List<string>? paths))
                {
                    paths = new List<string>();
                    pathsBySpan[spanIndex] = paths;
                }

                paths.Add(path);
            }

            setMarkers(pathsBySpan);
        }

        serialized = serialize();
        if (serialized.Length <= maxSize)
        {
            LogTruncated(logger, order);
            return serialized;
        }

        logger.LogWarning("Dropping {SpanCount} span(s): {Size} bytes after truncation exceeds the UDP limit", spanCount, serialized.Length);
        return null;
    }

    /// <summary>
    /// Largest size that saves at least need bytes when every longer value is cut down to it.
    /// Cutting all oversized values to one common size keeps as much of each value as possible, instead of
    /// emptying the longest value while leaving the next longest untouched.
    /// </summary>
    internal static int UniformKeepSize(List<(long Size, long Overhead)> costs, long need)
    {
        long Saved(long keep)
        {
            long total = 0;
            foreach (var (size, overhead) in costs)
            {
                if (size > keep + overhead)
                {
                    total += size - keep - overhead;
                }
            }

            return total;
        }

        long low = MinKeptValueSize;
        long high = low;
        foreach (var (size, _) in costs)
        {
            high = Math.Max(high, size);
        }

        if (Saved(low) < need)
        {
            return (int)low;
        }

        while (low < high)
        {
            long mid = (low + high + 1) / 2;
            if (Saved(mid) >= need)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return (int)low;
    }

    /// <summary>
    /// Returns the length of the longest prefix of value that is at most maxBytes long and does not end
    /// inside a multi-byte UTF-8 sequence, so a character (including a surrogate pair, which UTF-8 encodes
    /// as one 4-byte sequence) is never cut in half.
    /// </summary>
    internal static int Utf8TruncateLength(ArraySegment<byte> value, int maxBytes)
    {
        if (value.Count <= maxBytes)
        {
            return value.Count;
        }

        int cut = Math.Max(0, maxBytes);
        while (cut > 0 && (value.Array![value.Offset + cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return cut;
    }

    internal static string TruncationSuffix(long originalSize, long keptSize)
    {
        return $"...[truncated: {originalSize} -> {keptSize} bytes]";
    }

    private static void LogTruncated(ILogger logger, List<(int SpanIndex, string Path)> order)
    {
        if (order.Count == 0)
        {
            // Re-encoding alone made it fit: the upstream serializer pads length prefixes, this encodes them compactly
            return;
        }

        logger.LogWarning(
            "Truncated {Paths} to fit the {Limit} byte UDP limit",
            string.Join(", ", order.Select(entry => entry.Path)),
            MaxUdpDatagramSize);
    }

    /// <summary>
    /// Returns (current size, fixed overhead of truncating) for a value.
    /// </summary>
    private static (long Size, long Overhead) TruncationCost(int spanIndex, string path, ProtoField value, Dictionary<(int SpanIndex, string Path), ArraySegment<byte>> originals)
    {
        long originalSize = originals.TryGetValue((spanIndex, path), out ArraySegment<byte> original) ? original.Count : value.GetValueLength();

        // Kept size is unknown until the value is cut, so reserve room for the longest possible suffix
        long overhead = TruncationSuffix(originalSize, originalSize).Length;
        if (!originals.ContainsKey((spanIndex, path)))
        {
            // A newly truncated path also grows the marker attribute listing it
            overhead += Encoding.UTF8.GetByteCount(path) + 8;
        }

        return (value.GetValueLength(), overhead);
    }

    /// <summary>
    /// Cuts a value down to keep bytes plus the truncation suffix, if it is longer than that.
    /// </summary>
    private static void TruncateValue(
        int spanIndex,
        string path,
        ProtoField value,
        int keep,
        Dictionary<(int SpanIndex, string Path), ArraySegment<byte>> originals,
        List<(int SpanIndex, string Path)> order)
    {
        // The original value is read from the encoded input, which is never modified, so it is not copied
        bool known = originals.TryGetValue((spanIndex, path), out ArraySegment<byte> original);
        if (!known)
        {
            original = value.OriginalValue;
        }

        int originalSize = original.Count;
        if (value.GetValueLength() <= keep + TruncationSuffix(originalSize, originalSize).Length)
        {
            return;
        }

        int keptSize = Utf8TruncateLength(original, keep);
        byte[] suffix = Encoding.UTF8.GetBytes(TruncationSuffix(originalSize, keptSize));
        var truncated = new byte[keptSize + suffix.Length];
        Buffer.BlockCopy(original.Array!, original.Offset, truncated, 0, keptSize);
        Buffer.BlockCopy(suffix, 0, truncated, keptSize, suffix.Length);
        value.SetValue(truncated);
        if (!known)
        {
            originals[(spanIndex, path)] = original;
            order.Add((spanIndex, path));
        }
    }

    private static void SetTruncatedMarkers(List<ProtoMessage> spans, Dictionary<int, List<string>> pathsBySpan)
    {
        foreach (var entry in pathsBySpan)
        {
            List<ProtoField> attributes = spans[entry.Key].Fields;
            for (int i = 0; i < attributes.Count; i++)
            {
                if (attributes[i].Number == SpanAttributes && attributes[i].Message != null && GetKey(attributes[i].Message!) == TruncatedAttributeKey)
                {
                    attributes.RemoveAt(i);
                    break;
                }
            }

            var array = new ProtoMessage();
            foreach (string path in entry.Value)
            {
                var item = new ProtoMessage();
                item.AddBytes(AnyValueString, Encoding.UTF8.GetBytes(path));
                array.AddMessage(ArrayValueValues, item);
            }

            var anyValue = new ProtoMessage();
            anyValue.AddMessage(AnyValueArray, array);
            var keyValue = new ProtoMessage();
            keyValue.AddBytes(KeyValueKey, Encoding.UTF8.GetBytes(TruncatedAttributeKey));
            keyValue.AddMessage(KeyValueValue, anyValue);
            spans[entry.Key].AddMessage(SpanAttributes, keyValue);
        }
    }

    private static List<ProtoMessage> GetSpans(ProtoMessage request)
    {
        var spans = new List<ProtoMessage>();
        foreach (ProtoMessage resourceSpans in Children(request, RequestResourceSpans))
        {
            foreach (ProtoMessage scopeSpans in Children(resourceSpans, ResourceSpansScopeSpans))
            {
                spans.AddRange(Children(scopeSpans, ScopeSpansSpans));
            }
        }

        return spans;
    }

    /// <summary>
    /// Returns (span index, attribute path, field) for every string value in span, event and link attributes.
    /// </summary>
    private static List<(int SpanIndex, string Path, ProtoField Value)> StringValues(List<ProtoMessage> spans)
    {
        var values = new List<(int SpanIndex, string Path, ProtoField Value)>();
        for (int spanIndex = 0; spanIndex < spans.Count; spanIndex++)
        {
            ProtoMessage span = spans[spanIndex];
            CollectStringValues(spanIndex, string.Empty, Children(span, SpanAttributes), values);
            int eventIndex = 0;
            foreach (ProtoMessage spanEvent in Children(span, SpanEvents))
            {
                CollectStringValues(spanIndex, $"events[{eventIndex++}].", Children(spanEvent, EventAttributes), values);
            }

            int linkIndex = 0;
            foreach (ProtoMessage link in Children(span, SpanLinks))
            {
                CollectStringValues(spanIndex, $"links[{linkIndex++}].", Children(link, LinkAttributes), values);
            }
        }

        return values;
    }

    private static void CollectStringValues(int spanIndex, string prefix, IEnumerable<ProtoMessage> keyValues, List<(int SpanIndex, string Path, ProtoField Value)> values)
    {
        foreach (ProtoMessage keyValue in keyValues)
        {
            string key = GetKey(keyValue);
            if (key == TruncatedAttributeKey)
            {
                continue;
            }

            foreach (ProtoMessage anyValue in Children(keyValue, KeyValueValue))
            {
                CollectAnyValue(spanIndex, prefix + key, anyValue, values);
            }
        }
    }

    private static void CollectAnyValue(int spanIndex, string path, ProtoMessage anyValue, List<(int SpanIndex, string Path, ProtoField Value)> values)
    {
        // value is a oneof, so the last field set wins
        ProtoField? field = anyValue.Fields.LastOrDefault(candidate => candidate.Number >= AnyValueString && candidate.Number <= AnyValueBytes);
        if (field == null)
        {
            return;
        }

        if (field.Number == AnyValueString)
        {
            values.Add((spanIndex, path, field));
        }
        else if (field.Number == AnyValueArray && field.Message != null)
        {
            int itemIndex = 0;
            foreach (ProtoMessage item in Children(field.Message, ArrayValueValues))
            {
                CollectAnyValue(spanIndex, $"{path}[{itemIndex++}]", item, values);
            }
        }
        else if (field.Number == AnyValueKvList && field.Message != null)
        {
            CollectStringValues(spanIndex, path + ".", Children(field.Message, KeyValueListValues), values);
        }
    }

    private static string GetKey(ProtoMessage keyValue)
    {
        ProtoField? key = keyValue.Fields.LastOrDefault(field => field.Number == KeyValueKey);
        return key == null ? string.Empty : Encoding.UTF8.GetString(key.GetValue());
    }

    private static IEnumerable<ProtoMessage> Children(ProtoMessage message, int number)
    {
        foreach (ProtoField field in message.Fields)
        {
            if (field.Number == number && field.Message != null)
            {
                yield return field.Message;
            }
        }
    }

    private static long CeilingDivide(long dividend, long divisor)
    {
        return (dividend + divisor - 1) / divisor;
    }

    private static ProtoSchema BuildRequestSchema()
    {
        var anyValue = new ProtoSchema();
        var keyValue = new ProtoSchema();
        var arrayValue = new ProtoSchema();
        var keyValueList = new ProtoSchema();
        keyValue.Children[KeyValueValue] = anyValue;
        arrayValue.Children[ArrayValueValues] = anyValue;
        keyValueList.Children[KeyValueListValues] = keyValue;
        anyValue.Children[AnyValueArray] = arrayValue;
        anyValue.Children[AnyValueKvList] = keyValueList;

        var spanEvent = new ProtoSchema();
        spanEvent.Children[EventAttributes] = keyValue;
        var link = new ProtoSchema();
        link.Children[LinkAttributes] = keyValue;
        var span = new ProtoSchema();
        span.Children[SpanAttributes] = keyValue;
        span.Children[SpanEvents] = spanEvent;
        span.Children[SpanLinks] = link;

        var scopeSpans = new ProtoSchema();
        scopeSpans.Children[ScopeSpansSpans] = span;
        var resourceSpans = new ProtoSchema();
        resourceSpans.Children[ResourceSpansScopeSpans] = scopeSpans;
        var request = new ProtoSchema();
        request.Children[RequestResourceSpans] = resourceSpans;
        return request;
    }
}

/// <summary>
/// The result of encoding spans. Buffer is null when the spans did not fit in the largest encoding buffer,
/// in which case Length is a lower bound of their encoded size.
/// </summary>
internal readonly struct EncodedSpans
{
    internal EncodedSpans(byte[]? buffer, int length)
    {
        this.Buffer = buffer;
        this.Length = length;
    }

    internal byte[]? Buffer { get; }

    internal int Length { get; }
}
