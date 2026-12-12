// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation;
using AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.Sampling;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AWS.OpenTelemetry.CloudWatchPluginOtel;

/// <summary>
/// CloudWatch auto-instrumentation plugin for OpenTelemetry .NET.
/// </summary>
public sealed class CloudWatchPlugin
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CloudWatchPlugin"/> class.
    /// </summary>
    public CloudWatchPlugin()
    {
    }

    /// <summary>
    /// Installs an always-record wrapper around the sampler selected by OpenTelemetry environment variables.
    /// </summary>
    /// <remarks>
    /// When <c>OTEL_TRACES_SAMPLER</c> names a sampler this plugin cannot recreate (for example
    /// <c>xray</c>, which a host distribution configures itself), the sampler on the builder is kept
    /// as is and only the span metrics processor is registered. Does nothing when a host
    /// distribution registers the span metrics itself.
    /// </remarks>
    /// <param name="builder">The tracer provider builder.</param>
    /// <returns>The configured tracer provider builder.</returns>
    public TracerProviderBuilder AfterConfigureTracerProvider(TracerProviderBuilder builder)
    {
        if (HostWiring.IsWiredByHost)
        {
            CloudWatchPluginEventSource.Log.SpanMetricsWiredByHost();
            return builder;
        }

        var sampler = SamplerFactory.Create();
        if (sampler is null)
        {
            SpanMetricsTracerProviderBuilderExtensions.TryAddSpanMetricsProcessor(builder);
            return builder;
        }

        return builder.AddCloudWatchSpanMetrics(sampler);
    }

    /// <summary>
    /// Subscribes the application meter provider to the span metrics instruments.
    /// </summary>
    /// <remarks>
    /// Does nothing when a host distribution registers the span metrics itself.
    /// </remarks>
    /// <param name="builder">The meter provider builder.</param>
    /// <returns>The configured meter provider builder.</returns>
    public MeterProviderBuilder AfterConfigureMeterProvider(MeterProviderBuilder builder)
    {
        if (HostWiring.IsWiredByHost)
        {
            return builder;
        }

        return builder.AddCloudWatchSpanMetrics();
    }
}
