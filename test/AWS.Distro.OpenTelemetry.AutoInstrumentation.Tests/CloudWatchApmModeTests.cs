// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.Loader;
using OpenTelemetry.Exporter;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// CLOUDWATCH_APM_MODE parsing, gating, exporter defaults and the CloudWatch plugin claim.
/// </summary>
[Collection(CloudWatchApmModeTestCollection.Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class CloudWatchApmModeTests
{
    private const string GenericScriptEndpoint = "http://127.0.0.1:4316";

    [Theory]
    [InlineData(null, true, "v1")]
    [InlineData("", true, "v1")]
    [InlineData("  ", true, "v1")]
    [InlineData("v1", true, "v1")]
    [InlineData("V1", true, "v1")]
    [InlineData("dual", true, "dual")]
    [InlineData(" DUAL ", true, "dual")]
    [InlineData("v2", true, "v2")]
    [InlineData("V2", true, "v2")]
    [InlineData("v3", false, "v1")]
    [InlineData("both", false, "v1")]
    public void ParsesTheMode(string? value, bool valid, string expected)
    {
        Assert.Equal(valid, CloudWatchApmModes.TryParse(value, out var mode));
        Assert.Equal(expected, mode.ConfigValue());
    }

    [Theory]
    [InlineData("true", "dual", "dual")]
    [InlineData("TRUE", "v2", "v2")]
    [InlineData("true", null, "v1")]
    [InlineData("true", "bogus", "v1")]
    [InlineData("false", "dual", "v1")]
    [InlineData(null, "v2", "v1")]
    public void ModeIsOnlyReadWithApplicationSignals(string? applicationSignals, string? mode, string expected)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = applicationSignals,
            ["CLOUDWATCH_APM_MODE"] = mode,
        });

        Assert.Equal(expected, new Plugin().GetApmMode().ConfigValue());
    }

    [Theory]
    [InlineData("dual", null, true)]
    [InlineData("dual", "", true)]
    [InlineData("dual", "otlp", true)]
    [InlineData("v2", "console,otlp", true)]
    [InlineData("v2", "otlp,none", true)]
    [InlineData("v2", "console", false)]
    [InlineData("dual", "OTLP", false)]
    [InlineData("dual", " otlp", false)]
    [InlineData("dual", "none", false)]
    [InlineData("dual", "NONE", false)]
    [InlineData("v1", null, false)]
    [InlineData("v1", "otlp", false)]
    [InlineData(null, "otlp", false)]
    public void RegistersSpanMetricsOnlyInDualAndV2WithoutNone(string? mode, string? exporter, bool expected)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_METRICS_EXPORTER"] = exporter,
        });

        Assert.Equal(expected, new Plugin().RegistersSpanMetrics());
    }

    [Theory]

    // Defaults: also when the launch scripts set the generic endpoint to :4316.
    [InlineData("dual", null, null, OtlpExportProtocol.HttpProtobuf, null, null, "http://localhost:4318/v1/metrics")]
    [InlineData("dual", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, "http://localhost:4318/v1/metrics")]
    [InlineData("v2", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, "http://localhost:4318/v1/metrics")]
    [InlineData("dual", "", GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, "http://localhost:4318/v1/metrics")]

    // An explicit signal-specific endpoint wins.
    [InlineData("dual", "http://collector:4318/v1/metrics", GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, "http://collector:4318/v1/metrics")]

    // gRPC: the :4318 OTLP/HTTP default does not apply.
    [InlineData("v2", null, null, OtlpExportProtocol.Grpc, null, null, null)]

    // File-based configuration (exactly "true", as upstream reads it) is not supported: v1.
    [InlineData("dual", null, null, OtlpExportProtocol.HttpProtobuf, null, "true", null)]
    [InlineData("dual", null, null, OtlpExportProtocol.HttpProtobuf, null, "TRUE", "http://localhost:4318/v1/metrics")]

    // No span metrics: v1, or an explicit none.
    [InlineData("v1", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, null)]
    [InlineData(null, null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null, null, null)]
    [InlineData("dual", null, null, OtlpExportProtocol.HttpProtobuf, "none", null, null)]
    public void DefaultsTheMetricsEndpointForSpanMetrics(
        string? mode,
        string? metricsEndpoint,
        string? genericEndpoint,
        OtlpExportProtocol protocol,
        string? metricsExporter,
        string? fileBasedConfiguration,
        string? expectedEndpoint)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = metricsEndpoint,
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = genericEndpoint,
            ["OTEL_METRICS_EXPORTER"] = metricsExporter,
            ["OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED"] = fileBasedConfiguration,
        });

        var options = CreateUpstreamOptions(protocol, metricsEndpoint);
        var before = options.Endpoint;

        new Plugin().ConfigureMetricsOptions(options);

        Assert.Equal(expectedEndpoint is null ? before : new Uri(expectedEndpoint), options.Endpoint);
        Assert.Equal(protocol, options.Protocol);
    }

    [Theory]
    [InlineData("v2", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, "http://localhost:4318/v1/traces")]
    [InlineData("v2", null, null, OtlpExportProtocol.HttpProtobuf, "http://localhost:4318/v1/traces")]
    [InlineData("v2", "", null, OtlpExportProtocol.HttpProtobuf, "http://localhost:4318/v1/traces")]
    [InlineData("v2", "http://collector:4316/v1/traces", GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, "http://collector:4316/v1/traces")]
    [InlineData("v2", null, null, OtlpExportProtocol.Grpc, null)]
    [InlineData("dual", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null)]
    [InlineData("v1", null, GenericScriptEndpoint, OtlpExportProtocol.HttpProtobuf, null)]

    // V2 traces default even with OTEL_METRICS_EXPORTER=none: it is not about span metrics.
    public void DefaultsTheTracesEndpointOnlyInV2(
        string? mode,
        string? tracesEndpoint,
        string? genericEndpoint,
        OtlpExportProtocol protocol,
        string? expectedEndpoint)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = tracesEndpoint,
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = genericEndpoint,
        });

        var options = CreateUpstreamOptions(protocol, tracesEndpoint);
        var before = options.Endpoint;

        new Plugin().ConfigureTracesOptions(options);

        Assert.Equal(expectedEndpoint is null ? before : new Uri(expectedEndpoint), options.Endpoint);
    }

    [Fact]
    public void ModeDefaultsAreNotAppliedWithoutApplicationSignals()
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "false",
            ["CLOUDWATCH_APM_MODE"] = "v2",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = GenericScriptEndpoint,
        });

        var metrics = CreateUpstreamOptions(OtlpExportProtocol.HttpProtobuf, null);
        var traces = CreateUpstreamOptions(OtlpExportProtocol.HttpProtobuf, null);
        var metricsBefore = metrics.Endpoint;
        var tracesBefore = traces.Endpoint;

        var plugin = new Plugin();
        plugin.ConfigureMetricsOptions(metrics);
        plugin.ConfigureTracesOptions(traces);

        Assert.Equal(metricsBefore, metrics.Endpoint);
        Assert.Equal(tracesBefore, traces.Endpoint);
    }

    [Theory]
    [InlineData("dual", "true", null, "v1")]
    [InlineData("v2", "true", null, "v1")]
    [InlineData("v2", "TRUE", null, "v2")]
    [InlineData("dual", null, "false", "dual")]
    public void FileBasedConfigurationFallsBackToV1AndDisabledMetricsRegisterNothing(string mode, string? fileBased, string? metricsEnabled, string expectedMode)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED"] = fileBased,
            ["OTEL_DOTNET_AUTO_METRICS_ENABLED"] = metricsEnabled,
        });

        var plugin = new Plugin();
        Assert.Equal(expectedMode, plugin.GetApmMode().ConfigValue());
        Assert.Equal(expectedMode != "v1" && metricsEnabled != "false", plugin.RegistersSpanMetrics());
    }

    [Theory]
    [InlineData("true", "dual", null, true)]
    [InlineData("true", "v2", null, true)]
    [InlineData("true", "v2", "none", true)]
    [InlineData("true", "v1", null, false)]
    [InlineData("true", null, null, false)]
    [InlineData("true", "bogus", null, false)]
    [InlineData("false", "dual", null, false)]
    public void InitializingClaimsThePluginWiringOnlyInDualAndV2(string applicationSignals, string? mode, string? exporter, bool expectClaimed)
    {
        using var environment = new ApmModeEnvironment(new Dictionary<string, string?>
        {
            ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = applicationSignals,
            ["CLOUDWATCH_APM_MODE"] = mode,
            ["OTEL_METRICS_EXPORTER"] = exporter,
        });

        new Plugin().Initializing();

        Assert.Equal(expectClaimed, CloudWatchSpanMetricsWiring.IsClaimed);
        Assert.Equal(expectClaimed, AppContext.TryGetSwitch(CloudWatchSpanMetricsWiring.HostWiringSwitchName, out var on) && on);
    }

    [Fact]
    public void HostWiringSwitchNameMatchesThePlugin()
    {
        // The distribution keeps its own copy of the name so that claiming never loads the plugin.
        var pluginAssembly = typeof(global::AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin).Assembly;
        var hostWiring = pluginAssembly.GetType("AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.HostWiring", throwOnError: true)!;
        var switchName = hostWiring.GetField("SwitchName", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        Assert.Equal(switchName.GetRawConstantValue(), CloudWatchSpanMetricsWiring.HostWiringSwitchName);
    }

    [Theory]
    [InlineData("dual", null, new[] { "CloudWatch APM mode: dual" }, new string[0])]
    [InlineData("v2", null, new[] { "CloudWatch APM mode: v2" }, new string[0])]
    [InlineData(null, null, new[] { "CloudWatch APM mode: v1" }, new[] { "Invalid CLOUDWATCH_APM_MODE" })]
    [InlineData("v3", null, new[] { "[Warning]", "Invalid CLOUDWATCH_APM_MODE value \"v3\"; expected v1, dual or v2. Using v1.", "CloudWatch APM mode: v1" }, new string[0])]
    [InlineData("dual", "none", new[] { "[Warning]", "CLOUDWATCH_APM_MODE=dual but OTEL_METRICS_EXPORTER=none does not enable the OTLP metrics exporter: span metrics are disabled." }, new string[0])]
    public void InitializingLogsTheModeOnce(string? mode, string? exporter, string[] expected, string[] unexpected)
    {
        var output = RunInFreshCopy(
            new Dictionary<string, string?>
            {
                ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
                ["CLOUDWATCH_APM_MODE"] = mode,
                ["OTEL_METRICS_EXPORTER"] = exporter,
            },
            plugin =>
            {
                Invoke(plugin, nameof(Plugin.Initializing));
                Invoke(plugin, nameof(Plugin.Initializing));
            });

        foreach (var text in expected)
        {
            Assert.Contains(text, output);
        }

        foreach (var text in unexpected)
        {
            Assert.DoesNotContain(text, output);
        }

        Assert.Equal(1, CountOccurrences(output, "CloudWatch APM mode: "));
    }

    [Theory]
    [InlineData("OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED", "true", "CLOUDWATCH_APM_MODE=dual is not supported with file-based configuration (OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED=true). Using v1.", "CloudWatch APM mode: v1")]
    [InlineData("OTEL_DOTNET_AUTO_METRICS_ENABLED", "false", "CLOUDWATCH_APM_MODE=dual but OTEL_DOTNET_AUTO_METRICS_ENABLED=false: span metrics are disabled.", "CloudWatch APM mode: dual")]
    public void InitializingWarnsWhenTheModeCannotTakeEffect(string variable, string value, string warning, string modeLine)
    {
        var output = RunInFreshCopy(
            new Dictionary<string, string?>
            {
                ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
                ["CLOUDWATCH_APM_MODE"] = "dual",
                [variable] = value,
            },
            plugin => Invoke(plugin, nameof(Plugin.Initializing)));

        Assert.Contains("[Warning]", output);
        Assert.Contains(warning, output);
        Assert.Contains(modeLine, output);
    }

    [Fact]
    public void InitializingLogsThatTheStandalonePluginStandsDown()
    {
        var output = RunInFreshCopy(
            new Dictionary<string, string?>
            {
                ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
                ["CLOUDWATCH_APM_MODE"] = "dual",
                ["OTEL_DOTNET_AUTO_PLUGINS"] =
                    "AWS.Distro.OpenTelemetry.AutoInstrumentation.Plugin, AWS.Distro.OpenTelemetry.AutoInstrumentation:"
                    + "AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin, AWS.OpenTelemetry.CloudWatchPluginOtel",
            },
            plugin => Invoke(plugin, nameof(Plugin.Initializing)));

        Assert.Contains("the CloudWatchPlugin entry in OTEL_DOTNET_AUTO_PLUGINS registers nothing", output);
    }

    [Theory]
    [InlineData("dual")]
    [InlineData("v2")]
    public void ModeIsIgnoredOnLambda(string mode)
    {
        object? resolved = null;
        var output = RunInFreshCopy(
            new Dictionary<string, string?>
            {
                ["AWS_LAMBDA_FUNCTION_NAME"] = "test-function",
                ["OTEL_AWS_APPLICATION_SIGNALS_ENABLED"] = "true",
                ["CLOUDWATCH_APM_MODE"] = mode,
            },
            plugin =>
            {
                Invoke(plugin, nameof(Plugin.Initializing));
                resolved = Invoke(plugin, nameof(Plugin.GetApmMode));
                Assert.Equal(false, Invoke(plugin, nameof(Plugin.RegistersSpanMetrics)));
                Assert.False(CloudWatchSpanMetricsWiring.IsClaimed);
            });

        Assert.Equal((int)CloudWatchApmMode.V1, Convert.ToInt32(resolved, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("CLOUDWATCH_APM_MODE is ignored on AWS Lambda; Lambda behavior is unchanged.", output);
        Assert.DoesNotContain("CloudWatch APM mode: ", output);
    }

    // Mirrors upstream: the protocol is always set, and only a signal-specific endpoint is copied
    // onto the options (the SDK itself derives an endpoint from the generic variable).
    private static OtlpExporterOptions CreateUpstreamOptions(OtlpExportProtocol protocol, string? signalEndpoint)
    {
        var options = new OtlpExporterOptions { Protocol = protocol };
        if (!string.IsNullOrEmpty(signalEndpoint))
        {
            options.Endpoint = new Uri(signalEndpoint);
        }

        return options;
    }

    private static object? Invoke(object plugin, string method) =>
        plugin.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(plugin, null);

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    // Loads a fresh copy of the distribution, so the once-only log and the cached Lambda check start
    // from scratch, runs the action on a new Plugin from that copy, and returns what it logged.
    private static string RunInFreshCopy(IReadOnlyDictionary<string, string?> values, Action<object> action)
    {
        using var environment = new ApmModeEnvironment(values);
        var context = new AssemblyLoadContext(nameof(RunInFreshCopy), isCollectible: true);
        var originalOut = Console.Out;
        var output = new StringWriter();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Plugin).Assembly.Location);
            var plugin = Activator.CreateInstance(assembly.GetType(typeof(Plugin).FullName!)!)!;
            Console.SetOut(output);
            action(plugin);
            Console.Out.Flush();
            return output.ToString();
        }
        finally
        {
            Console.SetOut(originalOut);
            context.Unload();
        }
    }
}
