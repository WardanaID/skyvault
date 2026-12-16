using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Localization;

public sealed partial class LocalizationService : ObservableObject
{
    public static LocalizationService Instance { get; } = new();

    private static readonly CultureInfo IdCulture = new("id-ID");
    private static readonly CultureInfo EnCulture = new("en-US");

    private string _languageCode = "id-ID";

    private static readonly Dictionary<string, (string Id, string En)> Translations = LocalizationCatalog.BuildAll();

    public static IReadOnlyCollection<string> RegisteredKeys => Translations.Keys;

    public static bool HasKey(string key) => Translations.ContainsKey(key);

    public bool IsIndonesian => _languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase);

    public CultureInfo CurrentCulture => IsIndonesian ? IdCulture : EnCulture;

    public string LanguageCode
    {
        get => _languageCode;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) || value.StartsWith("id", StringComparison.OrdinalIgnoreCase)
                ? "id-ID"
                : "en-US";
            if (SetProperty(ref _languageCode, normalized))
            {
                OnPropertyChanged(string.Empty);
            }
        }
    }

    public string this[string key]
    {
        get
        {
            if (Translations.TryGetValue(key, out var pair))
            {
                return IsIndonesian ? pair.Id : pair.En;
            }
            return key;
        }
    }

    public string Format(string key, params object?[] args) =>
        string.Format(CurrentCulture, this[key], args);

    public string FormatFileCountAndBytes(int count, long bytes, string formattedBytes) =>
        count == 1
            ? Format("FileCountSizeSingleFormat", count, formattedBytes)
            : Format("FileCountSizeFormat", count, formattedBytes);
}
