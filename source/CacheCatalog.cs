using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace WindowsPerformance {
enum CacheLayout { Folder, Chromium, Firefox, WebView, Electron, Epic, Launcher, Downloads }

sealed class CleanupFolder {
    public readonly string Title, Path, ProcessName;
    public readonly CacheLayout Layout;
    public CleanupFolder(string title, string path, CacheLayout layout = CacheLayout.Folder, string processName = null) {
        Title = title; Path = path; Layout = layout; ProcessName=processName;
    }
    public override string ToString() { return Title; }

    static readonly string[] WebCaches = { @"Cache\Cache_Data", "Code Cache", "GPUCache" };
    static readonly string[] BrowserShaders = { "ShaderCache", "GrShaderCache", "GraphiteDawnCache" };

    bool Profile(string name) {
        switch (Layout) {
            case CacheLayout.Chromium:
                return name == "Default" || name == "Guest Profile" || Regex.IsMatch(name, @"\AProfile [1-9][0-9]*\z");
            case CacheLayout.WebView: return name == "Default" || Regex.IsMatch(name, @"\AWV2Profile[0-9]*\z");
            case CacheLayout.Epic: return Regex.IsMatch(name, @"\Awebcache(?:_[0-9]+)?\z");
            case CacheLayout.Firefox: return name.Length != 0;
            default: return false;
        }
    }

    internal bool AllowsRoot(string root) {
        if (Layout == CacheLayout.Folder || Layout == CacheLayout.Downloads) return Path == root;
        if (!root.StartsWith(Path + "\\", StringComparison.Ordinal)) return false;
        string relative = root.Substring(Path.Length + 1);
        if (Layout == CacheLayout.Electron) return WebCaches.Contains(relative);
        if (Layout == CacheLayout.Chromium && BrowserShaders.Contains(relative)) return true;
        var parts = relative.Split('\\');
        if (Layout == CacheLayout.Launcher) {
            if (parts.Length > 8) return false;
            return WebCaches.Any(s => relative == s || relative.EndsWith("\\" + s, StringComparison.Ordinal));
        }
        if (parts.Length < 2 || !Profile(parts[0])) return false;
        string tail = relative.Substring(parts[0].Length + 1);
        if (Layout == CacheLayout.Firefox) return tail == @"cache2\entries";
        return WebCaches.Contains(tail);
    }

    // Read only direct children while all ancestors are pinned. Never descend through a link.
    internal static string[] Subdirs(string dir, int? limit, CancellationToken token, Action truncated) {
        CleanupFiles.CanonicalPath(dir);
        if (new DriveInfo(System.IO.Path.GetPathRoot(dir)).DriveType != DriveType.Fixed)
            throw new IOException("Поиск доступен только на локальном диске.");
        var items = new List<string>();
        CleanupFiles.WithDirectories(dir, () => {
            int visited = 0;
            foreach (var path in Directory.EnumerateDirectories(dir)) {
                token.ThrowIfCancellationRequested();
                if (limit.HasValue && ++visited > limit.Value) { truncated(); break; }
                var full = CleanupFiles.CanonicalPath(path);
                if ((File.GetAttributes(full) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0)
                    items.Add(full);
            }
        },verifyLeaf:true,allowWrites:true);
        return items.ToArray();
    }

    public IEnumerable<string> Roots(CancellationToken token, Action truncated,bool bounded) {
        if (Layout == CacheLayout.Folder || Layout == CacheLayout.Downloads) { yield return Path; yield break; }
        if (Layout == CacheLayout.Chromium)
            foreach (string name in BrowserShaders) yield return System.IO.Path.Combine(Path, name);
        if (Layout == CacheLayout.Electron) {
            foreach (string name in WebCaches) yield return System.IO.Path.Combine(Path, name);
            yield break;
        }
        if (Layout == CacheLayout.Launcher) {
            var pending = new Queue<string>();
            pending.Enqueue(Path);
            int visited = 0;
            while (pending.Count > 0) {
                token.ThrowIfCancellationRequested();
                if (bounded) visited++;
                string parent = pending.Dequeue();
                string[] children;
                try { children = Subdirs(parent,bounded ? (int?)256 : null,token,truncated); }
                catch (Exception ex) { if (parent == Path || !CleanupFiles.ItemError(ex)) throw; truncated(); continue; }
                bool cacheLayout = children.Any(p => System.IO.Path.GetFileName(p) == "Cache") ||
                    (children.Contains(System.IO.Path.Combine(parent,"Code Cache")) && children.Contains(System.IO.Path.Combine(parent,"GPUCache")));
                foreach (var child in children) {
                    string name = System.IO.Path.GetFileName(child);
                    if (name == "Cache") { yield return System.IO.Path.Combine(child, "Cache_Data"); continue; }
                    if (name == "Code Cache" || name == "GPUCache") { if (cacheLayout) yield return child; continue; }
                    if (child.Substring(Path.Length + 1).Count(c => c == '\\') < 5 && (!bounded || visited + pending.Count < 1024))
                        pending.Enqueue(child);
                    else truncated();
                }
            }
            yield break;
        }
        foreach (string profile in Subdirs(Path,bounded ? (int?)512 : null,token,truncated)) {
            if (!Profile(System.IO.Path.GetFileName(profile))) continue;
            if (Layout == CacheLayout.Firefox) yield return System.IO.Path.Combine(profile, @"cache2\entries");
            else foreach (string name in WebCaches) yield return System.IO.Path.Combine(profile, name);
        }
    }
}

static class CacheCatalog {
    static void Add(List<CleanupFolder> rules, string basis, string title, string relative, CacheLayout layout = CacheLayout.Folder, string processName = null) {
        if (!String.IsNullOrEmpty(basis)) rules.Add(new CleanupFolder(title, Path.Combine(basis, relative), layout, processName));
    }

    internal static string RunningNote(IEnumerable<FileCandidate> files) {
        var names=files.Select(f=>f.Folder.ProcessName).Where(n=>n!=null).Distinct(StringComparer.OrdinalIgnoreCase);
        var running=new List<string>();
        foreach(string name in names) {
            try {
                var processes=System.Diagnostics.Process.GetProcessesByName(name);
                try { if(processes.Length>0) running.Add(name); }
                finally { foreach(var process in processes) process.Dispose(); }
            } catch(System.ComponentModel.Win32Exception) { }
              catch(InvalidOperationException) { }
        }
        return running.Count==0 ? "" : "Открыты приложения с найденным кэшем: "+String.Join(", ",running.OrderBy(n=>n))+
            ". Перед очисткой сохраните работу и закройте их. Занятые файлы будут пропущены.";
    }

    internal static CleanupFolder[] WeeklyFolders(string root) {
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] userFolders={Path.Combine(local,"Temp"),Path.Combine(local,"CrashDumps"),
            Path.Combine(local,@"Microsoft\Windows\WER\ReportArchive"),Path.Combine(local,@"Microsoft\Windows\WER\ReportQueue")};
        return Folders().Where(f=>DiskReview.OnVolume(f.Path,root) &&
            (f.ProcessName!=null || f.Layout==CacheLayout.Launcher || userFolders.Contains(f.Path,StringComparer.OrdinalIgnoreCase))).ToArray();
    }

    internal static CleanupFolder[] Folders() {
        var rules = new List<CleanupFolder>();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Add(rules, local, "Временные файлы пользователя", "Temp");
        Add(rules, windows, "Временные файлы Windows", "Temp");
        Add(rules, local, "Дампы приложений", "CrashDumps");
        Add(rules, windows, "Малые дампы Windows", "Minidump");
        foreach (string wer in new[] { "ReportArchive", "ReportQueue" }) {
            Add(rules, local, "Отчёты об ошибках пользователя · " + wer, @"Microsoft\Windows\WER\" + wer);
            Add(rules, common, "Отчёты об ошибках Windows · " + wer, @"Microsoft\Windows\WER\" + wer);
        }
        foreach (var browser in new[] { new[]{@"Google\Chrome","chrome"}, new[]{@"Microsoft\Edge","msedge"},
                new[]{@"BraveSoftware\Brave-Browser","brave"}, new[]{"Vivaldi","vivaldi"}, new[]{"Chromium","chrome"} })
            Add(rules, local, "Кэш браузера " + Path.GetFileName(browser[0]), browser[0] + @"\User Data", CacheLayout.Chromium,browser[1]);
        Add(rules, local, "Кэш Firefox", @"Mozilla\Firefox\Profiles", CacheLayout.Firefox,"firefox");
        foreach (string opera in new[] { "Opera Stable", "Opera GX Stable" })
            Add(rules, local, "Кэш " + opera, @"Opera Software\" + opera, CacheLayout.Electron,"opera");
        foreach (string app in new[] { "Code", "discord", "discordptb", "discordcanary", "Slack", @"Microsoft\Teams" })
            Add(rules, roaming, "Веб-кэш " + Path.GetFileName(app), app, CacheLayout.Electron,Path.GetFileName(app));
        Add(rules, local, "Веб-кэш Teams (WebView2)", @"Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView", CacheLayout.WebView,"ms-teams");
        Add(rules, roaming, "VS Code · кэш компиляции", @"Code\CachedData",processName:"Code");
        Add(rules, roaming, "VS Code · кэш пакетов расширений", @"Code\CachedExtensionVSIXs",processName:"Code");
        Add(rules, local, "Веб-кэш Spotify", @"Spotify\Browser", CacheLayout.Electron,"Spotify");
        Add(rules, local, "Потоковый кэш Spotify", @"Spotify\Data",processName:"Spotify");
        Add(rules, local, "Потоковый кэш Spotify (Store)", @"Packages\SpotifyAB.SpotifyMusic_zpdnekdrzrea0\LocalCache\Spotify\Data",processName:"Spotify");
        Add(rules, local, "Веб-кэш Epic Games Launcher", @"EpicGamesLauncher\Saved", CacheLayout.Epic,"EpicGamesLauncher");
        foreach (var app in new[] {new[]{@"Steam\htmlcache","steam"},new[]{"Battle.net","Battle.net"},new[]{@"Electronic Arts\EA Desktop","EADesktop"},
                new[]{@"Ubisoft Game Launcher","upc"},new[]{@"Riot Games\Riot Client","RiotClientServices"},new[]{@"GOG.com\Galaxy","GalaxyClient"}})
            Add(rules, local, "Веб-кэш " + app[0], app[0], CacheLayout.Launcher,app[1]);
        foreach (string cache in new[] { @"npm-cache\_cacache", @"pip\Cache\http", @"pip\Cache\http-v2", @"pip\Cache\wheels", @"Yarn\Cache", @"NuGet\v3-cache" })
            Add(rules, local, "Кэш пакетов · " + cache, cache);
        foreach (string cache in new[] { "D3DSCache", @"NVIDIA\DXCache", @"NVIDIA\GLCache", @"NVIDIA Corporation\NV_Cache",
                 @"AMD\DxCache", @"AMD\DxcCache", @"AMD\GLCache", @"AMD\VkCache", @"Intel\ShaderCache" })
            Add(rules, local, "Кэш шейдеров · " + cache, cache);
        Add(rules, common, "Общий кэш шейдеров NVIDIA", @"NVIDIA Corporation\NV_Cache");
        return rules.ToArray();
    }
}
}
