// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Moq;
using Xunit;
using static AWS.Distro.OpenTelemetry.AutoInstrumentation.AwsAttributeKeys;
using static AWS.Distro.OpenTelemetry.AutoInstrumentation.AwsSpanProcessingUtil;
using static OpenTelemetry.Trace.TraceSemanticConventions;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Tests")]
#pragma warning disable CS8602 // Possible null reference argument.
#pragma warning disable CS8604 // Possible null reference argument.
[Collection("OperationPaths")]
public class AwsSpanProcessingUtilTest
{
    private readonly ActivitySource testSource = new ActivitySource("Test Source");
    private readonly string internalOperation = "InternalOperation";
    private readonly string unknownOperation = "UnknownOperation";
    private readonly string defaultPathValue = "/";

    public AwsSpanProcessingUtilTest()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = (activitySource) => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
    }

    [Fact]
    public void TestGetIngressOperationValidName()
    {
        string validName = "ValidName";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = validName;
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(validName, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationWithnotServer()
    {
        string validName = "ValidName";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Client);
        spanDataMock.DisplayName = validName;
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(this.internalOperation, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationHttpMethodNameAndNoFallback()
    {
        string validName = "GET";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.SetTag(AttributeHttpRequestMethod, validName);
        spanDataMock.DisplayName = validName;
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(this.unknownOperation, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationEmptyNameAndNoFallback()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = string.Empty;
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(this.unknownOperation, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationUnknownNameAndNoFallback()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = this.unknownOperation;
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(this.unknownOperation, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationInvalidNameAndValidTarget()
    {
        string invalidName = string.Empty;
        string validTarget = "/";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = invalidName;
        spanDataMock.SetTag(AttributeUrlPath, validTarget);
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(validTarget, actualOperation);
    }

    [Fact]
    public void TestGetIngressOperationInvalidNameAndValidTargetAndMethod()
    {
        string invalidName = string.Empty;
        string validTarget = "/";
        string validMethod = "GET";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = invalidName;
        spanDataMock.SetTag(AttributeHttpRequestMethod, validMethod);
        spanDataMock.SetTag(AttributeUrlPath, validTarget);
        spanDataMock.Start();
        string actualOperation = AwsSpanProcessingUtil.GetIngressOperation(spanDataMock);
        Assert.Equal(validMethod + " " + validTarget, actualOperation);
    }

#if !NETFRAMEWORK
    [Fact]
    public void TestGetIngressOperationInvalidNameWithHttpContextPresentAndRouteDataAvailable()
    {
        var routeTemplate = "/test/{id}";
        string invalidName = string.Empty;
        string validTarget = "/";
        string validMethod = "GET";

        // Arrange
        var contextMock = new Mock<HttpContext>();
        var featuresMock = new Mock<IFeatureCollection>();
        var exceptionHandlerFeatureMock = new Mock<IExceptionHandlerPathFeature>();

        // Set up the RoutePattern
        var routePattern = RoutePatternFactory.Parse(routeTemplate);
        var routeEndpoint = new RouteEndpoint(
            requestDelegate: (context) => Task.CompletedTask,
            routePattern: routePattern,
            order: 0,
            metadata: new EndpointMetadataCollection(),
            displayName: "RouteTemplateTest");

        // Configure the exception handler feature to return the route endpoint
        exceptionHandlerFeatureMock.Setup(f => f.Endpoint).Returns(routeEndpoint);

        // Set up the Features collection
        featuresMock.Setup(f => f.Get<IExceptionHandlerPathFeature>()).Returns(exceptionHandlerFeatureMock.Object);
        contextMock.Setup(c => c.Features).Returns(featuresMock.Object);

        // Act
        var context = contextMock.Object;

        Activity? spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        if (spanDataMock != null)
        {
            spanDataMock.DisplayName = invalidName;
            spanDataMock.SetTag(AttributeHttpRequestMethod, validMethod);
            spanDataMock.SetTag(AttributeUrlPath, validTarget);
            spanDataMock.SetCustomProperty("HttpContextWeakRef", new WeakReference<HttpContext>(context));
            spanDataMock.Start();

            string actualOperation = GetIngressOperation(spanDataMock);
            Assert.Equal(validMethod + " " + routeTemplate, actualOperation);
        }
    }
#endif

    [Fact]
    public void TestGetIngressOperationInvalidNameWithHttpContextPresentAndRouteDataNotAvailable()
    {
        string invalidName = string.Empty;
        string validTarget = "/test";
        string validMethod = "GET";

        var contextMock = new Mock<HttpContext>();
        var featuresMock = new Mock<IFeatureCollection>();
        var exceptionHandlerFeatureMock = new Mock<IExceptionHandlerPathFeature>();

        RouteEndpoint? routeEndpoint = null;

        exceptionHandlerFeatureMock.Setup(f => f.Endpoint).Returns(routeEndpoint);

        featuresMock.Setup(f => f.Get<IExceptionHandlerPathFeature>()).Returns(exceptionHandlerFeatureMock.Object);
        contextMock.Setup(c => c.Features).Returns(featuresMock.Object);
        var context = contextMock.Object;

        Activity? spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        if (spanDataMock != null)
        {
            spanDataMock.DisplayName = invalidName;
            spanDataMock.SetTag(AttributeHttpRequestMethod, validMethod);
            spanDataMock.SetTag(AttributeUrlPath, validTarget);
            spanDataMock.SetCustomProperty("HttpContextWeakRef", new WeakReference<HttpContext>(context));
            spanDataMock.Start();

            string actualOperation = GetIngressOperation(spanDataMock);
            Assert.Equal(validMethod + " " + validTarget, actualOperation);
        }
    }

    [Fact]
    public void TestGetEgressOperationUseInternalOperation()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer);
        spanDataMock.DisplayName = string.Empty;
        spanDataMock.Start();
        string? actualOperation = AwsSpanProcessingUtil.GetEgressOperation(spanDataMock);
        Assert.Equal(this.internalOperation, actualOperation);
    }

    [Fact]
    public void TestGetEgressOperationUseLocalOperation()
    {
        string operation = "TestOperation";
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.SetTag(AttributeAWSLocalOperation, operation);
        spanDataMock.Start();
        string? actualOperation = AwsSpanProcessingUtil.GetEgressOperation(spanDataMock);
        Assert.Equal(operation, actualOperation);
    }

    [Fact]
    public void TestExtractAPIPathValueEmptyTarget()
    {
        string invalidTarget = string.Empty;
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(invalidTarget);
        Assert.Equal(this.defaultPathValue, pathValue);
    }

    [Fact]
    public void TestExtractAPIPathValueNullTarget()
    {
        string? invalidTarget = null;
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(invalidTarget);
        Assert.Equal(this.defaultPathValue, pathValue);
    }

    [Fact]
    public void TestExtractAPIPathValueNoSlash()
    {
        string invalidTarget = "users";
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(invalidTarget);
        Assert.Equal(this.defaultPathValue, pathValue);
    }

    [Fact]
    public void TestExtractAPIPathValueOnlySlash()
    {
        string invalidTarget = "/";
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(invalidTarget);
        Assert.Equal(this.defaultPathValue, pathValue);
    }

    [Fact]
    public void TestExtractAPIPathValueOnlySlashAtEnd()
    {
        string invalidTarget = "users/";
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(invalidTarget);
        Assert.Equal(this.defaultPathValue, pathValue);
    }

    [Fact]
    public void TestExtractAPIPathValidPath()
    {
        string validTarget = "/users/1/pet?query#fragment";
        string pathValue = AwsSpanProcessingUtil.ExtractAPIPathValue(validTarget);
        Assert.Equal("/users", pathValue);
    }

    [Fact]
    public void TestIsKeyPresentKeyPresent()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.SetTag(AttributeUrlPath, "target");
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.IsKeyPresent(spanDataMock, AttributeUrlPath));
    }

    [Fact]
    public void TestIsKeyPresentKeyAbsent()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.IsKeyPresent(spanDataMock, AttributeUrlPath));
    }

    [Fact]
    public void TestIsAwsSpanTrue()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.SetTag(AttributeRpcSystem, "aws-api");
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.IsAwsSDKSpan(spanDataMock));
    }

    [Fact]
    public void TestIsAwsSpanFalse()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.IsAwsSDKSpan(spanDataMock));
    }

    [Fact]
    public void TestIsDBSpanTrue()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.SetTag(AttributeDbSystem, "sqlite");
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.IsDBSpan(spanDataMock));
    }

    [Fact]
    public void TestIsDBSpanTrueWithStableSemanticConventions()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Client);
        spanDataMock.SetTag("db.system.name", "mongodb");
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.IsDBSpan(spanDataMock));
    }

    [Fact]
    public void TestIsDBSpanFalse()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.IsDBSpan(spanDataMock));
    }

    [Fact]
    public void TestShouldUseInternalOperationFalse()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        Assert.False(AwsSpanProcessingUtil.ShouldUseInternalOperation(spanDataMock));

        spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer);
        spanDataMock.Start();
        using (var subActivity = this.testSource.StartActivity("test Child"))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.False(AwsSpanProcessingUtil.ShouldUseInternalOperation(spanDataMock));
        }
    }

    [Fact]
    public void TestShouldGenerateServiceMetricAttributes()
    {
        var spanDataMock = this.testSource.StartActivity("test");
        spanDataMock.Start();
        using (var subActivity = this.testSource.StartActivity("test Child", ActivityKind.Server))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.True(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(subActivity));
        }

        using (var subActivity = this.testSource.StartActivity("test Child", ActivityKind.Consumer))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(subActivity));
        }

        using (var subActivity = this.testSource.StartActivity("test Child", ActivityKind.Internal))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(subActivity));
        }

        using (var subActivity = this.testSource.StartActivity("test Child", ActivityKind.Producer))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(subActivity));
        }

        using (var subActivity = this.testSource.StartActivity("test Child", ActivityKind.Client))
        {
            subActivity.SetParentId(spanDataMock.TraceId, spanDataMock.SpanId);
            subActivity.Start();
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(subActivity));
        }
    }

    [Fact]
    public void TestShouldGenerateDependencyMetricAttributes()
    {
        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server))
        {
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Internal))
        {
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer))
        {
            Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Producer))
        {
            Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Client))
        {
            Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        var parentSpan = this.testSource.StartActivity("test Parent");
        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer))
        {
            spanDataMock.SetParentId(parentSpan.TraceId, parentSpan.SpanId);
            spanDataMock.SetTag(AttributeMessagingOperation, MessagingOperationValues.Process);
            spanDataMock.SetTag(AttributeAWSConsumerParentSpanKind, ActivityKind.Consumer.ToString());
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer))
        {
            spanDataMock.SetTag(AttributeMessagingOperation, MessagingOperationValues.Process);
            spanDataMock.SetTag(AttributeAWSConsumerParentSpanKind, ActivityKind.Consumer.ToString());
            Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        }
    }

    [Fact]
    public void TestIsLocalRoot()
    {
        using (var spanDataMock = this.testSource.StartActivity("test"))
        {
            Assert.True(AwsSpanProcessingUtil.IsLocalRoot(spanDataMock));
        }

        var parentSpan = this.testSource.StartActivity("test Parent");
        using (var spanDataMock = this.testSource.StartActivity("test"))
        {
            spanDataMock.SetParentId(parentSpan.TraceId, parentSpan.SpanId);
            Assert.False(AwsSpanProcessingUtil.IsLocalRoot(spanDataMock));
        }

        using (var spanDataMock = this.testSource.StartActivity("test"))
        {
            spanDataMock.SetParentId(parentSpan.TraceId, parentSpan.SpanId);
            PropertyInfo? propertyInfo = typeof(Activity).GetProperty("HasRemoteParent", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            MethodInfo? setterMethodInfo = propertyInfo.GetSetMethod(true);
            setterMethodInfo.Invoke(spanDataMock, new object[] { true });
            Assert.True(AwsSpanProcessingUtil.IsLocalRoot(spanDataMock));
        }

        parentSpan.Dispose();
        using (var spanDataMock = this.testSource.StartActivity("test"))
        {
            PropertyInfo? propertyInfo = typeof(Activity).GetProperty("HasRemoteParent", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            MethodInfo? setterMethodInfo = propertyInfo.GetSetMethod(true);
            setterMethodInfo.Invoke(spanDataMock, new object[] { true });
            Assert.True(AwsSpanProcessingUtil.IsLocalRoot(spanDataMock));
        }
    }

    [Fact]
    public void TestIsConsumerProcessSpanFalse()
    {
        var spanDataMock = this.testSource.StartActivity("test");
        Assert.False(AwsSpanProcessingUtil.IsConsumerProcessSpan(spanDataMock));
    }

    [Fact]
    public void TestNoMetricAttributesForSqsConsumerSpanAwsSdk()
    {
        ActivitySource awsActivitySource = new ActivitySource("Amazon.AWS.AWSClientInstrumentation");
        var spanDataMock = awsActivitySource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
    }

    [Fact]
    public void TestMetricAttributesGeneratedForOtherInstrumentationSqsConsumerSpan()
    {
        var spanDataMock = this.testSource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
    }

    [Fact]
    public void TestNoMetricAttributesForAwsSdkSqsConsumerProcessSpan()
    {
        ActivitySource awsActivitySource = new ActivitySource("Amazon.AWS.AWSClientInstrumentation");
        var spanDataMock = awsActivitySource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.SetTag(AttributeMessagingOperation, MessagingOperationValues.Process);
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        spanDataMock.Dispose();

        spanDataMock = awsActivitySource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.SetTag(AttributeMessagingOperation, MessagingOperationValues.Receive);
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        spanDataMock.Dispose();
    }

    [Fact]
    public void TestIsConsumerProcessSpanWithStableMessagingOperationType()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeMessagingOperationType, MessagingOperationValues.Process);
        Assert.True(AwsSpanProcessingUtil.IsConsumerProcessSpan(spanDataMock));
        spanDataMock.Dispose();

        // messaging.operation (legacy) keeps priority when both are present.
        spanDataMock = this.testSource.StartActivity("test", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeMessagingOperation, MessagingOperationValues.Receive);
        spanDataMock.SetTag(AttributeMessagingOperationType, MessagingOperationValues.Process);
        Assert.False(AwsSpanProcessingUtil.IsConsumerProcessSpan(spanDataMock));
        spanDataMock.Dispose();
    }

    [Fact]
    public void TestAwsSdkSqsConsumerSpanWithStableMessagingOperationType()
    {
        ActivitySource awsActivitySource = new ActivitySource("Amazon.AWS.AWSClientInstrumentation");
        var spanDataMock = awsActivitySource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.SetTag(AttributeMessagingOperationType, MessagingOperationValues.Process);
        spanDataMock.Start();
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.False(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        spanDataMock.Dispose();

        spanDataMock = awsActivitySource.StartActivity("SQS.ReceiveMessage", ActivityKind.Consumer);
        spanDataMock.SetTag(AttributeAWSServiceName, "SQS");
        spanDataMock.SetTag(AttributeMessagingOperationType, MessagingOperationValues.Receive);
        spanDataMock.Start();
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateServiceMetricAttributes(spanDataMock));
        Assert.True(AwsSpanProcessingUtil.ShouldGenerateDependencyMetricAttributes(spanDataMock));
        spanDataMock.Dispose();
    }

    [Fact]
    public void TestGetIngressOperationInvalidNameAndLegacyTargetAndMethod()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = string.Empty;
        spanDataMock.SetTag(AttributeHttpMethod, "GET");
        spanDataMock.SetTag(AttributeHttpTarget, "/users/123");
        spanDataMock.Start();
        Assert.Equal("GET /users", AwsSpanProcessingUtil.GetIngressOperation(spanDataMock));
        spanDataMock.Dispose();

        // Span name equal to the legacy http.method is treated as invalid as before.
        spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = "GET";
        spanDataMock.SetTag(AttributeHttpMethod, "GET");
        spanDataMock.SetTag(AttributeHttpTarget, "/users/123");
        spanDataMock.Start();
        Assert.Equal("GET /users", AwsSpanProcessingUtil.GetIngressOperation(spanDataMock));
        spanDataMock.Dispose();
    }

    [Fact]
    public void TestGetIngressOperationStableAttributesTakePriorityOverLegacy()
    {
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = string.Empty;
        spanDataMock.SetTag(AttributeHttpRequestMethod, "POST");
        spanDataMock.SetTag(AttributeHttpMethod, "GET");
        spanDataMock.SetTag(AttributeUrlPath, "/orders/1");
        spanDataMock.SetTag(AttributeHttpTarget, "/users/123");
        spanDataMock.Start();
        Assert.Equal("POST /orders", AwsSpanProcessingUtil.GetIngressOperation(spanDataMock));
        spanDataMock.Dispose();
    }

    [Fact]
    public void TestGetIngressOperationValidNameWithLegacyTargetIsUnchanged()
    {
        // Only url.path forces the operation to be derived from the path; a valid span name on a
        // span that only has http.target keeps being used, as before.
        var spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = "ValidName";
        spanDataMock.SetTag(AttributeHttpMethod, "GET");
        spanDataMock.SetTag(AttributeHttpTarget, "/users/123");
        spanDataMock.Start();
        Assert.Equal("ValidName", AwsSpanProcessingUtil.GetIngressOperation(spanDataMock));
        spanDataMock.Dispose();
    }

#if !NETFRAMEWORK
    [Fact]
    public void TestGetIngressOperationRouteDataWithLegacyHttpMethod()
    {
        var routeTemplate = "/test/{id}";
        var contextMock = new Mock<HttpContext>();
        var featuresMock = new Mock<IFeatureCollection>();
        var exceptionHandlerFeatureMock = new Mock<IExceptionHandlerPathFeature>();
        var routeEndpoint = new RouteEndpoint(
            requestDelegate: (context) => Task.CompletedTask,
            routePattern: RoutePatternFactory.Parse(routeTemplate),
            order: 0,
            metadata: new EndpointMetadataCollection(),
            displayName: "RouteTemplateTest");
        exceptionHandlerFeatureMock.Setup(f => f.Endpoint).Returns(routeEndpoint);
        featuresMock.Setup(f => f.Get<IExceptionHandlerPathFeature>()).Returns(exceptionHandlerFeatureMock.Object);
        contextMock.Setup(c => c.Features).Returns(featuresMock.Object);

        Activity? spanDataMock = this.testSource.StartActivity("test", ActivityKind.Server);
        spanDataMock.DisplayName = string.Empty;
        spanDataMock.SetTag(AttributeHttpMethod, "GET");
        spanDataMock.SetTag(AttributeHttpTarget, "/test/1");
        spanDataMock.SetCustomProperty("HttpContextWeakRef", new WeakReference<HttpContext>(contextMock.Object));
        spanDataMock.Start();
        Assert.Equal("GET " + routeTemplate, GetIngressOperation(spanDataMock));
        spanDataMock.Dispose();
    }
#endif

    [Fact]
    public void TestSqlDialectKeywordsOrder()
    {
        List<string> keywords = AwsSpanProcessingUtil.GetDialectKeywords();
        int prevKeywordLength = int.MaxValue;
        foreach (var keyword in keywords)
        {
            int currKeywordLength = keyword.Length;
            Assert.True(prevKeywordLength >= currKeywordLength);
            prevKeywordLength = currKeywordLength;
        }
    }

    [Fact]
    public void TestSqlDialectKeywordsMaxLength()
    {
        var keywords = AwsSpanProcessingUtil.GetDialectKeywords();
        foreach (var keyword in keywords)
        {
            Assert.True(keyword.Length <= AwsSpanProcessingUtil.MaxKeywordLength);
        }
    }

    // --- Tests for OTEL_AWS_HTTP_OPERATION_PATHS and ApplyOperationPathSpanName ---
    [Fact]
    public void TestApplyOperationPathMatchesUrlPath()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests/{id}/leaderboard,/api/contests/{id},/api/contests");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests/123/leaderboard");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/contests/{id}/leaderboard", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathFallsBackToHttpTarget()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/teams/{id},/api/teams");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeHttpTarget, "/api/teams/5?include=roster");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/teams/{id}", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathLongestMatchWins()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests/{id}/leaderboard,/api/contests/{id},/api/contests,/api");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests/42");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/contests/{id}", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathSameLengthFirstConfigWins()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/v1/{userId},/api/{version}/user1");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/v1/user1");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/v1/{userId}", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathNoMatchReturnsOriginal()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests/{id}");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /unknown", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/unknown/path");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /unknown", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathEmptyConfigReturnsOriginal()
    {
        AwsSpanProcessingUtil.ResetOperationPaths();
        using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
        var result = AwsSpanProcessingUtil.ApplyOperationPathSpanName(span!);
        Assert.Equal(span, result);
    }

    [Fact]
    public void TestApplyOperationPathNoHttpMethod()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("/api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("/api/contests", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathTrailingSlashNormalized()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests/");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/contests", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathQueryStringStripped()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests?page=1&size=10");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/contests", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathColonParamWildcard()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/users/:userId/stats");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/users/42/stats");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/users/:userId/stats", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathStarWildcard()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/*/users/*");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/v2/users/42");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api/*/users/*", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

    [Fact]
    public void TestApplyOperationPathPatternLongerThanUrl()
    {
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests/{id}");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            using var span = this.testSource.StartActivity("GET /api", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            AwsSpanProcessingUtil.ApplyOperationPathSpanName(span);
            Assert.Equal("GET /api", span.DisplayName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }

#if !NETFRAMEWORK
    [Fact]
    public void TestGetIngressOperationPathOverrideTakesPrecedenceOverRouteTemplate()
    {
        // The configured path must win over the framework route template. Use distinct values so
        // the assertion fails if the route template is used instead of the configured path.
        Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, "/api/contests/{contestId}");
        AwsSpanProcessingUtil.ResetOperationPaths();
        try
        {
            var contextMock = new Mock<HttpContext>();
            var featuresMock = new Mock<IFeatureCollection>();
            var exceptionHandlerFeatureMock = new Mock<IExceptionHandlerPathFeature>();

            var routePattern = RoutePatternFactory.Parse("/api/contests/{id}");
            var routeEndpoint = new RouteEndpoint(
                requestDelegate: (context) => Task.CompletedTask,
                routePattern: routePattern,
                order: 0,
                metadata: new EndpointMetadataCollection(),
                displayName: "RouteTemplateTest");

            exceptionHandlerFeatureMock.Setup(f => f.Endpoint).Returns(routeEndpoint);
            featuresMock.Setup(f => f.Get<IExceptionHandlerPathFeature>()).Returns(exceptionHandlerFeatureMock.Object);
            contextMock.Setup(c => c.Features).Returns(featuresMock.Object);

            using var span = this.testSource.StartActivity("GET", ActivityKind.Server);
            span!.SetTag(AttributeUrlPath, "/api/contests/42");
            span.SetTag(AttributeHttpRequestMethod, "GET");
            span.SetCustomProperty("HttpContextWeakRef", new WeakReference<HttpContext>(contextMock.Object));
            span.Start();

            string actualOperation = GetIngressOperation(span);
            Assert.Equal("GET /api/contests/{contestId}", actualOperation);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OtelAwsHttpOperationPathsConfig, null);
            AwsSpanProcessingUtil.ResetOperationPaths();
        }
    }
#endif
}
