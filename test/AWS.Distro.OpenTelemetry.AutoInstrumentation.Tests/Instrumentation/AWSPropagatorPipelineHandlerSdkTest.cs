// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Net;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.SQS;
using Amazon.SQS.Model;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AWS.Implementation;
using OpenTelemetry.Trace;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests.Instrumentation;

/// <summary>
/// Sends a real AWS SDK request through the instrumented pipeline and checks the X-Amzn-Trace-Id header on the
/// wire. Unlike <see cref="AWSPropagatorPipelineHandlerTest"/>, this fails if the SDK stops writing the Lambda
/// trace header before <see cref="AWSPropagatorPipelineHandler"/> runs, or overwrites it afterwards.
/// </summary>
// Serialized with the other tests that set AWS_LAMBDA_FUNCTION_NAME.
[Collection("AWS credential providers")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
public class AWSPropagatorPipelineHandlerSdkTest : IDisposable
{
    private const string PlatformRoot = "Root=1-11111111-111111111111111111111111;Parent=2222222222222222;Sampled=0";
    private const string Lineage = "Lineage=2:a87bd80c:1";

    private readonly string? originalFunctionName = Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME");
    private readonly string? originalTraceId = Environment.GetEnvironmentVariable("_X_AMZN_TRACE_ID");

    public AWSPropagatorPipelineHandlerSdkTest()
    {
        Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", "test-function");
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", this.originalFunctionName);
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", this.originalTraceId);
        RuntimePipelineCustomizerRegistry.Instance.Deregister(new AWSTracingPipelineCustomizer(new()).UniqueName);
    }

    [Fact]
    public async Task SendsLineageFromLambdaTraceHeaderOnSdkRequest()
    {
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", $"{PlatformRoot};{Lineage}");

        var (sent, awsActivity) = await SendListQueuesAsync();

        Assert.Equal($"{ExpectedHeader(awsActivity)};{Lineage}", sent);
    }

    [Fact]
    public async Task SendsSpanContextWithoutLineageWhenLambdaTraceHeaderHasNone()
    {
        Environment.SetEnvironmentVariable("_X_AMZN_TRACE_ID", PlatformRoot);

        var (sent, awsActivity) = await SendListQueuesAsync();

        Assert.Equal(ExpectedHeader(awsActivity), sent);
    }

    private static string ExpectedHeader(Activity activity)
    {
        var traceId = activity.TraceId.ToHexString();
        return $"Root=1-{traceId.Substring(0, 8)}-{traceId.Substring(8)};Parent={activity.SpanId.ToHexString()};Sampled=1";
    }

    private static async Task<(string? Sent, Activity AwsActivity)> SendListQueuesAsync()
    {
        var activities = new List<Activity>();
        var handler = new CapturingHandler();

        using (Sdk.CreateTracerProviderBuilder()
                   .SetSampler(new AlwaysOnSampler())
                   .AddAWSInstrumentation()
                   .AddProcessor(new CollectingProcessor(activities))
                   .Build())
        {
            var config = new AmazonSQSConfig
            {
                RegionEndpoint = RegionEndpoint.USEast1,
                HttpClientFactory = new CapturingHttpClientFactory(handler),
            };
            using var sqs = new AmazonSQSClient(new BasicAWSCredentials("test-access-key", "test-secret-key"), config);

            await sqs.ListQueuesAsync(new ListQueuesRequest());
        }

        var awsActivity = Assert.Single(activities, a => a.Source.Name == AWSTracingPipelineHandler.ActivitySourceName);
        var sent = Assert.Single(handler.TraceHeaders);
        return (sent, awsActivity);
    }

    private sealed class CollectingProcessor : BaseProcessor<Activity>
    {
        private readonly List<Activity> activities;

        public CollectingProcessor(List<Activity> activities) => this.activities = activities;

        public override void OnEnd(Activity data) => this.activities.Add(data);
    }

    private sealed class CapturingHttpClientFactory : HttpClientFactory
    {
        private readonly HttpMessageHandler handler;

        public CapturingHttpClientFactory(HttpMessageHandler handler) => this.handler = handler;

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(this.handler, disposeHandler: false);
    }

    // Records the trace header of each request and answers it, so nothing leaves the process.
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string?> TraceHeaders { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.TraceHeaders.Add(
                request.Headers.TryGetValues(AWSPropagatorPipelineHandler.TraceHeaderName, out var values)
                    ? string.Join(",", values)
                    : null);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/x-amz-json-1.0"),
            });
        }
    }
}
