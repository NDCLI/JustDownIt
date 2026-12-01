using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class CategoryRulesViewModel : ObservableObject
{
    private readonly ICategoryRuleRepository _ruleRepository;
    private readonly PortableSettings _settings;

    [ObservableProperty]
    private CategoryRule? _selectedRule;

    [ObservableProperty]
    private string _editingId = string.Empty;

    [ObservableProperty]
    private string _editCategoryName = "Custom";

    [ObservableProperty]
    private string _editTargetDirectory = string.Empty;

    [ObservableProperty]
    private int _editPriority = 100;

    [ObservableProperty]
    private CategoryRuleType _editRuleType = CategoryRuleType.Extension;

    [ObservableProperty]
    private string _editPattern = string.Empty;

    [ObservableProperty]
    private bool _editIsEnabled = true;

    [ObservableProperty]
    private string? _statusMessage;

    public CategoryRulesViewModel(ICategoryRuleRepository ruleRepository, PortableSettings settings)
    {
        _ruleRepository = ruleRepository ?? throw new ArgumentNullException(nameof(ruleRepository));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _editTargetDirectory = Path.Combine(_settings.DefaultDownloadDirectory, "Custom");
    }

    public ObservableCollection<CategoryRule> Rules { get; } = [];
    public IReadOnlyList<CategoryRuleType> RuleTypes { get; } = Enum.GetValues<CategoryRuleType>();

    public event EventHandler? CloseRequested;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var items = await _ruleRepository.GetAllAsync(ct).ConfigureAwait(false);
        Rules.Clear();
        foreach (var rule in items)
        {
            Rules.Add(rule);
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
    }

    [RelayCommand]
    private void NewRule()
    {
        SelectedRule = null;
        EditingId = string.Empty;
        EditCategoryName = "Custom";
        EditTargetDirectory = Path.Combine(_settings.DefaultDownloadDirectory, "Custom");
        EditPriority = 100;
        EditRuleType = CategoryRuleType.Extension;
        EditPattern = string.Empty;
        EditIsEnabled = true;
        StatusMessage = "Editing new category rule.";
    }

    [RelayCommand]
    private async Task SaveRuleAsync()
    {
        StatusMessage = null;
        if (string.IsNullOrWhiteSpace(EditCategoryName))
        {
            StatusMessage = "Category name is required.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EditPattern))
        {
            StatusMessage = "Match pattern or extension list is required.";
            return;
        }

        var pattern = EditPattern.Trim();
        if (EditRuleType is CategoryRuleType.RegexFilename or CategoryRuleType.RegexDomain)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException ex)
            {
                StatusMessage = $"Invalid regex pattern: {ex.Message}";
                return;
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

        await _ruleRepository.UpsertAsync(rule).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
        SelectedRule = Rules.FirstOrDefault(r => string.Equals(r.Id, rule.Id, StringComparison.Ordinal)) ?? rule;
        StatusMessage = $"Saved rule '{rule.CategoryName}'.";
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedRule is null)
        {
            return;
        }

        var id = SelectedRule.Id;
        await _ruleRepository.DeleteAsync(id).ConfigureAwait(false);
        Rules.Remove(SelectedRule);
        NewRule();
        StatusMessage = "Deleted selected rule.";
    }

    [RelayCommand]
    private void Close()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
