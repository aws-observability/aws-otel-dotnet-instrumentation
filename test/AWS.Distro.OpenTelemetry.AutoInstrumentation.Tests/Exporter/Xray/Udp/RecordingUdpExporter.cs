// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net.Sockets;
using AWS.Distro.OpenTelemetry.Exporter.Xray.Udp;

namespace AWS.Distro.OpenTelemetry.AutoInstrumentation.Tests.Exporter.Xray.Udp;

/// <summary>
/// Records payloads instead of sending them, so tests do not depend on the datagram size the OS accepts
/// (macOS defaults net.inet.udp.maxdgram to 9,216 bytes, far below the 65,507 bytes Lambda allows).
/// Payloads are kept by reference, so a reused buffer would show up as corrupted payloads.
/// </summary>
internal sealed class RecordingUdpExporter : UdpExporter
{
    private readonly Func<int, bool>? shouldFail;
    private int calls;

    internal RecordingUdpExporter(Func<int, bool>? shouldFail = null)
    {
        this.shouldFail = shouldFail;
    }

    internal int Calls => this.calls;

    internal ConcurrentQueue<ArraySegment<byte>> Sent { get; } = new ConcurrentQueue<ArraySegment<byte>>();

    internal override void SendData(byte[] data, int offset, int serializedDataLength, string signalFormatPrefix)
    {
        int call = Interlocked.Increment(ref this.calls);
        if (this.shouldFail?.Invoke(call) == true)
        {
            throw new SocketException((int)SocketError.MessageSize);
        }

        this.Sent.Enqueue(new ArraySegment<byte>(data, offset, serializedDataLength));
    }
}
