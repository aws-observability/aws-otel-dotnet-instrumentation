# Release History: AWS.Distro.OpenTelemetry.Exporter.Xray.Udp

### Unreleased

* Split span exports larger than the 65,507 byte UDP datagram limit across datagrams instead of dropping them.
  A single oversized span has its longest string attribute values truncated (marked with `aws.otel.udp.truncated`),
  and is dropped alone if it still does not fit.

### v1.0.0 / 2025-05-15

* Initial release
