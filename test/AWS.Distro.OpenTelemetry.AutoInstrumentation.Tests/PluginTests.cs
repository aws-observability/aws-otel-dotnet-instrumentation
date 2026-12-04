// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.AutoInstrumentation.PluginApi.Telemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// Restores plugin configuration after each test and verifies upstream exporter customization.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public abstract class PluginTests : IDisposable
{
    private readonly Dictionary<string, string?> originalEnvironment;

    protected PluginTests(IReadOnlyDictionary<string, string?> environment)
    {
        this.originalEnvironment = environment.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        ApplyConfiguration(environment);
    }

    public void Dispose()
    {
        ApplyConfiguration(this.originalEnvironment);
        GC.SuppressFinalize(this);
    }

    protected static void CustomizeExporterTest(
        IReadOnlyDictionary<string, string?> config,
        string endpointConfigName,
        Action<OtlpExporterOptions> configureExporter,
        bool expectSigning)
    {
        ApplyConfiguration(config);
        var options = new OtlpExporterOptions { Protocol = OtlpExportProtocol.HttpProtobuf };
        var originalFactory = options.HttpClientFactory;
        if (config[endpointConfigName] is string endpoint)
        {
            options.Endpoint = new Uri(endpoint, UriKind.RelativeOrAbsolute);
        }

        if (config.TryGetValue(endpointConfigName.Replace("_ENDPOINT", "_HEADERS"), out var headers) && !string.IsNullOrWhiteSpace(headers))
        {
            options.Headers = headers;
        }

        var originalHeaders = options.Headers;
        configureExporter(options);
        Assert.Equal(originalHeaders, options.Headers);

        // Java checks the customized exporter type. .NET customizes upstream's HTTP client factory.
        if (expectSigning)
        {
            Assert.NotSame(originalFactory, options.HttpClientFactory);
        }
        else
        {
            Assert.Same(originalFactory, options.HttpClientFactory);
        }
    }

    protected static void ApplyConfiguration(IReadOnlyDictionary<string, string?> config)
    {
        foreach (var entry in config)
        {
            Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }
    }
}

/// <summary>
/// Validates SigV4 trace exporter customization using ADOT Java's valid and invalid configuration cases.
/// </summary>
[Collection("AWS credential providers")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class OtlpAwsSpanExporterConfigurationTests : PluginTests
{
    private const string XRayEndpoint = "https://xray.us-east-1.amazonaws.com/v1/traces";
    private static readonly Uri Endpoint = new(XRayEndpoint);

    public OtlpAwsSpanExporterConfigurationTests()
        : base(CreateEnvironment())
    {
    }

    // Endpoint cases mirror AwsApplicationSignalsCustomizerProviderTest in ADOT Java.
    public static IEnumerable<object[]> ValidSigV4TracesConfigs()
    {
        string[] endpoints =
        {
            "https://xray.us-east-1.amazonaws.com/v1/traces",
            "https://xray.eu-west-1.amazonaws.com/v1/traces",
            "https://xray.cn-north-1.amazonaws.com.cn/v1/traces",
            "https://xray.cn-northwest-1.amazonaws.com.cn/v1/traces",
            "https://XRAY.US-EAST-1.AMAZONAWS.COM/V1/TRACES",
            "https://XRAY.US-EAST-1.amazonaws.com/v1/traces",
            "https://xray.US-EAST-1.AMAZONAWS.com/v1/traces",
            "https://Xray.Us-East-1.amazonaws.com/v1/traces",
            "https://xRAY.us-EAST-1.amazonaws.com/v1/traces",
            "https://XRAY.us-EAST-1.AMAZONAWS.com/v1/TRACES",
            "https://xray.US-EAST-1.amazonaws.com/V1/Traces",
            "https://xray.us-east-1.AMAZONAWS.COM/v1/traces",
            "https://XrAy.Us-EaSt-1.AmAzOnAwS.cOm/V1/TrAcEs",
            "https://xray.US-EAST-1.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazonaws.com/V1/TRACES",
            "https://xray.us-east-1.AMAZONAWS.COM/V1/traces",
        };
        foreach (var endpoint in endpoints)
        {
            yield return new object[] { CreateSigV4TracesConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "x-test=value", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        foreach (var exporter in new string?[] { null, "otlp,console" })
        {
            var config = CreateSigV4TracesConfig(Endpoint.OriginalString);
            config["OTEL_TRACES_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        var legacyConfig = CreateSigV4TracesConfig(Endpoint.OriginalString);
        legacyConfig["OTEL_TRACES_EXPORTER"] = "none";
        legacyConfig["OTEL_AWS_SIG_V4_ENABLED"] = "true";
        yield return new object[] { legacyConfig };

        var legacyHeadersOverrideConfig = CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "x-test=value", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token");
        legacyHeadersOverrideConfig["OTEL_TRACES_EXPORTER"] = "none";
        legacyHeadersOverrideConfig["OTEL_AWS_SIG_V4_ENABLED"] = "true";
        yield return new object[] { legacyHeadersOverrideConfig };

        foreach (var exporter in new[] { "otlp", "none" })
        {
            foreach (var protocols in new (string? Trace, string? Global)[]
            {
                ("http/protobuf", null),
                (null, "http/protobuf"),
                ("http/protobuf", "grpc"),
            })
            {
                var config = CreateSigV4TracesConfig(Endpoint.OriginalString);
                config["OTEL_TRACES_EXPORTER"] = exporter;
                config["OTEL_AWS_SIG_V4_ENABLED"] = exporter == "none" ? "true" : null;
                config["OTEL_EXPORTER_OTLP_TRACES_PROTOCOL"] = protocols.Trace;
                config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
                yield return new object[] { config };
            }
        }
    }

    public static IEnumerable<object[]> InvalidSigV4TracesConfigs()
    {
        // The empty hostname label in Java's xray..amazonaws.com case is rejected by .NET's Uri before reaching the plugin.
        string[] endpoints =
        {
            "http://localhost:4318/v1/traces",
            "http://xray.us-east-1.amazonaws.com/v1/traces",
            "ftp://xray.us-east-1.amazonaws.com/v1/traces",
            "https://ray.us-east-1.amazonaws.com/v1/traces",
            "https://xra.us-east-1.amazonaws.com/v1/traces",
            "https://x-ray.us-east-1.amazonaws.com/v1/traces",
            "https://xray.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazon.com/v1/traces",
            "https://xray.us-east-1.aws.com/v1/traces",
            "https://xray.us_east_1.amazonaws.com/v1/traces",
            "https://xray.us.east.1.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazonaws.com/traces",
            "https://xray.us-east-1.amazonaws.com/v2/traces",
            "https://xray.us-east-1.amazonaws.com/v1/trace",
            "https://xray.us-east-1.amazonaws.com/v1/traces/",
            "https://xray.us-east-1.amazonaws.com//v1/traces",
            "https://xray.us-east-1.amazonaws.com/v1//traces",
            "https://xray.us-east-1.amazonaws.com/v1/traces?param=value",
            "https://xray.us-east-1.amazonaws.com/v1/traces#fragment",
            "https://xray.us-east-1.amazonaws.com:443/v1/traces",
            "https:/xray.us-east-1.amazonaws.com/v1/traces",
            "https:://xray.us-east-1.amazonaws.com/v1/traces",
            "https://logs.us-east-1.amazonaws.com/v1/logs",
            "https://xray.cn-north-1.amazonaws.com.cn.evil/v1/traces",
            "https://xray.us-east-1.amazonaws.com.evil/v1/traces",
            "https://xray.cn-north-1.amazonaws.cn/v1/traces",
            "https://xray.cn-north-1.cn.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazonaws.com/v1/metrics",
            "https://logs.us-east-1.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazonaws.com/v1/traces/extra",
            "https://example.com/v1/traces",
        };
        foreach (var endpoint in endpoints)
        {
            yield return new object[] { CreateSigV4TracesConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "Authorization=Bearer%20test-token") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: string.Empty, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: " ", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        var bearerLegacyConfig = CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpTracesHeaders: "Authorization=Bearer%20test-token");
        bearerLegacyConfig["OTEL_TRACES_EXPORTER"] = "none";
        bearerLegacyConfig["OTEL_AWS_SIG_V4_ENABLED"] = "true";
        yield return new object[] { bearerLegacyConfig };

        var globalBearerLegacyConfig = CreateSigV4TracesConfig(XRayEndpoint, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token");
        globalBearerLegacyConfig["OTEL_TRACES_EXPORTER"] = "none";
        globalBearerLegacyConfig["OTEL_AWS_SIG_V4_ENABLED"] = "true";
        yield return new object[] { globalBearerLegacyConfig };

        foreach (var exporter in new[] { "console", "none", "zipkin" })
        {
            var config = CreateSigV4TracesConfig(Endpoint.OriginalString);
            config["OTEL_TRACES_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        var disabledSigV4Config = CreateSigV4TracesConfig(Endpoint.OriginalString);
        disabledSigV4Config["OTEL_TRACES_EXPORTER"] = "none";
        disabledSigV4Config["OTEL_AWS_SIG_V4_ENABLED"] = "false";
        yield return new object[] { disabledSigV4Config };

        foreach (var exporter in new[] { "otlp", "none" })
        {
            foreach (var protocols in new (string? Trace, string? Global)[]
            {
                ("grpc", null),
                (null, "grpc"),
                ("grpc", "http/protobuf"),
                ("http/json", null),
            })
            {
                var config = CreateSigV4TracesConfig(Endpoint.OriginalString);
                config["OTEL_TRACES_EXPORTER"] = exporter;
                config["OTEL_AWS_SIG_V4_ENABLED"] = exporter == "none" ? "true" : null;
                config["OTEL_EXPORTER_OTLP_TRACES_PROTOCOL"] = protocols.Trace;
                config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
                yield return new object[] { config };
            }
        }

        yield return new object[] { CreateSigV4TracesConfig(null) };
    }

    [Theory]
    [MemberData(nameof(ValidSigV4TracesConfigs))]
    public void ShouldEnableSigV4SpanExporterIfConfigIsCorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", new Plugin().ConfigureTracesOptions, expectSigning: true);
    }

    [Theory]
    [MemberData(nameof(InvalidSigV4TracesConfigs))]
    public void ShouldNotUseSigV4SpanExporterIfConfigIsIncorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", new Plugin().ConfigureTracesOptions, expectSigning: false);
    }

    // In Lambda, a custom traces endpoint disables the X-Ray UDP exporter. Per the OTLP exporter spec the
    // generic endpoint is the fallback for traces, and empty values are treated as unset, matching ADOT
    // Python, JavaScript, and Java.
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", null, false)]
    [InlineData(null, "", false)]
    [InlineData("", "", false)]
    [InlineData("http://my-collector:4318/v1/traces", null, true)]
    [InlineData(null, "http://my-collector:4318", true)]
    [InlineData("http://my-collector:4318/v1/traces", "", true)]
    [InlineData("", "http://my-collector:4318", true)]
    public void HasCustomTracesEndpointTreatsEmptyValuesAsUnset(string? tracesEndpoint, string? endpoint, bool expected)
    {
        Assert.Equal(expected, Plugin.HasCustomTracesEndpoint(tracesEndpoint, endpoint));
    }

    [Fact]
    public void ShouldPreserveUpstreamTraceAndBatchSettings()
    {
        var plugin = new Plugin();
        var options = new OtlpExporterOptions
        {
            Endpoint = Endpoint,
            Protocol = OtlpExportProtocol.HttpProtobuf,
            Headers = "x-trace-header=trace-value",
            TimeoutMilliseconds = 4321,
            Compression = OtlpExportCompression.GZip,
            ExportProcessorType = ExportProcessorType.Batch,
            BatchExportProcessorOptions = new BatchExportProcessorOptions<Activity>
            {
                MaxQueueSize = 32,
                MaxExportBatchSize = 4,
                ScheduledDelayMilliseconds = 12345,
                ExporterTimeoutMilliseconds = 6789,
            },
        };
        var batchOptions = options.BatchExportProcessorOptions;
        var originalFactory = options.HttpClientFactory;

        plugin.ConfigureTracesOptions(options);

        Assert.Equal(Endpoint, options.Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, options.Protocol);
        Assert.Equal("x-trace-header=trace-value", options.Headers);
        Assert.Equal(4321, options.TimeoutMilliseconds);
        Assert.Equal(OtlpExportCompression.GZip, options.Compression);
        Assert.Equal(ExportProcessorType.Batch, options.ExportProcessorType);
        Assert.Same(batchOptions, options.BatchExportProcessorOptions);
        Assert.Equal(32, batchOptions.MaxQueueSize);
        Assert.Equal(4, batchOptions.MaxExportBatchSize);
        Assert.Equal(12345, batchOptions.ScheduledDelayMilliseconds);
        Assert.Equal(6789, batchOptions.ExporterTimeoutMilliseconds);
        Assert.NotSame(originalFactory, options.HttpClientFactory);
        using var client = options.HttpClientFactory();
        Assert.Equal(TimeSpan.FromMilliseconds(4321), client.Timeout);
    }

    [Theory]
    [InlineData(OtlpExportProtocol.Grpc)]
    [InlineData((OtlpExportProtocol)byte.MaxValue)]
    public void ShouldThrowIfSpanExporterProtocolIsIncorrect(OtlpExportProtocol protocol)
    {
        var plugin = new Plugin();
        var options = new OtlpExporterOptions { Endpoint = Endpoint, Protocol = protocol };
        var originalFactory = options.HttpClientFactory;

        Assert.Throws<ArgumentException>(() => plugin.ConfigureTracesOptions(options));

        Assert.Equal(protocol, options.Protocol);
        Assert.Same(originalFactory, options.HttpClientFactory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    public void ShouldSignXRayExportsBasedOnTheEndpoint(string? sigV4Enabled)
    {
        var config = CreateSigV4TracesConfig(XRayEndpoint);
        config["OTEL_AWS_SIG_V4_ENABLED"] = sigV4Enabled;
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", new Plugin().ConfigureTracesOptions, expectSigning: true);
    }

    [Fact]
    public void ShouldDescribeBothSupportedConfigurationsWhenUsingTheSigV4Flag()
    {
        var plugin = new Plugin();
        var options = new OtlpExporterOptions { Endpoint = Endpoint, Protocol = OtlpExportProtocol.HttpProtobuf };
        var originalFactory = options.HttpClientFactory;
        using var output = new StringWriter();
        var originalOutput = Console.Out;

        Environment.SetEnvironmentVariable("OTEL_TRACES_EXPORTER", "none");
        Environment.SetEnvironmentVariable("OTEL_AWS_SIG_V4_ENABLED", "true");
        try
        {
            Console.SetOut(output);
            plugin.ConfigureTracesOptions(options);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        var warning = Assert.Single(output.ToString().Split(Environment.NewLine)
            .Where(line => line.Contains("OTEL_AWS_SIG_V4_ENABLED is deprecated", StringComparison.Ordinal)));
        Assert.Contains("will be ignored in future releases", warning);
        Assert.Contains("OTEL_TRACES_EXPORTER=none with OTEL_AWS_SIG_V4_ENABLED=true", warning);
        Assert.Contains("recommended OTEL_TRACES_EXPORTER=otlp", warning);
        Assert.Contains("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", warning);
        Assert.Equal("none", Environment.GetEnvironmentVariable("OTEL_TRACES_EXPORTER"));
        Assert.Equal("true", Environment.GetEnvironmentVariable("OTEL_AWS_SIG_V4_ENABLED"));
        Assert.NotSame(originalFactory, options.HttpClientFactory);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "http/protobuf")]
    [InlineData("http/protobuf", null)]
    [InlineData("http/protobuf", "grpc")]
    [InlineData(null, "grpc")]
    [InlineData("grpc", null)]
    [InlineData("grpc", "http/protobuf")]
    public void ShouldRetainTheNoneConfigurationAndItsProtocolSettings(string? traceProtocol, string? globalProtocol)
    {
        var plugin = new Plugin();
        using var provider = Sdk.CreateTracerProviderBuilder().Build();
        using var output = new StringWriter();
        var originalOutput = Console.Out;

        Environment.SetEnvironmentVariable("OTEL_TRACES_EXPORTER", "none");
        Environment.SetEnvironmentVariable("OTEL_AWS_SIG_V4_ENABLED", "true");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_PROTOCOL", traceProtocol);
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL", globalProtocol);
        try
        {
            Console.SetOut(output);
            plugin.TracerProviderInitialized(provider);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        var warnings = output.ToString().Split(Environment.NewLine)
            .Where(line => line.Contains("OTEL_AWS_SIG_V4_ENABLED is deprecated", StringComparison.Ordinal));
        var protocol = traceProtocol ?? globalProtocol;
        if (protocol == null || protocol == "http/protobuf")
        {
            Assert.Single(warnings);
        }
        else
        {
            Assert.Empty(warnings);
        }

        Assert.Equal("none", Environment.GetEnvironmentVariable("OTEL_TRACES_EXPORTER"));
        Assert.Equal("true", Environment.GetEnvironmentVariable("OTEL_AWS_SIG_V4_ENABLED"));
        Assert.Equal(traceProtocol, Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_PROTOCOL"));
        Assert.Equal(globalProtocol, Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_PROTOCOL"));
        Assert.True(provider.ForceFlush(5000));
    }

    private static Dictionary<string, string?> CreateSigV4TracesConfig(
        string? otelExporterOtlpTracesEndpoint,
        string? otelExporterOtlpTracesHeaders = null,
        string? otelExporterOtlpHeaders = null) => new()
    {
        ["OTEL_AWS_SIG_V4_ENABLED"] = null,
        ["OTEL_TRACES_EXPORTER"] = "otlp",
        ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = otelExporterOtlpTracesEndpoint,
        ["OTEL_EXPORTER_OTLP_TRACES_HEADERS"] = otelExporterOtlpTracesHeaders,
        ["OTEL_EXPORTER_OTLP_HEADERS"] = otelExporterOtlpHeaders,
    };

    private static Dictionary<string, string?> CreateEnvironment()
    {
        var environment = CreateSigV4TracesConfig(Endpoint.OriginalString);
        environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = null;
        environment["OTEL_EXPORTER_OTLP_TRACES_PROTOCOL"] = null;
        environment["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "false";
        environment["OTEL_AWS_DYNAMIC_INSTRUMENTATION_ENABLED"] = "false";
        environment["OTEL_AWS_SERVICE_EVENTS_ENABLED"] = "false";
        environment["AWS_LAMBDA_FUNCTION_NAME"] = null;
        return environment;
    }
}

/// <summary>
/// Validates SigV4 log exporter customization, preservation of upstream log settings, and console log output.
/// </summary>
[Collection("AWS credential providers")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class OtlpAwsLogRecordExporterConfigurationTests : PluginTests
{
    private const string CloudWatchLogsEndpoint = "https://logs.us-east-1.amazonaws.com/v1/logs";
    private const string InfoLogMessage = "console-info-log-test";
    private const string TraceLogInSpanMessage = "console-trace-log-in-span-test";
    private static readonly string[] ConsoleLogMessages = { InfoLogMessage, TraceLogInSpanMessage };
    private static readonly Uri Endpoint = new(CloudWatchLogsEndpoint);

    public OtlpAwsLogRecordExporterConfigurationTests()
        : base(CreateEnvironment())
    {
    }

    // configurePlugin calls the plugin's ConfigureLogsOptions hook for the given options.
    private delegate void ConfigureLogger(Action<object> configurePlugin, OpenTelemetryLoggerOptions options);

    public static IEnumerable<object[]> ValidSigV4LogsConfigs()
    {
        foreach (var endpoint in new[]
        {
            CloudWatchLogsEndpoint,
            "https://logs.eu-west-1.amazonaws.com/v1/logs",
            "https://logs.cn-north-1.amazonaws.com.cn/v1/logs",
            "https://logs.cn-northwest-1.amazonaws.com.cn/v1/logs",
            "https://LOGS.US-EAST-1.AMAZONAWS.COM/V1/LOGS",
            "https://LOGS.US-EAST-1.amazonaws.com/v1/logs",
            "https://logs.US-EAST-1.AMAZONAWS.com/v1/logs",
            "https://Logs.Us-East-1.amazonaws.com/v1/logs",
            "https://LoGs.Us-EaSt-1.AmAzOnAwS.cOm/V1/LoGs",
        })
        {
            yield return new object[] { CreateSigV4LogsConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: "x-test=value", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        foreach (var exporter in new string?[] { null, "otlp,console" })
        {
            var config = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
            config["OTEL_LOGS_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        foreach (var protocols in new (string? Logs, string? Global)[]
        {
            ("http/protobuf", null),
            (null, "http/protobuf"),
            ("http/protobuf", "grpc"),
        })
        {
            var config = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
            config["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = protocols.Logs;
            config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
            yield return new object[] { config };
        }
    }

    public static IEnumerable<object[]> InvalidSigV4LogsConfigs()
    {
        foreach (var endpoint in new[]
        {
            "http://localhost:4318/v1/logs",
            "http://logs.us-east-1.amazonaws.com/v1/logs",
            "ftp://logs.us-east-1.amazonaws.com/v1/logs",
            "https://log.us-east-1.amazonaws.com/v1/logs",
            "https://logging.us-east-1.amazonaws.com/v1/logs",
            "https://cloud-logs.us-east-1.amazonaws.com/v1/logs",
            "https://logs.amazonaws.com/v1/logs",
            "https://logs.us-east-1.amazon.com/v1/logs",
            "https://logs.us-east-1.aws.com/v1/logs",
            "https://logs.us_east_1.amazonaws.com/v1/logs",
            "https://logs.us.east.1.amazonaws.com/v1/logs",
            "https://logs.us-east-1.amazonaws.com/logs",
            "https://logs.us-east-1.amazonaws.com/v2/logs",
            "https://logs.us-east-1.amazonaws.com/v1/log",
            "https://logs.us-east-1.amazonaws.com/v1/logs/",
            "https://logs.us-east-1.amazonaws.com//v1/logs",
            "https://logs.us-east-1.amazonaws.com/v1//logs",
            "https://logs.us-east-1.amazonaws.com/v1/logs?param=value",
            "https://logs.us-east-1.amazonaws.com/v1/logs#fragment",
            "https://logs.us-east-1.amazonaws.com:443/v1/logs",
            "https:/logs.us-east-1.amazonaws.com/v1/logs",
            "https:://logs.us-east-1.amazonaws.com/v1/logs",
            "https://xray.us-east-1.amazonaws.com/v1/traces",
            "https://logs.cn-north-1.amazonaws.com.cn.evil/v1/logs",
            "https://logs.us-east-1.amazonaws.com.evil/v1/logs",
            "https://logs.cn-north-1.amazonaws.cn/v1/logs",
            "https://logs.us-east-1.amazonaws.com/v1/traces",
            "https://xray.us-east-1.amazonaws.com/v1/logs",
            "https://example.com/v1/logs",
        })
        {
            yield return new object[] { CreateSigV4LogsConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: "Authorization=Bearer%20test-token") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: string.Empty, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4LogsConfig(CloudWatchLogsEndpoint, otelExporterOtlpLogsHeaders: " ", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        foreach (var exporter in new[] { "console", "none", "zipkin" })
        {
            var config = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
            config["OTEL_LOGS_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        foreach (var protocols in new (string? Logs, string? Global)[]
        {
            ("grpc", null),
            (null, "grpc"),
            ("grpc", "http/protobuf"),
            ("http/json", null),
        })
        {
            var config = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
            config["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = protocols.Logs;
            config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
            yield return new object[] { config };
        }

        yield return new object[] { CreateSigV4LogsConfig(null) };
    }

    [Theory]
    [MemberData(nameof(ValidSigV4LogsConfigs))]
    public void ShouldEnableSigV4LogExporterIfConfigIsCorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", new Plugin().ConfigureLogsOptions, expectSigning: true);
    }

    [Theory]
    [MemberData(nameof(InvalidSigV4LogsConfigs))]
    public void ShouldNotUseSigV4LogExporterIfConfigIsIncorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", new Plugin().ConfigureLogsOptions, expectSigning: false);
    }

    [Theory]
    [InlineData(ExportProcessorType.Simple)]
    [InlineData(ExportProcessorType.Batch)]
    public void ShouldPreserveUpstreamLogAndBatchSettings(ExportProcessorType processorType)
    {
        var plugin = new Plugin();
        var clientCount = 0;
        OtlpExporterOptions? configuredOptions = null;
        LogRecordExportProcessorOptions? configuredProcessorOptions = null;
        BatchExportLogRecordProcessorOptions? batchOptions = null;

        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_LOGS_HEADERS", "x-environment-header=environment-value");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_LOGS_TIMEOUT", "5432");
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddOpenTelemetry(options =>
        {
            plugin.ConfigureLogsOptions(options);
            options.AddOtlpExporter((exporterOptions, processorOptions) =>
            {
                exporterOptions.Endpoint = Endpoint;
                exporterOptions.Protocol = OtlpExportProtocol.HttpProtobuf;
                exporterOptions.Headers = "x-aws-log-group=test-group,x-aws-log-stream=test-stream,x-log-header=log-value";
                exporterOptions.TimeoutMilliseconds = 4321;
                exporterOptions.Compression = OtlpExportCompression.GZip;
                processorOptions.ExportProcessorType = processorType;
                processorOptions.BatchExportProcessorOptions = new BatchExportLogRecordProcessorOptions
                {
                    MaxQueueSize = 32,
                    MaxExportBatchSize = 4,
                    ScheduledDelayMilliseconds = 12345,
                    ExporterTimeoutMilliseconds = 6789,
                };
                batchOptions = processorOptions.BatchExportProcessorOptions;
                var originalFactory = exporterOptions.HttpClientFactory;

                plugin.ConfigureLogsOptions(exporterOptions);

                Assert.NotSame(originalFactory, exporterOptions.HttpClientFactory);
                var signingFactory = exporterOptions.HttpClientFactory;
                exporterOptions.HttpClientFactory = () =>
                {
                    clientCount++;
                    var client = signingFactory();
                    Assert.Equal(TimeSpan.FromMilliseconds(4321), client.Timeout);
                    return client;
                };
                configuredOptions = exporterOptions;
                configuredProcessorOptions = processorOptions;
            });
        }));

        loggerFactory.CreateLogger("SigV4.Logs.Configuration.Tests");

        Assert.NotNull(configuredOptions);
        Assert.Equal(Endpoint, configuredOptions.Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, configuredOptions.Protocol);
        Assert.Equal("x-aws-log-group=test-group,x-aws-log-stream=test-stream,x-log-header=log-value", configuredOptions.Headers);
        Assert.Equal(4321, configuredOptions.TimeoutMilliseconds);
        Assert.Equal(OtlpExportCompression.GZip, configuredOptions.Compression);
        Assert.NotNull(configuredProcessorOptions);
        Assert.Equal(processorType, configuredProcessorOptions.ExportProcessorType);
        Assert.Same(batchOptions, configuredProcessorOptions.BatchExportProcessorOptions);
        Assert.NotNull(batchOptions);
        Assert.Equal(32, batchOptions.MaxQueueSize);
        Assert.Equal(4, batchOptions.MaxExportBatchSize);
        Assert.Equal(12345, batchOptions.ScheduledDelayMilliseconds);
        Assert.Equal(6789, batchOptions.ExporterTimeoutMilliseconds);
        Assert.Equal(1, clientCount);
        Assert.Equal("otlp", Environment.GetEnvironmentVariable("OTEL_LOGS_EXPORTER"));
        Assert.Equal("x-environment-header=environment-value", Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_LOGS_HEADERS"));
        Assert.Equal("5432", Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_LOGS_TIMEOUT"));
    }

    [Theory]
    [InlineData(OtlpExportProtocol.Grpc)]
    [InlineData((OtlpExportProtocol)byte.MaxValue)]
    public void ShouldThrowIfLogExporterProtocolIsIncorrect(OtlpExportProtocol protocol)
    {
        var options = new OtlpExporterOptions { Endpoint = Endpoint, Protocol = protocol };
        var originalFactory = options.HttpClientFactory;

        Assert.Throws<ArgumentException>(() => new Plugin().ConfigureLogsOptions(options));

        Assert.Equal(protocol, options.Protocol);
        Assert.Same(originalFactory, options.HttpClientFactory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    public void ShouldSignCloudWatchLogsExportsBasedOnTheEndpoint(string? sigV4Enabled)
    {
        var config = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
        config["OTEL_AWS_SIG_V4_ENABLED"] = sigV4Enabled;
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", new Plugin().ConfigureLogsOptions, expectSigning: true);
    }

    [Theory]
    [InlineData(true, "console", false)]
    [InlineData(true, "console,otlp", false)]
    [InlineData(true, "otlp,console", false)]
    [InlineData(false, "console", true)]
    [InlineData(false, "console,otlp", true)]
    public void ShouldPrintUpstreamConsoleLogsOnlyOutsideLambda(bool isLambda, string exporters, bool expectPrinted)
    {
        var output = LogWithPlugin(isLambda, exporters, (configurePlugin, options) =>
            options.AddConsoleExporter(consoleOptions => configurePlugin(consoleOptions)));

        Assert.All(ConsoleLogMessages, message => Assert.Equal(expectPrinted, output.Contains(message)));
    }

    [Theory]
    [InlineData(true, "console", true)]
    [InlineData(true, "console,otlp", true)]
    [InlineData(true, "otlp,console", true)]
    [InlineData(true, "otlp", false)]
    [InlineData(true, "none", false)]
    [InlineData(true, null, false)]
    [InlineData(false, "console", false)]
    public void ShouldPrintCompactConsoleLogsOnlyInLambdaWithConsoleExporter(bool isLambda, string? exporters, bool expectPrinted)
    {
        var output = LogWithPlugin(isLambda, exporters, (configurePlugin, options) => configurePlugin(options));

        Assert.All(ConsoleLogMessages, message => Assert.Equal(expectPrinted, output.Contains(message)));
    }

    [Theory]
    [InlineData("console")]
    [InlineData("console,otlp")]
    [InlineData("otlp,console")]
    [InlineData("otlp, console")]
    public void ShouldPrintEachLogOnceInLambda(string exporters)
    {
        // Mirrors upstream: logger options hook first, then the console exporter if upstream's parsing (no trim) selects it.
        var output = LogWithPlugin(isLambda: true, exporters, (configurePlugin, options) =>
        {
            configurePlugin(options);
            if (exporters.Split(',').Contains("console"))
            {
                options.AddConsoleExporter(consoleOptions => configurePlugin(consoleOptions));
            }
        });

        var lines = output.Split('\n');
        Assert.All(ConsoleLogMessages, message => Assert.Single(lines, line => line.Contains(message)));
    }

    // Loads a fresh copy of the plugin so its cached Lambda check sees AWS_LAMBDA_FUNCTION_NAME. Returns stdout before
    // shutdown, since Lambda can freeze the function before buffered logs are written.
    private static string LogWithPlugin(bool isLambda, string? exporters, ConfigureLogger configure)
    {
        ApplyConfiguration(new Dictionary<string, string?>
        {
            ["AWS_LAMBDA_FUNCTION_NAME"] = isLambda ? "test-function" : null,
            ["OTEL_LOGS_EXPORTER"] = exporters,
        });
        var context = new AssemblyLoadContext(nameof(LogWithPlugin), isCollectible: true);
        var originalOut = Console.Out;
        var output = new StringWriter();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Plugin).Assembly.Location);

            var isLambdaEnvironment = assembly.GetType(typeof(AwsSpanProcessingUtil).FullName!)!.GetMethod(
                nameof(AwsSpanProcessingUtil.IsLambdaEnvironment), BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            Assert.True(
                Equals(isLambda, isLambdaEnvironment.Invoke(null, null)),
                "Lambda detection moved out of the plugin assembly.");

            var pluginType = assembly.GetType(typeof(Plugin).FullName!)!;
            var plugin = Activator.CreateInstance(pluginType);
            void ConfigurePlugin(object options)
            {
                var hook = typeof(IConfigureLogsOptions<>).MakeGenericType(options.GetType());
                if (hook.IsInstanceOfType(plugin))
                {
                    hook.GetMethod(nameof(Plugin.ConfigureLogsOptions))!.Invoke(plugin, new[] { options });
                }
            }

            Console.SetOut(output);
            using var loggerFactory = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(LogLevel.Trace)
                .AddOpenTelemetry(options => configure(ConfigurePlugin, options)));
            loggerFactory.CreateLogger("test").LogInformation(InfoLogMessage);
            using (new Activity("invocation").Start())
            {
                loggerFactory.CreateLogger("Microsoft.Extensions.Hosting").LogTrace(TraceLogInSpanMessage);
            }

            return output.ToString();
        }
        finally
        {
            Console.SetOut(originalOut);
            context.Unload();
        }
    }

    private static Dictionary<string, string?> CreateSigV4LogsConfig(
        string? otelExporterOtlpLogsEndpoint,
        string? otelExporterOtlpLogsHeaders = null,
        string? otelExporterOtlpHeaders = null) => new()
    {
        ["OTEL_AWS_SIG_V4_ENABLED"] = null,
        ["OTEL_LOGS_EXPORTER"] = "otlp",
        ["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"] = otelExporterOtlpLogsEndpoint,
        ["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = otelExporterOtlpLogsHeaders,
        ["OTEL_EXPORTER_OTLP_HEADERS"] = otelExporterOtlpHeaders,
    };

    private static Dictionary<string, string?> CreateEnvironment()
    {
        var environment = CreateSigV4LogsConfig(CloudWatchLogsEndpoint);
        environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = null;
        environment["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"] = null;
        environment["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = null;
        environment["OTEL_EXPORTER_OTLP_LOGS_TIMEOUT"] = null;
        environment["AWS_LAMBDA_FUNCTION_NAME"] = null;
        return environment;
    }
}

/// <summary>
/// Validates SigV4 metric exporter customization and preservation of upstream metric reader settings.
/// </summary>
[Collection("AWS credential providers")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class OtlpAwsMetricExporterConfigurationTests : PluginTests
{
    private const string CloudWatchMetricsEndpoint = "https://monitoring.us-east-1.amazonaws.com/v1/metrics";
    private static readonly Uri Endpoint = new(CloudWatchMetricsEndpoint);

    public OtlpAwsMetricExporterConfigurationTests()
        : base(CreateEnvironment())
    {
    }

    public static IEnumerable<object[]> ValidSigV4MetricsConfigs()
    {
        foreach (var endpoint in new[]
        {
            CloudWatchMetricsEndpoint,
            "https://monitoring.cn-north-1.amazonaws.com.cn/v1/metrics",
            "https://monitoring.cn-northwest-1.amazonaws.com.cn/v1/metrics",
            "https://MONITORING.US-EAST-1.AMAZONAWS.COM/V1/METRICS",
            "https://MONITORING.US-EAST-1.amazonaws.com/v1/metrics",
            "https://monitoring.US-EAST-1.AMAZONAWS.com/v1/metrics",
            "https://Monitoring.Us-East-1.amazonaws.com/v1/metrics",
            "https://MoNiToRiNg.Us-EaSt-1.AmAzOnAwS.cOm/V1/MeTrIcS",
        })
        {
            yield return new object[] { CreateSigV4MetricsConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: "x-test=value", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        foreach (var exporter in new string?[] { null, "otlp,console" })
        {
            var config = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
            config["OTEL_METRICS_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        foreach (var protocols in new (string? Metrics, string? Global)[]
        {
            ("http/protobuf", null),
            (null, "http/protobuf"),
            ("http/protobuf", "grpc"),
        })
        {
            var config = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
            config["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"] = protocols.Metrics;
            config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
            yield return new object[] { config };
        }
    }

    public static IEnumerable<object[]> InvalidSigV4MetricsConfigs()
    {
        foreach (var endpoint in new[]
        {
            "http://localhost:4318/v1/metrics",
            "http://monitoring.us-east-1.amazonaws.com/v1/metrics",
            "ftp://monitoring.us-east-1.amazonaws.com/v1/metrics",
            "https://metric.us-east-1.amazonaws.com/v1/metrics",
            "https://metrics.us-east-1.amazonaws.com/v1/metrics",
            "https://cloud-metrics.us-east-1.amazonaws.com/v1/metrics",
            "https://monitoring.amazonaws.com/v1/metrics",
            "https://monitoring.us-east-1.amazon.com/v1/metrics",
            "https://monitoring.us-east-1.aws.com/v1/metrics",
            "https://monitoring.us_east_1.amazonaws.com/v1/metrics",
            "https://monitoring.us.east.1.amazonaws.com/v1/metrics",
            "https://monitoring.us-east-1.amazonaws.com/metrics",
            "https://monitoring.us-east-1.amazonaws.com/v2/metrics",
            "https://monitoring.us-east-1.amazonaws.com/v1/metric",
            "https://monitoring.us-east-1.amazonaws.com/v1/metrics/",
            "https://monitoring.us-east-1.amazonaws.com//v1/metrics",
            "https://monitoring.us-east-1.amazonaws.com/v1//metrics",
            "https://monitoring.us-east-1.amazonaws.com/v1/metrics?param=value",
            "https://monitoring.us-east-1.amazonaws.com/v1/metrics#fragment",
            "https://monitoring.us-east-1.amazonaws.com:443/v1/metrics",
            "https:/monitoring.us-east-1.amazonaws.com/v1/metrics",
            "https:://monitoring.us-east-1.amazonaws.com/v1/metrics",
            "https://xray.us-east-1.amazonaws.com/v1/traces",
            "https://logs.us-east-1.amazonaws.com/v1/logs",
            "https://monitoring.cn-north-1.amazonaws.com.cn.evil/v1/metrics",
            "https://monitoring.cn-north-1.amazonaws.cn/v1/metrics",
            "http://monitoring.cn-north-1.amazonaws.com.cn/v1/metrics",
        })
        {
            yield return new object[] { CreateSigV4MetricsConfig(endpoint) };
        }

        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: "Authorization=Bearer%20test-token") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: "Authorization=Bearer%20test-token", otelExporterOtlpHeaders: "x-test=value") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: string.Empty, otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };
        yield return new object[] { CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint, otelExporterOtlpMetricsHeaders: " ", otelExporterOtlpHeaders: "Authorization=Bearer%20global-token") };

        foreach (var exporter in new[] { "console", "none", "prometheus" })
        {
            var config = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
            config["OTEL_METRICS_EXPORTER"] = exporter;
            yield return new object[] { config };
        }

        foreach (var protocols in new (string? Metrics, string? Global)[]
        {
            ("grpc", null),
            (null, "grpc"),
            ("grpc", "http/protobuf"),
            ("http/json", null),
        })
        {
            var config = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
            config["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"] = protocols.Metrics;
            config["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocols.Global;
            yield return new object[] { config };
        }

        yield return new object[] { CreateSigV4MetricsConfig(null) };
    }

    [Theory]
    [MemberData(nameof(ValidSigV4MetricsConfigs))]
    public void ShouldEnableSigV4MetricExporterIfConfigIsCorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", new Plugin().ConfigureMetricsOptions, expectSigning: true);
    }

    [Theory]
    [MemberData(nameof(InvalidSigV4MetricsConfigs))]
    public void ShouldNotUseSigV4MetricExporterIfConfigIsIncorrect(Dictionary<string, string?> config)
    {
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", new Plugin().ConfigureMetricsOptions, expectSigning: false);
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public void ShouldPreserveUpstreamMetricAndReaderSettings(MetricReaderTemporalityPreference temporality)
    {
        var plugin = new Plugin();
        var clientCount = 0;
        OtlpExporterOptions? configuredOptions = null;
        MetricReaderOptions? configuredReaderOptions = null;
        PeriodicExportingMetricReaderOptions? periodicReaderOptions = null;

        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_HEADERS", "x-environment-header=environment-value");
        Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_TIMEOUT", "5432");
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddOtlpExporter((exporterOptions, readerOptions) =>
            {
                exporterOptions.Endpoint = Endpoint;
                exporterOptions.Protocol = OtlpExportProtocol.HttpProtobuf;
                exporterOptions.Headers = "x-metric-header=metric-value";
                exporterOptions.TimeoutMilliseconds = 4321;
                exporterOptions.Compression = OtlpExportCompression.GZip;
                readerOptions.TemporalityPreference = temporality;
                readerOptions.PeriodicExportingMetricReaderOptions = new PeriodicExportingMetricReaderOptions
                {
                    ExportIntervalMilliseconds = 12345,
                    ExportTimeoutMilliseconds = 6789,
                };
                periodicReaderOptions = readerOptions.PeriodicExportingMetricReaderOptions;
                var originalFactory = exporterOptions.HttpClientFactory;

                plugin.ConfigureMetricsOptions(exporterOptions);

                Assert.NotSame(originalFactory, exporterOptions.HttpClientFactory);
                var signingFactory = exporterOptions.HttpClientFactory;
                exporterOptions.HttpClientFactory = () =>
                {
                    clientCount++;
                    var client = signingFactory();
                    Assert.Equal(TimeSpan.FromMilliseconds(4321), client.Timeout);
                    return client;
                };
                configuredOptions = exporterOptions;
                configuredReaderOptions = readerOptions;
            })
            .Build();

        Assert.NotNull(configuredOptions);
        Assert.Equal(Endpoint, configuredOptions.Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, configuredOptions.Protocol);
        Assert.Equal("x-metric-header=metric-value", configuredOptions.Headers);
        Assert.Equal(4321, configuredOptions.TimeoutMilliseconds);
        Assert.Equal(OtlpExportCompression.GZip, configuredOptions.Compression);
        Assert.NotNull(configuredReaderOptions);
        Assert.Equal(temporality, configuredReaderOptions.TemporalityPreference);
        Assert.Same(periodicReaderOptions, configuredReaderOptions.PeriodicExportingMetricReaderOptions);
        Assert.NotNull(periodicReaderOptions);
        Assert.Equal(12345, periodicReaderOptions.ExportIntervalMilliseconds);
        Assert.Equal(6789, periodicReaderOptions.ExportTimeoutMilliseconds);
        Assert.Equal(1, clientCount);
        Assert.Equal("otlp", Environment.GetEnvironmentVariable("OTEL_METRICS_EXPORTER"));
        Assert.Equal("x-environment-header=environment-value", Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_HEADERS"));
        Assert.Equal("5432", Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_TIMEOUT"));
    }

    [Theory]
    [InlineData(OtlpExportProtocol.Grpc)]
    [InlineData((OtlpExportProtocol)byte.MaxValue)]
    public void ShouldThrowIfMetricExporterProtocolIsIncorrect(OtlpExportProtocol protocol)
    {
        var options = new OtlpExporterOptions { Endpoint = Endpoint, Protocol = protocol };
        var originalFactory = options.HttpClientFactory;

        Assert.Throws<ArgumentException>(() => new Plugin().ConfigureMetricsOptions(options));

        Assert.Equal(protocol, options.Protocol);
        Assert.Same(originalFactory, options.HttpClientFactory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    public void ShouldSignCloudWatchMetricsExportsBasedOnTheEndpoint(string? sigV4Enabled)
    {
        var config = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
        config["OTEL_AWS_SIG_V4_ENABLED"] = sigV4Enabled;
        CustomizeExporterTest(config, "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", new Plugin().ConfigureMetricsOptions, expectSigning: true);
    }

    private static Dictionary<string, string?> CreateSigV4MetricsConfig(
        string? otelExporterOtlpMetricsEndpoint,
        string? otelExporterOtlpMetricsHeaders = null,
        string? otelExporterOtlpHeaders = null) => new()
    {
        ["OTEL_AWS_SIG_V4_ENABLED"] = null,
        ["OTEL_METRICS_EXPORTER"] = "otlp",
        ["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = otelExporterOtlpMetricsEndpoint,
        ["OTEL_EXPORTER_OTLP_METRICS_HEADERS"] = otelExporterOtlpMetricsHeaders,
        ["OTEL_EXPORTER_OTLP_HEADERS"] = otelExporterOtlpHeaders,
    };

    private static Dictionary<string, string?> CreateEnvironment()
    {
        var environment = CreateSigV4MetricsConfig(CloudWatchMetricsEndpoint);
        environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = null;
        environment["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"] = null;
        environment["OTEL_EXPORTER_OTLP_METRICS_HEADERS"] = null;
        environment["OTEL_EXPORTER_OTLP_METRICS_TIMEOUT"] = null;
        environment["AWS_LAMBDA_FUNCTION_NAME"] = null;
        return environment;
    }
}
