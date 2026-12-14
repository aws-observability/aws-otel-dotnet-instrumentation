// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation;

/// <summary>
/// Parsing and helpers for <see cref="CloudWatchApmMode"/>.
/// </summary>
internal static class CloudWatchApmModes
{
    /// <summary>
    /// The environment variable that selects the mode.
    /// </summary>
    internal const string EnvironmentVariable = "CLOUDWATCH_APM_MODE";

    /// <summary>
    /// Whether this mode emits the Application Signals metrics (AwsSpanMetricsProcessor and the
    /// Application Signals runtime metrics reader).
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns><see langword="true"/> for v1 and dual.</returns>
    internal static bool EmitsApplicationSignalsMetrics(this CloudWatchApmMode mode) => mode != CloudWatchApmMode.V2;

    /// <summary>
    /// Whether this mode registers the CloudWatch plugin span metrics.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns><see langword="true"/> for dual and v2.</returns>
    internal static bool EmitsSpanMetrics(this CloudWatchApmMode mode) => mode != CloudWatchApmMode.V1;

    /// <summary>
    /// The lower-case name, as set in <c>CLOUDWATCH_APM_MODE</c>.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The configuration value.</returns>
    internal static string ConfigValue(this CloudWatchApmMode mode) => mode switch
    {
        CloudWatchApmMode.Dual => "dual",
        CloudWatchApmMode.V2 => "v2",
        _ => "v1",
    };

    /// <summary>
    /// Whether <c>CLOUDWATCH_APM_MODE</c> is set to a non-blank value.
    /// </summary>
    /// <returns><see langword="true"/> when the variable has a non-blank value.</returns>
    internal static bool IsSet() => !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>
    /// Parses a <c>CLOUDWATCH_APM_MODE</c> value. Matching ignores case and surrounding white space.
    /// </summary>
    /// <param name="value">The configured value.</param>
    /// <param name="mode">The parsed mode; <see cref="CloudWatchApmMode.V1"/> for an unset, blank or unknown value.</param>
    /// <returns><see langword="false"/> only for a non-blank value that is not a known mode.</returns>
    internal static bool TryParse(string? value, out CloudWatchApmMode mode)
    {
        mode = CloudWatchApmMode.V1;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        switch (value!.Trim().ToLowerInvariant())
        {
            case "v1":
                return true;
            case "dual":
                mode = CloudWatchApmMode.Dual;
                return true;
            case "v2":
                mode = CloudWatchApmMode.V2;
                return true;
            default:
                return false;
        }
    }
}
