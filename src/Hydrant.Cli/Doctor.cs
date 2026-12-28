using System.Net;
using System.Net.Http.Headers;
using Hydrant.Core;
using Microsoft.Win32;

namespace Hydrant.Cli;

/// <summary>
/// `hydrant doctor [folder] [--url URL]`: checks everything Hydrant needs on this machine and says,
/// in one line each, what's fine and what to fix. Exit code 1 means at least one check failed.
/// </summary>
internal static class Doctor
{
    private const string Ok = "[ok]";
    private const string Fail = "[!!]";
    private const string Note = "[--]";

    public static int Run(string[] args)
    {
        string? url = null;
        string? folder = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--url" && i + 1 < args.Length)
            {
                url = args[++i];
            }
            else if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                folder ??= args[i];
            }
        }

        string target = Path.GetFullPath(folder ?? Environment.CurrentDirectory);
        int failures = 0;

        Console.WriteLine($"hydrant {Program.VersionString} doctor");
        Console.WriteLine();

        failures += CheckWindows();
        if (OperatingSystem.IsWindows())
        {
            failures += CheckCloudFilesDriver();
            failures += CheckDrive(target);
            CheckExplorerIntegration();
        }

        if (url is not null)
        {
            failures += CheckUrl(url);
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "Everything Hydrant needs is in place."
            : $"{failures} check{(failures == 1 ? "" : "s")} failed. Fix the lines marked {Fail} and run `hydrant doctor` again.");
        return failures == 0 ? 0 : 1;
    }

    private static int CheckWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Line(Fail, "Windows", "Mounting needs Windows 10 (1709 or later) or Windows 11. Other commands still work here.");
            return 1;
        }

        Version v = Environment.OSVersion.Version;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Line(Fail, "Windows", $"Version {v} is too old. Hydrant needs Windows 10 1709 (build 16299) or later.");
            return 1;
        }

        Line(Ok, "Windows", $"Version {v}.");
        return 0;
    }

    private static int CheckCloudFilesDriver()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\CldFlt");
            if (key is null)
            {
                Line(Fail, "Cloud Files driver", "cldflt.sys isn't installed. It ships with Windows 10 1709 and later; some stripped-down images remove it.");
                return 1;
            }

            if (key.GetValue("Start") is int start && start == 4)
            {
                Line(Fail, "Cloud Files driver", "cldflt.sys is disabled. Set it back to its default start type (an administrator can run `sc config cldflt start= auto`), then restart.");
                return 1;
            }

            Line(Ok, "Cloud Files driver", "cldflt.sys is installed and enabled.");
            return 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            Line(Note, "Cloud Files driver", "Couldn't read the driver's settings from this account; skipping.");
            return 0;
        }
    }

    private static int CheckDrive(string target)
    {
        string? root = Path.GetPathRoot(target);
        if (string.IsNullOrEmpty(root))
        {
            Line(Fail, "Drive", $"Couldn't tell which drive '{target}' is on.");
            return 1;
        }

        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                Line(Fail, "Drive", $"{root} isn't ready.");
                return 1;
            }

            string free = $"{drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):F1} GB free";
            if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                Line(Fail, "Drive", $"{root} is {drive.DriveFormat}. Mounts need an NTFS drive; pick a folder on one (usually C:).");
                return 1;
            }

            Line(Ok, "Drive", $"{root} is NTFS, {free}. Checked for '{target}'.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Line(Fail, "Drive", $"Couldn't read {root}: {ex.Message}");
            return 1;
        }
    }

    private static void CheckExplorerIntegration()
    {
        // Explorer icons are optional: mounts work without them, so these lines never fail the check.
        try
        {
            using RegistryKey? unlock = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock");
            bool devMode = unlock?.GetValue("AllowDevelopmentWithoutDevLicense") is int on && on == 1;
            Line(Note, "Developer Mode", devMode
                ? "On, so the sparse package in packaging\\ can add Explorer cloud icons."
                : "Off. Optional: turn it on in Settings > System > For developers to use packaging\\register-sparse.ps1 for Explorer cloud icons.");

            using RegistryKey? syncRoot = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\Hydrant!Local!Default");
            Line(Note, "Explorer integration", syncRoot is not null
                ? "Hydrant is registered with Explorer."
                : "Not registered. Optional: see `hydrant shell-probe <folder> --mode check` for the ways to add it.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            Line(Note, "Explorer integration", "Couldn't read Explorer settings from this account; skipping.");
        }
    }

    private static int CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            Line(Fail, "URL", $"'{url}' isn't an http or https address.");
            return 1;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"hydrant/{Program.VersionString}");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using HttpResponseMessage response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                long? total = response.Content.Headers.ContentRange?.Length;
                Line(Ok, "URL", $"The server supports range requests{(total is null ? "" : $"; the file is {total:N0} bytes")}. Hydrant can fetch just the parts you read.");
                return 0;
            }

            if (response.IsSuccessStatusCode)
            {
                Line(Fail, "URL", "The server ignores range requests and sends the whole file, so Hydrant can't fetch just the parts you read.");
                return 1;
            }

            Line(Fail, "URL", $"The server answered {(int)response.StatusCode} ({response.StatusCode}). Check the address, and for private files your token or keys.");
            return 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Line(Fail, "URL", ErrorExplainer.Explain(ex) ?? ex.Message);
            return 1;
        }
    }

    private static void Line(string mark, string what, string detail) => Console.WriteLine($"{mark} {what,-22} {detail}");
}
