namespace JustDownIt.Core.Models;

public sealed class DownloadChunk
{
    public string DownloadId { get; set; } = string.Empty;
    public int ChunkIndex { get; set; }
    public long StartOffset { get; set; }
    public long EndOffset { get; set; }
    public long CurrentOffset { get; set; }
    public ChunkState State { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
