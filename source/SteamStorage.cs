using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPerformance {
sealed class SteamGame {
    public string Id, Name, Path, Manifest;
    public long Bytes, LastPlayed;
}

static class SteamStorage {
    static string LocalPath(string value) {
        if (String.IsNullOrWhiteSpace(value)) return null;
        string path = CleanupFiles.CanonicalPath(value.Replace('/', '\\').TrimEnd('\\'));
        if (new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed) return null;
        return path;
    }

    public static string[] Libraries(CancellationToken token, MaintenanceResult warnings, Action limited,int? limit) {
        string root = null;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) {
            if (key != null) root = key.GetValue("SteamPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        if (String.IsNullOrEmpty(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        root = LocalPath(root);
        if (root == null) return new string[0];
        string config = Path.Combine(root, @"steamapps\libraryfolders.vdf");
        try {
            return ParseLibraries(root,CleanupFiles.ReadMetadata(config),token,warnings,limited,limit);
        } catch (System.ComponentModel.Win32Exception ex) {
            if (ex.NativeErrorCode!=2 && ex.NativeErrorCode!=3) warnings.Skip(config,ex);
        } catch (Exception ex) { if(!CleanupFiles.ItemError(ex)) throw; warnings.Skip(config,ex); }
        return new[]{root};
    }

    internal static string[] ParseLibraries(string root,string content,CancellationToken token,MaintenanceResult warnings,Action limited,int? limit) {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        foreach (Match m in Regex.Matches(content, "\"path\"\\s+\"([^\"\\r\\n]+)\"")) {
            token.ThrowIfCancellationRequested();
            string path = m.Groups[1].Value.Replace(@"\\", @"\");
            try {
                string library = LocalPath(path);
                if (library==null || libraries.Contains(library)) continue;
                if (limit.HasValue && libraries.Count>=limit.Value) { limited(); break; }
                libraries.Add(library);
            } catch (Exception ex) {
                if (!CleanupFiles.ItemError(ex)) throw;
                warnings.Skip(path,ex);
            }
        }
        return libraries.ToArray();
    }

    static string Value(string text, string key) {
        var match = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"\\r\\n]*)\"", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static SteamGame Parse(string manifest, string text, DateTime now) {
        string id = Value(text, "appid"), folder = Value(text, "installdir"), name = Value(text, "name");
        uint number;
        long bytes, played;
        if (!UInt32.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number == 0 ||
            number.ToString(CultureInfo.InvariantCulture) != id || id == "228980" || Path.GetFileName(manifest) != "appmanifest_" + id + ".acf" ||
            String.IsNullOrWhiteSpace(name) || name.Any(Char.IsControl) || String.IsNullOrWhiteSpace(folder) ||
            folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || folder.EndsWith(".") || folder.EndsWith(" ") ||
            !Int64.TryParse(Value(text,"SizeOnDisk"), NumberStyles.None, CultureInfo.InvariantCulture, out bytes) || bytes < 1L << 30 ||
            !Int64.TryParse(Value(text,"LastPlayed"), NumberStyles.None, CultureInfo.InvariantCulture, out played) ||
            played > (now.AddDays(-60) - new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalSeconds) return null;
        return new SteamGame { Id=id, Name=name, Bytes=bytes, LastPlayed=played, Manifest=manifest,
            Path=CleanupFiles.CanonicalPath(Path.Combine(Path.GetDirectoryName(manifest),"common",folder)) };
    }

    public static SteamGame ReadGame(string manifest) {
        var game = Parse(manifest, CleanupFiles.ReadMetadata(manifest), DateTime.UtcNow);
        if (game != null) CleanupFiles.WithDirectories(game.Path, delegate { },verifyLeaf:true,allowWrites:true);
        return game;
    }
}
}
