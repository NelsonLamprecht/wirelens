namespace Wirelens.Core;

/// <summary>
/// Lets a component receive a copy of selected response bodies as they stream through the proxy
/// (for example to save video segments to disk). Called on proxy worker threads.
/// </summary>
public interface IResponseTap
{
    /// <summary>
    /// Called once the response headers are known. Return a sink to receive the body, or null to ignore it.
    /// Request/response headers, URL and status are already filled in on <paramref name="session"/>.
    /// </summary>
    IResponseSink? OpenSink(Session session);
}

public interface IResponseSink
{
    /// <summary>
    /// How many body bytes the session itself should still keep in memory for the inspector.
    /// Sinks that store large bodies elsewhere return a small number to avoid holding them twice.
    /// </summary>
    int MemoryCaptureLimit { get; }

    // Note: the bytes are still content-encoded (e.g. gzip) as sent on the wire; only HTTP framing is removed.
    /// <summary>Receives the decoded-framing body bytes (no chunk headers) in order.</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>Called exactly once. <paramref name="success"/> is false if the transfer was cut short.</summary>
    void Complete(bool success);
}
