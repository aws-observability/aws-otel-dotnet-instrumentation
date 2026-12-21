// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry.Resources;
using OpenTelemetry.Sampler.AWS;
using OpenTelemetry.Trace;
using Xunit;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class SamplingRuleApplierTest
{
    private readonly Resource resource = ResourceBuilder.CreateEmpty()
        .AddAttributes(new List<KeyValuePair<string, object>> { new("service.name", "myServiceName") })
        .Build();

    [Fact]
    public void TestMatchesStableAttributes()
    {
        var applier = CreateApplier(host: "localhost", httpMethod: "GET", urlPath: "/hello");
        var tags = new List<KeyValuePair<string, object?>>
        {
            new("http.host", "localhost"),
            new("http.request.method", "GET"),
            new("url.path", "/hello"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));
    }

    [Fact]
    public void TestMatchesLegacyAttributes()
    {
        var applier = CreateApplier(host: "localhost", httpMethod: "GET", urlPath: "/hello");
        var tags = new List<KeyValuePair<string, object?>>
        {
            new("http.host", "localhost"),
            new("http.method", "GET"),
            new("http.target", "/hello"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));

        // Path derived from the legacy http.url
        tags = new List<KeyValuePair<string, object?>>
        {
            new("http.host", "localhost"),
            new("http.method", "GET"),
            new("http.url", "http://localhost:8080/hello"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));
    }

    [Fact]
    public void TestMatchesHostFromServerAddress()
    {
        var applier = CreateApplier(host: "localhost", httpMethod: "*", urlPath: "*");
        var tags = new List<KeyValuePair<string, object?>>
        {
            new("server.address", "localhost"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));

        // http.host keeps priority over server.address
        tags = new List<KeyValuePair<string, object?>>
        {
            new("http.host", "otherhost"),
            new("server.address", "localhost"),
        };
        Assert.False(applier.Matches(CreateSamplingParameters(tags), this.resource));
    }

    [Fact]
    public void TestStableAttributesTakePriorityOverLegacy()
    {
        var applier = CreateApplier(host: "*", httpMethod: "POST", urlPath: "/orders");
        var tags = new List<KeyValuePair<string, object?>>
        {
            new("http.request.method", "POST"),
            new("http.method", "GET"),
            new("url.path", "/orders"),
            new("http.target", "/hello"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));

        // url.full is used before http.target
        tags = new List<KeyValuePair<string, object?>>
        {
            new("http.request.method", "POST"),
            new("url.full", "http://localhost/orders"),
            new("http.target", "/hello"),
        };
        Assert.True(applier.Matches(CreateSamplingParameters(tags), this.resource));
    }

    [Fact]
    public void TestNoMatchWithoutAttributes()
    {
        var applier = CreateApplier(host: "localhost", httpMethod: "GET", urlPath: "/hello");
        Assert.False(applier.Matches(CreateSamplingParameters(new List<KeyValuePair<string, object?>>()), this.resource));
    }

    private static SamplingRuleApplier CreateApplier(string host, string httpMethod, string urlPath)
    {
        var rule = new SamplingRule(
            ruleName: "testRule",
            priority: 1,
            fixedRate: 0.05,
            reservoirSize: 1,
            host: host,
            httpMethod: httpMethod,
            resourceArn: "*",
            serviceName: "*",
            serviceType: "*",
            urlPath: urlPath,
            version: 1,
            attributes: new Dictionary<string, string>());
        return new SamplingRuleApplier("clientId", Clock.GetDefault(), rule, new Statistics());
    }

    private static SamplingParameters CreateSamplingParameters(IEnumerable<KeyValuePair<string, object?>> tags)
    {
        return new SamplingParameters(
            default,
            ActivityTraceId.CreateRandom(),
            "name",
            ActivityKind.Server,
            tags,
            null);
    }
}
