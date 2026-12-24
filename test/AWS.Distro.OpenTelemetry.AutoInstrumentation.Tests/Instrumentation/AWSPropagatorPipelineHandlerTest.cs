// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AWS.Implementation;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests.Instrumentation;

/// <summary>
/// Validates how <see cref="AWSPropagatorPipelineHandler"/> writes the X-Amzn-Trace-Id header.
/// </summary>
// Serialized with the other tests that set AWS_LAMBDA_FUNCTION_NAME.
[Collection("AWS credential providers")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class AWSPropagatorPipelineHandlerTest : IDisposable
{
    private const string PlatformRoot = "Root=1-11111111-111111111111111111111111;Parent=2222222222222222;Sampled=0";

    private readonly string? originalFunctionName = Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME");
    private readonly string? originalTraceId = Environment.GetEnvironmentVariable("_X_AMZN_TRACE_ID");
    private readonly Activity activity;

    public AWSPropagatorPipelineHandlerTest()
    {
        Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", null);
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", null);
        this.activity = new Activity("aws-sdk-call");
        this.activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        this.activity.Start();
    }

    private string ExpectedOtelHeader =>
        $"Root=1-{this.activity.TraceId.ToHexString().Substring(0, 8)}-{this.activity.TraceId.ToHexString().Substring(8)}" +
        $";Parent={this.activity.SpanId.ToHexString()};Sampled=1";

    public void Dispose()
    {
        this.activity.Stop();
        Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", this.originalFunctionName);
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", this.originalTraceId);
    }

    [Fact]
    public void KeepsV2LineageAndTakesTraceContextFromActivity()
    {
        var headers = Headers($"{PlatformRoot};Lineage=2:a87bd80c:1");

        this.Inject(headers);

        Assert.Equal($"{this.ExpectedOtelHeader};Lineage=2:a87bd80c:1", headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void KeepsEncodedV1LineageVerbatim()
    {
        var headers = Headers($"{PlatformRoot};Lineage=a87bd80c%7C1");

        this.Inject(headers);

        Assert.Equal($"{this.ExpectedOtelHeader};Lineage=a87bd80c%7C1", headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void ReplacesHeaderWithoutExtraFields()
    {
        var headers = Headers(PlatformRoot);

        this.Inject(headers);

        Assert.Equal(this.ExpectedOtelHeader, headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void KeepsUnknownFieldsInOrder()
    {
        var headers = Headers($"Self=1-33333333-333333333333333333333333;{PlatformRoot};Lineage=2:a87bd80c:1;Foo=bar");

        this.Inject(headers);

        Assert.Equal(
            $"{this.ExpectedOtelHeader};Self=1-33333333-333333333333333333333333;Lineage=2:a87bd80c:1;Foo=bar",
            headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void KeepsCasingOfExistingHeaderKey()
    {
        var headers = new Dictionary<string, string> { ["x-amzn-trace-id"] = $"{PlatformRoot};Lineage=2:a87bd80c:1" };

        this.Inject(headers);

        Assert.Single(headers);
        Assert.Equal($"{this.ExpectedOtelHeader};Lineage=2:a87bd80c:1", headers["x-amzn-trace-id"]);
    }

    [Fact]
    public void LeavesHeadersUntouchedWithoutActivity()
    {
        var headers = Headers($"{PlatformRoot};Lineage=2:a87bd80c:1");

        AWSPropagatorPipelineHandler.InjectTraceHeader(null, Baggage.Current, headers);

        Assert.Equal($"{PlatformRoot};Lineage=2:a87bd80c:1", headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void FallsBackToLambdaEnvironmentWhenHeaderIsAbsent()
    {
        Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", "test-function");
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", $"{PlatformRoot};Lineage=2:a87bd80c:1");
        var headers = Headers(null);

        this.Inject(headers);

        Assert.Equal($"{this.ExpectedOtelHeader};Lineage=2:a87bd80c:1", headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void IgnoresTraceEnvironmentVariableOutsideLambda()
    {
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", $"{PlatformRoot};Lineage=2:a87bd80c:1");
        var headers = Headers(null);

        this.Inject(headers);

        Assert.Equal(this.ExpectedOtelHeader, headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
    }

    [Fact]
    public void IsIdempotent()
    {
        var headers = Headers($"{PlatformRoot};Lineage=2:a87bd80c:1");

        this.Inject(headers);
        var first = headers[AWSPropagatorPipelineHandler.TraceHeaderName];
        this.Inject(headers);

        Assert.Equal(first, headers[AWSPropagatorPipelineHandler.TraceHeaderName]);
        Assert.Equal($"{this.ExpectedOtelHeader};Lineage=2:a87bd80c:1", first);
    }

    // The AWS SDK stores request headers in a case-insensitive dictionary.
    private static Dictionary<string, string> Headers(string? traceHeader)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/json" };
        if (traceHeader != null)
        {
            headers[AWSPropagatorPipelineHandler.TraceHeaderName] = traceHeader;
        }

        return headers;
    }

    private void Inject(IDictionary<string, string> headers) =>
        AWSPropagatorPipelineHandler.InjectTraceHeader(this.activity, Baggage.Current, headers);
}
