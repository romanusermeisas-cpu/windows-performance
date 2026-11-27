using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPerformance {
// Inactive populated folders require a second, file-level preview. Empty directories are reviewed individually.
static class AppDataReview {
    static readonly HashSet<string> Reserved = new HashSet<string>((
        "Microsoft|Windows|Packages|Temp|Programs|Publishers|Comms|ConnectedDevicesPlatform|D3DSCache|CrashDumps|IsolatedStorage|VirtualStore|" +
        "PlaceholderTileLogoFolder|Package Cache|Microsoft Help|Microsoft_Corporation|MicrosoftEdge|History|Application Data|NVIDIA|NVIDIA Corporation|AMD|ATI|Intel|Realtek|" +
        "npm|npm-cache|pip|Yarn|NuGet|pnpm|pnpm-cache|node-gyp|Python|Java|Sun|Oracle|Adobe|Google|Mozilla|BraveSoftware|Opera Software|Vivaldi|Chromium|" +
        "Steam|Discord|discordptb|discordcanary|Spotify|Slack|Code|Battle.net|EpicGamesLauncher|Electronic Arts|Ubisoft Game Launcher|Riot Games|GOG.com|" +
        "Roomy|WindowsPerformanceV2|Framecalm|SquirrelTemp|Downloaded Installations|ElevatedDiagnostics").Split('|'), StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<string> Roots() {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (local.Length > 0) yield return local;
        if (roaming.Length > 0) yield return roaming;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) yield return Path.Combine(profile, @"AppData\LocalLow");
    }

    static string Normalize(string name) { return new string(name.ToLowerInvariant().Where(Char.IsLetterOrDigit).ToArray()); }
    internal static string LocationName(string value) {
        if (String.IsNullOrWhiteSpace(value)) return "";
        string path=value.Trim().Trim('"').TrimEnd('\\','/');
        return path.Substring(Math.Max(path.LastIndexOf('\\'),path.LastIndexOf('/'))+1);
    }
    static void Add(HashSet<string> installed, string value) {
        if (String.IsNullOrWhiteSpace(value)) return;
        string name = Normalize(value);
        if (name.Length >= 3) installed.Add(name);
        foreach (var part in value.Split(' ','.','_','-','(',')',',')) {
            string word = Normalize(part);
            if (word.Length >= 4) installed.Add(word);
        }
    }

    internal static HashSet<string> Installed(CancellationToken token) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 }) {
            using (var h = RegistryKey.OpenBaseKey(hive, view))
            using (var key = h.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")) {
                if (key == null) continue;
                foreach (string name in key.GetSubKeyNames()) {
                    token.ThrowIfCancellationRequested();
                    using (var sub = key.OpenSubKey(name)) {
                        if (sub == null) continue;
                        Add(names, name);
                        Add(names, sub.GetValue("DisplayName") as string);
                        Add(names, sub.GetValue("Publisher") as string);
                        Add(names, LocationName(sub.GetValue("InstallLocation") as string));
                    }
                }
            }
        }
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(local,"Programs"), Path.Combine(local,"Packages") }) {
            try {
                foreach (string child in CleanupFolder.Subdirs(dir, 12000, token, () => { throw new IOException("Неполный список установленных приложений."); }))
                    Add(names, Path.GetFileName(child).Split('_')[0]);
            } catch (System.ComponentModel.Win32Exception ex) { if (ex.NativeErrorCode != 2 && ex.NativeErrorCode != 3) throw; }
        }
        return names;
    }

    internal static bool UnknownName(string name, HashSet<string> installed) {
        string norm = Normalize(name);
        return norm.Length >= 4 && !name.StartsWith(".") && !name.StartsWith("{") && !Reserved.Contains(name) &&
            !installed.Any(s => (s.Length >= 4 && norm.Contains(s)) || s.Contains(norm));
    }

    internal static bool Allowed(string dir,HashSet<string> installed) {
        string parent=Path.GetDirectoryName(CleanupFiles.CanonicalPath(dir));
        return Roots().Contains(parent,StringComparer.OrdinalIgnoreCase) && UnknownName(Path.GetFileName(dir),installed) &&
            !CleanupFiles.Protected(dir,CleanupFiles.PersonalFolders());
    }

    internal static FolderUsage Inspect(string dir, HashSet<string> installed, CancellationToken token) {
        if(!Allowed(dir,installed)) return null;
        return MeasureCandidate(dir,token);
    }

    internal static FolderUsage MeasureCandidate(string dir, CancellationToken token) {
        DateTime cutoff = DateTime.UtcNow.AddDays(-90);
        var attrs = File.GetAttributes(dir);
        if ((attrs & (FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
            Directory.GetLastWriteTimeUtc(dir) > cutoff) return null;
        var summary = SpaceUsage.Summarize(dir, token, 100000, cutoff);
        if (summary == null) return null;
        if (summary.Partial || !summary.Measured) throw new IOException("Возраст и размер папки проверены лишь частично.");
        return summary.Bytes >= 50L * 1024 * 1024 ? summary : null;
    }
}
}
