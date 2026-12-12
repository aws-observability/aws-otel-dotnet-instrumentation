// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using AWS.OpenTelemetry.CloudWatchPluginOtel.Implementation.Sampling;
using OpenTelemetry.Trace;

namespace AWS.OpenTelemetry.CloudWatchPluginOtel.Tests.Implementation.Sampling;

[Collection(SpanMetricsTestsCollection.Name)]
public class SamplerFactoryTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("always_on", null)]
    [InlineData("always_off", null)]
    [InlineData("traceidratio", "0.25")]
    [InlineData("parentbased_always_on", null)]
    [InlineData("parentbased_always_off", null)]
    [InlineData("parentbased_traceidratio", "0.25")]
    [InlineData("ALWAYS_OFF", null)]
    public void CreateUsesConfiguredSampler(string? samplerName, string? samplerArgument)
    {
        using var environment = new SamplerEnvironment(samplerName, samplerArgument);
        var expected = CreateExpectedSampler(samplerName, samplerArgument);

        var actual = Assert.IsAssignableFrom<Sampler>(SamplerFactory.Create());

        Assert.Equal(expected.Description, actual.Description);
    }

    [Fact]
    public void CreateReadsEnvironmentForEveryCall()
    {
        using var alwaysOffEnvironment = new SamplerEnvironment("always_off", null);
        var alwaysOffSampler = Assert.IsAssignableFrom<Sampler>(SamplerFactory.Create());

        using var alwaysOnEnvironment = new SamplerEnvironment("always_on", null);
        var alwaysOnSampler = Assert.IsAssignableFrom<Sampler>(SamplerFactory.Create());

        Assert.Equal("AlwaysOffSampler", alwaysOffSampler.Description);
        Assert.Equal("AlwaysOnSampler", alwaysOnSampler.Description);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("unknown")]
    [InlineData("xray")]
    [InlineData("alwayson")]
    public void CreateReturnsNullForUnsupportedSampler(string samplerName)
    {
        using var environment = new SamplerEnvironment(samplerName, null);

        // No exception: throwing here would fail the whole automatic instrumentation start-up.
        Assert.Null(SamplerFactory.Create());
    }

    private static Sampler CreateExpectedSampler(string? samplerName, string? samplerArgument)
    {
        return samplerName?.ToLowerInvariant() switch
        {
            "always_on" => new AlwaysOnSampler(),
            "always_off" => new AlwaysOffSampler(),
            "traceidratio" => new TraceIdRatioBasedSampler(
                double.Parse(samplerArgument!, CultureInfo.InvariantCulture)),
            "parentbased_always_on" => new ParentBasedSampler(new AlwaysOnSampler()),
            "parentbased_always_off" => new ParentBasedSampler(new AlwaysOffSampler()),
            "parentbased_traceidratio" => new ParentBasedSampler(
                new TraceIdRatioBasedSampler(double.Parse(samplerArgument!, CultureInfo.InvariantCulture))),
            _ => new ParentBasedSampler(new AlwaysOnSampler()),
        };
    }
}
