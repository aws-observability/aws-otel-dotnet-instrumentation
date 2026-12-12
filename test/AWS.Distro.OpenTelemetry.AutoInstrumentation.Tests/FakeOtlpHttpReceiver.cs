// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

/// <summary>
/// An in-process OTLP/HTTP (protobuf) receiver on 127.0.0.1 and a free port, standing in for one of
/// the CloudWatch agent's OTLP ports (:4316 or :4318). It records every metrics and traces request.
/// </summary>
internal sealed class FakeOtlpHttpReceiver : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly Task loop;

    public FakeOtlpHttpReceiver(string name)
    {
        this.Name = name;
        this.Port = GetFreePort();
        this.listener.Prefixes.Add($"http://127.0.0.1:{this.Port}/");
        this.listener.Start();
        this.loop = Task.Run(this.ServeAsync);
    }

    public string Name { get; }

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{this.Port}";

    public string MetricsUrl => this.BaseUrl + "/v1/metrics";

    public string TracesUrl => this.BaseUrl + "/v1/traces";

    public ConcurrentQueue<ExportMetricsServiceRequest> MetricsRequests { get; } = new();

    public ConcurrentQueue<ExportTraceServiceRequest> TraceRequests { get; } = new();

    /// <summary>
    /// Gets the instrumentation scope names of every metric received.
    /// </summary>
    public IReadOnlyCollection<string> MetricScopes => this.MetricsRequests
        .SelectMany(request => request.ResourceMetrics)
        .SelectMany(resource => resource.ScopeMetrics)
        .Where(scope => scope.Metrics.Count > 0)
        .Select(scope => scope.Scope.Name)
        .Distinct()
        .ToList();

    public IReadOnlyList<global::OpenTelemetry.Proto.Trace.V1.Span> Spans => this.TraceRequests
        .SelectMany(request => request.ResourceSpans)
        .SelectMany(resource => resource.ScopeSpans)
        .SelectMany(scope => scope.Spans)
        .ToList();

    public IEnumerable<global::OpenTelemetry.Proto.Metrics.V1.Metric> Metrics(string scopeName, string metricName) => this.MetricsRequests
        .SelectMany(request => request.ResourceMetrics)
        .SelectMany(resource => resource.ScopeMetrics)
        .Where(scope => scope.Scope.Name == scopeName)
        .SelectMany(scope => scope.Metrics)
        .Where(metric => metric.Name == metricName);

    /// <summary>
    /// The metrics of the last request that contains the metric: the current value of a
    /// cumulative metric that was exported more than once (a flush, then the final export on shutdown).
    /// </summary>
    public IEnumerable<global::OpenTelemetry.Proto.Metrics.V1.Metric> LatestMetrics(string scopeName, string metricName)
    {
        foreach (var request in this.MetricsRequests.Reverse())
        {
            var metrics = request.ResourceMetrics
                .SelectMany(resource => resource.ScopeMetrics)
                .Where(scope => scope.Scope.Name == scopeName)
                .SelectMany(scope => scope.Metrics)
                .Where(metric => metric.Name == metricName)
                .ToList();
            if (metrics.Count > 0)
            {
                return metrics;
            }
        }

        return Enumerable.Empty<global::OpenTelemetry.Proto.Metrics.V1.Metric>();
    }

    public void Dispose()
    {
        this.stopping.Cancel();
        this.listener.Stop();
        this.listener.Close();
        try
        {
            this.loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        this.stopping.Dispose();
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task ServeAsync()
    {
        while (!this.stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await this.listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (this.stopping.IsCancellationRequested || !this.listener.IsListening)
            {
                return;
            }

            try
            {
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body).ConfigureAwait(false);
                var payload = body.ToArray();
                switch (context.Request.Url?.AbsolutePath)
                {
                    case "/v1/metrics":
                        this.MetricsRequests.Enqueue(ExportMetricsServiceRequest.Parser.ParseFrom(payload));
                        break;
                    case "/v1/traces":
                        this.TraceRequests.Enqueue(ExportTraceServiceRequest.Parser.ParseFrom(payload));
                        break;
                }

                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/x-protobuf";
            }
            catch (Exception)
            {
                context.Response.StatusCode = 400;
            }
            finally
            {
                context.Response.Close();
            }
        }
    }
}
