namespace JustDownIt.Core.Models;

public sealed record CategorizationResult(
    string CategoryName,
    string TargetDirectory,
    string? MatchedRuleId);

public sealed record BatchPreviewItem(
    string Url,
    string SuggestedFilename,
    string Category,
    string TargetDirectory);

public sealed record PostProcessOptions(
    bool AutoExtractArchives,
    bool ScanWithWindowsDefender,
    string? AutoMoveDirectory,
    PostCompletionAction CompletionAction,
    bool AutoConvertMedia = false,
    string? AutoConvertVideoFormat = null,
    string? AutoConvertAudioFormat = null,
    bool AutoConvertOverwriteOriginal = false,
    IReadOnlyList<CustomPostProcessRule>? CustomRules = null);

public sealed record PostProcessResult(
    bool Extracted,
    string? ExtractedDirectory,
    bool VirusScanExecuted,
    bool? VirusScanClean,
    string? FinalPathAfterMove,
    string? DiagnosticMessage,
    bool Converted = false,
    string? ConvertedFilePath = null,
    int CustomRulesExecuted = 0);

public sealed class QueueCompletedEventArgs : EventArgs
{
    public QueueCompletedEventArgs(string queueId, string queueName, PostCompletionAction action)
    {
        QueueId = queueId;
        QueueName = queueName;
        Action = action;
    }

    public string QueueId { get; }
    public string QueueName { get; }
    public PostCompletionAction Action { get; }
}
