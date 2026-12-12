// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Reflection;
using AWS.OpenTelemetry.CloudWatchPluginOtel;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// Builds the tracer and meter providers the way the upstream automatic instrumentation does (plugin
/// callbacks before and after the environment configuration, the OTLP exporters configured through
/// the plugin's options callbacks), with two in-process OTLP/HTTP receivers standing in for the
/// CloudWatch agent's Application Signals port (:4316) and its OTLP port (:4318). Sends five SERVER
/// spans, two of them faults, and checks which receiver gets which metrics and traces per mode.
/// </summary>
[Collection(CloudWatchApmModeTestCollection.Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class CloudWatchApmModeExportTests
{
    private const string ApplicationSignalsScope = "AwsSpanMetricsProcessor";
    private const string SpanMetricsScope = "cloudwatch.plugin.otel.span_metrics";
    private const string SpanMetricsMarker = "aws.otel.span.metrics.schema";
    private const int SpanCount = 5;
    private const int FaultCount = 2;
    private const string RuntimeMeterName = "OpenTelemetry.Instrumentation.Runtime";

    [Fact]
    public void V1SendsOnlyApplicationSignalsMetrics()
    {
        // The launch scripts default OTEL_METRICS_EXPORTER to none in v1.
        var result = Run(mode: null, metricsExporter: "none");

        AssertApplicationSignalsMetrics(result.Port4316);
        Assert.Empty(result.Port4318.MetricsRequests);
        Assert.Equal(new[] { ApplicationSignalsScope }, result.Port4316.MetricScopes);
        Assert.Equal(SpanCount, result.Port4316.Spans.Count);
        Assert.Empty(result.Port4318.Spans);
        Assert.All(result.Port4316.Spans, span => Assert.DoesNotContain(span.Attributes, attribute => attribute.Key == SpanMetricsMarker));
        Assert.False(result.Claimed);
    }

    [Fact]
    public void V1RegistersNoSpanMetricsEvenWithAnOtlpMetricsExporter()
    {
        var result = Run(mode: "v1", metricsExporter: "otlp");

        AssertApplicationSignalsMetrics(result.Port4316);
        Assert.DoesNotContain(SpanMetricsScope, result.Port4318.MetricScopes);
        Assert.DoesNotContain(SpanMetricsScope, result.Port4316.MetricScopes);
        Assert.All(result.Port4316.Spans, span => Assert.DoesNotContain(span.Attributes, attribute => attribute.Key == SpanMetricsMarker));
        Assert.False(result.Claimed);
    }

    [Theory]
    [InlineData("dual", true)]
    [InlineData("v2", false)]
    public void ApplicationSignalsRuntimeMetricsGoToTheApplicationSignalsEndpointOnlyInDual(string mode, bool expectOn4316)
    {
        var result = Run(mode: mode, metricsExporter: null, runtimeMetrics: true);

        Assert.Equal(expectOn4316, result.Port4316.MetricScopes.Contains(RuntimeMeterName));

        // The standard OTLP metrics exporter (:4318) carries them in both modes.
        Assert.Contains(RuntimeMeterName, result.Port4318.MetricScopes);
    }

    [Fact]
    public void DualKeepsSpanMetricsWhenTheRuntimeMetricsFilterIsInstalled()
    {
        // "otlp,none" enables the OTLP exporter upstream, and the "none" installs the Application
        // Signals runtime metrics filter, which must not drop the span metrics.
        var result = Run(mode: "dual", metricsExporter: "otlp,none", runtimeMetrics: true);

        AssertSpanMetrics(result.Port4318);
        Assert.Contains(RuntimeMeterName, result.Port4316.MetricScopes);
    }

    [Fact]
    public void ExplicitV1MatchesUnsetMode()
    {
        var unset = Run(mode: null, metricsExporter: "none");
        var v1 = Run(mode: "v1", metricsExporter: "none");

        Assert.Equal(unset.Port4316.MetricScopes, v1.Port4316.MetricScopes);
        Assert.Equal(unset.Port4316.Spans.Count, v1.Port4316.Spans.Count);
        Assert.Equal(unset.SamplerType, v1.SamplerType);
        Assert.Empty(v1.Port4318.MetricsRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DualSendsBothMetricSets(bool standalonePluginAlsoListed)
    {
        var result = Run(mode: "dual", metricsExporter: null, standalonePluginAlsoListed: standalonePluginAlsoListed);

        AssertApplicationSignalsMetrics(result.Port4316);
        Assert.Equal(new[] { ApplicationSignalsScope }, result.Port4316.MetricScopes);

        // Exactly one span metrics processor, also with the standalone plugin listed.
        AssertSpanMetrics(result.Port4318);
        Assert.DoesNotContain(ApplicationSignalsScope, result.Port4318.MetricScopes);

        // Traces stay on the Application Signals endpoint (:4316) and carry the span metrics marker.
        Assert.Equal(SpanCount, result.Port4316.Spans.Count);
        Assert.Empty(result.Port4318.Spans);
        Assert.All(result.Port4316.Spans, span => Assert.Contains(span.Attributes, attribute => attribute.Key == SpanMetricsMarker && attribute.Value.StringValue == "v1"));

        // With the standalone plugin, it keeps the sampler (the test pins the distribution's before the
        // plugin runs). Without it, TheDistributionSamplerReplacesTheOneThePluginRegistrationSets covers
        // the distribution's own ordering.
        if (standalonePluginAlsoListed)
        {
            Assert.Equal(typeof(Plugin).Assembly, result.SamplerType.Assembly);
        }

        Assert.True(result.Claimed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V2SendsOnlySpanMetrics(bool standalonePluginAlsoListed)
    {
        var result = Run(mode: "v2", metricsExporter: null, standalonePluginAlsoListed: standalonePluginAlsoListed);

        Assert.Empty(result.Port4316.MetricsRequests);
        AssertSpanMetrics(result.Port4318);
        Assert.DoesNotContain(ApplicationSignalsScope, result.Port4318.MetricScopes);
        Assert.Equal(SpanCount, result.Port4318.Spans.Count);
        Assert.Empty(result.Port4316.Spans);

        // V2 keeps the aws.* span attributes for the service map and trace views.
        Assert.All(result.Port4318.Spans, span =>
        {
            Assert.Contains(span.Attributes, attribute => attribute.Key == SpanMetricsMarker);
            Assert.Contains(span.Attributes, attribute => attribute.Key == "aws.local.service");
        });
        if (standalonePluginAlsoListed)
        {
            Assert.Equal(typeof(Plugin).Assembly, result.SamplerType.Assembly);
        }
    }

    [Theory]
    [InlineData("dual")]
    [InlineData("v2")]
    public void ExplicitNoneKeepsSpanMetricsOff(string mode)
    {
        var result = Run(mode: mode, metricsExporter: "none");

        Assert.Empty(result.Port4318.MetricsRequests);
        var spans = mode == "v2" ? result.Port4318.Spans : result.Port4316.Spans;
        Assert.Equal(SpanCount, spans.Count);

        // No marker: the CloudWatch backend still derives the metrics for these spans.
        Assert.All(spans, span => Assert.DoesNotContain(span.Attributes, attribute => attribute.Key == SpanMetricsMarker));
        if (mode == "dual")
        {
            AssertApplicationSignalsMetrics(result.Port4316);
        }
        else
        {
            Assert.Empty(result.Port4316.MetricsRequests);
        }
    }

    [Fact]
    public void V1WithTheStandalonePluginKeepsWorking()
    {
        // v1 with a host that does load the standalone plugin (the shipped automatic instrumentation
        // skips it because it is not an IPlugin): the switch stays off and the plugin works as before.
        var result = Run(mode: null, metricsExporter: "otlp", standalonePluginAlsoListed: true);

        AssertApplicationSignalsMetrics(result.Port4316);
        AssertSpanMetrics(result.Port4318);
        Assert.False(result.Claimed);
    }

    [Theory]
    [InlineData("dual")]
    [InlineData("v2")]
    public void TheDistributionSamplerReplacesTheOneThePluginRegistrationSets(string mode)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["CLOUDWATCH_APM_MODE"] = mode,
        });
        var plugin = new Plugin();
        plugin.Initializing();

        // The span metrics registration (BeforeConfigureTracerProvider) sets the plugin's sampler
        // wrapper; the distribution's AfterConfigureTracerProvider must win.
        var builder = plugin.BeforeConfigureTracerProvider(Sdk.CreateTracerProviderBuilder());
        builder = plugin.AfterConfigureTracerProvider(builder);
        using var provider = builder.Build()!;

        Assert.IsType<AlwaysRecordSampler>(GetSampler(provider));
    }

    private static void AssertApplicationSignalsMetrics(FakeOtlpHttpReceiver receiver)
    {
        var latency = receiver.Metrics(ApplicationSignalsScope, "Latency").ToList();
        Assert.NotEmpty(latency);
        Assert.Equal(SpanCount, latency.Sum(metric => HistogramCount(metric)));
        var fault = receiver.Metrics(ApplicationSignalsScope, "Fault").ToList();
        Assert.Equal(FaultCount, fault.Sum(metric => HistogramSum(metric)));
    }

    private static void AssertSpanMetrics(FakeOtlpHttpReceiver receiver)
    {
        Assert.Contains(SpanMetricsScope, receiver.MetricScopes);

        // Cumulative (the OTLP exporter's default): the latest export holds the totals.
        var calls = receiver.LatestMetrics(SpanMetricsScope, "traces.span.metrics.calls").ToList();
        Assert.NotEmpty(calls);
        Assert.Equal(SpanCount, calls.SelectMany(metric => metric.Sum.DataPoints).Sum(point => point.AsInt));
        var faults = calls.SelectMany(metric => metric.Sum.DataPoints)
            .Where(point => point.Attributes.Any(attribute => attribute.Key == "status.code" && attribute.Value.StringValue == "ERROR"))
            .Sum(point => point.AsInt);
        Assert.Equal(FaultCount, faults);
        var duration = receiver.LatestMetrics(SpanMetricsScope, "traces.span.metrics.duration").ToList();
        Assert.Equal(SpanCount, duration.SelectMany(metric => metric.Histogram.DataPoints).Sum(point => (long)point.Count));
    }

    private static long HistogramCount(global::OpenTelemetry.Proto.Metrics.V1.Metric metric) =>
        (metric.Histogram?.DataPoints.Sum(point => (long)point.Count) ?? 0)
        + (metric.ExponentialHistogram?.DataPoints.Sum(point => (long)point.Count) ?? 0);

    private static double HistogramSum(global::OpenTelemetry.Proto.Metrics.V1.Metric metric) =>
        (metric.Histogram?.DataPoints.Sum(point => point.Sum) ?? 0)
        + (metric.ExponentialHistogram?.DataPoints.Sum(point => point.Sum) ?? 0);

    private static RunResult Run(string? mode, string? metricsExporter, bool standalonePluginAlsoListed = false, bool runtimeMetrics = false)
    {
        var port4316 = new FakeOtlpHttpReceiver(":4316");
        var port4318 = new FakeOtlpHttpReceiver(":4318");
        var sourceName = "apm-mode-export-" + Guid.NewGuid().ToString("N");
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["OTEL_AWS_APPLICATION_SIGNALS_RUNTIME_ENABLED"] = runtimeMetrics ? "true" : "false",
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_METRICS_EXPORTER"] = metricsExporter,
            ["OTEL_SERVICE_NAME"] = "apm-mode-export-test",

            // As the launch scripts set them; the generic endpoint is the Application Signals port.
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = port4316.BaseUrl,
            ["OTEL_AWS_APPLICATION_SIGNALS_EXPORTER_ENDPOINT"] = port4316.MetricsUrl,

            // The mode defaults point at localhost:4318, which a test cannot bind reliably, so these
            // stand in for them (the defaults themselves are covered by CloudWatchApmModeTests).
            ["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = port4318.MetricsUrl,
            ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = mode == "v2" ? port4318.TracesUrl : port4316.TracesUrl,
            ["OTEL_DOTNET_AUTO_PLUGINS"] = standalonePluginAlsoListed
                ? "AWS.Distro.OpenTelemetry.AutoInstrumentation.Plugin, AWS.Distro.OpenTelemetry.AutoInstrumentation:"
                    + "AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin, AWS.OpenTelemetry.CloudWatchPluginOtel"
                : null,
        });

        try
        {
            // A host that loads the standalone plugin calls every plugin in OTEL_DOTNET_AUTO_PLUGINS
            // order, the distribution first. (The shipped automatic instrumentation skips it.)
            var plugin = new Plugin();
            var standalone = standalonePluginAlsoListed ? new CloudWatchPlugin() : null;
            plugin.Initializing();

            Type samplerType;
            using (var tracerProvider = BuildTracerProvider(plugin, standalone, sourceName, out samplerType))
            using (var meterProvider = BuildMeterProvider(plugin, standalone, metricsExporter, runtimeMetrics))
            {
                using (var source = new ActivitySource(sourceName))
                {
                    for (var i = 0; i < SpanCount; i++)
                    {
                        var fault = i < FaultCount;
                        using var activity = source.StartActivity("GET /hello", ActivityKind.Server);
                        Assert.NotNull(activity);
                        activity.SetTag("http.request.method", "GET");
                        activity.SetTag("http.route", "/hello");
                        activity.SetTag("http.response.status_code", fault ? 500 : 200);
                        if (fault)
                        {
                            activity.SetStatus(ActivityStatusCode.Error);
                        }
                    }
                }

                if (runtimeMetrics)
                {
                    // Stands in for the runtime instrumentation upstream adds to the meter provider.
                    using var runtimeMeter = new System.Diagnostics.Metrics.Meter(RuntimeMeterName);
                    runtimeMeter.CreateCounter<long>("process.runtime.dotnet.gc.collections.count").Add(1);
                    meterProvider?.ForceFlush(10000);
                }

                // Flushes the trace exporter and, through AwsSpanMetricsProcessor, the Application
                // Signals meter provider.
                Assert.True(tracerProvider.ForceFlush(10000));
                meterProvider?.ForceFlush(10000);
            }

            return new RunResult(port4316, port4318, samplerType, CloudWatchSpanMetricsWiring.IsClaimed);
        }
        finally
        {
            port4316.Dispose();
            port4318.Dispose();
        }
    }

    private static TracerProvider BuildTracerProvider(Plugin plugin, CloudWatchPlugin? standalone, string sourceName, out Type samplerType)
    {
        var builder = Sdk.CreateTracerProviderBuilder();
        builder = plugin.BeforeConfigureTracerProvider(builder);
        builder.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("apm-mode-export-test"));
        builder.AddSource(sourceName);

        // UseEnvironmentVariables: the OTLP trace exporter. Upstream always sets the protocol and
        // copies only the signal-specific endpoint, then calls the plugins' options callbacks.
        builder.AddOtlpExporter(options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT")!);
            plugin.ConfigureTracesOptions(options);
        });

        builder = plugin.AfterConfigureTracerProvider(builder);

        // SamplerUtil reads OTEL_TRACES_SAMPLER once per process, so another test (always_off,
        // traceidratio) may already have fixed the root sampler. Pin the distribution's sampler with
        // an always-on root so every span is exported. This runs before the standalone plugin, so a
        // plugin that replaces the sampler still fails the sampler type assertions.
        builder.SetSampler(AlwaysRecordSampler.Create(new AlwaysOnSampler()));
        if (standalone != null)
        {
            builder = standalone.AfterConfigureTracerProvider(builder);
        }

        var provider = builder.Build()!;
        plugin.TracerProviderInitialized(provider);
        samplerType = GetSampler(provider).GetType();
        return provider;
    }

    private static MeterProvider? BuildMeterProvider(Plugin plugin, CloudWatchPlugin? standalone, string? metricsExporter, bool runtimeMetrics)
    {
        var builder = Sdk.CreateMeterProviderBuilder();
        builder = plugin.BeforeConfigureMeterProvider(builder);
        builder.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService("apm-mode-export-test"));
        if (runtimeMetrics)
        {
            builder.AddMeter(RuntimeMeterName);
        }

        if (metricsExporter != "none")
        {
            builder.AddOtlpExporter((options, readerOptions) =>
            {
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint = new Uri(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT")!);
                plugin.ConfigureMetricsOptions(options);
            });
        }

        builder = plugin.AfterConfigureMeterProvider(builder);
        if (standalone != null)
        {
            builder = standalone.AfterConfigureMeterProvider(builder);
        }

        return builder.Build();
    }

    private static Sampler GetSampler(TracerProvider provider)
    {
        var property = provider.GetType().GetProperty("Sampler", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        return Assert.IsAssignableFrom<Sampler>(property.GetValue(provider));
    }

    private sealed record RunResult(FakeOtlpHttpReceiver Port4316, FakeOtlpHttpReceiver Port4318, Type SamplerType, bool Claimed);
}
