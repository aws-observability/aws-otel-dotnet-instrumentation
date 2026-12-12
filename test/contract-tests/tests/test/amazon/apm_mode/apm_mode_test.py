# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0
import time
from typing import Dict

from typing_extensions import override

from amazon.apm_mode.apm_mode_contract_test_base import (
    DISTRO_PLUGIN,
    SPAN_METRICS_CALLS,
    SPAN_METRICS_DURATION,
    SPAN_METRICS_SCOPE,
    STANDALONE_PLUGIN,
    ApmModeContractTestBase,
)
from amazon.utils.application_signals_constants import ERROR_METRIC, FAULT_METRIC, LATENCY_METRIC


class ApmModeDualTest(ApmModeContractTestBase):
    """dual: Application Signals metrics plus the CloudWatch plugin span metrics."""

    @override
    def get_apm_mode(self) -> str:
        return "dual"

    def test_dual_emits_both_metric_sets(self) -> None:
        self.send_requests()
        metrics = self.get_all_metrics(
            {LATENCY_METRIC, ERROR_METRIC, FAULT_METRIC, SPAN_METRICS_CALLS, SPAN_METRICS_DURATION}
        )
        self.assert_application_signals_metrics(metrics, present=True)
        self.assert_span_metrics(metrics)
        self.assert_server_spans_marked()
        self.assertIn("CloudWatch APM mode: dual", self.application_logs())


class ApmModeDualWithStandalonePluginTest(ApmModeContractTestBase):
    """dual with the standalone CloudWatchPlugin also listed.

    The automatic instrumentation the distribution ships skips that entry (not an IPlugin), so this
    checks that listing it does not break dual and that the distribution logs that it owns the
    wiring. The plugin's own stand-down (the AppContext switch) is covered by unit tests.
    """

    @override
    def get_apm_mode(self) -> str:
        return "dual"

    @override
    def get_application_extra_environment_variables(self) -> Dict[str, str]:
        return {
            **super().get_application_extra_environment_variables(),
            "OTEL_DOTNET_AUTO_PLUGINS": f"{DISTRO_PLUGIN}:{STANDALONE_PLUGIN}",
        }

    def test_dual_with_the_standalone_plugin_entry(self) -> None:
        self.send_requests()
        metrics = self.get_all_metrics(
            {LATENCY_METRIC, ERROR_METRIC, FAULT_METRIC, SPAN_METRICS_CALLS, SPAN_METRICS_DURATION}
        )
        self.assert_application_signals_metrics(metrics, present=True)
        self.assert_span_metrics(metrics)
        self.assertIn("the CloudWatchPlugin entry in OTEL_DOTNET_AUTO_PLUGINS registers nothing", self.application_logs())


class ApmModeV2Test(ApmModeContractTestBase):
    """v2: only the CloudWatch plugin span metrics; no Application Signals metrics."""

    @override
    def get_apm_mode(self) -> str:
        return "v2"

    def test_v2_emits_only_span_metrics(self) -> None:
        self.send_requests()
        metrics = self.get_all_metrics({SPAN_METRICS_CALLS, SPAN_METRICS_DURATION})
        # Give a late Application Signals export (interval 50ms) the chance to show up.
        time.sleep(2)
        metrics = self.get_all_metrics({SPAN_METRICS_CALLS, SPAN_METRICS_DURATION})
        self.assert_application_signals_metrics(metrics, present=False)
        self.assert_span_metrics(metrics)
        self.assert_server_spans_marked()
        self.assertIn("CloudWatch APM mode: v2", self.application_logs())


class ApmModeV1WithStandalonePluginEntryTest(ApmModeContractTestBase):
    """v1 with the standalone CloudWatchPlugin listed and an OTLP metrics exporter.

    The automatic instrumentation the distribution ships accepts only IPlugin implementations, so
    it skips the entry: start-up succeeds, the Application Signals metrics are unchanged, and there
    are no span metrics (dual or v2 turn them on).
    """

    @override
    def get_apm_mode(self) -> str:
        return "v1"

    @override
    def get_application_extra_environment_variables(self) -> Dict[str, str]:
        return {
            **super().get_application_extra_environment_variables(),
            "OTEL_DOTNET_AUTO_PLUGINS": f"{DISTRO_PLUGIN}:{STANDALONE_PLUGIN}",
        }

    def test_v1_ignores_the_standalone_plugin_entry(self) -> None:
        self.send_requests()
        metrics = self.get_all_metrics({LATENCY_METRIC, ERROR_METRIC, FAULT_METRIC})
        self.assert_application_signals_metrics(metrics, present=True)
        self.assertFalse(
            [m for m in metrics if m.scope_metrics.scope.name == SPAN_METRICS_SCOPE],
            "expected no span metrics in v1",
        )
        self.assertIn("CloudWatch APM mode: v1", self.application_logs())
