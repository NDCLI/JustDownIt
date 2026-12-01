namespace JustDownIt.Core.Engine;

/// <summary>
/// Thrown when a resumed HTTP Range request detects that the remote resource has changed
/// (e.g. If-Range returned 200 OK instead of 206, 412/416, mismatched ETag, or changed total length).
/// </summary>
public sealed class RemoteResourceChangedException : Exception
{
    public RemoteResourceChangedException()
        : base("Remote resource changed since the download started.")
    {
    }

    public RemoteResourceChangedException(string message)
        : base(message)
    {
    }

    public RemoteResourceChangedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
