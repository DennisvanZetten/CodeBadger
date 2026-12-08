using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using System.Net.Http;
#if MACCATALYST
using Foundation;
#endif

namespace CodeBadger.Services;

public sealed record AppUpdate(string Version, Uri PackageUri, Uri CertificateUri, Uri RuntimeDependencyUri);
public sealed record MacAppUpdate(string Version, Uri PackageUri);
public sealed record AppRelease(
    string Version,
    string Name,
    string Notes,
    Uri Url,
    AppUpdate? Update = null,
    MacAppUpdate? MacUpdate = null);

public sealed class UpdateService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/DennisvanZetten/CodeBadger/releases?per_page=100";
    private const string ExpectedPublisher = "CN=CodeBadger Local";
    private static readonly HttpClient UpdateCheckHttp = CreateHttpClient(TimeSpan.FromSeconds(12));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(10));
    private readonly ILogger<UpdateService> _logger;

    public UpdateService(ILogger<UpdateService> logger) => _logger = logger;

    public async Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
#if WINDOWS
        try
        {
            if (string.IsNullOrWhiteSpace(GetSigningThumbprint()))
                return null;

            return (await GetLatestReleaseAsync(cancellationToken, includePrereleases: IncludesPrereleases))?.Update;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not check for an application update.");
            return null;
        }
#else
        await Task.CompletedTask;
        return null;
#endif
    }

    public async Task<AppRelease?> GetLatestReleaseAsync(
        CancellationToken cancellationToken = default,
        bool? includePrereleases = null)
    {
        var shouldIncludePrereleases = includePrereleases ?? IncludesPrereleases;
        var startedAt = Stopwatch.GetTimestamp();
        _logger.LogInformation("Loading latest application release from {Endpoint}.", LatestReleaseApi);
        using var response = await UpdateCheckHttp.GetAsync(LatestReleaseApi, cancellationToken);
        _logger.LogInformation("Application release request returned HTTP {StatusCode} in {ElapsedMilliseconds} ms.",
            (int)response.StatusCode, Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        _logger.LogInformation("Application release response body: {ResponseBody}", await ReadLogExcerptAsync(response.Content));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1024 * 1024)
            throw new InvalidOperationException("The GitHub release response is unexpectedly large.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var releases = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (releases.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        return releases.RootElement.EnumerateArray()
            .Where(item => item.TryGetProperty("prerelease", out var prerelease) &&
                (!prerelease.GetBoolean() || shouldIncludePrereleases) &&
                item.TryGetProperty("draft", out var draft) && !draft.GetBoolean() &&
                item.TryGetProperty("tag_name", out var tag) &&
                Version.TryParse(tag.GetString()?.TrimStart('v', 'V'), out var version) && version.Build >= 0)
            .OrderByDescending(item => Version.Parse(item.GetProperty("tag_name").GetString()!.TrimStart('v', 'V')))
            .Select(item =>
            {
                var urlText = item.TryGetProperty("html_url", out var htmlUrl) ? htmlUrl.GetString() : null;
                var versionText = item.GetProperty("tag_name").GetString()!.TrimStart('v', 'V');
                return Uri.TryCreate(urlText, UriKind.Absolute, out var url) && url.Host == "github.com"
                    ? new AppRelease(
                        versionText,
                        item.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
                        url,
                        TryCreateAppUpdate(item, versionText),
                        TryCreateMacAppUpdate(item, versionText))
                    : null;
            })
            .FirstOrDefault(release => release is not null);
    }

    private static bool IncludesPrereleases =>
        string.Equals(typeof(UpdateService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "CodeBadgerIncludePrereleases")?.Value,
            "true", StringComparison.OrdinalIgnoreCase);

    private static bool SupportsInternalMacUpdates =>
        OperatingSystem.IsMacCatalyst() && IncludesPrereleases &&
        string.Equals(typeof(UpdateService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "CodeBadgerMacInternalUpdater")?.Value,
            "true", StringComparison.OrdinalIgnoreCase);

    private MacAppUpdate? TryCreateMacAppUpdate(JsonElement release, string versionText)
    {
        if (!SupportsInternalMacUpdates || !Version.TryParse(versionText, out var latestVersion))
            return null;

        try
        {
            if (!release.TryGetProperty("prerelease", out var prerelease) || !prerelease.GetBoolean())
                return null;
            var currentText = typeof(UpdateService).Assembly.GetName().Version?.ToString(4);
            if (!Version.TryParse(currentText, out var currentVersion) || latestVersion <= currentVersion ||
                !release.TryGetProperty("assets", out var releaseAssets) || releaseAssets.ValueKind != JsonValueKind.Array)
                return null;

            var assets = releaseAssets.EnumerateArray()
                .Where(asset => asset.TryGetProperty("name", out _))
                .ToDictionary(asset => asset.GetProperty("name").GetString() ?? string.Empty, StringComparer.Ordinal);
            var assetPrefix = $"CodeBadger-Mac-{versionText}-internal";
        var asset = assets.FirstOrDefault(pair => pair.Key.StartsWith(assetPrefix, StringComparison.Ordinal) &&
            pair.Key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        return !string.IsNullOrEmpty(asset.Key) &&
            TryGetGitHubAsset(assets, asset.Key, out var packageUri)
                ? new MacAppUpdate(versionText, packageUri)
                : null;
        }
        catch (Exception)
        {
            // A malformed or missing Mac asset should not prevent release notes from loading.
            return null;
        }
    }

    private AppUpdate? TryCreateAppUpdate(JsonElement release, string versionText)
    {
#if WINDOWS
        try
        {
            if (string.IsNullOrWhiteSpace(GetSigningThumbprint()) ||
                !Version.TryParse(versionText, out var latestVersion))
                return null;

            var installed = Windows.ApplicationModel.Package.Current.Id.Version;
            var installedVersion = new Version(installed.Major, installed.Minor, installed.Build, installed.Revision);
            var packageVersion = new Version(latestVersion.Major, latestVersion.Minor, latestVersion.Build, 0);
            if (packageVersion <= installedVersion ||
                !release.TryGetProperty("assets", out var releaseAssets) || releaseAssets.ValueKind != JsonValueKind.Array)
                return null;

            var assets = releaseAssets.EnumerateArray()
                .Where(asset => asset.TryGetProperty("name", out _))
                .ToDictionary(asset => asset.GetProperty("name").GetString() ?? string.Empty, StringComparer.Ordinal);

            return TryGetGitHubAsset(assets, "CodeBadger.msix", out var packageUri) &&
                TryGetGitHubAsset(assets, "CodeBadger.cer", out var certificateUri) &&
                TryGetGitHubAsset(assets, "CodeBadger-WindowsAppRuntime-x64.msix", out var runtimeDependencyUri)
                    ? new AppUpdate(versionText, packageUri, certificateUri, runtimeDependencyUri)
                    : null;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Could not create the Windows application update entry for version {Version}.", versionText);
            return null;
        }
#else
        return null;
#endif
    }

    public async Task DownloadAndStartInstallAsync(AppRelease release, CancellationToken cancellationToken = default)
    {
#if WINDOWS
        var update = release.Update;
        if (update is null)
            throw new InvalidOperationException("This release does not include Windows update assets.");
        _logger.LogInformation("Starting application update download for version {Version}.", update.Version);
        var thumbprint = GetSigningThumbprint();

        if (string.IsNullOrWhiteSpace(thumbprint))
            throw new InvalidOperationException("This build does not include the release signing certificate thumbprint.");

        var updateDirectory = Path.Combine(FileSystem.CacheDirectory, "updates");
        Directory.CreateDirectory(updateDirectory);
        var packagePath = Path.Combine(updateDirectory, "CodeBadger.msix");
        var certificatePath = Path.Combine(updateDirectory, "CodeBadger.cer");
        var dependencyPath = Path.Combine(updateDirectory, "CodeBadger-WindowsAppRuntime-x64.msix");

        await DownloadAssetAsync(update.PackageUri, packagePath, cancellationToken);
        await DownloadAssetAsync(update.CertificateUri, certificatePath, cancellationToken);
        await DownloadAssetAsync(update.RuntimeDependencyUri, dependencyPath, cancellationToken);

        using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
        if (certificate.Subject != ExpectedPublisher ||
            !string.Equals(certificate.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase) ||
            certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow ||
            certificate.NotAfter.ToUniversalTime() < DateTime.UtcNow)
        {
            throw new InvalidOperationException("The downloaded update certificate could not be verified.");
        }

        using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.CurrentUser))
        {
            store.Open(OpenFlags.ReadOnly);
            var trustedCertificate = store.Certificates
                .Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false)
                .OfType<X509Certificate2>()
                .FirstOrDefault();
            if (trustedCertificate is null)
                throw new InvalidOperationException("Windows does not yet trust the CodeBadger publisher certificate. Install the official release package once and explicitly trust its certificate before using in-app updates.");
            trustedCertificate.Dispose();
        }

        var parentProcessId = Environment.ProcessId;
        var escapedPackagePath = EscapePowerShellLiteral(packagePath);
        var escapedCertificatePath = EscapePowerShellLiteral(certificatePath);
        var escapedDependencyPath = EscapePowerShellLiteral(dependencyPath);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $parent = Get-Process -Id {{parentProcessId}} -ErrorAction SilentlyContinue
            if ($parent) { $parent.WaitForExit() }
            $certificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new('{{escapedCertificatePath}}')
            if ($certificate.Subject -ne '{{ExpectedPublisher}}' -or $certificate.Thumbprint -ne '{{thumbprint}}') { throw 'The update signing certificate does not match this CodeBadger build.' }
            $signature = Get-AuthenticodeSignature -FilePath '{{escapedPackagePath}}'
            if ($signature.Status -notin @('Valid', 'NotTrusted') -or -not $signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) { throw 'The downloaded MSIX is not signed by the pinned CodeBadger certificate.' }
            $dependencySignature = Get-AuthenticodeSignature -FilePath '{{escapedDependencyPath}}'
            if ($dependencySignature.Status -ne 'Valid' -or $dependencySignature.SignerCertificate.Subject -ne 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US') { throw 'The Windows App Runtime dependency signature could not be verified.' }
            $trusted = Get-ChildItem Cert:\CurrentUser\TrustedPeople | Where-Object Thumbprint -eq $certificate.Thumbprint
            if (-not $trusted) { throw 'The CodeBadger signing certificate is not trusted. Run the official first-time installer and explicitly trust its publisher certificate before updating.' }
            $signature = Get-AuthenticodeSignature -FilePath '{{escapedPackagePath}}'
            if ($signature.Status -notin @('Valid', 'NotTrusted')) { throw "Windows could not validate the MSIX signature: $($signature.Status)" }
            Add-AppxPackage -Path '{{escapedPackagePath}}' -DependencyPath '{{escapedDependencyPath}}'
            Write-Host 'CodeBadger update installed successfully. You can close this window and start CodeBadger again.' -ForegroundColor Green
            Read-Host 'Press Enter to close'
            """;

        var encodedScript = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedScript}",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        };

        if (Process.Start(startInfo) is null)
            throw new InvalidOperationException("The Windows installer could not be started.");
        _logger.LogInformation("Started the Windows installer for application version {Version}.", update.Version);
#elif MACCATALYST
        var macUpdate = release.MacUpdate;
        if (macUpdate is null)
            throw new InvalidOperationException("This release does not include update assets for this platform.");
        if (!Version.TryParse(typeof(UpdateService).Assembly.GetName().Version?.ToString(4), out var installedMacVersion) ||
            !Version.TryParse(macUpdate.Version, out var offeredMacVersion) || offeredMacVersion <= installedMacVersion)
            throw new InvalidOperationException("The Mac update version is not newer than the installed version.");
        await DownloadAndInstallMacUpdateAsync(macUpdate, cancellationToken);
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("In-app updates are only supported on Windows and internal Mac builds.");
#endif
    }

    public async Task DownloadAndInstallMacUpdateAsync(MacAppUpdate update, CancellationToken cancellationToken = default)
    {
#if MACCATALYST
        if (!SupportsInternalMacUpdates)
            throw new PlatformNotSupportedException("Mac in-app updates are enabled only in supported internal test builds.");
        if (!Version.TryParse(typeof(UpdateService).Assembly.GetName().Version?.ToString(4), out var installedVersion) ||
            !Version.TryParse(update.Version, out var offeredVersion) || offeredVersion <= installedVersion)
            throw new InvalidOperationException("The Mac update version is not newer than the installed version.");
        if (update.PackageUri.Scheme != Uri.UriSchemeHttps || update.PackageUri.Host != "github.com")
            throw new InvalidOperationException("The Mac update download URL is not a GitHub HTTPS URL.");

        var stagingDirectory = Path.Combine(FileSystem.CacheDirectory, "CodeBadger-Mac-Update", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        var archivePath = Path.Combine(stagingDirectory, "update.zip");
        await DownloadAssetAsync(update.PackageUri, archivePath, cancellationToken);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(archivePath))
        {
            const int maximumEntries = 100_000;
            const long maximumExpandedBytes = 2L * 1024 * 1024 * 1024;
            if (archive.Entries.Count > maximumEntries || archive.Entries.Sum(entry => entry.Length) > maximumExpandedBytes)
                throw new InvalidOperationException("The Mac update archive exceeds the allowed extraction limits.");
            foreach (var entry in archive.Entries)
            {
                var normalized = entry.FullName.Replace('\\', '/');
                if (normalized.StartsWith('/', StringComparison.Ordinal) ||
                    normalized.Split('/').Any(part => part is "." or "..") ||
                    normalized.Contains(':') ||
                    ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidOperationException("The Mac update archive contains an unsafe file path.");
            }
        }

        var installedBundlePath = NSBundle.MainBundle.BundlePath;
        var applicationsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications");
        var bundleName = Path.GetFileName(installedBundlePath);
        if (!bundleName.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The running CodeBadger bundle path is invalid.");
        var bundleIdentifier = NSBundle.MainBundle.BundleIdentifier;
        if (string.IsNullOrWhiteSpace(bundleIdentifier))
            throw new InvalidOperationException("Could not identify the running CodeBadger app bundle.");
        var targetBundlePath = Path.Combine(applicationsDirectory, bundleName);
        if (!Directory.Exists(applicationsDirectory))
            Directory.CreateDirectory(applicationsDirectory);
        if (string.Equals(installedBundlePath, targetBundlePath, StringComparison.Ordinal))
            throw new InvalidOperationException("This first internal Mac updater supports apps installed in ~/Applications. Install the current build there manually first.");
        if (!Directory.Exists(installedBundlePath) || !File.Exists(Path.Combine(installedBundlePath, "Contents", "Info.plist")))
            throw new InvalidOperationException("The running app bundle could not be verified.");

        var helperPath = Path.Combine(stagingDirectory, "install-update.sh");
        var helperLogPath = Path.Combine(stagingDirectory, "install.log");
        var helperStartErrorPath = Path.Combine(stagingDirectory, "helper-start-error.log");
        await File.WriteAllTextAsync(helperLogPath, string.Empty, cancellationToken);
        var script = "#!/bin/sh\n" +
            "set -eu\n" +
            "parent_pid=\"$1\"\narchive=\"$2\"\ntarget_bundle=\"$3\"\nstaging=\"$4\"\nbundle_id=\"$5\"\ninstalled_bundle=\"$6\"\nexpected_version=\"$7\"\n" +
            "exec >>\"$staging/install.log\" 2>&1\n" +
            "log(){ printf '[mac-updater] %s\\n' \"$*\"; }\n" +
            "i=0\nwhile kill -0 \"$parent_pid\" 2>/dev/null; do\n  i=$((i + 1))\n  if [ \"$i\" -gt 120 ]; then exit 1; fi\n  sleep 1\ndone\n" +
            "log 'Application exited; extracting update archive.'\n" +
            "ditto -x -k \"$archive\" \"$staging/extracted\"\n" +
            "new_bundle=\"$(find \"$staging/extracted\" -maxdepth 3 -type d -name 'CodeBadger.app' -print -quit)\"\n" +
            "if [ -z \"$new_bundle\" ]; then echo 'CodeBadger.app not found in update archive' >&2; exit 1; fi\n" +
            "new_identifier=\"$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' \"$new_bundle/Contents/Info.plist\")\"\n" +
            "if [ \"$new_identifier\" != \"$bundle_id\" ]; then echo 'Update bundle identifier does not match this app' >&2; exit 1; fi\n" +
            "new_version=\"$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' \"$new_bundle/Contents/Info.plist\")\"\n" +
            "if [ \"$new_version\" != \"$expected_version\" ]; then echo 'Update app version does not match the requested release' >&2; exit 1; fi\n" +
            "mkdir -p \"$(dirname \"$target_bundle\")\"\n" +
            "backup=\"${target_bundle}.old.$$\"\n" +
            "if [ -d \"$target_bundle\" ]; then mv \"$target_bundle\" \"$backup\"; fi\n" +
            "log 'Replacing application bundle.'\n" +
            "if ! ditto \"$new_bundle\" \"$target_bundle\"; then\n  rm -rf \"$target_bundle\"\n  if [ -d \"$backup\" ]; then mv \"$backup\" \"$target_bundle\"; fi\n  exit 1\nfi\n" +
            "if ! open \"$target_bundle\"; then\n  echo 'Could not launch the installed update; opening the downloaded copy as a fallback.' >&2\n  open \"$new_bundle\" || true\n  exit 1\nfi\n" +
            "log 'Update launched successfully.'\n" +
            "rm -rf \"$backup\"\n" +
            "rm -rf \"$staging\"\n";
        await File.WriteAllTextAsync(helperPath, script, cancellationToken);

        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("nohup /bin/sh \"$1\" \"$2\" \"$3\" \"$4\" \"$5\" \"$6\" \"$7\" \"$8\" >\"$9\" 2>&1 </dev/null &");
        startInfo.ArgumentList.Add("codebadger-updater");
        startInfo.ArgumentList.Add(helperPath);
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(archivePath);
        startInfo.ArgumentList.Add(targetBundlePath);
        startInfo.ArgumentList.Add(stagingDirectory);
        startInfo.ArgumentList.Add(bundleIdentifier);
        startInfo.ArgumentList.Add(installedBundlePath);
        startInfo.ArgumentList.Add(update.Version);
        startInfo.ArgumentList.Add(helperStartErrorPath);

        using var updater = Process.Start(startInfo);
        if (updater is null)
            throw new InvalidOperationException("The Mac update installer could not be started.");
        await Task.Delay(500, cancellationToken);
        var launchError = File.Exists(helperStartErrorPath)
            ? await File.ReadAllTextAsync(helperStartErrorPath, cancellationToken)
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(launchError))
            throw new InvalidOperationException($"Could not start the Mac update helper: {launchError}");
        if (updater.HasExited && updater.ExitCode != 0)
        {
            var helperOutput = File.Exists(helperLogPath) ? await File.ReadAllTextAsync(helperLogPath, cancellationToken) : string.Empty;
            throw new InvalidOperationException($"The Mac update helper exited immediately with code {updater.ExitCode}. {helperOutput}");
        }
        updater.Dispose();

        _logger.LogInformation("Downloaded Mac update {Version}; installer will replace {InstalledBundle} with {TargetBundle} after this app exits.",
            update.Version, installedBundlePath, targetBundlePath);
        Application.Current?.Quit();
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("Mac in-app updates are only supported on macOS.");
#endif
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CodeBadger-UpdateChecker/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static async Task<string> ReadLogExcerptAsync(HttpContent content)
    {
        const int maximumLength = 12000;
        var text = await content.ReadAsStringAsync();
        return text.Length <= maximumLength ? text : text[..maximumLength] + "… [truncated]";
    }

    private static string? GetSigningThumbprint() => typeof(UpdateService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "CodeBadgerSigningCertificateThumbprint")?.Value;

    private static bool TryGetGitHubAsset(Dictionary<string, JsonElement> assets, string name, out Uri uri)
    {
        uri = null!;
        if (!assets.TryGetValue(name, out var asset) ||
            !Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps || candidate.Host != "github.com")
            return false;

        uri = candidate;
        return true;
    }

    private async Task DownloadAssetAsync(Uri uri, string destination, CancellationToken cancellationToken)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com")
            throw new InvalidOperationException("The update download URL is not a GitHub HTTPS URL.");

        var startedAt = Stopwatch.GetTimestamp();
        using var response = await DownloadHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        _logger.LogInformation("Update asset download returned HTTP {StatusCode} for {AssetName} in {ElapsedMilliseconds} ms.",
            (int)response.StatusCode, Path.GetFileName(destination), Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = File.Create(destination);
        await source.CopyToAsync(target, cancellationToken);
    }

    private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
