// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Reflection;
using AWS.OpenTelemetry.CloudWatchPluginOtel.Tests.Implementation.SpanMetrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AWS.OpenTelemetry.CloudWatchPluginOtel.Tests;

[Collection(SpanMetricsTestsCollection.Name)]
public class CloudWatchPluginTests
{
    private const string CloudWatchPluginName =
        "AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin, AWS.OpenTelemetry.CloudWatchPluginOtel";

    [Fact]
    public void AutoPluginRecordsMetricsWithoutExportingAlwaysOffSpans()
    {
        using var environment = new SamplerEnvironment("always_off", null);
        var metrics = new List<Metric>();
        var exportedActivities = new List<Activity>();
        var sourceName = UniqueName();
        var plugin = new CloudWatchPlugin();
        var meterBuilder = plugin.AfterConfigureMeterProvider(
            Sdk.CreateMeterProviderBuilder().AddInMemoryExporter(metrics));
        using var meterProvider = meterBuilder.Build();
        var tracerBuilder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sourceName)
            .AddInMemoryExporter(exportedActivities);
        plugin.AfterConfigureTracerProvider(tracerBuilder);
        using var tracerProvider = tracerBuilder.Build();
        using var source = new ActivitySource(sourceName);

        using (var activity = source.StartActivity("auto-plugin"))
        {
            Assert.NotNull(activity);
        }

        tracerProvider.ForceFlush();
        meterProvider.ForceFlush();

        Assert.Empty(exportedActivities);
        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.calls",
                "auto-plugin").GetSumLong());
        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.duration",
                "auto-plugin").GetHistogramCount());
    }

    [Fact]
    [Trait("Category", "AutoInstrumentation")]
    public void UpstreamAutoInstrumentationLoadsPluginAndRecordsMetrics()
    {
        using var environment = new SamplerEnvironment("always_off", null);
        var metrics = new List<Metric>();
        var exportedActivities = new List<Activity>();
        var sourceName = UniqueName();
        var pluginManager = CreateUpstreamPluginManager();
        var meterBuilder = Sdk.CreateMeterProviderBuilder().AddInMemoryExporter(metrics);
        meterBuilder = InvokePluginManager(
            pluginManager,
            "AfterConfigureMeterProviderBuilder",
            meterBuilder);
        using var meterProvider = meterBuilder.Build();
        var tracerBuilder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sourceName)
            .AddInMemoryExporter(exportedActivities);
        tracerBuilder = InvokePluginManager(
            pluginManager,
            "AfterConfigureTracerProviderBuilder",
            tracerBuilder);
        using var tracerProvider = tracerBuilder.Build();
        InvokePluginManagerAction(pluginManager, "InitializedProvider", tracerProvider);
        using var source = new ActivitySource(sourceName);

        using (var activity = source.StartActivity("upstream-auto-plugin"))
        {
            Assert.NotNull(activity);
            Assert.False(activity.Recorded);
        }

        tracerProvider.ForceFlush();
        meterProvider.ForceFlush();

        Assert.Empty(exportedActivities);
        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.calls",
                "upstream-auto-plugin").GetSumLong());
    }

    [Theory]
    [InlineData("xray")]
    [InlineData("unknown")]
    public void AutoPluginKeepsAnUnsupportedSamplerAndStillRecordsMetrics(string samplerName)
    {
        using var environment = new SamplerEnvironment(samplerName, null);
        var metrics = new List<Metric>();
        var sourceName = UniqueName();
        var plugin = new CloudWatchPlugin();
        using var meterProvider = plugin.AfterConfigureMeterProvider(
            Sdk.CreateMeterProviderBuilder().AddInMemoryExporter(metrics)).Build();

        // Stands in for the sampler a host distribution (here: one that records everything)
        // configured before the plugin runs.
        var hostSampler = new RecordOnlySampler();
        var tracerBuilder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sourceName)
            .SetSampler(hostSampler);

        // OTEL_TRACES_SAMPLER=xray used to throw, which failed the whole automatic instrumentation.
        var exception = Record.Exception(() => plugin.AfterConfigureTracerProvider(tracerBuilder));
        Assert.Null(exception);

        using var tracerProvider = tracerBuilder.Build();
        Assert.Same(hostSampler, GetInstalledSampler(tracerProvider));
        using var source = new ActivitySource(sourceName);

        using (var activity = source.StartActivity("unsupported-sampler"))
        {
            Assert.NotNull(activity);
        }

        meterProvider.ForceFlush();

        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.calls",
                "unsupported-sampler").GetSumLong());
    }

    [Fact]
    public void AutoPluginRegistersNothingWhenTheHostWiresSpanMetrics()
    {
        using var environment = new SamplerEnvironment("always_on", null);
        using var hostWiring = new HostWiringSwitch();
        var metrics = new List<Metric>();
        var sourceName = UniqueName();
        var plugin = new CloudWatchPlugin();

        // The host registers the meter and the processor itself, then the listed plugin runs.
        var meterBuilder = Sdk.CreateMeterProviderBuilder()
            .AddInMemoryExporter(metrics)
            .AddCloudWatchSpanMetrics();
        using var meterProvider = plugin.AfterConfigureMeterProvider(meterBuilder).Build();
        var hostSampler = new RecordOnlySampler();
        var tracerBuilder = Sdk.CreateTracerProviderBuilder()
            .AddSource(sourceName)
            .SetSampler(hostSampler);
        Assert.True(SpanMetricsTracerProviderBuilderExtensions.TryAddSpanMetricsProcessor(tracerBuilder));
        plugin.AfterConfigureTracerProvider(tracerBuilder);
        using var tracerProvider = tracerBuilder.Build();
        using var source = new ActivitySource(sourceName);

        Assert.Same(hostSampler, GetInstalledSampler(tracerProvider));

        using (var activity = source.StartActivity("host-wired"))
        {
            Assert.NotNull(activity);
        }

        meterProvider.ForceFlush();

        // Exactly one processor: the host's.
        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.calls",
                "host-wired").GetSumLong());
    }

    [Fact]
    public void AutoPluginDoesNotAddASecondProcessorAfterTheHostRegisteredOne()
    {
        using var environment = new SamplerEnvironment("always_on", null);
        var metrics = new List<Metric>();
        var sourceName = UniqueName();
        var plugin = new CloudWatchPlugin();
        using var meterProvider = plugin.AfterConfigureMeterProvider(
            Sdk.CreateMeterProviderBuilder().AddInMemoryExporter(metrics)).Build();
        var tracerBuilder = Sdk.CreateTracerProviderBuilder().AddSource(sourceName);
        Assert.True(SpanMetricsTracerProviderBuilderExtensions.TryAddSpanMetricsProcessor(tracerBuilder));
        Assert.False(SpanMetricsTracerProviderBuilderExtensions.TryAddSpanMetricsProcessor(tracerBuilder));
        plugin.AfterConfigureTracerProvider(tracerBuilder);
        using var tracerProvider = tracerBuilder.Build();
        using var source = new ActivitySource(sourceName);

        using (var activity = source.StartActivity("registered-once-by-host"))
        {
            Assert.NotNull(activity);
        }

        meterProvider.ForceFlush();

        Assert.Equal(
            1,
            SpanMetricsConnectorTests.GetPoint(
                metrics,
                "traces.span.metrics.calls",
                "registered-once-by-host").GetSumLong());
    }

    [Fact]
    public void HostWiringSwitchNameIsStable()
    {
        // Host distributions set this switch by name; renaming it breaks them silently.
        Assert.Equal(
            "AWS.OpenTelemetry.CloudWatchPluginOtel.SpanMetricsWiredByHost",
            AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.HostWiring.SwitchName);
    }

    [Fact]
    public void PluginDoesNotExposePostBuildRegistrationHook()
    {
        Assert.Null(typeof(CloudWatchPlugin).GetMethod("TracerProviderInitialized"));
    }

    private static object CreateUpstreamPluginManager()
    {
        var autoInstrumentationAssembly = Assembly.Load("OpenTelemetry.AutoInstrumentation");
        var settingsType = autoInstrumentationAssembly.GetType(
            "OpenTelemetry.AutoInstrumentation.Configurations.PluginsSettings");
        Assert.NotNull(settingsType);
        var settings = Activator.CreateInstance(settingsType, nonPublic: true);
        Assert.NotNull(settings);
        var pluginsProperty = settingsType.GetProperty("Plugins");
        Assert.NotNull(pluginsProperty);
        var plugins = Assert.IsAssignableFrom<IList<string>>(pluginsProperty.GetValue(settings));
        plugins.Add(CloudWatchPluginName);

        var pluginManagerType = autoInstrumentationAssembly.GetType(
            "OpenTelemetry.AutoInstrumentation.Plugins.PluginManager");
        Assert.NotNull(pluginManagerType);
        var pluginManager = Activator.CreateInstance(pluginManagerType, settings);
        Assert.NotNull(pluginManager);
        return pluginManager;
    }

    private static T InvokePluginManager<T>(object pluginManager, string methodName, T argument)
    {
        var method = pluginManager.GetType().GetMethod(methodName, new[] { typeof(T) });
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<T>(method.Invoke(pluginManager, new object[] { argument! }));
    }

    private static void InvokePluginManagerAction<T>(object pluginManager, string methodName, T argument)
    {
        var method = pluginManager.GetType().GetMethod(methodName, new[] { typeof(T) });
        Assert.NotNull(method);
        method.Invoke(pluginManager, new object[] { argument! });
    }

    private static Sampler GetInstalledSampler(TracerProvider provider)
    {
        var property = provider.GetType().GetProperty(
            "Sampler",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        return Assert.IsAssignableFrom<Sampler>(property.GetValue(provider));
    }

    private static string UniqueName()
    {
        return "span-metrics-registration-" + Guid.NewGuid().ToString("N");
    }

    private sealed class RecordOnlySampler : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
        {
            return new SamplingResult(SamplingDecision.RecordOnly);
        }
    }

    private sealed class HostWiringSwitch : IDisposable
    {
        public HostWiringSwitch()
        {
            AppContext.SetSwitch(AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.HostWiring.SwitchName, true);
        }

        public void Dispose()
        {
            AppContext.SetSwitch(AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.HostWiring.SwitchName, false);
        }
    }
}
