// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation;

/// <summary>
/// Lets a host distribution that bundles this plugin, such as the AWS Distro for OpenTelemetry
/// .NET, own the span metrics wiring.
/// </summary>
/// <remarks>
/// The host sets the <see cref="SwitchName"/> AppContext switch before the OpenTelemetry providers
/// are built (for automatic instrumentation, in its <c>Initializing</c> callback, which runs for
/// every plugin before any provider callback). <see cref="CloudWatchPlugin"/> then registers
/// nothing, so listing the plugin in <c>OTEL_DOTNET_AUTO_PLUGINS</c> as well does not add a second
/// span processor or replace the host's sampler. An AppContext switch is process-wide, so it also
/// reaches a copy of this assembly that was loaded into a different AssemblyLoadContext.
/// </remarks>
internal static class HostWiring
{
    /// <summary>
    /// The AppContext switch a host distribution sets when it registers the span metrics itself.
    /// </summary>
    internal const string SwitchName = "AWS.OpenTelemetry.CloudWatchPluginOtel.SpanMetricsWiredByHost";

    /// <summary>
    /// Gets a value indicating whether a host distribution registers the span metrics itself.
    /// </summary>
    internal static bool IsWiredByHost => AppContext.TryGetSwitch(SwitchName, out var enabled) && enabled;
}
