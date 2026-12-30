using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TarkovConnector.Core;

/// <summary>Finds the game's log folder for both the Battlestate launcher and Steam installs.</summary>
public static class LogFolderLocator
{
    private const string SteamAppId = "3932890";

    public static string? Find() => OperatingSystem.IsWindows()
        ? LauncherInstalls().Concat(SteamInstalls()).Select(LogsIn).FirstOrDefault(l => l is not null) : null;

    /// <summary>Accepts either the log folder itself or the game folder that contains it.</summary>
    public static string? LogsIn(string folder) =>
        new[] { Path.Combine(folder, "Logs"), Path.Combine(folder, "build", "Logs") }.FirstOrDefault(Directory.Exists);

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> LauncherInstalls() =>
        Values(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EscapeFromTarkov", "InstallLocation")
            .Concat(Values($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {SteamAppId}", "InstallLocation"));

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> SteamInstalls()
    {
        foreach (var steam in Values(@"SOFTWARE\Valve\Steam", "InstallPath").Concat(Values(@"SOFTWARE\Valve\Steam", "SteamPath")).Distinct())
        {
            var list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            var libraries = File.Exists(list)
                ? Regex.Matches(File.ReadAllText(list), "\"path\"\\s+\"([^\"]+)\"").Select(m => m.Groups[1].Value.Replace(@"\\", @"\")) : [];
            foreach (var library in libraries.Prepend(steam))
            {
                var manifest = Path.Combine(library, "steamapps", $"appmanifest_{SteamAppId}.acf");
                if (!File.Exists(manifest)) continue;
                var name = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
                if (name.Success) yield return Path.Combine(library, "steamapps", "common", name.Groups[1].Value);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> Values(string key, string name)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var sub = root.OpenSubKey(key);
                if (sub?.GetValue(name) is string { Length: > 0 } value) yield return value;
            }
    }
}
