// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation;

/// <summary>
/// Which CloudWatch application performance monitoring (APM) metrics the distribution emits with
/// Application Signals enabled. Set with the <c>CLOUDWATCH_APM_MODE</c> environment variable.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><see cref="V1"/> (default): Application Signals metrics to the Application
/// Signals endpoint (:4316). Unchanged behavior.</description></item>
/// <item><description><see cref="Dual"/>: <see cref="V1"/> plus the span metrics of the bundled
/// CloudWatch plugin for OpenTelemetry (<c>traces.span.metrics.*</c>) through the OTLP metrics
/// exporter (:4318).</description></item>
/// <item><description><see cref="V2"/>: only the span metrics through the OTLP metrics exporter
/// (:4318), and traces to the OTLP endpoint (:4318). No Application Signals metrics.</description></item>
/// </list>
/// The mode is only read when Application Signals is enabled, and is ignored on AWS Lambda.
/// </remarks>
internal enum CloudWatchApmMode
{
    /// <summary>Application Signals metrics only.</summary>
    V1,

    /// <summary>Application Signals metrics plus the CloudWatch plugin span metrics.</summary>
    Dual,

    /// <summary>CloudWatch plugin span metrics only.</summary>
    V2,
}
