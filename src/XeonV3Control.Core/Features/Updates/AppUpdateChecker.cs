using System.Text.Json;
using System.Text.RegularExpressions;

namespace XeonV3Control.Core;

public enum AppUpdateStatus
{
    NoReleases,
    UpToDate,
    UpdateAvailable
}

public sealed record AppUpdateCheckResult(
    AppUpdateStatus Status,
    Version CurrentVersion,
    Version? LatestVersion,
    string? ReleaseTag,
    string? ReleaseUrl);

public static class AppUpdateChecker
{
    public const string RepositoryUrl = "https://github.com/SlimRG/XeonV3Control2";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    private const string ReleasesApiUrl = "https://api.github.com/repos/SlimRG/XeonV3Control2/releases?per_page=10";
    private const string ReleaseUrlPrefix = RepositoryUrl + "/releases/";

    private static readonly HttpClient Client = CreateClient();
    private static readonly Regex VersionPattern = new(
        @"(?<![\d.])\d+(?:\.\d+){1,3}(?![\d.])", RegexOptions.CultureInvariant);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("XeonV3Control2");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    public static async Task<AppUpdateCheckResult> CheckAsync(Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        using HttpResponseMessage response =
            await Client.GetAsync(ReleasesApiUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseReleases(json, currentVersion);
    }

    public static AppUpdateCheckResult ParseReleases(string json, Version currentVersion)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(currentVersion);
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GitHub releases response is not an array.");
        }

        AppUpdateCheckResult? newest = null;
        foreach (JsonElement release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object || IsTrue(release, "draft")) continue;
            string? tag = GetString(release, "tag_name");
            string? name = GetString(release, "name");
            Version? version = TryParseVersion(tag) ?? TryParseVersion(name);
            if (version is null) continue;
            if (newest?.LatestVersion is { } previous && CompareVersions(version, previous) <= 0) continue;

            string? releaseUrl = SafeReleaseUrl(GetString(release, "html_url"));
            newest = new AppUpdateCheckResult(
                CompareVersions(version, currentVersion) > 0 ? AppUpdateStatus.UpdateAvailable : AppUpdateStatus.UpToDate,
                currentVersion,
                version,
                tag ?? name,
                releaseUrl ?? ReleasesUrl);
        }

        return newest ?? new AppUpdateCheckResult(
            AppUpdateStatus.NoReleases, currentVersion, null, null, null);
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static Version? TryParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (Match match in VersionPattern.Matches(text))
        {
            if (Version.TryParse(match.Value, out Version? version)) return version;
        }
        return null;
    }

    private static string? SafeReleaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsoluteUri.StartsWith(ReleaseUrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return uri.AbsoluteUri;
    }

    private static int CompareVersions(Version left, Version right)
    {
        ReadOnlySpan<int> leftParts = [left.Major, left.Minor, Math.Max(left.Build, 0), Math.Max(left.Revision, 0)];
        ReadOnlySpan<int> rightParts = [right.Major, right.Minor, Math.Max(right.Build, 0), Math.Max(right.Revision, 0)];
        for (int index = 0; index < 4; index++)
        {
            int comparison = leftParts[index].CompareTo(rightParts[index]);
            if (comparison != 0) return comparison;
        }
        return 0;
    }
}
