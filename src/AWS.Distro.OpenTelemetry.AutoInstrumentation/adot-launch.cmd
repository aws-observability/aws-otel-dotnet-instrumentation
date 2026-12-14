@echo off
setlocal

:: This script is expected to be used in a build that specified a RuntimeIdentifier (RID)
set BASE_PATH=%~dp0

set OTEL_DOTNET_AUTO_PLUGINS=AWS.Distro.OpenTelemetry.AutoInstrumentation.Plugin, AWS.Distro.OpenTelemetry.AutoInstrumentation

if not defined OTEL_EXPORTER_OTLP_PROTOCOL set OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
if not defined OTEL_EXPORTER_OTLP_ENDPOINT set OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4316
set OTEL_AWS_APPLICATION_SIGNALS_EXPORTER_ENDPOINT=http://127.0.0.1:4316/v1/metrics
:: CLOUDWATCH_APM_MODE=dual|v2 export the CloudWatch plugin span metrics through the OTLP metrics
:: exporter, so the OTEL_METRICS_EXPORTER=none default only applies to v1 (unset, v1 or an invalid value).
set "ADOT_APM_MODE="
:: Trims surrounding spaces and tabs like the distribution does; a value with inner white space is invalid.
if defined CLOUDWATCH_APM_MODE for /f "tokens=1,2" %%a in ("%CLOUDWATCH_APM_MODE%") do (
  set "ADOT_APM_MODE=%%a"
  if not "%%b"=="" set "ADOT_APM_MODE="
)
set "ADOT_METRICS_NONE_DEFAULT=1"
if /I "%ADOT_APM_MODE%"=="dual" set "ADOT_METRICS_NONE_DEFAULT="
if /I "%ADOT_APM_MODE%"=="v2" set "ADOT_METRICS_NONE_DEFAULT="
if defined ADOT_METRICS_NONE_DEFAULT if not defined OTEL_METRICS_EXPORTER set OTEL_METRICS_EXPORTER=none
set "ADOT_APM_MODE="
set "ADOT_METRICS_NONE_DEFAULT="
set OTEL_AWS_APPLICATION_SIGNALS_ENABLED=true
set OTEL_TRACES_SAMPLER=xray
set OTEL_TRACES_SAMPLER_ARG=endpoint=http://127.0.0.1:2000

call %BASE_PATH%instrument.cmd %*
