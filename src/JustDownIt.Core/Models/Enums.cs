namespace JustDownIt.Core.Models;

public enum DownloadProtocol
{
    Http = 0,
    Ftp = 1,
    Sftp = 2,
    Media = 3,
    Torrent = 4
}

public enum DownloadStatus
{
    Queued = 0,
    Probing = 1,
    Downloading = 2,
    Paused = 3,
    Verifying = 4,
    PostProcessing = 5,
    Seeding = 6,
    Completed = 7,
    Failed = 8,
    Canceled = 9
}

public enum ChunkState
{
    Pending = 0,
    Active = 1,
    Completed = 2,
    Failed = 3
}

public enum AuthType
{
    None = 0,
    Basic = 1,
    Bearer = 2,
    FtpCredentials = 3,
    SshKey = 4
}

public enum ProxyType
{
    None = 0,
    Http = 1,
    Https = 2,
    Socks5 = 3
}

public enum HashAlgorithmType
{
    Md5 = 0,
    Sha1 = 1,
    Sha256 = 2
}

public enum PostCompletionAction
{
    None = 0,
    Shutdown = 1,
    Hibernate = 2
}

public enum CategoryRuleType
{
    Extension = 0,
    RegexFilename = 1,
    RegexDomain = 2
}

public enum DownloadPerformanceMode
{
    Eco = 0,
    Balance = 1,
    Turbo = 2,
    Heavy24x7 = 3,
    Auto = 4
}
