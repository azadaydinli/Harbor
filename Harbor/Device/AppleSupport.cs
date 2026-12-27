using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Harbor;

/// Apple's own USB driver and device service, the only part of iTunes that Harbor needs.
internal static class AppleSupport
{
    public const string FileName = "AppleMobileDeviceSupport64.msi";
    public const string Url = "https://swcdn.apple.com/content/downloads/20/49/047-76422/qcw2a7028lr8yp4rdkrfyzkvlhi9q1gg2g/" + FileName;
    private const string Sha256 = "B60533FB54E7BD81FFC52D99678A9CCE04E58CB54A76281BD7B1309F20D360E9";

    /// Apple has no ARM64 build of this package.
    public static bool IsAvailable => RuntimeInformation.OSArchitecture == Architecture.X64;

    public static async Task<string> DownloadAsync(IProgress<double> progress, CancellationToken cancel)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Harbor_{Guid.NewGuid():N}.msi");
        try
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            await using var target = File.Create(path);
            var total = response.Content.Headers.ContentLength ?? 0;
            var buffer = new byte[1 << 17];
            for (int read; (read = await source.ReadAsync(buffer, cancel)) > 0;)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                if (total > 0) progress.Report(target.Length / (double)total);
            }
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    /// Windows itself asks for the administrator password. Returns Windows Installer's exit code.
    public static async Task<int> InstallAsync(string path)
    {
        // Held open so that the file cannot be swapped between the check and the installation.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(await SHA256.HashDataAsync(file)) != Sha256) throw new InvalidDataException();
        using var installer = Process.Start(new ProcessStartInfo("msiexec.exe")
        {
            ArgumentList = { "/i", path, "/passive", "/norestart" }
        })!;
        await installer.WaitForExitAsync();
        return installer.ExitCode;
    }
}
