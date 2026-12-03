// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace BIMproxy.Transport;

/// <summary>The connection is broken or a peer violated the protocol (bad frame, oversized message, bad handshake).</summary>
public sealed class TransportException : IOException
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="message">Description of the failure.</param>
    public TransportException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance.</summary>
    /// <param name="message">Description of the failure.</param>
    /// <param name="innerException">Underlying exception.</param>
    public TransportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
