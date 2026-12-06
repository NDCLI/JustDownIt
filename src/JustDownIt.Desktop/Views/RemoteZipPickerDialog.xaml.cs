using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.Views;

public partial class RemoteZipPickerDialog : AppFluentWindow, IDisposable
{
    private readonly IRemoteZipService _remoteZipService;
    private readonly ThemeManagerService _themeManager;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly string? _cookies;
    private readonly ProxyConfig? _proxy;
    private readonly ObservableCollection<RemoteZipEntryRow> _visibleRows = [];
    private readonly List<RemoteZipEntryRow> _allRows = [];
    private RemoteZipCatalog? _catalog;
    private CancellationTokenSource? _opCts;

    public RemoteZipPickerDialog(
        IRemoteZipService remoteZipService,
        ThemeManagerService themeManager,
        string initialUrl,
        string initialSaveDirectory,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null)
    {
        InitializeComponent();
        _remoteZipService = remoteZipService ?? throw new ArgumentNullException(nameof(remoteZipService));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _headers = headers;
        _cookies = cookies;
        _proxy = proxy;

        UrlBox.Text = initialUrl ?? string.Empty;
        SaveDirBox.Text = initialSaveDirectory ?? string.Empty;
        EntriesGrid.ItemsSource = _visibleRows;

        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Closed += (_, _) => Dispose();

        if (!string.IsNullOrWhiteSpace(initialUrl))
        {
            Loaded += async (_, _) => await InspectAsync().ConfigureAwait(true);
        }
    }

    private async void OnInspectClicked(object sender, RoutedEventArgs e)
    {
        await InspectAsync().ConfigureAwait(true);
    }

    private async Task InspectAsync()
    {
        var url = UrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText.Text = "Vui lòng nhập URL hợp lệ.";
            return;
        }

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        InspectBtn.IsEnabled = false;
        ExtractBtn.IsEnabled = false;
        StatusText.Text = "Đang đọc End of Central Directory qua HTTP Range...";
        _allRows.Clear();
        _visibleRows.Clear();

        try
        {
            _catalog = await _remoteZipService.InspectAsync(url, _headers, _cookies, _proxy, ct).ConfigureAwait(true);
            foreach (var entry in _catalog.Entries)
            {
                if (entry.IsDirectory)
                {
                    continue;
                }

                _allRows.Add(new RemoteZipEntryRow(entry));
            }

            ApplyFilter();
            ExtractBtn.IsEnabled = _allRows.Count > 0;
            StatusText.Text = $"Tìm thấy {_allRows.Count:N0} tệp trong gói ZIP {FormatBytes(_catalog.TotalArchiveBytes)}. Chọn tệp cần tải lẻ.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Đã hủy quét mục lục ZIP.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Không thể đọc ZIP từ xa: {ex.Message}";
        }
        finally
        {
            InspectBtn.IsEnabled = true;
        }
    }

    private async void OnExtractClicked(object sender, RoutedEventArgs e)
    {
        if (_catalog is null)
        {
            return;
        }

        var selected = _allRows.Where(static r => r.IsSelected && r.Entry.IsSupportedMethod).ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "Hãy tích chọn ít nhất 1 tệp (Stored/Deflate) để tải.";
            return;
        }

        var outDir = SaveDirBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(outDir))
        {
            StatusText.Text = "Vui lòng nhập thư mục lưu.";
            return;
        }

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        InspectBtn.IsEnabled = false;
        ExtractBtn.IsEnabled = false;
        ExtractProgress.Visibility = Visibility.Visible;
        ExtractProgress.Value = 0;

        try
        {
            var completed = 0;
            foreach (var row in selected)
            {
                StatusText.Text = $"Đang tải ({completed + 1}/{selected.Count}): {row.FullName}...";
                var idx = completed;
                var progress = new Progress<double>(p =>
                {
                    ExtractProgress.Value = ((idx + p) / selected.Count) * 100.0;
                });

                await _remoteZipService.ExtractEntryAsync(
                    _catalog,
                    row.Entry,
                    outDir,
                    _headers,
                    _cookies,
                    _proxy,
                    progress,
                    ct).ConfigureAwait(true);

                completed++;
                ExtractProgress.Value = ((double)completed / selected.Count) * 100.0;
            }

            StatusText.Text = $"Đã tải và xác thực CRC-32 thành công {completed}/{selected.Count} tệp vào '{outDir}'.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Đã hủy tải tệp từ ZIP.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Lỗi tải tệp từ ZIP: {ex.Message}";
        }
        finally
        {
            InspectBtn.IsEnabled = true;
            ExtractBtn.IsEnabled = _allRows.Count > 0;
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnSelectAllClicked(object sender, RoutedEventArgs e)
    {
        foreach (var row in _visibleRows)
        {
            row.IsSelected = row.Entry.IsSupportedMethod;
        }
    }

    private void OnSelectNoneClicked(object sender, RoutedEventArgs e)
    {
        foreach (var row in _allRows)
        {
            row.IsSelected = false;
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _opCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            cts.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private void ApplyFilter()
    {
        var query = FilterBox.Text?.Trim();
        _visibleRows.Clear();
        foreach (var row in _allRows)
        {
            if (string.IsNullOrEmpty(query) ||
                row.FullName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _visibleRows.Add(row);
            }
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        string[] units = ["KB", "MB", "GB", "TB"];
        double val = bytes / 1024.0;
        var unit = 0;
        while (val >= 1024 && unit < units.Length - 1)
        {
            val /= 1024.0;
            unit++;
        }

        return $"{val.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private sealed partial class RemoteZipEntryRow : ObservableObject
    {
        [ObservableProperty]
        private bool _isSelected;

        public RemoteZipEntryRow(RemoteZipEntry entry)
        {
            Entry = entry;
            FullName = entry.FullName;
            CompressedSizeDisplay = FormatBytes(entry.CompressedSize);
            UncompressedSizeDisplay = FormatBytes(entry.UncompressedSize);
            MethodDisplay = entry.CompressionMethod switch
            {
                0 => "Stored",
                8 => "Deflate",
                _ => $"#{entry.CompressionMethod}"
            };
        }

        public RemoteZipEntry Entry { get; }
        public string FullName { get; }
        public string CompressedSizeDisplay { get; }
        public string UncompressedSizeDisplay { get; }
        public string MethodDisplay { get; }
    }
}
