// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using ProtoSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests.Exporter.Xray.Udp;

[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public sealed class UdpSpanPayloadTest : IDisposable
{
    private const string SampledPrefix = "T1S";

    private static readonly int MaxSize = XrayUdpExporter.MaxPayloadSizeFor(SampledPrefix);
    private static readonly Regex SuffixPattern = new Regex(@"\.\.\.\[truncated: (\d+) -> (\d+) bytes\]$", RegexOptions.Compiled);

    private readonly ActivitySource source = new ActivitySource($"Xray.Udp.Payload.Tests.{Guid.NewGuid()}");
    private readonly ActivityListener listener;

    public UdpSpanPayloadTest()
    {
        this.listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, this.source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(this.listener);
    }

    public void Dispose()
    {
        this.listener.Dispose();
        this.source.Dispose();
    }

    [Fact]
    public void LargestPayloadFitsInDatagram()
    {
        Assert.Equal(49_104, MaxSize);
        Assert.True(DatagramSize(new byte[MaxSize]) <= UdpSpanPayload.MaxUdpDatagramSize);
        Assert.True(DatagramSize(new byte[MaxSize + 1]) > UdpSpanPayload.MaxUdpDatagramSize);
    }

    [Fact]
    public void SmallBatchIsEncodedOnce()
    {
        var spans = this.MakeSpans(Enumerable.Repeat(100, 10));
        int encodeCalls = 0;

        var payloads = UdpSpanPayload.BuildPayloads(
            spans,
            batch =>
            {
                encodeCalls++;
                return Encode(batch);
            },
            MaxSize).ToList();

        var payload = Assert.Single(payloads);
        Assert.Equal(10, payload.SpanCount);
        Assert.Equal(ToArray(Encode(spans)), ToArray(payload.Payload!.Value));
        Assert.Equal(1, encodeCalls);
    }

    [Fact]
    public void EmptyBatchYieldsNoPayload()
    {
        int encodeCalls = 0;
        var payloads = UdpSpanPayload.BuildPayloads(
            new List<Activity>(),
            batch =>
            {
                encodeCalls++;
                return Encode(batch);
            },
            MaxSize).ToList();

        Assert.Empty(payloads);
        Assert.Equal(0, encodeCalls);
    }

    [Fact]
    public void OversizedBatchIsSplitWithoutLosingSpans()
    {
        // Matches the reported case: 10 SQL spans of 6,000 characters encode to ~60KB
        var spans = this.MakeSpans(Enumerable.Repeat(6_000, 10));
        Assert.True(DatagramSize(ToArray(Encode(spans))) > UdpSpanPayload.MaxUdpDatagramSize);

        var payloads = UdpSpanPayload.BuildPayloads(spans, Encode, MaxSize).ToList();

        Assert.True(payloads.Count > 1);
        Assert.Equal(10, payloads.Sum(payload => payload.SpanCount));
        var exported = payloads.SelectMany(payload => DecodeSpans(payload.Payload!.Value)).ToList();
        Assert.Equal(10, exported.Count);
        Assert.All(payloads, payload => Assert.True(DatagramSize(ToArray(payload.Payload!.Value)) <= UdpSpanPayload.MaxUdpDatagramSize));
        Assert.All(exported, span =>
        {
            Assert.Equal(6_000, Attributes(span)["db.statement"].StringValue.Length);
            Assert.DoesNotContain(UdpSpanPayload.TruncatedAttributeKey, Attributes(span).Keys);
        });
    }

    [Fact]
    public void OnlyOversizedSpanIsTruncated()
    {
        var spans = this.MakeSpans(new[] { 100, 100_000, 100 });

        var payloads = UdpSpanPayload.BuildPayloads(spans, Encode, MaxSize).ToList();

        var exported = payloads.SelectMany(payload => DecodeSpans(payload.Payload!.Value)).ToList();
        Assert.Equal(3, exported.Count);
        var truncated = exported.Where(span => Attributes(span).ContainsKey(UdpSpanPayload.TruncatedAttributeKey)).Select(span => span.Name);
        Assert.Equal(new[] { "INSERT 1" }, truncated);
        Assert.All(payloads, payload => Assert.True(DatagramSize(ToArray(payload.Payload!.Value)) <= UdpSpanPayload.MaxUdpDatagramSize));
    }

    [Fact]
    public void SpanExactlyAtLimitIsSentUnchangedAndOneByteMoreIsTruncated()
    {
        // Find a statement size whose single span encodes to exactly the payload limit
        int statementSize = MaxSize - 200;
        int encodedSize;
        while ((encodedSize = Encode(this.MakeSpans(new[] { statementSize })).Length) < MaxSize)
        {
            statementSize += MaxSize - encodedSize;
        }

        Assert.Equal(MaxSize, encodedSize);

        var atLimit = Assert.Single(UdpSpanPayload.BuildPayloads(this.MakeSpans(new[] { statementSize }), Encode, MaxSize));
        Assert.Equal(MaxSize, atLimit.Payload!.Value.Count);
        Assert.Equal(UdpSpanPayload.MaxUdpDatagramSize - 2, DatagramSize(ToArray(atLimit.Payload!.Value)));
        Assert.DoesNotContain(UdpSpanPayload.TruncatedAttributeKey, Attributes(DecodeSpans(atLimit.Payload!.Value).Single()).Keys);

        // One byte over: the upstream serializer pads length prefixes, so re-encoding them compactly is enough
        var overByOne = Encode(this.MakeSpans(new[] { statementSize + 1 }));
        Assert.Equal(MaxSize + 1, overByOne.Length);
        var logger = new RecordingLogger();
        byte[]? compacted = UdpSpanPayload.TruncateSpanPayload(overByOne.ToSegment(), MaxSize, logger);
        Assert.NotNull(compacted);
        Assert.True(compacted.Length <= MaxSize);
        var compactedAttributes = Attributes(DecodeSpans(compacted).Single());
        Assert.Equal(statementSize + 1, compactedAttributes["db.statement"].StringValue.Length);
        Assert.DoesNotContain(UdpSpanPayload.TruncatedAttributeKey, compactedAttributes.Keys);
        Assert.Empty(logger.Messages);

        var overLimit = Assert.Single(UdpSpanPayload.BuildPayloads(this.MakeSpans(new[] { statementSize + 100 }), Encode, MaxSize));
        Assert.True(overLimit.Payload!.Value.Count <= MaxSize);
        var overLimitAttributes = Attributes(DecodeSpans(overLimit.Payload!.Value).Single());
        Assert.Equal(new[] { "db.statement" }, MarkerPaths(overLimitAttributes));
        AssertSuffix(overLimitAttributes["db.statement"].StringValue, statementSize + 100);
    }

    [Fact]
    public void EncodedSizeEstimateCoversActualSize()
    {
        // An oversized batch is re-encoded once at the estimated size, so the estimate must not fall short
        var linked = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        using var withEverything = this.source.StartActivity(
            new string('n', 1_000),
            ActivityKind.Client,
            default(ActivityContext),
            links: new[] { new ActivityLink(linked, new ActivityTagsCollection { ["link.note"] = new string('l', 20_000) }) })!;
        withEverything.SetTag("unicode", string.Concat(Enumerable.Repeat("\U0001F600\u4E2D", 20_000)));
        withEverything.SetTag("strings", Enumerable.Repeat("s", 2_000).ToArray());
        withEverything.SetTag("ints", Enumerable.Range(0, 2_000).ToArray());
        withEverything.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection { ["exception.stacktrace"] = new string('s', 50_000) }));
        withEverything.Stop();
        var cases = new[]
        {
            this.MakeSpans(new[] { 200_000 }),
            this.MakeSpans(Enumerable.Repeat(6_000, 200)),
            this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["items"] = Enumerable.Repeat(new string('v', 200), 500).ToArray() }),
            this.MakeSpans(Enumerable.Repeat(0, 100), Enumerable.Range(0, 100).ToDictionary(i => $"key.{i}", i => (object?)i)),
            new[] { withEverything },
        };
        var resource = ResourceBuilder.CreateEmpty().AddService("svc").AddAttributes(new Dictionary<string, object> { ["big"] = new string('r', 10_000) }).Build();

        foreach (var spans in cases)
        {
            int actual = XrayUdpExporter.EncodeSpans(resource, spans).Length;
            long estimate = XrayUdpExporter.EstimateEncodedSize(resource, spans, spans.Length);
            Assert.True(estimate >= actual, $"estimate {estimate} < actual {actual}");
            Assert.True(estimate < (actual * 3L) + 100_000, $"estimate {estimate} far above actual {actual}");
        }
    }

    [Fact]
    public void TruncatesLongestValueAndKeepsOthers()
    {
        var spans = this.MakeSpans(new[] { 100_000 }, new Dictionary<string, object?> { ["short"] = "keep me", ["medium"] = new string('m', 1_000), ["count"] = 3 });
        var logger = new RecordingLogger();

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize, logger);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var attributes = Attributes(DecodeSpans(data).Single());
        Assert.Equal(new[] { "db.statement" }, MarkerPaths(attributes));
        int keptSize = AssertSuffix(attributes["db.statement"].StringValue, 100_000);
        Assert.True(keptSize > MaxSize - 2_000);
        Assert.Equal("keep me", attributes["short"].StringValue);
        Assert.Equal(new string('m', 1_000), attributes["medium"].StringValue);
        Assert.Equal(3, attributes["count"].IntValue);
        Assert.Contains(logger.Messages, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Truncated db.statement"));
    }

    [Fact]
    public void TruncatesEventAttributes()
    {
        using var activity = this.source.StartActivity("failing")!;
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection { ["exception.stacktrace"] = new string('s', 100_000) }));
        activity.Stop();

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(new[] { activity }).ToSegment(), MaxSize);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var span = DecodeSpans(data).Single();
        Assert.Equal(new[] { "events[0].exception.stacktrace" }, MarkerPaths(Attributes(span)));
        AssertSuffix(span.Events[0].Attributes.Single(kv => kv.Key == "exception.stacktrace").Value.StringValue, 100_000);
    }

    [Fact]
    public void TruncatesLinkAttributes()
    {
        var linked = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        var link = new ActivityLink(linked, new ActivityTagsCollection { ["link.note"] = new string('l', 100_000) });
        using var activity = this.source.StartActivity("linked", ActivityKind.Internal, default(ActivityContext), links: new[] { link })!;
        activity.Stop();

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(new[] { activity }).ToSegment(), MaxSize);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var span = DecodeSpans(data).Single();
        Assert.Equal(new[] { "links[0].link.note" }, MarkerPaths(Attributes(span)));
        AssertSuffix(span.Links[0].Attributes.Single(kv => kv.Key == "link.note").Value.StringValue, 100_000);
    }

    [Fact]
    public void TruncatesStringArrays()
    {
        var spans = this.MakeSpans(new[] { 10 }, new Dictionary<string, object?> { ["queries"] = new[] { new string('q', 50_000), new string('r', 50_000) } });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var attributes = Attributes(DecodeSpans(data).Single());
        Assert.Equal(new[] { "queries[0]", "queries[1]" }, MarkerPaths(attributes).OrderBy(path => path, StringComparer.Ordinal));
        Assert.All(attributes["queries"].ArrayValue.Values, item => AssertSuffix(item.StringValue, 50_000));
    }

    [Fact]
    public void MarksEveryTruncatedValue()
    {
        var spans = this.MakeSpans(new[] { 60_000 }, new Dictionary<string, object?> { ["http.url"] = new string('u', 60_000), ["short"] = "keep me" });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var attributes = Attributes(DecodeSpans(data).Single());
        Assert.Equal(new[] { "db.statement", "http.url" }, MarkerPaths(attributes).OrderBy(path => path, StringComparer.Ordinal));
        AssertSuffix(attributes["db.statement"].StringValue, 60_000);
        AssertSuffix(attributes["http.url"].StringValue, 60_000);
        Assert.Equal("keep me", attributes["short"].StringValue);
    }

    [Fact]
    public void CutsOversizedValuesToACommonSize()
    {
        var spans = this.MakeSpans(new[] { 60_000 }, new Dictionary<string, object?> { ["http.url"] = new string('u', 40_000), ["stack"] = new string('s', 50_000), ["small"] = new string('x', 5_000) });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        Assert.True(DatagramSize(data) <= UdpSpanPayload.MaxUdpDatagramSize);
        var attributes = Attributes(DecodeSpans(data).Single());
        Assert.Equal(new[] { "db.statement", "http.url", "stack" }, MarkerPaths(attributes).OrderBy(path => path, StringComparer.Ordinal));
        var keptSizes = new[]
        {
            AssertSuffix(attributes["db.statement"].StringValue, 60_000),
            AssertSuffix(attributes["http.url"].StringValue, 40_000),
            AssertSuffix(attributes["stack"].StringValue, 50_000),
        };
        Assert.Single(keptSizes.Distinct());

        // The common size is as large as fits: roughly the payload limit shared by the three values
        Assert.True(keptSizes[0] > ((MaxSize - 5_000) / 3) - 500);
        Assert.Equal(new string('x', 5_000), attributes["small"].StringValue);
    }

    [Fact]
    public void CutsOnUtf8CharacterBoundary()
    {
        // "中" is one UTF-16 char but three UTF-8 bytes, so sizes must be counted in UTF-8 bytes
        string statement = new string('中', 40_000);
        Assert.Equal(120_000, Encoding.UTF8.GetByteCount(statement));
        var spans = this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["db.statement"] = statement });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        string value = Attributes(DecodeSpans(data).Single())["db.statement"].StringValue;
        int keptSize = AssertSuffix(value, 120_000);
        string kept = value.Substring(0, value.IndexOf("...[truncated:", StringComparison.Ordinal));
        Assert.Equal(new[] { '中' }, kept.Distinct());
        Assert.Equal(keptSize, Encoding.UTF8.GetByteCount(kept));
    }

    [Fact]
    public void DoesNotSplitSurrogatePairs()
    {
        // An emoji is a UTF-16 surrogate pair and one 4-byte UTF-8 sequence
        string emoji = "\U0001F600";
        Assert.Equal(2, emoji.Length);
        string statement = "a" + string.Concat(Enumerable.Repeat(emoji, 30_000));
        var spans = this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["db.statement"] = statement });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        string value = Attributes(DecodeSpans(data).Single())["db.statement"].StringValue;
        int keptSize = AssertSuffix(value, 120_001);
        string kept = value.Substring(0, value.IndexOf("...[truncated:", StringComparison.Ordinal));
        Assert.Equal(1, (keptSize - 1) % 4 == 0 ? 1 : 0);
        Assert.StartsWith("a", kept, StringComparison.Ordinal);
        Assert.Equal(string.Concat(Enumerable.Repeat(emoji, (kept.Length - 1) / 2)), kept.Substring(1));
        Assert.DoesNotContain('\uFFFD', kept);
    }

    [Fact]
    public void LoneSurrogatesAreEncodedAsReplacementCharactersAndCutCleanly()
    {
        // A lone surrogate is not valid UTF-16; the serializer writes it as U+FFFD (3 bytes)
        string statement = new string('\uD800', 40_000);
        var spans = this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["db.statement"] = statement });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        string value = Attributes(DecodeSpans(data).Single())["db.statement"].StringValue;
        int keptSize = AssertSuffix(value, 120_000);
        string kept = value.Substring(0, value.IndexOf("...[truncated:", StringComparison.Ordinal));
        Assert.Equal(new[] { '\uFFFD' }, kept.Distinct());
        Assert.Equal(0, keptSize % 3);
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0x62, 0x63 }, 2, 2)]
    [InlineData(new byte[] { 0x61, 0xE4, 0xB8, 0xAD }, 3, 1)]
    [InlineData(new byte[] { 0x61, 0xE4, 0xB8, 0xAD }, 2, 1)]
    [InlineData(new byte[] { 0x61, 0xE4, 0xB8, 0xAD }, 4, 4)]
    [InlineData(new byte[] { 0xF0, 0x9F, 0x98, 0x80, 0x62 }, 3, 0)]
    [InlineData(new byte[] { 0xF0, 0x9F, 0x98, 0x80, 0x62 }, 4, 4)]
    [InlineData(new byte[] { 0x61 }, 0, 0)]
    public void Utf8TruncateLengthStopsOnCharacterBoundary(byte[] value, int maxBytes, int expected)
    {
        Assert.Equal(expected, UdpSpanPayload.Utf8TruncateLength(new ArraySegment<byte>(value), maxBytes));

        // The same bytes inside a larger buffer
        var padded = new byte[value.Length + 4];
        Buffer.BlockCopy(value, 0, padded, 2, value.Length);
        Assert.Equal(expected, UdpSpanPayload.Utf8TruncateLength(new ArraySegment<byte>(padded, 2, value.Length), maxBytes));
    }

    [Fact]
    public void KeepsNonStringAttributeTypes()
    {
        var spans = this.MakeSpans(new[] { 100_000 }, new Dictionary<string, object?>
        {
            ["int"] = 42,
            ["long"] = 1L << 40,
            ["double"] = 1.5,
            ["bool"] = true,
            ["ints"] = new[] { 1, 2, 3 },
            ["mixed"] = new object?[] { "m", 7, null, false },
            ["null"] = null,
        });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        var attributes = Attributes(DecodeSpans(data).Single());
        Assert.Equal(new[] { "db.statement" }, MarkerPaths(attributes));
        Assert.Equal(42, attributes["int"].IntValue);
        Assert.Equal(1L << 40, attributes["long"].IntValue);
        Assert.Equal(1.5, attributes["double"].DoubleValue);
        Assert.True(attributes["bool"].BoolValue);
        Assert.Equal(new long[] { 1, 2, 3 }, attributes["ints"].ArrayValue.Values.Select(value => value.IntValue));
        Assert.Equal(EncodedAttributes(spans[0], "mixed"), attributes["mixed"]);
    }

    [Fact]
    public void ReturnsNullWhenManySmallValuesCannotFit()
    {
        // Values of at most 256 bytes are never cut, so 500 of them cannot be made to fit. A string array is
        // used because Activity tags beyond the default limit of 128 attributes are dropped by the serializer.
        var spans = this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["items"] = Enumerable.Repeat(new string('v', 200), 500).ToArray() });
        var logger = new RecordingLogger();

        Assert.Null(UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize, logger));
        Assert.Contains(logger.Messages, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Dropping 1 span(s)"));
    }

    [Fact]
    public void ReturnsNullWhenSpanNameIsTooLarge()
    {
        // Span names are not attributes, so they are never truncated
        using var activity = this.source.StartActivity(new string('n', 100_000))!;
        activity.Stop();

        Assert.Null(UdpSpanPayload.TruncateSpanPayload(Encode(new[] { activity }).ToSegment(), MaxSize));
    }

    [Fact]
    public void ReturnsNullWhenResourceIsTooLarge()
    {
        // Resource attributes are shared by every span and are left as is
        var resource = ResourceBuilder.CreateEmpty().AddAttributes(new Dictionary<string, object> { ["big"] = new string('r', 100_000) }).Build();
        var spans = this.MakeSpans(new[] { 10 });

        Assert.Null(UdpSpanPayload.TruncateSpanPayload(XrayUdpExporter.EncodeSpans(resource, spans).ToSegment(), MaxSize));
    }

    [Fact]
    public void ReturnsNullForMalformedPayload()
    {
        Assert.Null(UdpSpanPayload.TruncateSpanPayload(new ArraySegment<byte>(new byte[] { 0x0A, 0xFF }), MaxSize));
    }

    [Fact]
    public void ReplacesUserSetMarkerAttribute()
    {
        var spans = this.MakeSpans(new[] { 100_000 }, new Dictionary<string, object?> { [UdpSpanPayload.TruncatedAttributeKey] = "user value" });

        byte[]? data = UdpSpanPayload.TruncateSpanPayload(Encode(spans).ToSegment(), MaxSize);

        Assert.NotNull(data);
        var span = DecodeSpans(data).Single();
        Assert.Single(span.Attributes, kv => kv.Key == UdpSpanPayload.TruncatedAttributeKey);
        Assert.Equal(new[] { "db.statement" }, MarkerPaths(Attributes(span)));
    }

    [Fact]
    public void TruncationLeavesEncodedInputUnchanged()
    {
        var spans = this.MakeSpans(new[] { 100_000 });
        var encoded = Encode(spans);
        byte[] before = ToArray(encoded.ToSegment());

        UdpSpanPayload.TruncateSpanPayload(encoded.ToSegment(), MaxSize);

        Assert.Equal(before, ToArray(encoded.ToSegment()));
    }

    [Fact]
    public void ExporterSendsOversizedBatchInMultipleDatagrams()
    {
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);

        var result = exporter.Export(ToBatch(this.MakeSpans(Enumerable.Repeat(6_000, 10))));

        Assert.Equal(ExportResult.Success, result);
        Assert.True(sender.Sent.Count > 1);
        Assert.Equal(10, sender.Sent.Sum(payload => DecodeSpans(payload).Count));
        Assert.All(sender.Sent, payload => Assert.True(DatagramSize(ToArray(payload)) <= UdpSpanPayload.MaxUdpDatagramSize));
    }

    [Fact]
    public void ExporterSplitsBatchFromBatchProcessor()
    {
        // The batch processor hands over a batch that can only be enumerated once
        var sender = new RecordingUdpExporter();
        using var source = new ActivitySource($"Xray.Udp.Processor.Tests.{Guid.NewGuid()}");
        Activity.Current = null;
        using (var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .SetSampler(new AlwaysOnSampler())
            .AddProcessor(new BatchActivityExportProcessor(new XrayUdpExporter(Resource.Empty, sender, SampledPrefix), maxExportBatchSize: 10))
            .Build())
        {
            for (int i = 0; i < 10; i++)
            {
                using var activity = source.StartActivity($"INSERT {i}")!;
                activity.SetTag("db.statement", new string('x', 6_000));
            }

            Assert.True(provider!.ForceFlush());
        }

        Assert.True(sender.Sent.Count > 1, $"{sender.Sent.Count} datagram(s), {sender.Calls} send(s)");
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"INSERT {i}"), sender.Sent.SelectMany(DecodeSpans).Select(span => span.Name).OrderBy(name => int.Parse(name.Substring(7))));
    }

    [Fact]
    public void ExporterSendFailureDoesNotStopRemainingDatagrams()
    {
        var sender = new RecordingUdpExporter(call => call == 1);
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);

        var result = exporter.Export(ToBatch(this.MakeSpans(Enumerable.Repeat(6_000, 10))));

        Assert.Equal(ExportResult.Failure, result);
        Assert.True(sender.Calls > 1);
        Assert.Equal(sender.Calls - 1, sender.Sent.Count);
        Assert.True(sender.Sent.Sum(payload => DecodeSpans(payload).Count) > 0);
    }

    [Fact]
    public void ExporterReportsFailureForUnfittableSpanAndSendsOthers()
    {
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);
        var spans = this.MakeSpans(new[] { 10 })
            .Concat(this.MakeSpans(new[] { 0 }, new Dictionary<string, object?> { ["items"] = Enumerable.Repeat(new string('v', 200), 500).ToArray() }))
            .ToArray();

        var result = exporter.Export(ToBatch(spans));

        Assert.Equal(ExportResult.Failure, result);
        var payload = Assert.Single(sender.Sent);
        Assert.Equal("INSERT 0", DecodeSpans(payload).Single().Name);
    }

    [Fact]
    public void ExporterDropsSpanLargerThanEncodeBufferAndSendsOthers()
    {
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);
        var spans = this.MakeSpans(new[] { 10, XrayUdpExporter.MaxEncodeBufferSize + 1, 10 });

        var result = exporter.Export(ToBatch(spans));

        Assert.Equal(ExportResult.Failure, result);
        Assert.Equal(2, sender.Sent.Sum(payload => DecodeSpans(payload).Count));
    }

    [Fact]
    public void ExporterReturnsSuccessForEmptyBatch()
    {
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);

        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(Array.Empty<Activity>(), 0)));
        Assert.Equal(0, sender.Calls);
    }

    [Fact]
    public void ExporterTruncatesWithoutTouchingOriginalActivity()
    {
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);
        var queries = new[] { new string('q', 30_000), "short" };
        using var activity = this.source.StartActivity("huge")!;
        activity.SetTag("db.statement", new string('y', 100_000));
        activity.SetTag("queries", queries);
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection { ["exception.stacktrace"] = new string('s', 50_000) }));
        activity.Stop();
        var tagsBefore = activity.TagObjects.ToList();

        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(activity)));

        var payload = Assert.Single(sender.Sent);
        Assert.True(DatagramSize(ToArray(payload)) <= UdpSpanPayload.MaxUdpDatagramSize);
        var exported = DecodeSpans(payload).Single();
        var attributes = Attributes(exported);
        Assert.Equal(new[] { "db.statement", "events[0].exception.stacktrace", "queries[0]" }, MarkerPaths(attributes).OrderBy(path => path, StringComparer.Ordinal));
        AssertSuffix(attributes["db.statement"].StringValue, 100_000);
        Assert.Equal("short", attributes["queries"].ArrayValue.Values[1].StringValue);
        AssertSuffix(exported.Events[0].Attributes.Single(kv => kv.Key == "exception.stacktrace").Value.StringValue, 50_000);

        // The activity itself is unchanged, so later processors and exporters see the full values
        Assert.Equal(tagsBefore, activity.TagObjects.ToList());
        Assert.Equal(new string('y', 100_000), activity.GetTagItem("db.statement"));
        Assert.Same(queries, activity.GetTagItem("queries"));
        Assert.Equal(new string('q', 30_000), queries[0]);
        Assert.Equal(new string('s', 50_000), activity.Events.Single().Tags.Single().Value);
        Assert.Null(activity.GetTagItem(UdpSpanPayload.TruncatedAttributeKey));
    }

    [Fact]
    public void ConcurrentExportsDeliverEverySpanInIntactDatagrams()
    {
        // Payload buffers are kept by reference, so this also fails if any buffer is reused after it is sent
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, SampledPrefix);
        var batches = Enumerable.Range(0, 16).Select(index => this.MakeSpans(index % 2 == 0 ? Enumerable.Repeat(6_000, 20) : new[] { 100, 100_000, 100 })).ToList();
        var results = new ConcurrentBag<ExportResult>();

        Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = 8 }, batch => results.Add(exporter.Export(ToBatch(batch))));

        Assert.All(results, result => Assert.Equal(ExportResult.Success, result));
        var exported = sender.Sent.SelectMany(DecodeSpans).ToList();
        Assert.Equal(batches.Sum(batch => batch.Length), exported.Count);
        Assert.Equal(batches.SelectMany(batch => batch).Select(span => span.SpanId.ToHexString()).OrderBy(id => id), exported.Select(span => Convert.ToHexString(span.SpanId.ToByteArray()).ToLowerInvariant()).OrderBy(id => id));
        Assert.All(sender.Sent, payload => Assert.True(DatagramSize(ToArray(payload)) <= UdpSpanPayload.MaxUdpDatagramSize));
    }

    private static EncodedSpans Encode(IReadOnlyList<Activity> spans)
    {
        return XrayUdpExporter.EncodeSpans(Resource.Empty, spans);
    }

    private static Batch<Activity> ToBatch(Activity[] spans)
    {
        return new Batch<Activity>(spans, spans.Length);
    }

    private static byte[] ToArray(ArraySegment<byte> segment)
    {
        return segment.ToArray();
    }

    private static byte[] ToArray(EncodedSpans encoded)
    {
        return ToArray(encoded.ToSegment());
    }

    private static List<ProtoSpan> DecodeSpans(ArraySegment<byte> data)
    {
        var request = ExportTraceServiceRequest.Parser.ParseFrom(data.Array, data.Offset, data.Count);
        return request.ResourceSpans.SelectMany(rs => rs.ScopeSpans).SelectMany(ss => ss.Spans).ToList();
    }

    private static List<ProtoSpan> DecodeSpans(byte[] data)
    {
        return DecodeSpans(new ArraySegment<byte>(data));
    }

    private static Dictionary<string, AnyValue> Attributes(ProtoSpan span)
    {
        return span.Attributes.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static AnyValue EncodedAttributes(Activity activity, string key)
    {
        return Attributes(DecodeSpans(ToArray(Encode(new[] { activity }))).Single())[key];
    }

    private static List<string> MarkerPaths(Dictionary<string, AnyValue> attributes)
    {
        return attributes[UdpSpanPayload.TruncatedAttributeKey].ArrayValue.Values.Select(value => value.StringValue).ToList();
    }

    /// <summary>
    /// Asserts value ends with the truncation suffix for originalSize and returns the kept size.
    /// </summary>
    private static int AssertSuffix(string value, int originalSize)
    {
        var match = SuffixPattern.Match(value);
        Assert.True(match.Success, value.Length > 80 ? value.Substring(value.Length - 80) : value);
        Assert.Equal(originalSize, int.Parse(match.Groups[1].Value));
        int keptSize = int.Parse(match.Groups[2].Value);
        Assert.Equal(keptSize, Encoding.UTF8.GetByteCount(value.Substring(0, match.Index)));
        return keptSize;
    }

    private static int DatagramSize(byte[] data)
    {
        string message = UdpExporter.ProtocolHeader + SampledPrefix + Convert.ToBase64String(data);
        return Encoding.UTF8.GetByteCount(message);
    }

    private Activity[] MakeSpans(IEnumerable<int> statementSizes, Dictionary<string, object?>? otherAttributes = null)
    {
        var spans = new List<Activity>();
        int index = 0;
        foreach (int size in statementSizes)
        {
            var activity = this.source.StartActivity($"INSERT {index++}")!;
            if (otherAttributes?.ContainsKey("db.statement") != true)
            {
                activity.SetTag("db.statement", new string('x', size));
            }

            foreach (var attribute in otherAttributes ?? new Dictionary<string, object?>())
            {
                // AddTag keeps null values, which SetTag would remove
                activity.AddTag(attribute.Key, attribute.Value);
            }

            activity.Stop();
            spans.Add(activity);
        }

        return spans.ToArray();
    }

    private sealed class RecordingUdpExporter : UdpExporter
    {
        private readonly Func<int, bool>? shouldFail;
        private int calls;

        internal RecordingUdpExporter(Func<int, bool>? shouldFail = null)
        {
            this.shouldFail = shouldFail;
        }

        internal int Calls => this.calls;

        internal ConcurrentQueue<ArraySegment<byte>> Sent { get; } = new ConcurrentQueue<ArraySegment<byte>>();

        internal override void SendData(byte[] data, int offset, int serializedDataLength, string signalFormatPrefix)
        {
            int call = Interlocked.Increment(ref this.calls);
            if (this.shouldFail?.Invoke(call) == true)
            {
                throw new SocketException((int)SocketError.MessageSize);
            }

            this.Sent.Enqueue(new ArraySegment<byte>(data, offset, serializedDataLength));
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal ConcurrentQueue<(LogLevel Level, string Message)> Messages { get; } = new ConcurrentQueue<(LogLevel Level, string Message)>();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            this.Messages.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
internal static class EncodedSpansExtensions
{
    internal static ArraySegment<byte> ToSegment(this EncodedSpans encoded)
    {
        return new ArraySegment<byte>(encoded.Buffer!, 0, encoded.Length);
    }
}
