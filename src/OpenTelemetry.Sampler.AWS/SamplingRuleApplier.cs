// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Sampler.AWS;

internal class SamplingRuleApplier
{
    private const int MaxSeenTraceIds = 10_000;
    private readonly object boostLock = new();
    private long totalCount;
    private long anomalyCount;
    private long sampledAnomalyCount;
    private HashSet<string> seenTraceIds = new();
    private TraceIdRatioBasedSampler? boostedFixedRateSampler;
    private long boostEndTimeMillis;

    public SamplingRuleApplier(string clientId, Clock clock, SamplingRule rule, Statistics? statistics)
    {
        this.ClientId = clientId;
        this.Clock = clock;
        this.Rule = rule;
        this.RuleName = this.Rule.RuleName;
        this.Statistics = statistics ?? new Statistics();

        if (rule.ReservoirSize > 0)
        {
            // Until calling GetSamplingTargets, the default is to borrow 1/s if reservoir size is
            // positive.
            this.ReservoirSampler = new RateLimitingSampler(1, this.Clock);
            this.Borrowing = true;
        }
        else
        {
            // No reservoir sampling, we will always use the fixed rate.
            this.ReservoirSampler = new AlwaysOffSampler();
            this.Borrowing = false;
        }

        this.FixedRateSampler = new TraceIdRatioBasedSampler(rule.FixedRate);

        // We either have no reservoir sampling or borrow until we get a quota so have no end time.
        this.ReservoirEndTime = DateTimeOffset.MaxValue;

        // We don't have a SamplingTarget so are ready to report a snapshot right away.
        this.NextSnapshotTime = this.Clock.Now();
    }

    private SamplingRuleApplier(
        string clientId,
        SamplingRule rule,
        Clock clock,
        Trace.Sampler reservoirSampler,
        Trace.Sampler fixedRateSampler,
        bool borrowing,
        Statistics statistics,
        DateTimeOffset reservoirEndTime,
        DateTimeOffset nextSnapshotTime)
    {
        this.ClientId = clientId;
        this.Rule = rule;
        this.RuleName = rule.RuleName;
        this.Clock = clock;
        this.ReservoirSampler = reservoirSampler;
        this.FixedRateSampler = fixedRateSampler;
        this.Borrowing = borrowing;
        this.Statistics = statistics;
        this.ReservoirEndTime = reservoirEndTime;
        this.NextSnapshotTime = nextSnapshotTime;
    }

    internal string ClientId { get; set; }

    internal SamplingRule Rule { get; set; }

    internal string RuleName { get; set; }

    internal Clock Clock { get; set; }

    internal Statistics Statistics { get; set; }

    internal Trace.Sampler ReservoirSampler { get; set; }

    internal Trace.Sampler FixedRateSampler { get; set; }

    internal bool Borrowing { get; set; }

    internal DateTimeOffset ReservoirEndTime { get; set; }

    internal DateTimeOffset NextSnapshotTime { get; set; }

    // check if this rule applier matches the request
    public bool Matches(SamplingParameters samplingParameters, Resource resource)
    {
        string? httpTarget = null;
        string? httpUrl = null;
        string? httpMethod = null;
        string? httpHost = null;

        // Fallback values: legacy http.target / http.url / http.method, and stable server.address
        // for the host. They are only used when the attribute read above is not present.
        string? legacyHttpTarget = null;
        string? legacyHttpUrl = null;
        string? legacyHttpMethod = null;
        string? serverAddress = null;

        if (samplingParameters.Tags is not null)
        {
            foreach (var tag in samplingParameters.Tags)
            {
                if (tag.Key.Equals(SemanticConventions.AttributeUrlPath, StringComparison.Ordinal))
                {
                    httpTarget = (string?)tag.Value;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeUrlFull, StringComparison.Ordinal))
                {
                    httpUrl = (string?)tag.Value;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeHttpRequestMethod, StringComparison.Ordinal))
                {
                    httpMethod = (string?)tag.Value;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeHttpHost, StringComparison.Ordinal))
                {
                    httpHost = (string?)tag.Value;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeHttpTarget, StringComparison.Ordinal))
                {
                    legacyHttpTarget = tag.Value as string;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeHttpUrl, StringComparison.Ordinal))
                {
                    legacyHttpUrl = tag.Value as string;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeHttpMethod, StringComparison.Ordinal))
                {
                    legacyHttpMethod = tag.Value as string;
                }
                else if (tag.Key.Equals(SemanticConventions.AttributeServerAddress, StringComparison.Ordinal))
                {
                    serverAddress = tag.Value as string;
                }
            }
        }

        httpMethod ??= legacyHttpMethod;
        httpHost ??= serverAddress;

        // URL path may be in either url.path or url.full, with legacy http.target and http.url as
        // fallbacks in that order.
        httpTarget ??= GetPathFromUrl(httpUrl);
        httpTarget ??= legacyHttpTarget;
        httpTarget ??= GetPathFromUrl(legacyHttpUrl);

        var serviceName = (string)resource.Attributes.FirstOrDefault(kvp =>
                kvp.Key.Equals("service.name", StringComparison.Ordinal)).Value;

        return Matcher.AttributeMatch(samplingParameters.Tags, this.Rule.Attributes) &&
               Matcher.WildcardMatch(httpTarget, this.Rule.UrlPath) &&
               Matcher.WildcardMatch(httpMethod, this.Rule.HttpMethod) &&
               Matcher.WildcardMatch(httpHost, this.Rule.Host) &&
               Matcher.WildcardMatch(serviceName, this.Rule.ServiceName) &&
               Matcher.WildcardMatch(GetServiceType(resource), this.Rule.ServiceType) &&
               Matcher.WildcardMatch(GetArn(in samplingParameters, resource), this.Rule.ResourceArn);
    }

    public SamplingResult ShouldSample(in SamplingParameters samplingParameters)
    {
        Interlocked.Increment(ref this.Statistics.RequestCount);
        var reservoirExpired = this.Clock.Now() >= this.ReservoirEndTime;
        var result = !reservoirExpired
            ? this.ReservoirSampler.ShouldSample(in samplingParameters)
            : new SamplingResult(SamplingDecision.Drop);

        if (result.Decision != SamplingDecision.Drop)
        {
            if (this.Borrowing)
            {
                Interlocked.Increment(ref this.Statistics.BorrowCount);
            }

            Interlocked.Increment(ref this.Statistics.SampleCount);

            return result;
        }

        if (this.boostedFixedRateSampler != null &&
            this.Clock.Now().ToUnixTimeMilliseconds() < this.boostEndTimeMillis)
        {
            result = this.boostedFixedRateSampler.ShouldSample(samplingParameters);
        }
        else
        {
            result = this.FixedRateSampler.ShouldSample(samplingParameters);
        }

        if (result.Decision != SamplingDecision.Drop)
        {
            Interlocked.Increment(ref this.Statistics.SampleCount);
        }

        return result;
    }

    // take the snapshot and reset the statistics.
    public SamplingStatisticsDocument Snapshot(DateTimeOffset now)
    {
        var timestamp = this.Clock.ToDouble(now);

        var matchedRequests = Interlocked.Exchange(ref this.Statistics.RequestCount, 0L);
        var sampledRequests = Interlocked.Exchange(ref this.Statistics.SampleCount, 0L);
        var borrowedRequests = Interlocked.Exchange(ref this.Statistics.BorrowCount, 0L);

        var statiscticsDocument = new SamplingStatisticsDocument(
            this.ClientId,
            this.RuleName,
            matchedRequests,
            sampledRequests,
            borrowedRequests,
            timestamp);

        return statiscticsDocument;
    }

    public SamplingRuleApplier WithTarget(SamplingTargetDocument target, DateTimeOffset now)
    {
        var newFixedRateSampler = target.FixedRate != null
            ? new TraceIdRatioBasedSampler(target.FixedRate.Value)
            : this.FixedRateSampler;

        Trace.Sampler newReservoirSampler = new AlwaysOffSampler();
        var newReservoirEndTime = DateTimeOffset.MaxValue;
        if (target.ReservoirQuota != null && target.ReservoirQuotaTTL != null)
        {
            newReservoirSampler = target.ReservoirQuota > 0
                ? new RateLimitingSampler(target.ReservoirQuota.Value, this.Clock)
                : new AlwaysOffSampler();

            newReservoirEndTime = this.Clock.ToDateTime(target.ReservoirQuotaTTL.Value);
        }

        var newNextSnapshotTime = target.Interval != null
            ? now.AddSeconds(target.Interval.Value)
            : now.Add(AWSXRayRemoteSampler.DefaultTargetInterval);

        var applier = new SamplingRuleApplier(
            this.ClientId,
            this.Rule,
            this.Clock,
            newReservoirSampler,
            newFixedRateSampler,
            false, // no need for borrow
            this.Statistics,
            newReservoirEndTime,
            newNextSnapshotTime);

        // Apply boost rate from target response only if it raises the effective rate
        if (target.SamplingBoost != null && target.SamplingBoost.BoostRate >= this.Rule.FixedRate)
        {
            applier.boostedFixedRateSampler = new TraceIdRatioBasedSampler(target.SamplingBoost.BoostRate);
            applier.boostEndTimeMillis = (long)(target.SamplingBoost.BoostRateTTL * 1000);
        }

        return applier;
    }

    public void CountTrace(string traceId)
    {
        lock (this.boostLock)
        {
            if (this.seenTraceIds.Contains(traceId))
            {
                return;
            }

            if (this.seenTraceIds.Count < MaxSeenTraceIds)
            {
                this.seenTraceIds.Add(traceId);
            }
        }

        Interlocked.Increment(ref this.totalCount);
    }

    public void CountAnomalyTrace(bool isSampled)
    {
        Interlocked.Increment(ref this.anomalyCount);
        if (isSampled)
        {
            Interlocked.Increment(ref this.sampledAnomalyCount);
        }
    }

    public SamplingBoostStatisticsDocument? SnapshotBoostStatistics(string clientId, string serviceName, double timestamp)
    {
        long total;
        lock (this.boostLock)
        {
            total = Interlocked.Exchange(ref this.totalCount, 0);
            this.seenTraceIds = new HashSet<string>();
        }

        long anomaly = Interlocked.Exchange(ref this.anomalyCount, 0);
        long sampledAnomaly = Interlocked.Exchange(ref this.sampledAnomalyCount, 0);

        if (total == 0)
        {
            return null;
        }

        return new SamplingBoostStatisticsDocument(clientId, this.RuleName, serviceName, total, anomaly, sampledAnomaly, timestamp);
    }

    private static string GetServiceType(Resource resource)
    {
        var cloudPlatform = (string)resource.Attributes.FirstOrDefault(kvp =>
            kvp.Key.Equals("cloud.platform", StringComparison.Ordinal)).Value;

        return cloudPlatform == null ? string.Empty :
            Matcher.XRayCloudPlatform.TryGetValue(cloudPlatform, out var value) ? value : string.Empty;
    }

    // Per spec, url.full (http.url) is always populated with scheme://host/target. If scheme doesn't
    // match, assume it's bad instrumentation and ignore.
    private static string? GetPathFromUrl(string? url)
    {
        if (url == null)
        {
            return null;
        }

        var schemeEndIndex = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEndIndex > 0)
        {
            var pathIndex = url.IndexOf('/', schemeEndIndex + "://".Length);
            return pathIndex < 0 ? "/" : url.Substring(pathIndex);
        }

        return null;
    }

    private static string GetArn(in SamplingParameters samplingParameters, Resource resource)
    {
        // currently the aws resource detectors only capture ARNs for ECS and Lambda environments.
        var arn = (string?)resource.Attributes.FirstOrDefault(kvp =>
            kvp.Key.Equals("aws.ecs.container.arn", StringComparison.Ordinal)).Value;

        if (arn != null)
        {
            return arn;
        }

        if (GetServiceType(resource).Equals("AWS::Lambda::Function", StringComparison.Ordinal))
        {
            arn = (string?)samplingParameters.Tags?.FirstOrDefault(kvp => kvp.Key.Equals("faas.id", StringComparison.Ordinal)).Value;

            if (arn != null)
            {
                return arn;
            }
        }

        return string.Empty;
    }
}
