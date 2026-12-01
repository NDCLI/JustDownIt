using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class BatchDownloadViewModel : ObservableObject
{
    private readonly IBatchUrlExpander _expander;
    private readonly ICategorizationService _categorizer;
    private readonly IDownloadEngine _engine;
    private readonly PortableSettings _settings;
    private readonly IQueueManager? _queueManager;

    [ObservableProperty]
    private string _rawInput = string.Empty;

    [ObservableProperty]
    private string _selectedQueueId = "main";

    [ObservableProperty]
    private bool _autoStart = true;

    [ObservableProperty]
    private string? _statusMessage;

    public BatchDownloadViewModel(
        IBatchUrlExpander expander,
        ICategorizationService categorizer,
        IDownloadEngine engine,
        PortableSettings settings,
        IQueueManager? queueManager = null)
    {
        _expander = expander ?? throw new ArgumentNullException(nameof(expander));
        _categorizer = categorizer ?? throw new ArgumentNullException(nameof(categorizer));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _queueManager = queueManager;
    }

    public ObservableCollection<BatchPreviewItem> PreviewItems { get; } = [];

    public event EventHandler<bool>? CloseRequested;

    [RelayCommand]
    private async Task PreviewAsync()
    {
        var urls = _expander.ParseFromText(RawInput);
        PreviewItems.Clear();

        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "download.bin";
            }

            var resolved = await _categorizer.ResolveAsync(name, uri, _settings.DefaultDownloadDirectory);
            PreviewItems.Add(new BatchPreviewItem(url, name, resolved.CategoryName, resolved.TargetDirectory));
        }

        StatusMessage = $"{PreviewItems.Count} URL(s) ready to queue.";
    }

    [RelayCommand]
    private async Task ImportFileAsync(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        RawInput = await File.ReadAllTextAsync(filePath);
        await PreviewAsync();
    }

    [RelayCommand]
    private async Task PasteClipboardAsync()
    {
        if (Clipboard.ContainsText())
        {
            RawInput = Clipboard.GetText();
            await PreviewAsync();
        }
    }

    [RelayCommand]
    private async Task QueueAllAsync()
    {
        if (PreviewItems.Count == 0)
        {
            await PreviewAsync();
        }

        var useManagedQueueDispatch = AutoStart && _queueManager is not null && PreviewItems.Count > 1;
        foreach (var item in PreviewItems)
        {
            await _engine.EnqueueAsync(new DownloadRequest
            {
                Url = item.Url,
                SaveDirectory = item.TargetDirectory,
                Filename = item.SuggestedFilename,
                Category = item.Category,
                QueueId = SelectedQueueId,
                MaxConnections = _settings.DefaultMaxConnections,
                AutoStart = useManagedQueueDispatch ? false : AutoStart
            });
        }

        if (useManagedQueueDispatch && _queueManager is not null)
        {
            await _queueManager.DispatchPendingAsync();
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        CloseRequested?.Invoke(this, false);
    }
}
