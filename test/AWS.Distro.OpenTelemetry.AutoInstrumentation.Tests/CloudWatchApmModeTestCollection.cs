// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// The CLOUDWATCH_APM_MODE tests read and write many process-wide environment variables (Application
/// Signals, OTLP exporter and sampler settings) that the "ProcessGlobalState" and "AWS credential
/// providers" collections also write, and the process-wide AppContext switch for the CloudWatch
/// plugin. Running this collection on its own, after the parallel ones, keeps them deterministic.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CloudWatchApmModeTestCollection
{
    /// <summary>
    /// The collection name.
    /// </summary>
    public const string Name = "CloudWatch APM mode";
}
