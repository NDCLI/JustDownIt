using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Desktop.Localization;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class DonateTierItem : ObservableObject
{
    public DonateTierItem(
        string id,
        int amountVnd,
        string amountDisplay,
        string titleLocKey,
        string transferContent,
        string glyph,
        string qrPackUri,
        string initialTitle)
    {
        Id = id;
        AmountVnd = amountVnd;
        AmountDisplay = amountDisplay;
        TitleLocKey = titleLocKey;
        TransferContent = transferContent;
        Glyph = glyph;
        QrPackUri = qrPackUri;
        _title = initialTitle;
    }

    public string Id { get; }

    public int AmountVnd { get; }

    public string AmountDisplay { get; }

    public string TitleLocKey { get; }

    public string TransferContent { get; }

    public string Glyph { get; }

    public string QrPackUri { get; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class DonateViewModel : ObservableObject, IDisposable
{
    public const string DefaultBankName = "VP Bank";
    public const string DefaultAccountNumber = "59182087777";
    public const string DefaultAccountHolder = "NGUYEN THANH LONG";

    private readonly ILocalizationService _localization;
    private readonly Action<string> _clipboardSetter;
    private int _disposed;

    [ObservableProperty]
    private DonateTierItem _selectedTier;

    [ObservableProperty]
    private string? _copiedFeedback;

    public DonateViewModel(
        ILocalizationService? localization = null,
        Action<string>? clipboardSetter = null)
    {
        _localization = localization ?? LocalizationManager.Instance;
        _clipboardSetter = clipboardSetter ?? Clipboard.SetText;

        Tiers =
        [
            new DonateTierItem(
                id: "10k",
                amountVnd: 10_000,
                amountDisplay: "10,000 đ",
                titleLocKey: "Donate_Tier_10k",
                transferContent: "mua cho long banh my",
                glyph: "\uED56",
                qrPackUri: "pack://application:,,,/JustDownIt;component/Resources/Donate/qr-10k.jpg",
                initialTitle: _localization.Get("Donate_Tier_10k")),
            new DonateTierItem(
                id: "50k",
                amountVnd: 50_000,
                amountDisplay: "50,000 đ",
                titleLocKey: "Donate_Tier_50k",
                transferContent: "mua cho long coc tra sua",
                glyph: "\uEC32",
                qrPackUri: "pack://application:,,,/JustDownIt;component/Resources/Donate/qr-50k.jpg",
                initialTitle: _localization.Get("Donate_Tier_50k")),
            new DonateTierItem(
                id: "100k",
                amountVnd: 100_000,
                amountDisplay: "100,000 đ",
                titleLocKey: "Donate_Tier_100k",
                transferContent: "mua cho long bat pho dac biet",
                glyph: "\uE735",
                qrPackUri: "pack://application:,,,/JustDownIt;component/Resources/Donate/qr-100k.jpg",
                initialTitle: _localization.Get("Donate_Tier_100k")),
            new DonateTierItem(
                id: "200k",
                amountVnd: 200_000,
                amountDisplay: "200,000 đ",
                titleLocKey: "Donate_Tier_200k",
                transferContent: "mua cho long tien xang nua thang",
                glyph: "\uE804",
                qrPackUri: "pack://application:,,,/JustDownIt;component/Resources/Donate/qr-200k.jpg",
                initialTitle: _localization.Get("Donate_Tier_200k")),
            new DonateTierItem(
                id: "500k",
                amountVnd: 500_000,
                amountDisplay: "500,000 đ",
                titleLocKey: "Donate_Tier_500k",
                transferContent: "ban phuoc ban loc",
                glyph: "\uEB52",
                qrPackUri: "pack://application:,,,/JustDownIt;component/Resources/Donate/qr-500k.jpg",
                initialTitle: _localization.Get("Donate_Tier_500k")),
        ];

        _selectedTier = Tiers[0];
        _selectedTier.IsSelected = true;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public string BankName => DefaultBankName;

    public string AccountNumber => DefaultAccountNumber;

    public string AccountHolder => DefaultAccountHolder;

    public string AppLogoPackUri => "pack://application:,,,/JustDownIt;component/Resources/AppIconSource.png";

    public IReadOnlyList<DonateTierItem> Tiers { get; }

    partial void OnSelectedTierChanged(DonateTierItem? oldValue, DonateTierItem newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectTier(DonateTierItem? tier)
    {
        if (tier is null || ReferenceEquals(tier, SelectedTier))
        {
            return;
        }

        SelectedTier = tier;
        CopiedFeedback = null;
    }

    [RelayCommand]
    private void CopyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            _clipboardSetter(value);
            CopiedFeedback = _localization.Format("Donate_CopiedFeedback", value);
        }
        catch
        {
            // Ignore transient clipboard lock.
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var tier in Tiers)
        {
            tier.Title = _localization.Get(tier.TitleLocKey);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _localization.LanguageChanged -= OnLanguageChanged;
        }
    }
}
