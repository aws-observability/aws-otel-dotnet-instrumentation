# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0
"""
Contract tests for CLOUDWATCH_APM_MODE: the distribution, running under the real automatic
instrumentation, emits Application Signals metrics, the bundled CloudWatch plugin span metrics, or
both. All signals go to the one mock collector, so the tests tell them apart by instrumentation scope.
"""
from typing import Dict, List, Set

from mock_collector_client import ResourceScopeMetric, ResourceScopeSpan
from typing_extensions import override

from amazon.base.contract_test_base import ContractTestBase
from amazon.utils.application_signals_constants import AWS_LOCAL_SERVICE, ERROR_METRIC, FAULT_METRIC, LATENCY_METRIC
from opentelemetry.proto.trace.v1.trace_pb2 import Span

APPLICATION_SIGNALS_SCOPE: str = "AwsSpanMetricsProcessor"
SPAN_METRICS_SCOPE: str = "cloudwatch.plugin.otel.span_metrics"
SPAN_METRICS_CALLS: str = "traces.span.metrics.calls"
SPAN_METRICS_DURATION: str = "traces.span.metrics.duration"
SPAN_METRICS_MARKER: str = "aws.otel.span.metrics.schema"
DISTRO_PLUGIN: str = "AWS.Distro.OpenTelemetry.AutoInstrumentation.Plugin, AWS.Distro.OpenTelemetry.AutoInstrumentation"
STANDALONE_PLUGIN: str = "AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin, AWS.OpenTelemetry.CloudWatchPluginOtel"


class ApmModeContractTestBase(ContractTestBase):
    """Base class: the AppSignals.NetCore application with a CLOUDWATCH_APM_MODE."""

    @override
    @staticmethod
    def get_application_image_name() -> str:
        return "aws-application-signals-tests-appsignals.netcore-app"

    @override
    def get_application_wait_pattern(self) -> str:
        return "Content root path: /app"

    def get_apm_mode(self) -> str:
        raise NotImplementedError

    @override
    def get_application_extra_environment_variables(self) -> Dict[str, str]:
        # The base sets OTEL_METRICS_EXPORTER=none (the v1 launch-script default); the mode needs the
        # OTLP metrics exporter, which here goes to the mock collector like every other signal.
        return {
            "CLOUDWATCH_APM_MODE": self.get_apm_mode(),
            "OTEL_METRICS_EXPORTER": "otlp",
        }

    def send_requests(self) -> None:
        self.do_send_request("success", "GET", 200)
        self.do_send_request("fault", "GET", 500)

    def get_all_metrics(self, present: Set[str]) -> List[ResourceScopeMetric]:
        return self.mock_collector_client.get_metrics(present, False)

    def assert_span_metrics(self, metrics: List[ResourceScopeMetric]) -> None:
        calls = [m for m in metrics if m.metric.name == SPAN_METRICS_CALLS]
        self.assertTrue(calls, "expected traces.span.metrics.calls")
        for metric in calls:
            self.assertEqual(SPAN_METRICS_SCOPE, metric.scope_metrics.scope.name)
        routes: Set[str] = set()
        statuses: Set[str] = set()
        for metric in calls:
            for point in metric.metric.sum.data_points:
                attributes = self._get_attribute_values(point.attributes)
                if attributes.get("span.kind") == "SERVER":
                    self.assertGreaterEqual(point.as_int, 1)
                    routes.add(attributes.get("http.route"))
                    statuses.add(attributes.get("status.code"))
        self.assertIn("/success", routes)
        self.assertIn("/fault", routes)
        self.assertIn("ERROR", statuses)
        durations = [m for m in metrics if m.metric.name == SPAN_METRICS_DURATION]
        self.assertTrue(durations, "expected traces.span.metrics.duration")
        for metric in durations:
            self.assertEqual(SPAN_METRICS_SCOPE, metric.scope_metrics.scope.name)

    def assert_application_signals_metrics(self, metrics: List[ResourceScopeMetric], present: bool) -> None:
        names = {LATENCY_METRIC, ERROR_METRIC, FAULT_METRIC}
        found = [m for m in metrics if m.scope_metrics.scope.name == APPLICATION_SIGNALS_SCOPE or m.metric.name.lower() in names]
        if present:
            self.assertTrue(found, "expected Application Signals metrics")
            for metric in found:
                self.assertEqual(APPLICATION_SIGNALS_SCOPE, metric.scope_metrics.scope.name)
        else:
            self.assertFalse(found, "expected no Application Signals metrics")

    def assert_server_spans_marked(self) -> None:
        spans: List[ResourceScopeSpan] = self.mock_collector_client.get_traces()
        server = [s.span for s in spans if s.span.kind == Span.SPAN_KIND_SERVER]
        self.assertTrue(server, "expected SERVER spans")
        for span in server:
            attributes = self._get_attribute_values(span.attributes)
            self.assertEqual("v1", attributes.get(SPAN_METRICS_MARKER))
            # The aws.* span attributes stay in every mode, for the service map and trace views.
            self.assertEqual(self.get_application_otel_service_name(), attributes.get(AWS_LOCAL_SERVICE))

    def application_logs(self) -> str:
        return self.application.get_logs()[0].decode()

    # The base class asserts v1 attributes through do_test_requests, which these tests do not use.
    @override
    def _assert_aws_span_attributes(self, resource_scope_spans: List[ResourceScopeSpan], path: str, **kwargs) -> None:
        return

    @override
    def _assert_semantic_conventions_span_attributes(
        self, resource_scope_spans: List[ResourceScopeSpan], method: str, path: str, status_code: int, **kwargs
    ) -> None:
        return

    @override
    def _assert_metric_attributes(
        self, resource_scope_metrics: List[ResourceScopeMetric], metric_name: str, expected_sum: int, **kwargs
    ) -> None:
        return
