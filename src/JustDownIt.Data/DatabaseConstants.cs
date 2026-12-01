namespace JustDownIt.Data;

public static class DatabaseConstants
{
    public const string DefaultDatabaseFileName = "justdownit.db";
    public const int BusyTimeoutMs = 10000;

    public const string ConnectionPragmasSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 10000;
        PRAGMA foreign_keys = ON;
        PRAGMA temp_store = MEMORY;
        PRAGMA cache_size = -8000;
        """;
}
