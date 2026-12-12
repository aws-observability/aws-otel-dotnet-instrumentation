// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using AWS.OpenTelemetry.CloudWatchPluginOtel;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation;

/// <summary>
/// Wires the bundled CloudWatch plugin for OpenTelemetry (<c>AWS.OpenTelemetry.CloudWatchPluginOtel</c>)
/// for <see cref="CloudWatchApmMode.Dual"/> and <see cref="CloudWatchApmMode.V2"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the only distribution class that references plugin types, and its members are not
/// inlined, so the plugin assembly is not loaded in <see cref="CloudWatchApmMode.V1"/>. Callers
/// catch exceptions from these members: if an application ships an older, incompatible copy of the
/// plugin assembly, span metrics are skipped instead of breaking the tracer or meter provider.
/// </para>
/// <para>
/// <see cref="Claim"/> sets a process-wide AppContext switch the plugin honors: when the
/// customer also lists <c>CloudWatchPlugin</c> in <c>OTEL_DOTNET_AUTO_PLUGINS</c>, that plugin
/// registers nothing, so there is exactly one span metrics processor and the distribution's
/// sampler is kept.
/// </para>
/// </remarks>
internal static class CloudWatchSpanMetricsWiring
{
    /// <summary>
    /// The AppContext switch the plugin reads (<c>HostWiring.SwitchName</c> in the plugin). The
    /// string is duplicated here, rather than read from the plugin, so that setting it never loads
    /// the plugin assembly; a plugin test pins the plugin's side of the name.
    /// </summary>
    internal const string HostWiringSwitchName = "AWS.OpenTelemetry.CloudWatchPluginOtel.SpanMetricsWiredByHost";

    /// <summary>
    /// The plugin's meter (instrumentation scope) name.
    /// </summary>
    internal const string ScopeName = "cloudwatch.plugin.otel.span_metrics";

    /// <summary>
    /// The assembly-qualified type name customers use to load the standalone plugin.
    /// </summary>
    internal const string StandalonePluginTypeName = "AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin";

    /// <summary>
    /// Gets a value indicating whether the distribution owns the span metrics wiring in this process.
    /// </summary>
    internal static bool IsClaimed => AppContext.TryGetSwitch(HostWiringSwitchName, out var claimed) && claimed;

    /// <summary>
    /// The distribution owns the span metrics wiring for this process. Idempotent; does not load the plugin assembly.
    /// </summary>
    internal static void Claim() => AppContext.SetSwitch(HostWiringSwitchName, true);

    /// <summary>
    /// Registers the plugin's span metrics processor (once per builder) through the plugin's public
    /// API, which a published copy of the plugin also has. That call also sets a sampler; the
    /// distribution's AfterConfigureTracerProvider, which runs later, replaces it with the
    /// distribution's own record-everything sampler.
    /// </summary>
    /// <param name="builder">The tracer provider builder.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddSpanMetricsProcessor(TracerProviderBuilder builder)
    {
        builder.AddCloudWatchSpanMetrics(new AlwaysOnSampler());
    }

    /// <summary>
    /// Subscribes the meter provider to the plugin's span metrics instruments.
    /// </summary>
    /// <param name="builder">The meter provider builder.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AddSpanMetricsMeter(MeterProviderBuilder builder)
    {
        builder.AddCloudWatchSpanMetrics();
    }

    // Visible for testing.
    internal static void ResetForTesting() => AppContext.SetSwitch(HostWiringSwitchName, false);
}
