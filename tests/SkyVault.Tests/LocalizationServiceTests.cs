using System.Reflection;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Xunit;

namespace SkyVault.Tests;

public sealed class LocalizationServiceTests
{
    [Fact]
    public void AllRegisteredKeys_HaveNonEmptyIndonesianAndEnglishTranslations()
    {
        var idLoc = new LocalizationService { LanguageCode = "id-ID" };
        var enLoc = new LocalizationService { LanguageCode = "en-US" };

        Assert.True(idLoc.IsIndonesian);
        Assert.False(enLoc.IsIndonesian);
        Assert.Equal("id-ID", idLoc.CurrentCulture.Name);
        Assert.Equal("en-US", enLoc.CurrentCulture.Name);
        Assert.NotEmpty(LocalizationService.RegisteredKeys);

        foreach (string key in LocalizationService.RegisteredKeys)
        {
            Assert.True(LocalizationService.HasKey(key));
            string idVal = idLoc[key];
            string enVal = enLoc[key];

            Assert.False(string.IsNullOrWhiteSpace(idVal), $"Indonesian translation missing for key '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"English translation missing for key '{key}'");
        }
    }

    [Fact]
    public void AllStronglyTypedBindProperties_MapToRegisteredKeysAndResolveBothLanguages()
    {
        var loc = new LocalizationService { LanguageCode = "id-ID" };
        int propertyChangeCount = 0;
        loc.PropertyChanged += (_, _) => propertyChangeCount++;

        var stringProps = typeof(LocalizationService)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0 && p.Name != nameof(LocalizationService.LanguageCode))
            .ToList();

        Assert.True(stringProps.Count >= 90);

        foreach (var prop in stringProps)
        {
            Assert.True(LocalizationService.HasKey(prop.Name), $"Strongly-typed property '{prop.Name}' is not registered in Translations dictionary");
            string? idVal = (string?)prop.GetValue(loc);
            Assert.False(string.IsNullOrWhiteSpace(idVal), $"Property '{prop.Name}' returned empty for id-ID");
        }

        loc.LanguageCode = "en-US";
        Assert.True(propertyChangeCount > 0);

        foreach (var prop in stringProps)
        {
            string? enVal = (string?)prop.GetValue(loc);
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"Property '{prop.Name}' returned empty for en-US");
        }

        Assert.Equal("Light (Light Mica)", loc.ThemeLight);
        Assert.Equal("Default Cloud Streaming Quality", loc.SettingsCloudQualityTitle);
        Assert.Equal("Standard (Extra Buffer)", loc.QualityStandard);
        Assert.Equal("Automatic Application Updates (GitHub Releases)", loc.SettingsAutoUpdateTitle);
        Assert.Equal("Check for Updates", loc.SettingsCheckUpdateBtn);
        Assert.Equal("Error Logs & System Diagnostics", loc.SettingsDiagTitle);
        Assert.Equal("Copy All Error Logs", loc.SettingsCopyErrorLogsBtn);
        Assert.Equal("Open Full Log Viewer", loc.SettingsOpenFullLogViewerBtn);
    }

    [Fact]
    public void FormatHelpers_ProduceLocalizedStringsForEnglishAndIndonesian()
    {
        var idLoc = new LocalizationService { LanguageCode = "id-ID" };
        var enLoc = new LocalizationService { LanguageCode = "en-US" };

        Assert.Equal("0 file (0 B)", idLoc.FormatFileCountAndBytes(0, 0, "0 B"));
        Assert.Equal("0 files (0 B)", enLoc.FormatFileCountAndBytes(0, 0, "0 B"));
        Assert.Equal("1 file (12 MB)", enLoc.FormatFileCountAndBytes(1, 12_000_000, "12 MB"));
        Assert.Equal("3 selected (1.20 GB)", enLoc.Format("SelectedSummaryFormat", 3, "1.20 GB"));
        Assert.Equal("3 dipilih (1.20 GB)", idLoc.Format("SelectedSummaryFormat", 3, "1.20 GB"));
    }
}
