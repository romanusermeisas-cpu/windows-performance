using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace WindowsPerformance {
sealed class FolderUsage {
    public readonly string Path;
    public readonly FolderUsage Parent;
    public readonly List<FolderUsage> Children = new List<FolderUsage>();
    public long Bytes, DirectBytes;
    public DateTime NewestUtc;
    public bool Measured, Partial;
    public string SizeLabel {
        get { return Measured ? (Partial ? "≥ " : "") + SpaceUsage.SizeText(Bytes) : "Не проверено"; }
    }
    public FolderUsage(string path, FolderUsage parent) { Path = path; Parent = parent; }
}

sealed class LargeFile {
    public string Path;
    public long Bytes;
}

// Map entries describe logical sizes. They are never accepted by the cleanup engine.
sealed class SpaceUsage {
    public readonly FolderUsage Root;
    public readonly List<LargeFile> Largest = new List<LargeFile>();
    public readonly DateTime Started = DateTime.Now;
    readonly string volumeRoot,volumeGuid,volumeLabel;
    public int Files, Skipped;
    public bool Limited;
    readonly bool keepMap;
    readonly DateTime newestAllowedUtc;
    readonly int maxEntries;
    readonly CancellationToken cancel;
    int entries, directories = 1;
    const int MaxFolders = 50000, MaxDepth = 64, TopFiles = 40;

    SpaceUsage(string root, CancellationToken cancel, int maxEntries, bool keepMap, DateTime newestAllowedUtc,
        string expectedVolume=null,string volumeLabel=null) {
        cancel.ThrowIfCancellationRequested();
        root = CleanupFiles.CanonicalPath(root);
        volumeRoot=Path.GetPathRoot(root);
        if (new DriveInfo(volumeRoot).DriveType != DriveType.Fixed)
            throw new IOException("Выберите локальный диск.");
        if(keepMap) {
            volumeGuid=expectedVolume??DiskMaintenance.VolumeName(volumeRoot);
            this.volumeLabel=volumeLabel??volumeRoot;
            CheckVolume();
        }
        Root = new FolderUsage(root, null);
        this.cancel = cancel;
        this.maxEntries = maxEntries;
        this.keepMap = keepMap;
        this.newestAllowedUtc = newestAllowedUtc;
    }

    internal void CheckVolume() {
        if(!String.Equals(volumeGuid,DiskMaintenance.VolumeName(volumeRoot),StringComparison.OrdinalIgnoreCase))
            throw new IOException("Том изменился. Обновите список дисков и повторите анализ.");
    }

    public static SpaceUsage Scan(string root, CancellationToken cancel, int maxEntries = 1000000,
        string expectedVolume=null,string volumeLabel=null) {
        var report = new SpaceUsage(root, cancel, maxEntries, true, DateTime.MaxValue,expectedVolume,volumeLabel);
        report.Measure(report.Root, 0);
        report.CheckVolume();
        return report;
    }

    // Summaries use the same traversal and limits as the map. A recent entry rules out an inactive folder immediately.
    internal static FolderUsage Summarize(string root, CancellationToken cancel, int maxEntries, DateTime? inactiveBeforeUtc = null) {
        var report = new SpaceUsage(root, cancel, maxEntries, false, inactiveBeforeUtc ?? DateTime.MaxValue);
        report.Measure(report.Root, 0);
        return report.Root.NewestUtc > report.newestAllowedUtc ? null : report.Root;
    }

    void Measure(FolderUsage node, int depth) {
        cancel.ThrowIfCancellationRequested();
        try {
            // Pin the current path only for the duration of its flat enumeration.
            CleanupFiles.WithDirectories(node.Path, () => ReadDirectory(node, depth), verifyLeaf:true,allowWrites:true,volumeGuid:volumeGuid);
        } catch (Exception ex) {
            if (node.Parent == null || !CleanupFiles.ItemError(ex)) throw;
            Skipped++;
            node.Partial = true;
        }
        node.Bytes = node.DirectBytes;
        foreach (var child in node.Children) {
            if (node.NewestUtc > newestAllowedUtc) break;
            if (Limited) { node.Partial = true; break; }
            Measure(child, depth + 1);
            node.Bytes += child.Bytes;
            if (child.NewestUtc > node.NewestUtc) node.NewestUtc = child.NewestUtc;
            if (child.Partial) node.Partial = true;
        }
        if (keepMap) node.Children.Sort((a,b) => b.Bytes.CompareTo(a.Bytes));
        else node.Children.Clear();
    }

    void ReadDirectory(FolderUsage node, int depth) {
        node.NewestUtc = Directory.GetLastWriteTimeUtc(node.Path);
        if (node.NewestUtc > newestAllowedUtc) return;
        foreach (FileSystemInfo entry in new DirectoryInfo(node.Path).EnumerateFileSystemInfos()) {
            cancel.ThrowIfCancellationRequested();
            node.Measured = true;
            if (++entries > maxEntries) { Limited = node.Partial = true; break; }
            try {
                string path = CleanupFiles.CanonicalPath(entry.FullName);
                FileAttributes flags = entry.Attributes;
                if (entry.LastWriteTimeUtc > node.NewestUtc) node.NewestUtc = entry.LastWriteTimeUtc;
                if (node.NewestUtc > newestAllowedUtc) return;
                if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) { Skipped++; node.Partial = true; continue; }
                if ((flags & FileAttributes.Directory) != 0) {
                    if (depth >= MaxDepth || directories >= MaxFolders) { Skipped++; node.Partial = true; continue; }
                    node.Children.Add(new FolderUsage(path, node));
                    directories++;
                } else {
                    long bytes = ((FileInfo)entry).Length;
                    node.DirectBytes += bytes;
                    Files++;
                    if (keepMap) Track(path, bytes);
                }
            } catch (Exception ex) { if (!CleanupFiles.ItemError(ex)) throw; Skipped++; node.Partial = true; }
        }
        node.Measured = true;
    }

    void Track(string path, long bytes) {
        if (Largest.Count == TopFiles) {
            if (bytes <= Largest[TopFiles - 1].Bytes) return;
            Largest.RemoveAt(TopFiles - 1);
        }
        // Insert after equally sized files to keep their enumeration order.
        int first = 0, end = Largest.Count;
        while (first < end) {
            int mid = first + (end - first) / 2;
            if (Largest[mid].Bytes < bytes) end = mid;
            else first = mid + 1;
        }
        Largest.Insert(first, new LargeFile { Path = path, Bytes = bytes });
    }

    static readonly string[] Units = { "Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ" };
    internal string TextReport() {
        var text = new StringBuilder();
        text.AppendLine("Карта диска " + Root.Path + "   " + Started.ToString("yyyy-MM-dd HH:mm"));
        text.AppendLine(volumeLabel+"   ·   "+volumeGuid);
        text.AppendLine("Учтено файлов: " + Files + ". Логический размер: " + Root.SizeLabel + ". Пропущено: " + Skipped + ".");
        if (Root.Partial || Limited) text.AppendLine("Частичный результат. Размеры относятся к прочитанным объектам.");
        text.AppendLine("Папки от 500 МиБ, до пяти уровней");
        AppendFolders(text, Root, 1);
        text.AppendLine("Крупнейшие найденные файлы");
        foreach (var file in Largest) text.AppendLine(SizeText(file.Bytes) + "\t" + file.Path);
        return text.ToString();
    }

    static void AppendFolders(StringBuilder text, FolderUsage parent, int depth) {
        foreach (var folder in parent.Children) {
            if (folder.Bytes < 500L * 1024 * 1024) continue;
            text.AppendLine(folder.SizeLabel + "\t" + folder.Path);
            if (depth < 5) AppendFolders(text, folder, depth + 1);
        }
    }
    internal static string SizeText(long bytes) {
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < Units.Length - 1) { size /= 1024; unit++; }
        return size.ToString(unit == 0 ? "N0" : "0.##") + " " + Units[unit];
    }
}
}
