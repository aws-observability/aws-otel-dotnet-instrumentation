// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;
using OpenTelemetry;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Resources;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests.Exporter.Xray.Udp;

[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class OtlpExporterUtilsTest
{
    [Fact]
    public void ExportSendsSmallSpanOverUdpSocket()
    {
        // A real socket send; the datagram is small enough for every OS default limit
        using var exporter = new XrayUdpExporter(Resource.Empty);
        using var activity = new Activity("normal span").Start();
        activity.Stop();

        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(activity)));
    }

    [Fact]
    public void ExportTruncatesOversizedSpanWithoutAffectingNextBatch()
    {
        // Payloads are recorded rather than sent: a 65 KB datagram is valid on Lambda (Linux) but is
        // rejected by the default UDP limit on macOS, so a real send would make this test OS dependent
        var sender = new RecordingUdpExporter();
        using var exporter = new XrayUdpExporter(Resource.Empty, sender, UdpExporter.DefaultFormatOtelTracesBinaryPrefix);
        using var normalActivity = new Activity("normal span").Start();
        normalActivity.Stop();

        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(normalActivity)));

        using var activity = new Activity("oversized span").Start();
        activity.SetTag("large.attribute", new string('x', 100_000));
        activity.Stop();

        // A single oversized span is truncated to fit in one datagram instead of being dropped
        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(activity)));

        using var nextActivity = new Activity("following span").Start();
        nextActivity.Stop();
        Assert.Equal(ExportResult.Success, exporter.Export(new Batch<Activity>(nextActivity)));

        var payloads = sender.Sent.ToList();
        Assert.Equal(3, payloads.Count);
        var names = new List<string>();
        foreach (var payload in payloads)
        {
            string message = UdpExporter.ProtocolHeader + UdpExporter.DefaultFormatOtelTracesBinaryPrefix + Convert.ToBase64String(payload.Array!, payload.Offset, payload.Count);
            Assert.True(Encoding.UTF8.GetByteCount(message) <= UdpSpanPayload.MaxUdpDatagramSize);
            var span = Assert.Single(ExportTraceServiceRequest.Parser.ParseFrom(payload.Array, payload.Offset, payload.Count).ResourceSpans.SelectMany(rs => rs.ScopeSpans).SelectMany(ss => ss.Spans));
            names.Add(span.Name);
        }

        Assert.Equal(new[] { "normal span", "oversized span", "following span" }, names);
        var truncated = ExportTraceServiceRequest.Parser.ParseFrom(payloads[1].Array, payloads[1].Offset, payloads[1].Count).ResourceSpans[0].ScopeSpans[0].Spans[0];
        Assert.Equal(new[] { "large.attribute" }, truncated.Attributes.Single(kv => kv.Key == UdpSpanPayload.TruncatedAttributeKey).Value.ArrayValue.Values.Select(value => value.StringValue));
        Assert.Matches(@"\.\.\.\[truncated: 100000 -> \d+ bytes\]$", truncated.Attributes.Single(kv => kv.Key == "large.attribute").Value.StringValue);
    }

    [Fact]
    public void WriteTraceDataSerializesBatchWithResolvedOtlpExporter()
    {
        using var source = new ActivitySource($"Xray.Udp.Tests.{Guid.NewGuid()}");
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("test span");
        Assert.NotNull(activity);
        activity.Stop();
        var resource = ResourceBuilder.CreateEmpty().AddService("test-udp-service").Build();

        // Same buffer size XrayUdpExporter uses.
        byte[] buffer = new byte[65527];
        int length = OtlpExporterUtils.WriteTraceData(ref buffer, 0, resource, new Batch<Activity>(activity));

        Assert.True(length > 0);
        var exported = ExportTraceServiceRequest.Parser.ParseFrom(buffer, 0, length);
        var resourceSpans = Assert.Single(exported.ResourceSpans);
        Assert.Contains(resourceSpans.Resource.Attributes, attribute => attribute.Key == "service.name" && attribute.Value.StringValue == "test-udp-service");
        Assert.Equal("test span", Assert.Single(Assert.Single(resourceSpans.ScopeSpans).Spans).Name);
    }
}
