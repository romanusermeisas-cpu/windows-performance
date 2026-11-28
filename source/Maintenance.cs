using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace WindowsPerformance {
sealed class MaintenanceResult {
    public int Completed, Skipped;
    public long RemovedBytes;
    public readonly List<string> Issues = new List<string>();

    readonly HashSet<string> skippedPaths;
    public MaintenanceResult(bool distinctPaths=false) {
        if(distinctPaths) skippedPaths=new HashSet<string>(StringComparer.Ordinal);
    }
    public void Skip(string item, Exception error) {
        if(skippedPaths!=null && !skippedPaths.Add(item)) return;
        Skipped++;
        if (Issues.Count < 20) Issues.Add(item + " — " + error.Message);
    }

    public string Summary(string verb) {
        return verb + ": " + Completed + ". Пропущено: " + Skipped + "." +
            (Issues.Count == 0 ? "" : Environment.NewLine + String.Join(Environment.NewLine, Issues));
    }

    public string FileSummary() {
        return "Логический размер удалённых файлов: " + SpaceUsage.SizeText(RemovedBytes) + ". " + Summary("Удалено файлов");
    }
}

sealed class FileCandidate {
    public CleanupFolder Folder;
    public string Path;
    public CleanupFiles.FileSnapshot Snapshot;
    public CleanupFiles.FileInfoNative Info { get { return Snapshot.Metadata; } }
}

sealed class FileScan {
    public readonly List<FileCandidate> Files = new List<FileCandidate>();
    public readonly MaintenanceResult Result;
    public FileScan(MaintenanceResult warnings=null) { Result=warnings ?? new MaintenanceResult(); }
    public bool Limited, DiscoveryPartial;
    public long Visited;
}

static class CleanupFiles {
    public const int MaxFiles = 5000;
    internal const int MaxEntries = 100000;
    const int MaxDepth = 48;
    const uint ListDirectory = 1, ReadAttributes = 0x80, Delete = 0x10000, ShareRead = 1, ShareAll = 7;
    const uint OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    const FileAttributes Excluded = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.System | FileAttributes.ReadOnly;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInfoNative {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        public long Bytes { get { return ((long)SizeHigh << 32) | SizeLow; } }
        public DateTime WrittenUtc { get { return DateTime.FromFileTimeUtc(((long)WrittenHigh << 32) | WrittenLow); } }

    }

    // FILE_ID_INFO contains a 64-bit volume serial and all 128 opaque file ID bits, including on ReFS.
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdentity {
        internal ulong Volume, Low, High;
    }
    internal struct FileSnapshot {
        internal FileInfoNative Metadata;
        internal FileIdentity Identity;
        internal bool Matches(FileSnapshot other) {
            return (Identity.Low!=0 || Identity.High!=0) && Identity.Volume==other.Identity.Volume &&
                Identity.Low==other.Identity.Low && Identity.High==other.Identity.High &&
                Metadata.Bytes==other.Metadata.Bytes && Metadata.CreatedLow==other.Metadata.CreatedLow &&
                Metadata.CreatedHigh==other.Metadata.CreatedHigh && Metadata.WrittenLow==other.Metadata.WrittenLow &&
                Metadata.WrittenHigh==other.Metadata.WrittenHigh;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);

    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int infoClass,out FileIdentity identity,uint size);

    static FileSnapshot Snapshot(SafeFileHandle handle,FileInfoNative info) {
        const int fileIdInfo=18;
        FileIdentity identity;
        if(!GetFileInformationByHandleEx(handle,fileIdInfo,out identity,24))
            throw new IOException("Не удалось проверить идентификатор файла. Объект пропущен.",new Win32Exception());
        if(identity.Low==0 && identity.High==0) throw new IOException("Файловая система не вернула идентификатор объекта.");
        return new FileSnapshot {Metadata=info,Identity=identity};
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte value, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    internal static string[] PersonalFolders(bool includeDownloads = true) {
        var roots = new List<string>();
        foreach (var folder in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.Favorites, Environment.SpecialFolder.Startup }) {
            roots.Add(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));
        }
        if (includeDownloads) roots.Add(DownloadsPath());
        string bundle=Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        if (!String.IsNullOrWhiteSpace(bundle)) roots.Add(Path.GetFullPath(bundle));
        return roots.Where(p => !String.IsNullOrEmpty(p)).Select(p => p.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToArray();
    }

    internal static string DownloadsPath() {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        IntPtr path;
        int error = SHGetKnownFolderPath(ref downloads, 0x4000, IntPtr.Zero, out path);
        try {
            if (error != 0 || path == IntPtr.Zero) throw new IOException("Не удалось определить папку загрузок.");
            return Marshal.PtrToStringUni(path);
        } finally { Marshal.FreeCoTaskMem(path); }
    }

    internal static bool Protected(string path, string[] roots) {
        string prefix = path.TrimEnd('\\') + "\\";
        return prefix.IndexOf(@"\.net\", StringComparison.OrdinalIgnoreCase) >= 0 ||
            roots.Any(root => prefix.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    public static CleanupFolder[] Folders() { return CacheCatalog.Folders(); }

    internal static string DownloadKind(string root, string path, FileInfoNative info, DateTime now) {
        DateTime created = DateTime.FromFileTimeUtc(((long)info.CreatedHigh << 32) | info.CreatedLow);
        DateTime touched = created > info.WrittenUtc ? created : info.WrittenUtc;
        string ext = Path.GetExtension(path);
        if (InstallerExtensions.Contains(ext))
            return Path.GetDirectoryName(path) == root && touched <= now.AddDays(-7) ? "Старый установщик" : null;
        DateTime access = DateTime.FromFileTimeUtc(((long)info.AccessedHigh << 32) | info.AccessedLow);
        return info.Bytes >= 250L * 1024 * 1024 && touched <= now.AddDays(-30) && access <= now.AddDays(-30)
            ? "Крупная загрузка" : null;
    }

    static readonly HashSet<string> InstallerExtensions = new HashSet<string>(
        new[] { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle" }, StringComparer.OrdinalIgnoreCase);

    internal static string CanonicalPath(string path) {
        if (String.IsNullOrEmpty(path) || !Regex.IsMatch(path, @"\A[A-Za-z]:\\") || path.IndexOf(':', 2) >= 0 ||
            path.Substring(3).Split('\\').Any(part => part.EndsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(" ", StringComparison.Ordinal)) || path != Path.GetFullPath(path))
            throw new IOException("Неподдерживаемый путь.");
        return path;
    }

    static SafeFileHandle Open(string path, uint access, uint share, uint flags) {
        SafeFileHandle handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) {
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(code);
        }
        return handle;
    }

    static FileInfoNative Info(SafeFileHandle handle) {
        FileInfoNative info;
        if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception();
        return info;
    }

    static void VerifyOpenedPath(SafeFileHandle handle, string path,string volumeGuid=null) {
        string expected=volumeGuid==null ? @"\\?\"+path : volumeGuid+path.Substring(Path.GetPathRoot(path).Length);
        var actual = new StringBuilder(expected.Length + 2);
        const uint volumeNameGuid=1;
        uint length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, volumeGuid==null ? 0 : volumeNameGuid);
        if (length == 0) throw new Win32Exception();
        if (length >= actual.Capacity || !String.Equals(actual.ToString(), expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows перенаправила путь. Объект исключён из очистки.");
    }

    internal static string ReadMetadata(string path) {
        CanonicalPath(path);
        string content = null;
        WithDirectories(Path.GetDirectoryName(path), () => {
            using (var handle = Open(path, 0x80000000, (uint)(FileShare.Read | FileShare.Delete), 0)) {
                var info = Info(handle);
                if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != 0 ||
                    info.Bytes > 1024 * 1024) throw new IOException("Неподдерживаемый файл метаданных Steam.");
                VerifyOpenedPath(handle,path);
                using (var stream = new FileStream(handle, FileAccess.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true)) content = reader.ReadToEnd();
            }
        },verifyLeaf:true,allowWrites:true);
        return content;
    }

    static SafeFileHandle OpenDirectory(string path, bool allowWrites = false) {
        const uint shareWrite = 2;
        SafeFileHandle handle = Open(path, ListDirectory | ReadAttributes, allowWrites ? ShareRead | shareWrite : ShareRead, BackupSemantics);
        try {
            var flags = Info(handle).Attributes;
            if ((flags & FileAttributes.Directory) == 0 || (flags & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("Ссылка или перенаправление пропущены.");
            return handle;
        } catch { handle.Dispose(); throw; }
    }

    // The caller holds the parent chain. Pin this directory while allowing writes to its contents.
    internal static void WithWritableDirectory(string path, Action action) {
        using (var handle = OpenDirectory(path, allowWrites: true)) {
            VerifyOpenedPath(handle, path);
            action();
        }
    }

    // Hold each ancestor without FILE_SHARE_DELETE until the leaf handle is closed.
    internal static void WithDirectories(string path, Action action, bool verifyLeaf = false, bool allowWrites = false,string volumeGuid=null) {
        var ancestors = new Stack<string>();
        var handles = new Stack<SafeFileHandle>();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) ancestors.Push(dir.FullName);
        try {
            while (ancestors.Count > 0) handles.Push(OpenDirectory(ancestors.Pop(), allowWrites));
            if (verifyLeaf || volumeGuid!=null) VerifyOpenedPath(handles.Peek(), path,volumeGuid);
            action();
        } finally {
            while (handles.Count > 0) handles.Pop().Dispose();
        }
    }

    // File.Copy preserves shortcut metadata and alternate streams. Publish only the verified copy.
    internal static void CopyShortcut(string source, string destination, string expectedHash, bool removeSource) {
        CanonicalPath(source);
        CanonicalPath(destination);
        string parent = Path.GetDirectoryName(destination);
        WithDirectories(Path.GetDirectoryName(source), () => WithDirectories(parent, () => {
            FileSnapshot original;
            string temporary = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".tmp");
            try {
                using (var handle = Open(source, ReadAttributes, ShareRead, 0)) {
                    var info=Info(handle);
                    original = removeSource ? Snapshot(handle,info) : new FileSnapshot {Metadata=info};
                    VerifyOpenedPath(handle, source);
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                            info.Links != 1 || Util.Hash(source) != expectedHash)
                        throw new IOException("Ярлык изменился или перенаправлен.");
                    File.Copy(source, temporary, false);
                }
                if (Util.Hash(temporary) != expectedHash) throw new IOException("Не удалось проверить копию ярлыка.");
                File.Move(temporary, destination);
            } finally { Util.DeleteTemporary(temporary); }
            if (removeSource) {
                const uint genericRead = 0x80000000;
                using (var handle = Open(source, genericRead | Delete | ReadAttributes, 0, 0))
                using (var contents = new FileStream(handle, FileAccess.Read)) {
                    VerifyOpenedPath(handle, source);
                    FileInfoNative current = Info(handle);
                    if (current.Links != 1 || !original.Matches(Snapshot(handle,current)) || current.Attributes != original.Metadata.Attributes || Util.Hash(contents) != expectedHash)
                        throw new IOException("Ярлык изменился после резервного копирования.");
                    DeleteByHandle(handle);
                }
            }
        }, true, true), true, true);
    }

    static void DeleteByHandle(SafeFileHandle handle) {
        byte remove = 1;
        const int fileDispositionInfo = 4;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref remove, 1)) throw new Win32Exception();
    }

    internal static void CheckFileForExplorer(string path,FileSnapshot expected) {
        using(var handle=Open(CanonicalPath(path),ReadAttributes,ShareRead,0)) {
            var current=Info(handle);
            if(!expected.Matches(Snapshot(handle,current)) || current.Links!=1 || (current.Attributes & (Excluded|FileAttributes.Directory))!=0)
                throw new IOException("Файл изменился. Повторите поиск.");
            VerifyOpenedPath(handle,path);
        }
    }

    static bool OldDirectory(FileInfoNative info,DateTime cutoff) {
        return (info.Attributes & FileAttributes.Directory)!=0 && (info.Attributes & (Excluded|FileAttributes.Hidden))==0 && info.WrittenUtc<=cutoff;
    }

    internal static FileSnapshot? PreviewEmptyDirectory(string path,DateTime cutoff) {
        CanonicalPath(path);
        if(Protected(path,PersonalFolders())) return null;
        FileSnapshot? snapshot=null;
        WithDirectories(Path.GetDirectoryName(path),()=>{
            using(var directory=OpenDirectory(path)) {
                var info=Info(directory);
                if(!OldDirectory(info,cutoff)) return;
                VerifyOpenedPath(directory,path);
                if(!Directory.EnumerateFileSystemEntries(path).Any()) snapshot=Snapshot(directory,info);
            }
        });
        return snapshot;
    }

    internal static void RemoveEmptyDirectory(string path,FileSnapshot snapshot,DateTime cutoff) {
        CanonicalPath(path);
        if(Protected(path,PersonalFolders()) || new DriveInfo(Path.GetPathRoot(path)).DriveType!=DriveType.Fixed)
            throw new IOException("Папка защищена от очистки.");
        WithDirectories(Path.GetDirectoryName(path),()=>{
            using(var directory=Open(path,Delete|ReadAttributes,0,BackupSemantics)) {
                var current=Info(directory);
                if(!OldDirectory(current,cutoff) || !snapshot.Matches(Snapshot(directory,current)) || current.Attributes!=snapshot.Metadata.Attributes)
                    throw new IOException("Папка изменилась после предпросмотра. Повторите поиск.");
                VerifyOpenedPath(directory,path);
                // Windows rejects directory disposition if any child still exists.
                DeleteByHandle(directory);
            }
        });
    }

    static bool Eligible(FileInfoNative info, DateTime cutoff) {
        return (info.Attributes & (Excluded | FileAttributes.Directory)) == 0 && info.Links == 1 && info.WrittenUtc <= cutoff;
    }

    internal static bool ItemError(Exception ex) {
        return ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception ||
            ex is ArgumentException || ex is System.Security.SecurityException || ex is NotSupportedException;
    }

    public static FileScan Scan(CleanupFolder[] folders, DateTime cutoff, CancellationToken cancel = default(CancellationToken), MaintenanceResult warnings=null) {
        return ScanFolders(folders,cutoff,cancel,null,null,warnings);
    }

    internal static FileScan ScanBounded(CleanupFolder[] folders, DateTime cutoff, CancellationToken cancel, int fileLimit, MaintenanceResult warnings=null,int visitLimit=MaxEntries) {
        return ScanFolders(folders,cutoff,cancel,fileLimit,visitLimit,warnings);
    }

    static FileScan ScanFolders(CleanupFolder[] folders,DateTime cutoff,CancellationToken cancel,int? fileLimit,int? visitLimit,
        MaintenanceResult warnings) {
        var scan = new FileScan(warnings);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string[] personal = PersonalFolders();
        foreach (CleanupFolder folder in folders) {
            cancel.ThrowIfCancellationRequested();
            try {
                string root = CanonicalPath(folder.Path);
                bool downloads = folder.Layout == CacheLayout.Downloads;
                string[] guard = downloads ? PersonalFolders(false) : personal;
                if (Protected(root, guard)) throw new IOException("Личная папка защищена от очистки.");
                if (new DriveInfo(Path.GetPathRoot(root)).DriveType != DriveType.Fixed)
                    throw new IOException("Очистка доступна только на локальном диске.");
                foreach (string cache in folder.Roots(cancel, () => scan.DiscoveryPartial = true, bounded:fileLimit.HasValue)) {
                    if (!folder.AllowsRoot(cache) || !seen.Add(cache)) continue;
                    try {
                        if (Protected(cache, guard)) throw new IOException("Личная папка защищена от очистки.");
                        var concrete = new CleanupFolder(folder.Title, cache, downloads ? CacheLayout.Downloads : CacheLayout.Folder, folder.ProcessName);
                        WithDirectories(cache, () => Walk(concrete,cache,cutoff,scan,0,cancel,guard,fileLimit,visitLimit),verifyLeaf:true,allowWrites:true);
                    } catch (Win32Exception ex) {
                        if (ex.NativeErrorCode != 2 && ex.NativeErrorCode != 3) scan.Result.Skip(cache, ex);
                    } catch (Exception ex) { if (!ItemError(ex)) throw; scan.Result.Skip(cache, ex); }
                    if (scan.Limited) break;
                }
            } catch (Win32Exception ex) {
                if (ex.NativeErrorCode != 2 && ex.NativeErrorCode != 3) scan.Result.Skip(folder.Path, ex);
            } catch (Exception ex) { if (!ItemError(ex)) throw; scan.Result.Skip(folder.Path, ex); }
            if (scan.Limited) break;
        }
        if(seen.Count>1) {
            var paths=new HashSet<string>(StringComparer.Ordinal);
            scan.Files.RemoveAll(file=>!paths.Add(file.Path));
        }
        cancel.ThrowIfCancellationRequested();
        return scan;
    }

    static void Walk(CleanupFolder folder,string dir,DateTime cutoff,FileScan scan,int depth,CancellationToken cancel,string[] personal,
        int? fileLimit,int? visitLimit) {
        try {
            foreach (string item in Directory.EnumerateFileSystemEntries(dir)) {
                cancel.ThrowIfCancellationRequested();
                if (visitLimit.HasValue && scan.Visited>=visitLimit.Value) { scan.Limited = true; return; }
                scan.Visited++;
                if (fileLimit.HasValue && scan.Files.Count>=fileLimit.Value) { scan.Limited = true; return; }
                try {
                    string path = CanonicalPath(item);
                    var flags = File.GetAttributes(path);
                    if ((flags & FileAttributes.ReparsePoint) != 0) {
                        scan.Result.Skip(path, new IOException("Ссылка или перенаправление пропущены."));
                        continue;
                    }
                    if ((flags & FileAttributes.Directory) != 0) {
                        if (Protected(path, personal)) { scan.Result.Skip(path, new IOException("Личная папка защищена от очистки.")); continue; }
                        if (depth >= MaxDepth) { scan.Result.Skip(path, new IOException("Достигнут предел глубины.")); continue; }
                        WithWritableDirectory(path, () => Walk(folder,path,cutoff,scan,depth+1,cancel,personal,fileLimit,visitLimit));
                        if (scan.Limited) return;
                        continue;
                    }
                    if ((flags & Excluded) != 0 || File.GetLastWriteTimeUtc(path) > cutoff) continue;
                    using (var handle = Open(path, ReadAttributes, ShareAll, 0)) {
                        FileInfoNative info = Info(handle);
                        if (Eligible(info, cutoff) && (folder.Layout != CacheLayout.Downloads ||
                            DownloadKind(folder.Path, path, info, DateTime.UtcNow) != null)) {
                            VerifyOpenedPath(handle, path);
                            scan.Files.Add(new FileCandidate { Folder = folder, Path = path, Snapshot = Snapshot(handle,info) });
                        }
                    }
                } catch (Exception ex) { if (!ItemError(ex)) throw; scan.Result.Skip(item, ex); }
            }
        } catch (Exception ex) { if (!ItemError(ex)) throw; scan.Result.Skip(dir, ex); }
    }

    public static MaintenanceResult Remove(FileCandidate[] candidates, DateTime cutoff) {
        return Remove(candidates, cutoff, Folders());
    }

    internal static MaintenanceResult Remove(FileCandidate[] candidates, DateTime cutoff, CleanupFolder[] allowed) {
        var result = new MaintenanceResult();
        string[] personal = PersonalFolders();
        string[] otherPersonal = PersonalFolders(false);
        foreach (FileCandidate candidate in candidates) {
            try {
                string folder = CanonicalPath(candidate.Folder.Path);
                bool downloads = candidate.Folder.Layout == CacheLayout.Downloads;
                if (!allowed.Any(rule => (rule.Layout == CacheLayout.Downloads) == downloads && rule.AllowsRoot(folder)) || new DriveInfo(Path.GetPathRoot(folder)).DriveType != DriveType.Fixed)
                    throw new IOException("Папка вне разрешённых мест очистки.");
                string root = folder.TrimEnd('\\') + "\\";
                string path = CanonicalPath(candidate.Path);
                if (!path.StartsWith(root, StringComparison.Ordinal) || path.Length <= root.Length || Protected(path, downloads ? otherPersonal : personal))
                    throw new IOException("Файл находится вне выбранной папки.");
                WithDirectories(Path.GetDirectoryName(path), () => {
                    using (var handle = Open(path, Delete | ReadAttributes, 0, 0)) {
                        FileInfoNative current = Info(handle);
                        if (!Eligible(current, cutoff) || !candidate.Snapshot.Matches(Snapshot(handle,current)) ||
                            (downloads && DownloadKind(folder, path, current, DateTime.UtcNow) == null))
                            throw new IOException("Файл изменился после сканирования или больше не подходит для очистки.");
                        VerifyOpenedPath(handle, path);
                        DeleteByHandle(handle);
                    }
                });
                result.Completed++;
                result.RemovedBytes += candidate.Info.Bytes;
            } catch (Exception ex) { if (!ItemError(ex)) throw; result.Skip(candidate.Path, ex); }
        }
        return result;
    }
}

public sealed class RegistryCandidate {
    public string Category, Name, State = "Pending";
    public RegData Before;
}

public sealed class RegistryCleanupJournal {
    public int Version = 1;
    public string UserSid, Machine;
    public RegistryCandidate[] Entries;

    internal string SerializeForRecovery(bool beforeRemoval) {
        // A previous run may have left unprocessed entries. Restore never changes those pending rows.
        int reserve = Entries.Where(entry => beforeRemoval || entry.State != "Pending")
            .Sum(entry => "Restored".Length - entry.State.Length);
        return Util.SerializeJson(this, reserve);
    }
}

sealed partial class RegistryCleanup {
    public const string Startup = "Startup", TypedPaths = "TypedPaths";
    public const int MaxEntries = 300;
    const string StartupRoot=@"(?:[a-z]:|%(?<folder>LOCALAPPDATA|APPDATA|USERPROFILE)%)\\";
    static readonly Regex StartupExe=new Regex(@"\A(?:""(?<exe>"+StartupRoot+@"[^""]+\.exe)""(?:\s|\z)|(?<exe>"+StartupRoot+@"[^\s""]+\.exe)\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    readonly ISystem system;
    readonly Func<string[]> programFolders;
    public readonly string Backups;

    public RegistryCleanup(ISystem system, string store,Func<string[]> programFolders=null) {
        this.system = system;
        this.programFolders=programFolders ?? ProgramFolders;
        Backups = Path.Combine(store, "RegistryCleanup");
    }

    internal static bool MissingExecutable(string command,bool expandFolders=false) {
        var match=StartupExe.Match(command);
        if(!match.Success) return false;
        string path=match.Groups["exe"].Value;
        var variable=match.Groups["folder"];
        if(variable.Success) {
            if(!expandFolders) return false;
            string name=variable.Value.ToUpperInvariant();
            var knownFolder=name=="LOCALAPPDATA" ? Environment.SpecialFolder.LocalApplicationData :
                name=="APPDATA" ? Environment.SpecialFolder.ApplicationData : Environment.SpecialFolder.UserProfile;
            string folder=Environment.GetFolderPath(knownFolder,Environment.SpecialFolderOption.DoNotVerify);
            if(String.IsNullOrEmpty(folder) || !String.Equals(folder,Environment.GetEnvironmentVariable(name),StringComparison.OrdinalIgnoreCase) ||
                (command[0]!='"' && folder.Any(Char.IsWhiteSpace))) return false;
            path=folder+path.Substring(variable.Length+2);
        }
        return MissingApplication(path);
    }

    static bool MissingApplication(string path) {
        string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return windows.Length>0 && !path.StartsWith(windows.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase) && MissingPath(path);
    }

    internal static bool MissingPath(string exe) {
        try {
            if (!Regex.IsMatch(exe,@"\A[A-Za-z]:\\") || exe.IndexOfAny(new[]{'"','*','?','<','>','|'})>=0 || exe.Any(Char.IsControl) || exe.IndexOf('%') >= 0 || exe.IndexOf(':', 2) >= 0 || exe != Path.GetFullPath(exe)) return false;
            string root = Path.GetPathRoot(exe);
            if (new DriveInfo(root).DriveType != DriveType.Fixed || !Directory.Exists(root)) return false;
            var parts = exe.Substring(root.Length).Split('\\');
            if(!parts.All(CachePathPart)) return false;
            string path = root;
            foreach (string part in parts) {
                path = Path.Combine(path, part);
                try {
                    if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) return false;
                } catch (FileNotFoundException) { return true; }
                catch (DirectoryNotFoundException) { return false; }
            }
        } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; }
        return false;
    }

    public RegistryCandidate[] Scan(string[] categories) {
        return Find(categories,new MaintenanceResult(),CancellationToken.None);
    }

    static void Validate(RegistryCandidate[] entries) {
        if (entries == null || entries.Length == 0 || entries.Length > MaxEntries || entries.Any(x => !Supported(x) ||
            (x.State != "Pending" && x.State != "Started" && x.State != "Removed" && x.State != "Restored")) ||
            entries.Select(x => Key(x) + "|" + x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidDataException("Некорректная копия очистки реестра.");
    }

    bool CheckForRemoval(RegistryCandidate item,string key,MaintenanceResult result) {
        try {
            if(system.CanRemoveRegistryValue(key) && Util.Equal(system.ReadReg(key,ValueName(item)),item.Before) && EligibleTarget(item)) return true;
            result.Skip(item.Name,new IOException("Запись или её цель изменились после поиска."));
        } catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex)) throw;
            result.Skip(item.Name,ex);
        }
        return false;
    }

    // While deletion is in progress the JSON snapshot is immutable. Atomically replace only this
    // small, snapshot-bound state vector before each registry write. An interrupted write stays Started.
    static void SaveProgress(string file,string digest,RegistryCandidate[] entries) {
        var states=new StringBuilder(digest, digest.Length+entries.Length);
        foreach(var item in entries) {
            switch(item.State) {
                case "Pending": states.Append('P'); break;
                case "Started": states.Append('S'); break;
                case "Removed": states.Append('R'); break;
                default: throw new InvalidDataException("Недопустимое состояние очистки.");
            }
        }
        Util.SaveText(file+".progress",states.ToString());
    }

    void LoadProgress(string file,RegistryCleanupJournal journal) {
        string path=file+".progress";
        Util.Under(path,Backups);
        if(journal.Entries.Any(item=>item.State!="Pending")) throw new InvalidDataException("Повреждён исходный снимок очистки.");
        string digest=Util.Fingerprint(journal);
        using(var stream=Util.OpenSnapshot(path)) {
            if(stream.Length!=digest.Length+journal.Entries.Length) throw new InvalidDataException("Повреждён журнал хода очистки.");
            using(var reader=new BinaryReader(stream,Encoding.ASCII)) {
                if(Encoding.ASCII.GetString(reader.ReadBytes(digest.Length))!=digest)
                    throw new InvalidDataException("Журнал хода очистки относится к другой копии.");
                foreach(var item in journal.Entries) {
                    switch(reader.ReadByte()) {
                        case (byte)'P': break;
                        case (byte)'S': item.State="Started"; break;
                        case (byte)'R': item.State="Removed"; break;
                        default: throw new InvalidDataException("Неизвестное состояние в журнале хода очистки.");
                    }
                }
            }
        }
    }

    static void SaveFinishedJournal(string file,RegistryCleanupJournal journal) {
        bool hasProgress=journal.Version==2;
        journal.Version=1;
        Util.Save(file,journal);
        if(hasProgress) Util.DeleteTemporary(file+".progress");
    }

    public string Remove(RegistryCandidate[] entries,bool saveBackup=true) {
        Validate(entries);
        if (entries.Any(x => x.State != "Pending")) throw new InvalidDataException("Выполните новый поиск записей.");
        return Util.WithChangeLock(() => {
            string file=null,digest=null;
            RegistryCleanupJournal journal=null;
            if(saveBackup) {
                file=Path.Combine(Backups,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N")+".json");
                Util.Under(file,Backups);
                journal=new RegistryCleanupJournal {Version=2,UserSid=Util.Sid,Machine=Util.Machine,Entries=entries};
                string snapshot=journal.SerializeForRecovery(true);
                digest=Util.Fingerprint(journal);
                SaveProgress(file,digest,entries);
                try {Util.SaveText(file,snapshot);}
                catch {Util.DeleteTemporary(file+".progress");throw;}
            }
            var result = new MaintenanceResult();
            foreach (var item in entries) {
                string key = Key(item);
                if(!CheckForRemoval(item,key,result)) continue;
                if(journal!=null) {
                    item.State="Started";
                    SaveProgress(file,digest,entries);
                    if(!CheckForRemoval(item,key,result)) {
                        item.State="Pending";
                        SaveProgress(file,digest,entries);
                        continue;
                    }
                }
                try {
                    system.WriteReg(key, ValueName(item), new RegData());
                    item.State = "Removed";
                    result.Completed++;
                } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; result.Skip(item.Name, ex); }
            }
            string summary=result.Summary("Удалено значений")+Environment.NewLine;
            if(journal==null) return summary+"Очистка без резервной копии.";
            SaveFinishedJournal(file,journal);
            return summary+"Резервная копия: "+file;
        });
    }

    RegistryCleanupJournal ReadSnapshot(string file) {
        Util.Under(file,Backups);
        var journal=Util.Load<RegistryCleanupJournal>(file);
        if(journal==null || (journal.Version!=1 && journal.Version!=2) || journal.UserSid!=Util.Sid || journal.Machine!=Util.Machine)
            throw new InvalidDataException("Копия другого пользователя, компьютера или формата.");
        Validate(journal.Entries);
        return journal;
    }

    internal RegistryCleanupJournal ReadBackup(string file) {
        var journal=ReadSnapshot(file);
        if(journal.Version==2) {
            try { LoadProgress(file,journal); }
            catch(FileNotFoundException) {
                // Finalization publishes the complete snapshot before removing its progress file.
                journal=ReadSnapshot(file);
                if(journal.Version!=1) throw;
            }
        }
        journal.SerializeForRecovery(false);
        return journal;
    }

    public string Restore(string file,string expectedFingerprint=null) {
        return Util.WithChangeLock(() => {
            var journal=ReadBackup(file);
            if(expectedFingerprint!=null && expectedFingerprint!=Util.Fingerprint(journal))
                throw new IOException("Копия изменилась после предпросмотра. Откройте её заново.");
            var result = new MaintenanceResult();
            foreach (var item in journal.Entries.Where(x => x.State == "Removed" || x.State == "Started")) {
                try {
                    string key = Key(item);
                    RegData current = system.ReadReg(key, ValueName(item));
                    if (!current.Exists) {
                        if((item.Category==AppPaths || item.Category==MenuOrder) &&
                            (system.RegistryNames(key).Length!=0 || system.RegistrySubkeys(key).Length!=0))
                            throw new IOException("Содержимое раздела изменилось. Новые параметры сохранены.");
                        system.WriteReg(key, ValueName(item), item.Before);
                    }
                    else if (!Util.Equal(current, item.Before)) throw new IOException("На месте записи уже есть другое значение.");
                    item.State = "Restored";
                    result.Completed++;
                } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; result.Skip(item.Name, ex); }
            }
            SaveFinishedJournal(file,journal);
            return result.Summary("Восстановлено или уже совпало");
        });
    }
}

static class DiskMaintenance {
    static string Letter(string drive) {
        if (drive == null || !Regex.IsMatch(drive, @"\A[A-Za-z]:\z")) throw new InvalidDataException("Выберите локальный том с буквой диска.");
        return drive.ToUpperInvariant();
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volume, int size);

    internal static string VolumeName(string root) {
        var name=new StringBuilder(64);
        if(!GetVolumeNameForVolumeMountPoint(root,name,name.Capacity)) throw new Win32Exception();
        return name.ToString();
    }

    internal static string Arguments(string expected, string current, bool optimize, bool normalPriority) {
        const string prefix=@"\\?\Volume";
        Guid id;
        if(current==null || current.Length!=prefix.Length+39 || !current.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ||
            !current.EndsWith(@"\",StringComparison.Ordinal) || !Guid.TryParseExact(current.Substring(prefix.Length,38),"B",out id) ||
            !String.Equals(current,expected,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Выбранный том изменился. Обновите список дисков и подтвердите операцию заново.");
        return current + (optimize ? " /O /V" : " /A /V") + (normalPriority ? " /H" : "");
    }

    static readonly string[] Formats = { "NTFS", "ReFS", "FAT", "FAT32" };
    internal static bool CanOptimize(string format) { return Formats.Contains(format, StringComparer.OrdinalIgnoreCase); }

    public static DriveInfo[] Volumes() {
        return DriveInfo.GetDrives().Where(d => {
            try {
                return d.DriveType == DriveType.Fixed && d.IsReady;
            } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; return false; }
        }).ToArray();
    }

    [DllImport("kernel32.dll")] static extern uint GetOEMCP();

    internal static DriveInfo ReadyVolume(string drive) {
        string root = Letter(drive) + "\\";
        var volume = Volumes().FirstOrDefault(d => String.Equals(d.Name, root, StringComparison.OrdinalIgnoreCase));
        if (volume == null) throw new IOException("Выбранный локальный том больше недоступен.");
        return volume;
    }

    internal static ProcessStartInfo CleanupCommand(string drive) {
        return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cleanmgr.exe"), "/d " + Letter(drive)[0]) {
            WorkingDirectory = Environment.SystemDirectory, UseShellExecute = false
        };
    }

    internal static void OpenCleanup(string drive) {
        ReadyVolume(drive);
        using (var process = Process.Start(CleanupCommand(drive))) {
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Средство очистки Windows вернуло код " + process.ExitCode + ".");
        }
    }

    public static Result Run(string drive, string volumeGuid, bool optimize, bool normalPriority) {
        var volume = ReadyVolume(drive);
        if (!CanOptimize(volume.DriveFormat))
            throw new IOException("Выбранный том больше недоступен или его файловая система не поддерживается.");
        string args = Arguments(volumeGuid,VolumeName(volume.Name),optimize,normalPriority);
        var encoding = Encoding.GetEncoding((int)GetOEMCP());
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "defrag.exe"), args) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding
        };
        using (var process = Process.Start(start)) return WaitForDiskCommand(process,args,TimeSpan.FromHours(12));
    }

    internal static Result WaitForDiskCommand(Process process,string args,TimeSpan timeout) {
        using(var output=process.StandardOutput)
        using(var errors=process.StandardError) {
            var capture=Task.WhenAll(output.ReadToEndAsync(),errors.ReadToEndAsync());
            if(!process.WaitForExit(checked((int)timeout.TotalMilliseconds)) || !capture.Wait(TimeSpan.FromSeconds(5))) {
                capture.ContinueWith(t=>t.Exception.Handle(_=>true),TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
                return new Result {Message="Время ожидания отчёта истекло (PID "+process.Id+"). Проверьте состояние операции в Windows перед повторным запуском."};
            }
            return new Result {Success=process.ExitCode==0,Message="defrag.exe "+args+Environment.NewLine+
                "Код завершения: "+process.ExitCode+Environment.NewLine+String.Concat(capture.Result)};
        }
    }
}
}
