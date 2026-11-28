using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPerformance {
enum DiskScope { Caches, Downloads, Windows, Games, AppData }
enum DiskAction { File, WindowsDialog, Steam, DisableHibernate, EnableHibernate, InspectFolder, Information, RemoveEmptyFolder }

sealed class DiskItem {
    public DiskAction Action;
    public string Title, Path, Note;
    public long Bytes;
    public bool Partial;
    public FileCandidate File;
    public SteamGame Game;
    public CleanupFiles.FileSnapshot? EmptyDirectory;
    public string SizeText { get { return Bytes < 0 ? "—" : (Partial ? "≥ " : "") + SpaceUsage.SizeText(Bytes); } }
}

sealed class DiskPlan {
    public readonly string Root,VolumeGuid;
    public readonly DiskScope Scope;
    public readonly DateTime Cutoff;
    public readonly uint VolumeId;
    public readonly List<DiskItem> Items = new List<DiskItem>();
    public readonly MaintenanceResult Warnings = new MaintenanceResult(true);
    public string AppFolder;
    public string Advisory = "";
    public bool Limited;

    internal DiskPlan(string root, DiskScope scope, DateTime cutoff) {
        Root = root; Scope = scope; Cutoff = cutoff; VolumeId = DiskReview.Serial(root); VolumeGuid=DiskMaintenance.VolumeName(root);
    }

    internal void CheckVolume() {
        if (DiskMaintenance.ReadyVolume(Root.Substring(0, 2)).Name != Root || DiskReview.Serial(Root) != VolumeId ||
            !String.Equals(DiskMaintenance.VolumeName(Root),VolumeGuid,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Том изменился. Повторите анализ.");
    }

    internal void CheckSelection(DiskItem[] selected) {
        var fromPreview = new HashSet<DiskItem>(Items);
        if (selected.Length == 0 || selected.Any(row => !fromPreview.Remove(row)) ||
            (selected.Length > 1 && selected.Any(row => row.Action != DiskAction.File)))
            throw new IOException("Отметьте файлы либо одно отдельное действие из текущего предпросмотра.");
        CheckVolume();
    }
}

static class DiskReview {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool GetVolumeInformation(string root, IntPtr label, uint labelSize, out uint serial,
        out uint component, out uint flags, IntPtr format, uint formatSize);
    [StructLayout(LayoutKind.Sequential)]
    struct BinInfo { public int Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet=CharSet.Unicode)]
    static extern int SHQueryRecycleBin(string root, ref BinInfo info);

    internal static uint Serial(string root) {
        uint serial, component, flags;
        if (!GetVolumeInformation(root, IntPtr.Zero, 0, out serial, out component, out flags, IntPtr.Zero, 0)) throw new Win32Exception();
        return serial;
    }
    internal static bool OnVolume(string path, string root) {
        return !String.IsNullOrEmpty(path) && String.Equals(Path.GetPathRoot(path), root, StringComparison.OrdinalIgnoreCase);
    }
    static string WindowsDir { get { return Environment.GetFolderPath(Environment.SpecialFolder.Windows); } }

    // A redirected Downloads folder must not grant cleanup authority over an entire drive or another known folder.
    internal static bool SafeDownloads(string path) {
        path = CleanupFiles.CanonicalPath(path);
        if (path.TrimEnd('\\') == Path.GetPathRoot(path).TrimEnd('\\')) return false;
        string prefix = path.TrimEnd('\\') + "\\";
        var blocked = new List<string>(CleanupFiles.PersonalFolders(false));
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData }) {
            string known = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
            if (!String.IsNullOrEmpty(known)) blocked.Add(known.TrimEnd('\\') + "\\");
        }
        return !blocked.Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            prefix.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    static CleanupFolder[] FileRules(DiskPlan plan, CancellationToken token) {
        if (plan.Scope == DiskScope.Downloads) {
            string path = CleanupFiles.DownloadsPath();
            if (!OnVolume(path, plan.Root)) return new CleanupFolder[0];
            if (!SafeDownloads(path)) throw new IOException("Расположение загрузок пересекается с защищённой папкой.");
            return new[] { new CleanupFolder("Загрузки", path, CacheLayout.Downloads) };
        }
        if (plan.Scope == DiskScope.AppData) {
            if (plan.AppFolder == null || !OnVolume(plan.AppFolder, plan.Root) ||
                AppDataReview.Inspect(plan.AppFolder, AppDataReview.Installed(token), token) == null)
                throw new IOException("Папка приложения изменилась или приложение найдено. Повторите анализ.");
            return new[] { new CleanupFolder("Файлы старой папки AppData", plan.AppFolder) };
        }
        if (plan.Scope != DiskScope.Caches) throw new IOException("Раздел не поддерживает удаление файлов.");
        var rules = new List<CleanupFolder>(CleanupFiles.Folders());
        TryRead(plan, "Библиотеки Steam", () => {
            foreach (string library in ReadLibraries(plan,token))
                rules.Add(new CleanupFolder("Кэш шейдеров Steam", Path.Combine(library, @"steamapps\shadercache")));
        });
        return rules.Where(rule => OnVolume(rule.Path, plan.Root)).ToArray();
    }

    static void TryRead(DiskPlan plan, string path, Action action) {
        try { action(); }
        catch (Win32Exception ex) { if (ex.NativeErrorCode != 2 && ex.NativeErrorCode != 3) plan.Warnings.Skip(path, ex); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; plan.Warnings.Skip(path, ex); }
    }

    public static DiskPlan Scan(string drive, DiskScope scope, CancellationToken token, string appFolder = null,string expectedVolume=null) {
        var root = DiskMaintenance.ReadyVolume(drive).Name;
        var plan = new DiskPlan(root, scope, DateTime.UtcNow.AddDays(scope == DiskScope.AppData ? -90 : -7)) { AppFolder = appFolder };
        token.ThrowIfCancellationRequested();
        if(expectedVolume!=null && !String.Equals(plan.VolumeGuid,expectedVolume,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Том был заменён. Обновите список дисков.");
        switch (scope) {
            case DiskScope.Caches: case DiskScope.Downloads: AddFiles(plan, token); break;
            case DiskScope.AppData:
                if (appFolder == null) AddAppFolders(plan, token); else AddFiles(plan, token);
                break;
            case DiskScope.Windows: AddWindows(plan, token); break;
            case DiskScope.Games: AddGames(plan, token); break;
            default: throw new InvalidDataException("Неизвестный раздел.");
        }
        token.ThrowIfCancellationRequested();
        plan.CheckVolume();
        plan.Items.Sort((a,b) => b.Bytes.CompareTo(a.Bytes));
        return plan;
    }

    static void AddFiles(DiskPlan plan, CancellationToken token) {
        CollectFiles(plan,token,FileRules(plan,token));
        if(plan.Scope==DiskScope.Caches) plan.Advisory=CacheCatalog.RunningNote(plan.Items.Select(r=>r.File));
    }

    internal static void CollectFiles(DiskPlan plan,CancellationToken token,CleanupFolder[] rules) {
        var files=plan.Scope==DiskScope.Caches
            ? CleanupFiles.Scan(rules,plan.Cutoff,token,plan.Warnings)
            : CleanupFiles.ScanBounded(rules,plan.Cutoff,token,CleanupFiles.MaxFiles,plan.Warnings);
        plan.Limited |= files.Limited || files.DiscoveryPartial;
        foreach (var file in files.Files) {
            token.ThrowIfCancellationRequested();
            plan.Items.Add(new DiskItem { Action=DiskAction.File, File=file, Path=file.Path, Bytes=file.Info.Bytes,
                Title=plan.Scope == DiskScope.Downloads ? CleanupFiles.DownloadKind(file.Folder.Path,file.Path,file.Info,DateTime.UtcNow) : file.Folder.Title,
                Note="Удаление выбранного файла без корзины" });
        }
    }

    static void AddAppFolders(DiskPlan plan, CancellationToken token) {
        var roots = AppDataReview.Roots().Where(p => OnVolume(p,plan.Root)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 0) return;
        var names = AppDataReview.Installed(token);
        foreach (string root in roots)
            TryRead(plan, root, () => {
                foreach (string dir in CleanupFolder.Subdirs(root, 2048, token, () => plan.Limited = true))
                    TryRead(plan, dir, () => {
                        token.ThrowIfCancellationRequested();
                        if(!AppDataReview.Allowed(dir,names)) return;
                        var snapshot=CleanupFiles.PreviewEmptyDirectory(dir,plan.Cutoff);
                        if(snapshot.HasValue) {
                            plan.Items.Add(new DiskItem { Action=DiskAction.RemoveEmptyFolder,Title="Пустая папка AppData",Path=dir,
                                Bytes=0,EmptyDirectory=snapshot,Note="Удалить только эту пустую папку без корзины." });
                            return;
                        }
                        var folder = AppDataReview.MeasureCandidate(dir,token);
                        if (folder != null) plan.Items.Add(new DiskItem { Action=DiskAction.InspectFolder, Title="Возможный остаток приложения",
                            Path=dir, Bytes=folder.Bytes, Note="Открыть список файлов. Папка может содержать сохранения или настройки." });
                    });
            });
    }

    static string[] ReadLibraries(DiskPlan plan,CancellationToken token) {
        return SteamStorage.Libraries(token,plan.Warnings,()=>plan.Limited=true,plan.Scope==DiskScope.Caches ? (int?)null : 128);
    }

    static void AddGames(DiskPlan plan, CancellationToken token) {
        foreach (string lib in ReadLibraries(plan,token).Where(p => OnVolume(p,plan.Root))) {
            string apps = Path.Combine(lib, "steamapps");
            TryRead(plan, apps, () => CleanupFiles.WithDirectories(apps, () => {
                int count = 0;
                foreach (string manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf")) {
                    token.ThrowIfCancellationRequested();
                    if (++count > 4000) { plan.Limited = true; break; }
                    TryRead(plan, manifest, () => {
                        var game = SteamStorage.ReadGame(manifest);
                        if (game == null) return;
                        string last = game.LastPlayed == 0 ? "Время игры не зарегистрировано" :
                            "Последний запуск " + new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(game.LastPlayed).ToLocalTime().ToShortDateString();
                        plan.Items.Add(new DiskItem { Action=DiskAction.Steam, Title=game.Name, Path=game.Path, Bytes=game.Bytes,
                            Game=game, Note=last + ". Удаление через Steam." });
                    });
                }
            },verifyLeaf:true,allowWrites:true));
        }
    }

    static long SystemFileSize(string path) {
        long size = 0;
        CleanupFiles.WithDirectories(Path.GetDirectoryName(path), () => {
            var file = new FileInfo(path);
            var flags = File.GetAttributes(path);
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("Неподдерживаемый системный файл.");
            size = file.Length;
        });
        return size;
    }

    static long HibernateSize(string root) {
        if (!OnVolume(WindowsDir,root)) throw new IOException("Выберите системный том.");
        try { return SystemFileSize(Path.Combine(root,"hiberfil.sys")); }
        catch (FileNotFoundException) { return 0; }
    }

    static void AddWindows(DiskPlan plan, CancellationToken token) {
        string root = plan.Root;
        var bin = new BinInfo { Size=Marshal.SizeOf(typeof(BinInfo)) };
        int hr = SHQueryRecycleBin(root, ref bin);
        if (hr == 0)
            plan.Items.Add(new DiskItem { Action=bin.Items > 0 ? DiskAction.WindowsDialog : DiskAction.Information,
                Title="Корзина", Path=root, Bytes=bin.Bytes, Note=bin.Items > 0 ?
                    "Элементов: " + bin.Items + ". Проверьте категорию «Корзина» в диалоге Windows." : "Корзина этого тома пуста." });
        else if (hr < 0) plan.Warnings.Skip("Корзина " + root, Marshal.GetExceptionForHR(hr));
        if (OnVolume(WindowsDir, root)) {
            foreach (var pair in new[] {
                new[] { "Предыдущая установка Windows", Path.Combine(root,"Windows.old") },
                new[] { "Загруженные обновления Windows", Path.Combine(WindowsDir,@"SoftwareDistribution\Download") },
                new[] { "Оптимизация доставки", Path.Combine(WindowsDir,@"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") }
            }) TryRead(plan, pair[1], () => {
                token.ThrowIfCancellationRequested();
                var summary = SpaceUsage.Summarize(pair[1], token, 100000);
                plan.Items.Add(new DiskItem { Action=DiskAction.WindowsDialog, Title=pair[0], Path=pair[1], Bytes=summary.Bytes,
                    Partial=summary.Partial, Note="Проверить доступные категории в диалоге Windows." });
            });
            string dump = Path.Combine(WindowsDir,"MEMORY.DMP");
            TryRead(plan, dump, () => plan.Items.Add(new DiskItem { Action=DiskAction.WindowsDialog, Title="Дамп памяти Windows",
                Path=dump, Bytes=SystemFileSize(dump), Note="Системный дамп может потребоваться для диагностики. Очистка через Windows." }));
            TryRead(plan, "Гибернация", () => {
                long bytes = HibernateSize(root);
                plan.Items.Add(new DiskItem { Action=bytes > 0 ? DiskAction.DisableHibernate : DiskAction.EnableHibernate,
                    Title=bytes > 0 ? "Файл гибернации" : "Включить гибернацию", Path=Path.Combine(root,"hiberfil.sys"), Bytes=bytes,
                    Note=bytes > 0 ? "Отключить гибернацию и быстрый запуск. Файл удалит Windows." : "Windows создаст файл гибернации. Потребуется место на диске." });
            });
        }
        plan.Items.Add(new DiskItem { Action=DiskAction.WindowsDialog, Title="Другие категории Windows", Path=root, Bytes=-1,
            Note="Windows рассчитает размеры и запросит выбор категорий в отдельном окне." });
    }

    static long? AvailableSpace(string root) {
        try {return new DriveInfo(root).AvailableFreeSpace;}
        catch(Exception ex) {if(!CleanupFiles.ItemError(ex)) throw; return null;}
    }

    internal static string Execute(DiskPlan plan, DiskItem[] rows) {
        plan.CheckSelection(rows);
        var item = rows[0];
        switch (item.Action) {
            case DiskAction.File:
                return Util.WithChangeLock(() => {
                    var rules = FileRules(plan, CancellationToken.None);
                    long? before=AvailableSpace(plan.Root);
                    var result = CleanupFiles.Remove(rows.Select(r => r.File).ToArray(),plan.Cutoff,rules);
                    long? after=AvailableSpace(plan.Root);
                    return result.FileSummary()+(before.HasValue && after.HasValue ? Environment.NewLine+"Свободно на томе до операции: "+
                        SpaceUsage.SizeText(before.Value)+", после: "+SpaceUsage.SizeText(after.Value)+"." : "");
                });
            case DiskAction.RemoveEmptyFolder:
                return Util.WithChangeLock(()=>{
                    if(plan.Scope!=DiskScope.AppData || !item.EmptyDirectory.HasValue || !OnVolume(item.Path,plan.Root) ||
                        !AppDataReview.Allowed(item.Path,AppDataReview.Installed(CancellationToken.None)))
                        throw new IOException("Папка больше не соответствует условиям поиска.");
                    CleanupFiles.RemoveEmptyDirectory(item.Path,item.EmptyDirectory.Value,plan.Cutoff);
                    return "Удалена пустая папка: "+item.Path;
                });
            case DiskAction.WindowsDialog:
                DiskMaintenance.OpenCleanup(plan.Root.Substring(0,2));
                return "Диалог Windows закрыт. Повторите анализ для обновления результата.";
            case DiskAction.DisableHibernate: case DiskAction.EnableHibernate:
                bool enable = item.Action == DiskAction.EnableHibernate;
                if (HibernateSize(plan.Root) != item.Bytes) throw new IOException("Состояние гибернации изменилось. Повторите анализ.");
                var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"powercfg.exe"), enable ? "/hibernate on" : "/hibernate off") {
                    WorkingDirectory=Environment.SystemDirectory, UseShellExecute=true, Verb="runas", WindowStyle=ProcessWindowStyle.Hidden };
                using (var p = Process.Start(command)) {
                    p.WaitForExit();
                    if (p.ExitCode != 0) throw new IOException("Windows отклонила изменение гибернации. Код " + p.ExitCode);
                }
                return enable ? "Гибернация включена." : "Гибернация отключена. Включить её можно после повторного анализа.";
            case DiskAction.Steam:
                if (Util.Admin) throw new IOException("Для открытия Steam запустите оптимизатор с обычными правами.");
                var game = SteamStorage.ReadGame(item.Game.Manifest);
                if (game == null || game.Id != item.Game.Id || game.Path != item.Path || game.Bytes != item.Bytes ||
                    game.LastPlayed != item.Game.LastPlayed || game.Name != item.Game.Name ||
                    !ReadLibraries(plan,CancellationToken.None).Contains(Path.GetDirectoryName(Path.GetDirectoryName(game.Manifest)), StringComparer.OrdinalIgnoreCase))
                    throw new IOException("Игра или библиотека Steam изменилась. Повторите анализ.");
                using (Process.Start(new ProcessStartInfo("steam://uninstall/" + game.Id) { UseShellExecute=true })) { }
                return "Запрос передан Steam. Проверьте игру и подтвердите удаление в Steam.";
            default: throw new IOException("Сначала откройте список файлов.");
        }
    }
}
}
