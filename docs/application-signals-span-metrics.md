# Application Signals and OpenTelemetry span metrics (`CLOUDWATCH_APM_MODE`)

With Application Signals enabled (`OTEL_AWS_APPLICATION_SIGNALS_ENABLED=true`), the distribution
computes Application Signals metrics (`Latency`, `Error`, `Fault`) in-process from every span and
sends them to the CloudWatch agent's Application Signals endpoint (`:4316`). The distribution also
bundles the
[CloudWatch plugin for OpenTelemetry](../src/AWS.OpenTelemetry.CloudWatch.Plugin/README.md)
(`AWS.OpenTelemetry.CloudWatchPluginOtel`), which derives the OpenTelemetry span metrics
`traces.span.metrics.calls` (counter, `{call}`) and `traces.span.metrics.duration` (histogram,
seconds) under the instrumentation scope `cloudwatch.plugin.otel.span_metrics`. These are exported
by the standard OTLP metrics exporter, normally to the CloudWatch agent's OTLP endpoint (`:4318`).

`CLOUDWATCH_APM_MODE` selects which of the two the distribution emits:

| Mode | Application Signals metrics (`:4316`) | Span metrics `traces.span.metrics.*` (`:4318`) | Traces default | Defaults (only when unset) |
| --- | --- | --- | --- | --- |
| `v1` (default, unset, or invalid with a WARNING) | yes | no | unchanged | unchanged |
| `dual` | yes | yes | unchanged (`:4316`) | OTLP metrics endpoint `http://localhost:4318/v1/metrics` |
| `v2` | no (no `AwsSpanMetricsProcessor`, no Application Signals runtime metrics reader to `:4316`) | yes | `http://localhost:4318/v1/traces` | as `dual`, plus the traces endpoint |

## Rules

- The mode is read only when Application Signals is enabled. Without Application Signals it is
  ignored. On AWS Lambda it is ignored and an INFO line says so; Lambda behavior does not change.
- File-based configuration (`OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED=true`) is not
  supported: the automatic instrumentation then configures its exporters from the file, not from the
  variables the modes depend on. `dual` and `v2` log a WARNING and use `v1`.
- Values are matched ignoring case and surrounding white space. The resolved mode is logged once at
  INFO (`CloudWatch APM mode: dual`). Any other value logs a WARNING and uses `v1`.
- A value the customer sets explicitly always wins over a mode default.
- **Only the signal-specific OTLP endpoint variables count as explicit**
  (`OTEL_EXPORTER_OTLP_METRICS_ENDPOINT`, `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`); an empty one counts
  as unset. The generic `OTEL_EXPORTER_OTLP_ENDPOINT` does not, because the distribution's launch
  scripts (`instrument.sh`, `adot-launch.sh`, `adot-launch.cmd`, the PowerShell module) and the
  CloudWatch agent operator set it to the Application Signals endpoint (`:4316`). This differs on
  purpose from the Java distribution, where a generic endpoint also counts as explicit. The operator
  also sets `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` to `:4316`, which does count as explicit (see
  below).
- The `:4318` defaults are OTLP/HTTP endpoints. They are not applied when the exporter uses gRPC
  (`OTEL_EXPORTER_OTLP_METRICS_PROTOCOL` or `OTEL_EXPORTER_OTLP_PROTOCOL` set to `grpc`).
- `dual` and `v2` need the OTLP metrics exporter. The automatic instrumentation's default exporter is
  OTLP, so leave `OTEL_METRICS_EXPORTER` unset or include `otlp` (lowercase, as the automatic
  instrumentation requires; for example `otlp` or `console,otlp`). With `dual` or `v2` the launch
  scripts no longer default it to `none`. When `OTEL_METRICS_EXPORTER` does not enable the OTLP
  exporter (for example `none`), span metrics stay off and a WARNING is logged, because nothing
  would export them to CloudWatch. The same applies with `OTEL_DOTNET_AUTO_METRICS_ENABLED=false`.
  The spans are then not marked, so the CloudWatch backend still derives metrics for them.
- The PowerShell module's `Register-OpenTelemetryForIIS` and `Register-OpenTelemetryForWindowsService`
  read `CLOUDWATCH_APM_MODE` from the PowerShell session that runs them and write either it or
  `OTEL_METRICS_EXPORTER=none` into the service environment. Set `CLOUDWATCH_APM_MODE` in that session
  before you register, and register again to change the mode; setting it later only on the app pool
  or service leaves `OTEL_METRICS_EXPORTER=none` in place. `Register-OpenTelemetryForCurrentSession`
  does not clear an `OTEL_METRICS_EXPORTER=none` that an earlier `v1` registration left in the
  session; remove it before you register with `dual` or `v2`.
- In `dual` and `v2` the OTLP metrics exporter sends **all** metrics of the global meter provider to
  `:4318`, not only the span metrics: for example the ASP.NET Core and HttpClient metrics, and the
  runtime metrics when metrics instrumentation is enabled
  (`OTEL_DOTNET_AUTO_METRICS_INSTRUMENTATION_ENABLED`). Each of them is a CloudWatch metric.
- All modes keep the distribution's record-everything sampler (`AlwaysRecordSampler`, so metrics see
  every span), the configured sampler (by default the X-Ray remote sampler), and the `aws.*` span
  attributes that X-Ray and the Application Signals service map and trace views read.
- X-Ray adaptive sampling keeps working in `v2`. Unlike the Java distribution, its signal does not
  come from `AwsSpanMetricsProcessor`.
- Span metrics mark every span they count with `aws.otel.span.metrics.schema`, so the CloudWatch
  (X-Ray) backend does not derive span metrics for it a second time. Only the CloudWatch backend
  honors the marker; collector `spanmetrics` connectors (including the CloudWatch agent
  `default:otel` preset) ignore it.

## Bundled plugin and the standalone plugin

The distribution registers the bundled plugin's span metrics processor and meter itself in `dual`
and `v2`, so no `OTEL_DOTNET_AUTO_PLUGINS` entry is needed. In `v1` the distribution does not load
the plugin assembly (an `OTEL_DOTNET_AUTO_PLUGINS` entry for it does, before it is skipped).

Use `dual` or `v2`, not an `OTEL_DOTNET_AUTO_PLUGINS` entry, to get the span metrics with the
distribution. The standalone plugin
(`AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin, AWS.OpenTelemetry.CloudWatchPluginOtel`)
supports the upstream automatic instrumentation 1.15 and 1.16. The automatic instrumentation this
distribution ships accepts only plugins that implement its `IPlugin` interface, which the standalone
plugin does not, so it skips such an entry with a warning
(`Type 'AWS.OpenTelemetry.CloudWatchPluginOtel.CloudWatchPlugin' does not implement IPlugin`), in
every mode.

As a safeguard for hosts that do load the plugin, the distribution sets the AppContext switch
`AWS.OpenTelemetry.CloudWatchPluginOtel.SpanMetricsWiredByHost` during start-up in `dual` and `v2`.
A copy of the plugin that is loaded then registers nothing: there is exactly one span metrics
processor and the distribution's sampler. With the entry listed, the distribution logs this at INFO.
Copies of the plugin older than this change do not know the switch.

## CloudWatch agent requirements and known `v2` caveats

- `dual` and `v2` need the CloudWatch agent's OTLP pipeline on `:4318` (`opentelemetry.collect.otlp`,
  agent 1.300070.0+, or `-c default:otel`, 1.300071.0+). It binds `127.0.0.1` by default; the
  Amazon CloudWatch Observability EKS add-on 8.0.1+ enables it by default.
- The `:4318` defaults point at `localhost`. **When the agent is not on the same host or in the same
  pod, set the endpoints explicitly**: `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT` (for example
  `http://cloudwatch-agent.amazon-cloudwatch:4318/v1/metrics` on EKS) and, in `v2`,
  `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`. The generic `OTEL_EXPORTER_OTLP_ENDPOINT` does not change
  them. Otherwise the span metrics (and in `v2` the traces) are sent to `localhost` and lost, and
  because the spans carry the span metrics marker, the CloudWatch backend does not derive the
  metrics for them either.
- `v2` sends traces as OTLP to `:4318` by default. **This default is open and under team
  discussion.** The agent forwards OTLP traces on `:4318` to the X-Ray OTLP endpoint, which needs
  Transaction Search (trace segment destination CloudWatch Logs); otherwise the agent drops them
  (`HTTP 400`). **Enable Transaction Search before using `v2`.** Pointing `v2` traces at `:4316` is
  not equivalent: the agent's `traces/application_signals` pipeline converts them to X-Ray
  segments and sends them with `PutTraceSegments`, so `v2` would no longer be OpenTelemetry end to
  end.
- The CloudWatch agent's `spanmetrics` connector (`default:otel`, EKS add-on
  `otlp.spanMetrics.enabled`) ignores the span marker, so in `v2` the spans sent to `:4318` are
  metered a second time (scope `spanmetricsconnector`). `dual` sends traces to `:4316` and is not
  affected.
- The CloudWatch agent operator injects `OTEL_METRICS_EXPORTER=none` and an
  `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` on the agent service's `:4316` (on Linux
  `http://cloudwatch-agent.amazon-cloudwatch:4316/v1/traces`) for auto-instrumented .NET pods; it
  does not override variables the workload already sets. To use `dual` or `v2` there, set on the
  workload `CLOUDWATCH_APM_MODE`, `OTEL_METRICS_EXPORTER=otlp`, and the agent endpoints above. **In
  `v2`, also set `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` to the same agent host on `:4318`** (on Linux
  `http://cloudwatch-agent.amazon-cloudwatch:4318/v1/traces`): the injected `:4316` value counts as
  explicit, so without it `v2` traces keep going to `:4316`.

## Example

```sh
export OTEL_AWS_APPLICATION_SIGNALS_ENABLED=true
export CLOUDWATCH_APM_MODE=dual
# Required when the CloudWatch agent is not on localhost (for example on EKS):
export OTEL_EXPORTER_OTLP_METRICS_ENDPOINT=http://cloudwatch-agent.amazon-cloudwatch:4318/v1/metrics
# In v2 (Transaction Search enabled), also send the traces to the agent's OTLP endpoint (Linux EKS):
# export OTEL_EXPORTER_OTLP_TRACES_ENDPOINT=http://cloudwatch-agent.amazon-cloudwatch:4318/v1/traces
```
