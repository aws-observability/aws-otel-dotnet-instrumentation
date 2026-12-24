# Changelog

All notable changes to this project will be documented in this file.

> **Note:** This CHANGELOG was created starting after version 1.9.1. Earlier changes are not documented here.

For any change that affects end users of this package, please add an entry under the **Unreleased** section. Briefly summarize the change and provide the link to the PR. Example:
- add GenAI attribute support for Amazon Bedrock models
  ([#137](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/137))

If your change does not need a CHANGELOG entry, add the "skip changelog" label to your PR.

## Unreleased
- fix: AWS SDK requests keep the `Lineage` field (used by Lambda recursive loop detection) and any other
  non-trace-context fields of an existing `X-Amzn-Trace-Id` header when the trace context is injected, instead of
  replacing the whole header with only `Root`, `Parent` and `Sampled`
  ([#PLACEHOLDER](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/PLACEHOLDER))
- chore: upgrade `YamlDotNet` from 16.3.0 to 18.1.2 to address CVE-2026-142212
  ([#519](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/519))
- fix: on Lambda, X-Ray UDP span exports larger than the 65,507 byte datagram limit are split across datagrams instead
  of being dropped with `Message too long`; a single oversized span has its longest string attributes truncated and
  is marked with `aws.otel.udp.truncated`. A span that still does not fit is dropped alone, and a failed datagram no
  longer stops the rest of the batch from being sent.
  ([#518](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/518))
- fix: Application Signals and the X-Ray sampler now also read the stable and legacy semantic convention names
  they missed: `messaging.operation.type`, `server.address`/`server.port`, `network.peer.address`/`network.peer.port`,
  `http.url`, `http.method` and `http.target` (used only as fallbacks when the attribute read today is absent),
  and a port recorded as `int` or string no longer throws when deriving `aws.remote.service`
  ([#517](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/517))
- fix: in Lambda, treat empty `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` values as
  unset, so traces fall back to the X-Ray UDP exporter instead of being dropped
  ([#513](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/513))

## v1.16.0 - 2026-11-19
- **(Breaking Change)** In AWS Lambda, the compact JSON console log exporter is no longer added to every function,
  which printed `ILogger` logs twice. It now replaces the upstream console exporter when `OTEL_LOGS_EXPORTER`
  includes `console`. Functions whose `ILogger` logs reached stdout only through this distro (no logging provider
  that writes to stdout, for example only `AddDebug()` or after `ClearProviders()`) must add `console` to
  `OTEL_LOGS_EXPORTER` (for example `console` or `console,otlp`) to keep their logs on stdout. Compact log lines
  now include logged exceptions.
  With `console`, logs from the log4net and NLog bridges are no longer printed to stdout; use the library's own
  console appender or target instead.
  ([#501](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/501))
- Fix .NET Framework release package restore and keep the upstream PluginApi, NuGet loader,
  and distribution versions synchronized. Select the matching macOS native profiler architecture
  and handle oversized X-Ray UDP trace batches with the upgraded serializer.
  ([#500](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/500))

- Nightly dependency update: Core 1.20.1, Instrumentation v1.19.1
  includes OpenTelemetry.OpAmp.Client 0.10.0-alpha.1 and requires Google.Protobuf >= 3.31.1.
  NuGet consumers with an older direct Protobuf pin must update it.
  ([#465](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/465))

- Application Signals now recognizes database spans that use the stable semantic conventions
  (`db.system.name`, `db.operation.name`, `db.query.text`, `db.namespace`), such as spans from
  MongoDB.Driver's native tracing. Previously they showed up as `UnknownRemoteService`.
  The legacy attributes still take precedence when both are present.
  ([#495](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/495))

- Support the AWS China partition (`cn-north-1`, `cn-northwest-1`) when detecting the X-Ray and
  CloudWatch Logs OTLP endpoints. SigV4 signing was previously skipped for `*.amazonaws.com.cn`
  endpoints because the detection patterns required `.amazonaws.com`, so those exports failed with
  HTTP 403. Note the signed OTLP log exporter is only registered in AWS Lambda, so the logs half of
  this applies to Lambda workloads

- Windows installer (`AWS.Otel.DotNet.Auto.psm1`) no longer registers `AWSSDK.*` assemblies in the GAC,
  and removes ones registered by earlier versions. GAC'd copies replaced the AWS SDK of every .NET Framework
  application on the host, which crashed applications using newer AWS SDK packages
  (e.g. `MissingMethodException`), even when not instrumented.
  ([#487](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/487))

- Add SigV4 signing to the upstream OTLP metric exporter.
  To enable it, set `OTEL_METRICS_EXPORTER=otlp`,
  `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT=https://monitoring.<region>.amazonaws.com/v1/metrics`,
  and `OTEL_EXPORTER_OTLP_METRICS_PROTOCOL=http/protobuf`.
  ([#484](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/484)).

- **(Breaking Change)** Reuse the upstream OTLP log exporter for SigV4.
  In AWS Lambda, you must explicitly set `OTEL_LOGS_EXPORTER=otlp` to enable
  SigV4 log export. Setting `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` alone no longer
  enables SigV4 log export.
  ([#477](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/477)).

- Reuse the upstream OTLP trace exporter for SigV4
  ([#475](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/475)).
- Fix `XrayUdpExporter` crashing with `MissingMethodException: WriteTraceData not found` when
  `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.18.0 or later is resolved
  ([#483](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/483)).

## v1.15.0 - 2026-08-25
- Add ServiceEvents, which emits per-endpoint summaries, error metrics, deployment events,
  incident snapshots, and per-function duration histograms to power Application Signals'
  service investigation experience. Targets modern .NET (net8.0/net9.0/net10.0); does not
  initialize on .NET Framework apps. Disabled by default and never enabled in AWS Lambda:
  set `OTEL_AWS_SERVICE_EVENTS_ENABLED=true` to turn it on. Enabling it alongside AWS
  Application Signals needs nothing further, since Application Signals supplies the
  endpoints; enabling it without Application Signals additionally requires
  `OTEL_AWS_OTLP_LOGS_ENDPOINT` and `OTEL_AWS_OTLP_METRICS_ENDPOINT`. Per-function
  instrumentation stays off until `OTEL_AWS_SERVICE_EVENTS_PACKAGES_INCLUDE` names at least
  one package
  ([#443](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/443),
  [#447](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/447))
- Attribute presigned S3 URLs as `AWS::S3` dependencies in Application Signals, opt-in via
  `OTEL_AWS_APPLICATION_SIGNALS_PRESIGNED_URL_ATTRIBUTION_ENABLED`
  ([#440](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/440))

- Apply OTEL_AWS_HTTP_OPERATION_PATHS to aws.local.operation for ASP.NET Core spans
  ([#441](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/441))

- Add adaptive sampling support for anomaly detection and trace capture
  ([#410](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/410))

- **(Breaking Change)** Migrate AWS SDK for .NET dependency from v3 to v4. Since AWS SDK v4 targets .NET Framework 4.7.2 and above, this change drops support for .NET Framework 4.6.2.
  ([#436](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/436))

  **Note: this release drops support for AWS SDK for .NET v3.** Users should upgrade their applications to AWS SDK v4 to continue using the latest distribution.

## v1.14.0 - 2026-07-15
- Fix Linux arm64 image being built with the x64 payload, which caused the shared
  store and native profiler to not match the image architecture and made .NET
  applications fail to start on arm64. Images are now built per architecture.
  ([#424](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/424))

## v1.13.0 - 2026-06-06
- Update OpenTelemetry dependencies - Core: 1.15.3, Instrumentation: 1.15.0
  ([#414](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/414))
- Support environment-configured endpoint visibility for HTTP operation names
  ([#392](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/392))
- Enhancement(lambda-layer): Align CompactConsoleLogRecordExporter output with CloudWatch OTLP backend schema.
  Field renames: `timestamp` → `timeUnixNano`, `observedTimestamp` → `observedTimeUnixNano`,
  `instrumentationScope` → `scope`, `traceFlags` → `flags`. Attribute values preserve native
  types. Added `exportPath: "console"` discriminator field.
  ([#394](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/394))

## v1.12.0 - 2026-03-19
- KafkaEvent input type support for Lambda and Task<unit> return type serialization issue fix for f#
  ([#368](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/368))
- OTel dependency update: Upgrade Core to 1.15.0 and Instrumentation to v1.13.0
  ([311](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/311))
- add dotnet9 and dotnet10 support
  ([373](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/373))

## v1.11.1 - 2026-02-11
- Migrate dotnet linux image to scratch base to avoid vulnerability scan tickets
  ([#358](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/358))

## v1.11.0 - 2026-01-20
- Ugraded OTel Instrumentation.AWS dependencies to 1.14.2
  ([#309](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/309))

## v1.10.1 - 2025-12-31
- Ugraded OTel Instrumentation.AWS dependencies to 1.14.1
  ([#302](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/302))

## v1.10.0 - 2025-12-10
- Upgraded OTEL runtime dependencies to 1.14 and OTEL AutoInstrumentation to 1.13
  ([#293]https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/293)

## v1.9.2 - 2025-11-11
- Fix: Disable instrumentation of AWS SDK v4
  ([#277](https://github.com/aws-observability/aws-otel-dotnet-instrumentation/pull/277))
