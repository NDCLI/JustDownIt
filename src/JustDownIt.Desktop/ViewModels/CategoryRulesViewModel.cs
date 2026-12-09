using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed record CategoryRulePreset(
    string Label,
    string CategoryName,
    CategoryRuleType RuleType,
    string Pattern,
    int Priority,
    string SubfolderName);

public sealed partial class CategoryRulesViewModel : ObservableObject
{
    private readonly ICategoryRuleRepository _ruleRepository;
    private readonly PortableSettings _settings;
    private readonly ICategorizationService _categorizationService;
    private List<CategoryRule> _allRules = [];

    [ObservableProperty]
    private CategoryRule? _selectedRule;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingExistingRule))]
    [NotifyPropertyChangedFor(nameof(EditorHeaderText))]
    private string _editingId = string.Empty;

    [ObservableProperty]
    private string _editCategoryName = "Custom";

    [ObservableProperty]
    private string _editTargetDirectory = string.Empty;

    [ObservableProperty]
    private int _editPriority = 50;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PatternHintText))]
    [NotifyPropertyChangedFor(nameof(PatternPlaceholderText))]
    private CategoryRuleType _editRuleType = CategoryRuleType.Extension;

    [ObservableProperty]
    private string _editPattern = string.Empty;

    [ObservableProperty]
    private bool _editIsEnabled = true;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _isStatusError;

    // Live Rule Tester / Simulator
    [ObservableProperty]
    private string _testFilename = "movie_1080p.mkv";

    [ObservableProperty]
    private string _testUrl = "https://github.com/user/repo/releases/download/v1.0/movie_1080p.mkv";

    [ObservableProperty]
    private string _testResultSummary = string.Empty;

    [ObservableProperty]
    private string _testResultFolder = string.Empty;

    [ObservableProperty]
    private bool _hasTestResult;

    public CategoryRulesViewModel(
        ICategoryRuleRepository ruleRepository,
        PortableSettings settings,
        ICategorizationService? categorizationService = null)
    {
        _ruleRepository = ruleRepository ?? throw new ArgumentNullException(nameof(ruleRepository));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _categorizationService = categorizationService ?? new CategorizationService(ruleRepository, settings);
        _editTargetDirectory = Path.Combine(_settings.DefaultDownloadDirectory, "Custom");
    }

    public ObservableCollection<CategoryRule> Rules { get; } = [];
    public IReadOnlyList<CategoryRuleType> RuleTypes { get; } = Enum.GetValues<CategoryRuleType>();

    public IReadOnlyList<CategoryRulePreset> Presets { get; } =
    [
        new("Video / Phim", "Video", CategoryRuleType.Extension, ".mp4, .mkv, .webm, .mov, .avi, .ts", 20, "Video"),
        new("Âm thanh / Nhạc", "Audio", CategoryRuleType.Extension, ".mp3, .flac, .m4a, .wav, .opus, .ogg", 25, "Audio"),
        new("Hình ảnh / Thiết kế", "Images", CategoryRuleType.Extension, ".jpg, .jpeg, .png, .webp, .gif, .svg, .psd", 30, "Images"),
        new("Tài liệu / Ebook", "Documents", CategoryRuleType.Extension, ".pdf, .doc, .docx, .xls, .xlsx, .pptx, .epub", 35, "Documents"),
        new("Nén & ISO Game", "Archives", CategoryRuleType.Extension, ".zip, .rar, .7z, .iso, .tar, .gz", 40, "Archives"),
        new("Phụ đề Video", "Subtitles", CategoryRuleType.Extension, ".srt, .ass, .vtt, .sub", 45, "Subtitles"),
        new("Nguồn GitHub", "GitHub", CategoryRuleType.RegexDomain, @"github\.com|githubusercontent\.com", 15, "GitHub"),
        new("Video 4K / 1080p", "HD Video", CategoryRuleType.RegexFilename, @"(2160p|4K|1080p).*\.(mp4|mkv|webm)$", 10, "Video_HD")
    ];

    public bool IsEditingExistingRule => !string.IsNullOrWhiteSpace(EditingId);
    public string EditorHeaderText => IsEditingExistingRule
        ? $"Đang chỉnh sửa quy tắc ({EditingId})"
        : "Tạo quy tắc phân loại mới";

    public string PatternHintText => EditRuleType switch
    {
        CategoryRuleType.Extension => "Nhập danh sách phần mở rộng ngăn cách bằng dấu phẩy hoặc chấm phẩy (VD: .mp4, .mkv, .webm hoặc *.iso, *.zip). Không phân biệt chữ hoa/thường.",
        CategoryRuleType.RegexFilename => "Khớp theo tên tệp bằng Regex hoặc Wildcard (VD: ^ubuntu.*\\.iso$ hoặc *1080p*.mkv). Mức ưu tiên cao nhất trong các loại quy tắc.",
        CategoryRuleType.RegexDomain => "Khớp theo tên miền hoặc đường dẫn URL tải xuống bằng Regex hoặc Wildcard (VD: github\\.com|gitlab\\.com hoặc *.drive.google.com).",
        _ => string.Empty
    };

    public string PatternPlaceholderText => EditRuleType switch
    {
        CategoryRuleType.Extension => ".mp4, .mkv, .webm, .mov",
        CategoryRuleType.RegexFilename => @"^(ubuntu|debian).*\.iso$",
        CategoryRuleType.RegexDomain => @"github\.com|releases\.ubuntu\.com",
        _ => string.Empty
    };

    public event EventHandler? CloseRequested;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var items = (await _ruleRepository.GetAllAsync(ct))
            .OrderBy(static r => r.Priority)
            .ThenBy(static r => r.CategoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _allRules = items;
        ApplySearchFilter(SelectedRule?.Id);
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplySearchFilter(SelectedRule?.Id);
    }

    private void ApplySearchFilter(string? preferredSelectId = null)
    {
        var q = (SearchQuery ?? string.Empty).Trim();
        Rules.Clear();
        foreach (var rule in _allRules)
        {
            if (string.IsNullOrEmpty(q) ||
                rule.CategoryName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                rule.Pattern.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                rule.TargetDirectory.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                Rules.Add(rule);
            }
        }

        if (!string.IsNullOrWhiteSpace(preferredSelectId))
        {
            var found = Rules.FirstOrDefault(r => string.Equals(r.Id, preferredSelectId, StringComparison.Ordinal));
            if (found is not null)
            {
                SelectedRule = found;
                return;
            }
        }

        if (Rules.Count > 0 && SelectedRule is null)
        {
            SelectedRule = Rules[0];
        }
    }

    partial void OnSelectedRuleChanged(CategoryRule? value)
    {
        if (value is null)
        {
            return;
        }

        EditingId = value.Id;
        EditCategoryName = value.CategoryName;
        EditTargetDirectory = value.TargetDirectory;
        EditPriority = value.Priority;
        EditRuleType = value.RuleType;
        EditPattern = value.Pattern;
        EditIsEnabled = value.IsEnabled;
        StatusMessage = null;
        IsStatusError = false;
    }

    [RelayCommand]
    private void NewRule()
    {
        SelectedRule = null;
        EditingId = string.Empty;
        EditCategoryName = "Custom";
        EditTargetDirectory = Path.Combine(_settings.DefaultDownloadDirectory, "Custom");
        EditPriority = _allRules.Count > 0 ? Math.Min(10000, _allRules.Max(static r => r.Priority) + 10) : 50;
        EditRuleType = CategoryRuleType.Extension;
        EditPattern = string.Empty;
        EditIsEnabled = true;
        IsStatusError = false;
        StatusMessage = "Đang soạn quy tắc phân loại mới — nhập thông tin rồi bấm Lưu quy tắc.";
    }

    [RelayCommand]
    private void ApplyPreset(CategoryRulePreset? preset)
    {
        if (preset is null)
        {
            return;
        }

        SelectedRule = null;
        EditingId = string.Empty;
        EditCategoryName = preset.CategoryName;
        EditRuleType = preset.RuleType;
        EditPattern = preset.Pattern;
        EditPriority = preset.Priority;
        EditTargetDirectory = Path.Combine(_settings.DefaultDownloadDirectory, preset.SubfolderName);
        EditIsEnabled = true;
        IsStatusError = false;
        StatusMessage = $"Đã nạp mẫu '{preset.Label}' — kiểm tra thư mục đích rồi bấm Lưu quy tắc.";
    }

    [RelayCommand]
    private void DuplicateSelected()
    {
        if (SelectedRule is null)
        {
            return;
        }

        var src = SelectedRule;
        SelectedRule = null;
        EditingId = string.Empty;
        EditCategoryName = $"{src.CategoryName} (Copy)";
        EditRuleType = src.RuleType;
        EditPattern = src.Pattern;
        EditPriority = Math.Min(10000, src.Priority + 5);
        EditTargetDirectory = src.TargetDirectory;
        EditIsEnabled = src.IsEnabled;
        IsStatusError = false;
        StatusMessage = $"Đã nhân bản từ '{src.CategoryName}' — bấm Lưu quy tắc để lưu.";
    }

    [RelayCommand]
    private async Task ToggleSelectedEnabledAsync()
    {
        if (SelectedRule is null)
        {
            return;
        }

        SelectedRule.IsEnabled = !SelectedRule.IsEnabled;
        EditIsEnabled = SelectedRule.IsEnabled;
        await _ruleRepository.UpsertAsync(SelectedRule);
        await LoadAsync();
        IsStatusError = false;
        StatusMessage = EditIsEnabled
            ? $"Đã bật quy tắc '{EditCategoryName}'."
            : $"Đã tạm tắt quy tắc '{EditCategoryName}'.";
    }

    [RelayCommand]
    private async Task MovePriorityUpAsync()
    {
        if (SelectedRule is null)
        {
            return;
        }

        var targetId = SelectedRule.Id;
        var nextPriority = Math.Max(1, SelectedRule.Priority - 5);
        SelectedRule.Priority = nextPriority;
        EditPriority = nextPriority;
        await _ruleRepository.UpsertAsync(SelectedRule);
        await LoadAsync();
        SelectedRule = Rules.FirstOrDefault(r => string.Equals(r.Id, targetId, StringComparison.Ordinal));
        IsStatusError = false;
        StatusMessage = $"Đã tăng độ ưu tiên quy tắc lên #{nextPriority}.";
    }

    [RelayCommand]
    private async Task MovePriorityDownAsync()
    {
        if (SelectedRule is null)
        {
            return;
        }

        var targetId = SelectedRule.Id;
        var nextPriority = Math.Min(10000, SelectedRule.Priority + 5);
        SelectedRule.Priority = nextPriority;
        EditPriority = nextPriority;
        await _ruleRepository.UpsertAsync(SelectedRule);
        await LoadAsync();
        SelectedRule = Rules.FirstOrDefault(r => string.Equals(r.Id, targetId, StringComparison.Ordinal));
        IsStatusError = false;
        StatusMessage = $"Đã giảm độ ưu tiên quy tắc xuống #{nextPriority}.";
    }

    [RelayCommand]
    private async Task SaveRuleAsync()
    {
        StatusMessage = null;
        IsStatusError = false;

        if (string.IsNullOrWhiteSpace(EditCategoryName))
        {
            IsStatusError = true;
            StatusMessage = "Vui lòng nhập Tên danh mục.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EditPattern))
        {
            IsStatusError = true;
            StatusMessage = "Vui lòng nhập mẫu khớp hoặc danh sách đuôi tệp.";
            return;
        }

        var pattern = EditPattern.Trim();
        if (EditRuleType is CategoryRuleType.RegexFilename or CategoryRuleType.RegexDomain)
        {
            // Allow wildcard globs like "*.github.com" cleanly, validate raw regex syntax otherwise.
            var isSimpleGlob = pattern.StartsWith("*.", StringComparison.Ordinal) ||
                               (pattern.Contains('*', StringComparison.Ordinal) &&
                                !pattern.Contains(".*", StringComparison.Ordinal) &&
                                !pattern.Contains('\\', StringComparison.Ordinal) &&
                                !pattern.Contains('^', StringComparison.Ordinal) &&
                                !pattern.Contains('[', StringComparison.Ordinal));
            if (!isSimpleGlob)
            {
                try
                {
                    _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException ex)
                {
                    IsStatusError = true;
                    StatusMessage = $"Invalid regex (Biểu thức Regex không hợp lệ): {ex.Message}";
                    return;
                }
            }
        }

        var category = EditCategoryName.Trim();
        var targetDir = string.IsNullOrWhiteSpace(EditTargetDirectory)
            ? Path.Combine(_settings.DefaultDownloadDirectory, category)
            : EditTargetDirectory.Trim();

        var rule = new CategoryRule
        {
            Id = string.IsNullOrWhiteSpace(EditingId) ? "rule-" + Guid.NewGuid().ToString("N")[..8] : EditingId,
            CategoryName = category,
            TargetDirectory = targetDir,
            Priority = Math.Clamp(EditPriority, 1, 10000),
            RuleType = EditRuleType,
            Pattern = pattern,
            IsEnabled = EditIsEnabled
        };

        // Keep SynchronizationContext (no ConfigureAwait(false)) so ObservableCollection updates safely on UI thread.
        await _ruleRepository.UpsertAsync(rule);
        await LoadAsync();
        SelectedRule = Rules.FirstOrDefault(r => string.Equals(r.Id, rule.Id, StringComparison.Ordinal)) ?? rule;
        IsStatusError = false;
        StatusMessage = $"Đã lưu quy tắc '{rule.CategoryName}' (ưu tiên #{rule.Priority}).";
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedRule is null)
        {
            return;
        }

        var id = SelectedRule.Id;
        var name = SelectedRule.CategoryName;
        await _ruleRepository.DeleteAsync(id);
        await LoadAsync();
        if (Rules.Count > 0)
        {
            SelectedRule = Rules[0];
        }
        else
        {
            NewRule();
        }

        IsStatusError = false;
        StatusMessage = $"Đã xóa quy tắc '{name}'.";
    }

    [RelayCommand]
    private async Task TestRuleAsync()
    {
        var filename = string.IsNullOrWhiteSpace(TestFilename) ? "sample.mp4" : TestFilename.Trim();
        var urlText = string.IsNullOrWhiteSpace(TestUrl) ? $"https://example.com/{filename}" : TestUrl.Trim();
        if (!Uri.TryCreate(urlText, UriKind.Absolute, out var uri))
        {
            uri = new Uri($"https://example.com/{Uri.EscapeDataString(filename)}");
        }

        var result = await _categorizationService.ResolveAsync(filename, uri, _settings.DefaultDownloadDirectory);
        var matchedRule = result.MatchedRuleId is not null
            ? _allRules.FirstOrDefault(r => string.Equals(r.Id, result.MatchedRuleId, StringComparison.Ordinal))
            : null;

        TestResultSummary = matchedRule is not null
            ? $"Khớp quy tắc: '{matchedRule.CategoryName}' ({matchedRule.RuleType}, ưu tiên #{matchedRule.Priority})"
            : $"Không khớp quy tắc tùy chỉnh → dùng phân loại mặc định: '{result.CategoryName}'";
        TestResultFolder = result.TargetDirectory;
        HasTestResult = true;
    }

    [RelayCommand]
    private void Close()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
