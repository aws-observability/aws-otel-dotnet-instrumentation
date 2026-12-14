// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation;
using OpenTelemetry.Trace;

namespace AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.Sampling;

internal static class SamplerFactory
{
    private const string TracesSamplerEnvironmentVariable = "OTEL_TRACES_SAMPLER";
    private const string TracesSamplerArgumentEnvironmentVariable = "OTEL_TRACES_SAMPLER_ARG";

    /// <summary>
    /// Recreates the sampler selected by <c>OTEL_TRACES_SAMPLER</c> and <c>OTEL_TRACES_SAMPLER_ARG</c>.
    /// </summary>
    /// <returns>
    /// The sampler, or <see langword="null"/> when <c>OTEL_TRACES_SAMPLER</c> names a sampler this
    /// plugin cannot recreate, such as <c>xray</c>, which a host distribution configures itself.
    /// The caller then keeps the sampler that is already configured.
    /// </returns>
    public static Sampler? Create()
    {
        // OTel parses sampler configuration internally and exposes no supported way for a plugin
        // to read the configured sampler, so recreate it here before wrapping it.
        var samplerName = Environment.GetEnvironmentVariable(TracesSamplerEnvironmentVariable);
        var samplerArgument = Environment.GetEnvironmentVariable(TracesSamplerArgumentEnvironmentVariable);

        if (samplerName is null)
        {
            return new ParentBasedSampler(new AlwaysOnSampler());
        }

        if (string.Equals(samplerName, "always_on", StringComparison.OrdinalIgnoreCase))
        {
            return new AlwaysOnSampler();
        }

        if (string.Equals(samplerName, "always_off", StringComparison.OrdinalIgnoreCase))
        {
            return new AlwaysOffSampler();
        }

        if (string.Equals(samplerName, "traceidratio", StringComparison.OrdinalIgnoreCase))
        {
            return CreateTraceIdRatioSampler(samplerArgument);
        }

        if (string.Equals(samplerName, "parentbased_always_on", StringComparison.OrdinalIgnoreCase))
        {
            return new ParentBasedSampler(new AlwaysOnSampler());
        }

        if (string.Equals(samplerName, "parentbased_always_off", StringComparison.OrdinalIgnoreCase))
        {
            return new ParentBasedSampler(new AlwaysOffSampler());
        }

        if (string.Equals(samplerName, "parentbased_traceidratio", StringComparison.OrdinalIgnoreCase))
        {
            return new ParentBasedSampler(CreateTraceIdRatioSampler(samplerArgument));
        }

        // Do not throw: an exception here fails the whole automatic instrumentation start-up, and
        // OTEL_TRACES_SAMPLER=xray is the default of the AWS Distro for OpenTelemetry .NET.
        // Do not replace the sampler with a different policy either; keep the configured one.
        CloudWatchPluginEventSource.Log.UnsupportedSamplerConfiguration(samplerName);
        return null;
    }

    private static Sampler CreateTraceIdRatioSampler(string? samplerArgument)
    {
        if (!double.TryParse(
                samplerArgument,
                NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out var probability) ||
            double.IsNaN(probability) ||
            double.IsInfinity(probability) ||
            probability < 0 ||
            probability > 1)
        {
            probability = 1;
        }

        return new TraceIdRatioBasedSampler(probability);
    }
}
