// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// Sets the environment for a CLOUDWATCH_APM_MODE test and restores it, and the CloudWatch plugin
/// AppContext switch, on dispose. Every variable the mode logic reads is cleared first, so a value
/// left by the machine or another test cannot leak in.
/// </summary>
internal sealed class ApmModeEnvironment : IDisposable
{
    private static readonly string[] ManagedVariables =
    {
        "AWS_LAMBDA_FUNCTION_NAME",
        "CLOUDWATCH_APM_MODE",
        "OTEL_AWS_APPLICATION_SIGNALS_ENABLED",
        "OTEL_AWS_APPLICATION_SIGNALS_EXPORTER_ENDPOINT",
        "OTEL_AWS_APPLICATION_SIGNALS_RUNTIME_ENABLED",
        "OTEL_AWS_DYNAMIC_INSTRUMENTATION_ENABLED",
        "OTEL_AWS_SERVICE_EVENTS_ENABLED",
        "OTEL_AWS_SIG_V4_ENABLED",
        "OTEL_DOTNET_AUTO_METRICS_ENABLED",
        "OTEL_DOTNET_AUTO_PLUGINS",
        "OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED",
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_HEADERS",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
        "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
        "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        "OTEL_METRICS_EXPORTER",
        "OTEL_METRIC_EXPORT_INTERVAL",
        "OTEL_RESOURCE_ATTRIBUTES",
        "OTEL_SERVICE_NAME",
        "OTEL_TRACES_EXPORTER",
        "OTEL_TRACES_SAMPLER",
        "OTEL_TRACES_SAMPLER_ARG",
        "RESOURCE_DETECTORS_ENABLED",
    };

    private readonly Dictionary<string, string?> original = new();

    public ApmModeEnvironment(IReadOnlyDictionary<string, string?> values)
    {
        foreach (var name in ManagedVariables.Concat(values.Keys).Distinct())
        {
            this.original[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        // Defaults that keep the tests off the network and away from unrelated features.
        Environment.SetEnvironmentVariable("RESOURCE_DETECTORS_ENABLED", "false");
        Environment.SetEnvironmentVariable("OTEL_AWS_SERVICE_EVENTS_ENABLED", "false");
        Environment.SetEnvironmentVariable("OTEL_AWS_DYNAMIC_INSTRUMENTATION_ENABLED", "false");
        Environment.SetEnvironmentVariable("OTEL_TRACES_SAMPLER", "always_on");

        foreach (var entry in values)
        {
            Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }

        CloudWatchSpanMetricsWiring.ResetForTesting();
    }

    public void Dispose()
    {
        foreach (var entry in this.original)
        {
            Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }

        CloudWatchSpanMetricsWiring.ResetForTesting();
    }
}
