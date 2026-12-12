using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CourseGuard.Frontend.Helpers;

internal static class WindowsAppUpdate
{
    internal const string Marker = ".courseguard-release";
    internal const string AssetName = "CourseGuard-Windows-x64.zip";
    private const string Repository = "Dotuantai24521545/CourseGuard-project-NT106";
    private const long MaxDownloadSize = 150 * 1024 * 1024;
    private const long MaxExpandedSize = 500 * 1024 * 1024;

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false });
    internal record Release(Version Version, Uri Download, long Size, byte[] Digest);

    internal static bool TryUpdateAtStartup(string? apiUrl, Action releaseInstance)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, Marker))
            || !Uri.TryCreate(apiUrl, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length > 0)
            return false;

        var assemblyVersion = Assembly.GetExecutingAssembly().GetName().Version!;
        var current = new Version(assemblyVersion.Major, assemblyVersion.Minor, assemblyVersion.Build);
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CourseGuard", "releases", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri))));

        try
        {
            if (Directory.Exists(cache))
            {
                var installed = Directory.EnumerateDirectories(cache)
                    .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path))))
                    .Where(item => item.Version is not null && item.Version > current)
                    .OrderByDescending(item => item.Version);
                foreach (var item in installed)
                {
                    if (IsPackage(item.Path, item.Version!) && Start(item.Path, releaseInstance))
                        return true;
                }
            }

            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Release? release = CheckAsync(current, check.Token).GetAwaiter().GetResult();
            if (release is null || MessageBox.Show(
                    $"Đã có CourseGuard {release.Version}. Tải và mở bản mới ngay?",
                    "Cập nhật CourseGuard", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return false;

            using var progress = new Form
            {
                Text = "Đang cập nhật CourseGuard",
                ClientSize = new Size(365, 110),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                ControlBox = false
            };
            var cancel = new Button { Text = "Hủy", Dock = DockStyle.Bottom, Height = 36 };
            var status = new Label { Text = "Đang tải và kiểm tra gói cập nhật…", Dock = DockStyle.Top, Height = 42,
                TextAlign = ContentAlignment.MiddleCenter };
            progress.Controls.Add(cancel);
            progress.Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee, Dock = DockStyle.Fill });
            progress.Controls.Add(status);
            using var download = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            cancel.Click += (_, _) => { cancel.Enabled = false; download.Cancel(); };
            string? folder = null;
            progress.Shown += async (_, _) =>
            {
                try
                {
                    folder = await Task.Run(() => InstallAsync(cache, endpoint, release, download.Token));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Trace.WriteLine(ex);
                    MessageBox.Show(progress, "Không cài được bản cập nhật. CourseGuard sẽ mở bản hiện có.",
                        "Cập nhật CourseGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally { progress.Close(); }
            };
            progress.ShowDialog();
            return folder is not null && Start(folder, releaseInstance);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            return false;
        }
    }

    private static async Task<Release?> CheckAsync(Version current, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("CourseGuard-Windows");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false));
        return SelectRelease(json.RootElement, current);
    }

    internal static Release? SelectRelease(JsonElement root, Version current)
    {
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return null;
        string? tag = root.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || ParseVersion(tag[1..]) is not { } version || version <= current)
            return null;

        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString() == AssetName);
        if (asset.ValueKind == JsonValueKind.Undefined || asset.GetProperty("state").GetString() != "uploaded")
            return null;
        long size = asset.GetProperty("size").GetInt64();
        if (size is <= 0 or > MaxDownloadSize || !asset.TryGetProperty("digest", out var digestValue))
            return null;
        string? digest = digestValue.GetString();
        if (digest is null || digest.Length != 71 || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || !digest[7..].All(Uri.IsHexDigit))
            return null;

        var download = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{AssetName}");
        if (asset.GetProperty("browser_download_url").GetString() != download.AbsoluteUri)
            return null;
        return new Release(version, download, size, Convert.FromHexString(digest[7..]));
    }

    private static Version? ParseVersion(string value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0
            && version.ToString(3) == value ? version : null;

    private static async Task<string> InstallAsync(string cache, Uri endpoint, Release release, CancellationToken cancellation)
    {
        Directory.CreateDirectory(cache);
        string work = Path.Combine(cache, "pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string zip = Path.Combine(work, AssetName);
            await DownloadAsync(zip, release, cancellation).ConfigureAwait(false);
            string expanded = Path.Combine(work, "expanded");
            using (var archive = ZipFile.OpenRead(zip))
            {
                if (archive.Entries.Count > 4000 || archive.Entries.Sum(entry => entry.Length) > MaxExpandedSize)
                    throw new InvalidDataException("The update archive exceeds the extraction limit.");
                archive.ExtractToDirectory(expanded);
            }
            string package = Path.Combine(expanded, "CourseGuard");
            if (!IsPackage(package, release.Version))
                throw new InvalidDataException("The package version does not match the release.");

            // Keep the machine's API address while accepting no other settings from the old .env.
            File.WriteAllText(Path.Combine(package, ".env"), $"COURSEGUARD_API_URL={endpoint.AbsoluteUri}\n");
            cancellation.ThrowIfCancellationRequested();
            string destination = Path.Combine(cache, release.Version.ToString(3));
            try { Directory.Move(package, destination); }
            catch (IOException) when (IsPackage(destination, release.Version)) { }
            return destination;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsPackage(string folder, Version version)
    {
        if (!File.Exists(Path.Combine(folder, Marker)) || !File.Exists(Path.Combine(folder, "CourseGuard.exe")))
            return false;
        try
        {
            return AssemblyName.GetAssemblyName(Path.Combine(folder, "CourseGuard.dll")).Version ==
                new Version(version.Major, version.Minor, version.Build, 0);
        }
        catch (IOException) { return false; }
        catch (BadImageFormatException) { return false; }
    }

    private static async Task DownloadAsync(string path, Release release, CancellationToken cancellation)
    {
        using var initial = await Http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        HttpResponseMessage response = initial;
        try
        {
            if (initial.StatusCode is System.Net.HttpStatusCode.Found or System.Net.HttpStatusCode.TemporaryRedirect)
            {
                var target = initial.Headers.Location;
                if (target is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 }
                    || !target.IsDefaultPort || target.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Unexpected release download host.");
                response = await Http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            }

            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            await using var output = File.Create(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > release.Size) throw new InvalidDataException("Unexpected download size.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            }
            if (length != release.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), release.Digest))
                throw new InvalidDataException("The package SHA-256 does not match the GitHub release.");
        }
        finally
        {
            if (response != initial) response.Dispose();
        }
    }

    private static bool Start(string folder, Action releaseInstance)
    {
        releaseInstance();
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(folder, "CourseGuard.exe"))
        {
            WorkingDirectory = folder,
            UseShellExecute = false
        });
        return process is not null && !process.WaitForExit(1000);
    }
}
