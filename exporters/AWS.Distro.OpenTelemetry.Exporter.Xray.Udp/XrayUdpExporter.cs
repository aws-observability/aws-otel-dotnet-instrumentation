// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using AWS.Distro.OpenTelemetry.AutoInstrumentation.Logging;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Resources;

namespace AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;

/// <summary>
/// OTLP UDP Exporter class. This class is used to build an XrayUdpExporter to registered as in exporter
/// during the instrumentation initialization phase
/// </summary>
public class XrayUdpExporter : BaseExporter<Activity>
{
    private static readonly ILoggerFactory Factory = LoggerFactory.Create(builder => builder.AddProvider(new ConsoleLoggerProvider()));
    private static readonly ILogger Logger = Factory.CreateLogger<XrayUdpExporter>();

    /// <summary>
    /// Largest encoding buffer. A single span encoding to more than this cannot be truncated and is dropped.
    /// This bounds the memory a pathological span can take on a small Lambda function.
    /// </summary>
    internal const int MaxEncodeBufferSize = 8 * 1024 * 1024;

    // Same size as the buffer used before payloads were size checked, larger than any payload that fits
    private const int InitialEncodeBufferSize = 65527;

    private UdpExporter udpExporter;
    private string signalPrefix;
    private Resource processResource;
    private int maxPayloadSize;
    private Func<IReadOnlyList<Activity>, EncodedSpans> encode;

    /// <summary>
    /// Initializes a new instance of the <see cref="XrayUdpExporter"/> class.
    /// </summary>
    /// <param name="endpoint">Endpoint to export requests to</param>
    /// <param name="signalPrefix">Sampled vs UnSampled signal prefix</param>
    /// <param name="processResource">Otel Resource object</param>
    public XrayUdpExporter(Resource processResource, string? endpoint = null, string? signalPrefix = null)
    {
        // Check if running in AWS Lambda environment
        if (endpoint == null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME")))
        {
            endpoint = Environment.GetEnvironmentVariable("AWS_XRAY_DAEMON_ADDRESS") ?? UdpExporter.DefaultEndpoint;
        }
        else
        {
            endpoint = endpoint ?? UdpExporter.DefaultEndpoint;
        }
        this.udpExporter = new UdpExporter(endpoint);
        this.signalPrefix = signalPrefix ?? UdpExporter.DefaultFormatOtelTracesBinaryPrefix;
        this.processResource = processResource;
        this.maxPayloadSize = MaxPayloadSizeFor(this.signalPrefix);
        this.encode = this.Encode;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="XrayUdpExporter"/> class that sends through the given UDP exporter.
    /// </summary>
    internal XrayUdpExporter(Resource processResource, UdpExporter udpExporter, string signalPrefix)
    {
        this.udpExporter = udpExporter;
        this.signalPrefix = signalPrefix;
        this.processResource = processResource;
        this.maxPayloadSize = MaxPayloadSizeFor(signalPrefix);
        this.encode = this.Encode;
    }

    internal static int MaxPayloadSizeFor(string signalPrefix)
    {
        return UdpSpanPayload.MaxPayloadSize(Encoding.UTF8.GetByteCount(UdpExporter.ProtocolHeader) + Encoding.UTF8.GetByteCount(signalPrefix));
    }

    /// <inheritdoc/>
    public override ExportResult Export(in Batch<Activity> batch)
    {
        try
        {
            // A batch from the batch processor can only be enumerated once, so copy it before encoding. The copy
            // is pooled so the common case allocates nothing beyond what encoding and sending already did.
            Activity[] rented = ArrayPool<Activity>.Shared.Rent((int)Math.Max(1, Math.Min(batch.Count, int.MaxValue)));
            int count = 0;
            try
            {
                foreach (Activity activity in batch)
                {
                    if (count == rented.Length)
                    {
                        Activity[] larger = ArrayPool<Activity>.Shared.Rent(rented.Length * 2);
                        Array.Copy(rented, larger, count);
                        ArrayPool<Activity>.Shared.Return(rented, clearArray: true);
                        rented = larger;
                    }

                    rented[count++] = activity;
                }

                if (count == 0)
                {
                    return ExportResult.Success;
                }

                // Common case: the batch fits in one datagram and is sent as encoded, as before
                EncodedSpans encoded = EncodeSpans(this.processResource, rented, count);
                if (encoded.Buffer != null && encoded.Length <= this.maxPayloadSize)
                {
                    return this.Send(count, new ArraySegment<byte>(encoded.Buffer, 0, encoded.Length)) ? ExportResult.Success : ExportResult.Failure;
                }

                var spans = new Activity[count];
                Array.Copy(rented, spans, count);
                return this.ExportSplit(spans, encoded);
            }
            finally
            {
                // Clear so the pool does not keep the activities alive
                ArrayPool<Activity>.Shared.Return(rented, clearArray: true);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Error exporting spans: {ex.Message}");
            return ExportResult.Failure;
        }
    }

    /// <summary>
    /// Encodes spans as an ExportTraceServiceRequest, growing the buffer up to <see cref="MaxEncodeBufferSize"/>.
    /// </summary>
    internal static EncodedSpans EncodeSpans(Resource resource, IReadOnlyList<Activity> spans)
    {
        Activity[] items = spans as Activity[] ?? spans.ToArray();
        return EncodeSpans(resource, items, items.Length);
    }

    /// <inheritdoc/>
    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        try
        {
            this.udpExporter.Shutdown();
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogError($"Error shutting down exporter: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Encodes spans as an ExportTraceServiceRequest, growing the buffer up to <see cref="MaxEncodeBufferSize"/>.
    /// </summary>
    private static EncodedSpans EncodeSpans(Resource resource, Activity[] items, int count, bool estimateFirst = false)
    {
        int size = InitialEncodeBufferSize;
        if (estimateFirst)
        {
            // Chunks of a split batch often hold a large span, so size their buffer up front
            size = (int)Math.Min(Math.Max(size, EstimateEncodedSize(resource, items, count)), MaxEncodeBufferSize);
        }

        while (true)
        {
            byte[] buffer = new byte[size];
            try
            {
                int length = OtlpExporterUtils.WriteTraceData(ref buffer, 0, resource, new Batch<Activity>(items, count));
                if (length == -1)
                {
                    throw new InvalidOperationException("The OTLP trace serializer is not available");
                }

                return new EncodedSpans(buffer, length);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is IndexOutOfRangeException or ArgumentException)
            {
                // The serializer never grows the buffer it is given, see OtlpExporterUtils.WriteTraceData
                if (size >= MaxEncodeBufferSize)
                {
                    return new EncodedSpans(null, size);
                }

                // Jump to the estimated size rather than doubling through several failed attempts
                long next = (long)size * 2;
                if (size == InitialEncodeBufferSize)
                {
                    next = Math.Max(next, EstimateEncodedSize(resource, items, count));
                }

                size = (int)Math.Min(next, MaxEncodeBufferSize);
            }
        }
    }

    /// <summary>
    /// Returns a generous estimate of the encoded size of spans, from the UTF-8 size of their strings plus a fixed
    /// allowance per field. Only used once a batch is known not to fit in the initial buffer.
    /// </summary>
    internal static long EstimateEncodedSize(Resource resource, Activity[] items, int count)
    {
        long size = 4096 + EstimateAttributesSize((IEnumerable<KeyValuePair<string, object?>>)resource.Attributes);
        for (int i = 0; i < count; i++)
        {
            Activity activity = items[i];
            size += 256 + Utf8Size(activity.DisplayName) + Utf8Size(activity.TraceStateString) + Utf8Size(activity.StatusDescription)
                + Utf8Size(activity.Source.Name) + Utf8Size(activity.Source.Version) + EstimateAttributesSize(activity.TagObjects);
            foreach (ActivityEvent activityEvent in activity.Events)
            {
                size += 32 + Utf8Size(activityEvent.Name) + EstimateAttributesSize(activityEvent.Tags);
            }

            foreach (ActivityLink link in activity.Links)
            {
                size += 64 + Utf8Size(link.Context.TraceState) + EstimateAttributesSize(link.Tags);
            }
        }

        return size;
    }

    private static long EstimateAttributesSize(IEnumerable<KeyValuePair<string, object?>>? attributes)
    {
        long size = 0;
        if (attributes == null)
        {
            return size;
        }

        foreach (var attribute in attributes)
        {
            size += 16 + Utf8Size(attribute.Key) + EstimateValueSize(attribute.Value);
        }

        return size;
    }

    private static long EstimateValueSize(object? value)
    {
        switch (value)
        {
            case string text:
                return Utf8Size(text);
            case System.Collections.IEnumerable items:
                long size = 8;
                foreach (object? item in items)
                {
                    size += 8 + (item is string itemText ? Utf8Size(itemText) : 16);
                }

                return size;
            default:
                return 16;
        }
    }

    private static long Utf8Size(string? value)
    {
        return value == null ? 0 : Encoding.UTF8.GetByteCount(value);
    }

    private ExportResult ExportSplit(Activity[] spans, EncodedSpans encoded)
    {
        // Split by encoded size so one oversized batch does not drop every span in it
        var result = ExportResult.Success;
        foreach (var (spanCount, payload) in UdpSpanPayload.BuildPayloads(spans, this.encode, this.maxPayloadSize, encoded: encoded))
        {
            // A failed datagram does not stop the remaining ones from being sent
            if (payload == null || !this.Send(spanCount, payload.Value))
            {
                result = ExportResult.Failure;
            }
        }

        return result;
    }

    private EncodedSpans Encode(IReadOnlyList<Activity> spans)
    {
        Activity[] items = spans as Activity[] ?? spans.ToArray();
        return EncodeSpans(this.processResource, items, items.Length, estimateFirst: true);
    }

    private bool Send(int spanCount, ArraySegment<byte> payload)
    {
        try
        {
            this.udpExporter.SendData(payload.Array!, payload.Offset, payload.Count, this.signalPrefix);
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
        {
            // Payloads are sized for the 65,507 byte IPv4 limit that Lambda accepts; some OSes default lower
            int datagramSize = Encoding.UTF8.GetByteCount(UdpExporter.ProtocolHeader) + Encoding.UTF8.GetByteCount(this.signalPrefix) + ((payload.Count + 2) / 3 * 4);
            Logger.LogError(
                "Error exporting {SpanCount} span(s): the OS rejected a {DatagramSize} byte UDP datagram as too large. Spans are sized for the {Limit} byte UDP limit; this host may allow less (for example macOS net.inet.udp.maxdgram)",
                spanCount,
                datagramSize,
                UdpSpanPayload.MaxUdpDatagramSize);
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError("Error exporting {SpanCount} span(s): {Message}", spanCount, ex.Message);
            return false;
        }
    }
}

internal class UdpExporter
{
    internal const string DefaultEndpoint = "127.0.0.1:2000";
    internal const string ProtocolHeader = "{\"format\":\"json\",\"version\":1}\n";
    internal const string DefaultFormatOtelTracesBinaryPrefix = "T1S";

    private static readonly ILoggerFactory Factory = LoggerFactory.Create(builder => builder.AddProvider(new ConsoleLoggerProvider()));
    private static readonly ILogger Logger = Factory.CreateLogger<UdpExporter>();

    private string endpoint;
    private string host;
    private int port;
    private UdpClient udpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="UdpExporter"/> class.
    /// </summary>
    /// <param name="endpoint">Endpoint to send udp request to</param>
    internal UdpExporter(string? endpoint = null)
    {
        this.endpoint = endpoint ?? DefaultEndpoint;
        (this.host, this.port) = this.ParseEndpoint(this.endpoint);
        this.udpClient = new UdpClient();
        this.udpClient.Client.ReceiveTimeout = 1000; // Optional: Set timeout
    }

    internal virtual void SendData(byte[] data, int offset, int serializedDataLength, string signalFormatPrefix)
    {
        byte[] messageBytes = BuildMessage(data, offset, serializedDataLength, signalFormatPrefix);

        try
        {
            this.udpClient.Send(messageBytes, messageBytes.Length, this.host, this.port);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Error sending UDP data: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Builds the datagram: protocol header, signal prefix and the base64 encoded payload, as UTF-8 bytes.
    /// The payload is base64 encoded straight into the datagram buffer. Going through a string would allocate
    /// about three times the payload size, and for payloads over ~32 KB put the string on the large object heap.
    /// </summary>
    internal static byte[] BuildMessage(byte[] data, int offset, int length, string signalFormatPrefix)
    {
        int headerLength = Encoding.UTF8.GetByteCount(ProtocolHeader);
        int prefixLength = Encoding.UTF8.GetByteCount(signalFormatPrefix);
        var message = new byte[headerLength + prefixLength + Base64.GetMaxEncodedToUtf8Length(length)];
        int position = Encoding.UTF8.GetBytes(ProtocolHeader, 0, ProtocolHeader.Length, message, 0);
        position += Encoding.UTF8.GetBytes(signalFormatPrefix, 0, signalFormatPrefix.Length, message, position);
        OperationStatus status = Base64.EncodeToUtf8(new ReadOnlySpan<byte>(data, offset, length), new Span<byte>(message, position, message.Length - position), out _, out int written);
        if (status != OperationStatus.Done || position + written != message.Length)
        {
            throw new InvalidOperationException($"Base64 encoding of the UDP payload failed: {status}");
        }

        return message;
    }

    internal void Shutdown()
    {
        this.udpClient.Close();
    }

    private (string, int) ParseEndpoint(string endpoint)
    {
        try
        {
            var parts = endpoint.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[1], out int port))
            {
                throw new ArgumentException($"Invalid endpoint: {endpoint}");
            }

            return (parts[0], port);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"Invalid endpoint: {endpoint}", ex);
        }
    }
}
