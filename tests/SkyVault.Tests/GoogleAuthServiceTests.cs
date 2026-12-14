using SkyVault.Core.Localization;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class GoogleAuthServiceTests
{
    [Fact]
    public void GuideUrls_AllPointToValidHttpsGoogleCloudConsolePages()
    {
        string[] urls =
        [
            GoogleOAuthGuideUrls.CreateProjectUrl,
            GoogleOAuthGuideUrls.EnableDriveApiUrl,
            GoogleOAuthGuideUrls.AuthOverviewUrl,
            GoogleOAuthGuideUrls.AuthAudienceUrl,
            GoogleOAuthGuideUrls.AuthClientsUrl
        ];

        foreach (string url in urls)
        {
            Assert.True(Uri.TryCreate(url, UriKind.Absolute, out var uri), $"Invalid URL: {url}");
            Assert.Equal(Uri.UriSchemeHttps, uri!.Scheme);
            Assert.Equal("console.cloud.google.com", uri.Host);
        }
    }

    [Fact]
    public void ValidateCredentialsJson_AcceptsValidInstalledDesktopClient()
    {
        const string validDesktopJson = """
        {
          "installed": {
            "client_id": "1234567890-abcdefg.apps.googleusercontent.com",
            "project_id": "skyvault-demo",
            "auth_uri": "https://accounts.google.com/o/oauth2/auth",
            "token_uri": "https://oauth2.googleapis.com/token",
            "client_secret": "GOCSPX-test-secret-value",
            "redirect_uris": ["http://localhost"]
          }
        }
        """;

        var secrets = GoogleAuthService.ValidateCredentialsJson(validDesktopJson);
        Assert.Equal("1234567890-abcdefg.apps.googleusercontent.com", secrets.ClientId);
        Assert.Equal("GOCSPX-test-secret-value", secrets.ClientSecret);
    }

    [Fact]
    public void ValidateCredentialsJson_RejectsServiceAccountWithBeginnerFriendlyMessage()
    {
        const string serviceAccountJson = """
        {
          "type": "service_account",
          "project_id": "skyvault-demo",
          "private_key_id": "abc",
          "client_email": "bot@skyvault-demo.iam.gserviceaccount.com"
        }
        """;

        var idLoc = new LocalizationService { LanguageCode = "id-ID" };
        var enLoc = new LocalizationService { LanguageCode = "en-US" };

        var idEx = Assert.Throws<InvalidOperationException>(() =>
            GoogleAuthService.ValidateCredentialsJson(serviceAccountJson, idLoc));
        Assert.Contains("Service Account", idEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Desktop app", idEx.Message, StringComparison.OrdinalIgnoreCase);

        var enEx = Assert.Throws<InvalidOperationException>(() =>
            GoogleAuthService.ValidateCredentialsJson(serviceAccountJson, enLoc));
        Assert.Contains("Service Account", enEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Desktop app", enEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCredentialsJson_RejectsWebApplicationClientWithDesktopGuidance()
    {
        const string webClientJson = """
        {
          "web": {
            "client_id": "1234567890-web.apps.googleusercontent.com",
            "client_secret": "GOCSPX-web-secret",
            "redirect_uris": ["https://example.com/callback"]
          }
        }
        """;

        var idLoc = new LocalizationService { LanguageCode = "id-ID" };
        var ex = Assert.Throws<InvalidOperationException>(() =>
            GoogleAuthService.ValidateCredentialsJson(webClientJson, idLoc));

        Assert.Contains("Web application", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Desktop app", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-json-at-all")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void ValidateCredentialsJson_RejectsInvalidOrEmptyJson(string rawJson)
    {
        var enLoc = new LocalizationService { LanguageCode = "en-US" };
        Assert.Throws<InvalidOperationException>(() =>
            GoogleAuthService.ValidateCredentialsJson(rawJson, enLoc));
    }

    [Fact]
    public void DiagnoseAuthError_MapsCommonGoogleOAuthErrorsToDirectFixLinks()
    {
        var idLoc = new LocalizationService { LanguageCode = "id-ID" };

        // 1. Drive API disabled with explicit project URL from Google error
        var apiDisabled = GoogleAuthService.DiagnoseAuthError(
            "Google.GoogleApiException: Google Drive API has not been used in project 99999 before or it is disabled. Enable it by visiting https://console.developers.google.com/apis/api/drive.googleapis.com/overview?project=99999 then retry.",
            idLoc);
        Assert.Equal("https://console.developers.google.com/apis/api/drive.googleapis.com/overview?project=99999", apiDisabled.RecoveryUrl);
        Assert.Equal(idLoc["OAuthDlgErrApiDisabledHint"], apiDisabled.FriendlyMessage);
        Assert.Equal(idLoc["OAuthDlgEnableApiLink"], apiDisabled.RecoveryActionLabel);

        // 2. Access denied / missing test user -> redirects directly to Audience / Test Users
        var testUserMissing = GoogleAuthService.DiagnoseAuthError(
            "Error:\"access_denied\", Description:\"SkyVault has not completed the Google verification process. The app is currently being tested.\"",
            idLoc);
        Assert.Equal(GoogleOAuthGuideUrls.AuthAudienceUrl, testUserMissing.RecoveryUrl);
        Assert.Equal(idLoc["OAuthDlgErrTestUserHint"], testUserMissing.FriendlyMessage);
        Assert.Equal(idLoc["OAuthDlgFixTestUserLink"], testUserMissing.RecoveryActionLabel);

        // 3. redirect_uri_mismatch -> redirects directly to OAuth Clients
        var redirectMismatch = GoogleAuthService.DiagnoseAuthError(
            "Error 400: redirect_uri_mismatch",
            idLoc);
        Assert.Equal(GoogleOAuthGuideUrls.AuthClientsUrl, redirectMismatch.RecoveryUrl);
        Assert.Equal(idLoc["OAuthDlgErrRedirectHint"], redirectMismatch.FriendlyMessage);
        Assert.Equal(idLoc["OAuthDlgFixClientTypeLink"], redirectMismatch.RecoveryActionLabel);

        // 4. Generic unknown error -> preserves formatted message without false link
        var generic = GoogleAuthService.DiagnoseAuthError("Network timeout while reaching accounts.google.com", idLoc);
        Assert.Null(generic.RecoveryUrl);
        Assert.Null(generic.RecoveryActionLabel);
        Assert.Contains("Network timeout", generic.FriendlyMessage);
    }
}
