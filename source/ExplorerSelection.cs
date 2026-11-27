using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WindowsPerformance {
static class ExplorerSelection {
    [DllImport("shell32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int SHParseDisplayName(string name, IntPtr bind, out IntPtr pidl, uint attrs, IntPtr resultAttrs);
    [DllImport("shell32.dll", ExactSpelling=true)]
    static extern int SHOpenFolderAndSelectItems(IntPtr pidl,uint count,[In] IntPtr[] items,uint flags);
    [DllImport("shell32.dll", ExactSpelling=true)]
    static extern IntPtr ILFindLastID(IntPtr pidl);

    static IntPtr Parse(string path) {
        IntPtr id;
        int hr=SHParseDisplayName(CleanupFiles.CanonicalPath(path),IntPtr.Zero,out id,0,IntPtr.Zero);
        if(hr<0) { Marshal.FreeCoTaskMem(id); Marshal.ThrowExceptionForHR(hr); }
        if(id==IntPtr.Zero) throw new IOException("Проводник не распознал путь.");
        return id;
    }
    internal static void Show(string path) {
        var id=Parse(path);
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(id,0,null,0)); }
        finally { Marshal.FreeCoTaskMem(id); }
    }
    internal static DiskItem[] InFolder(DiskItem[] selected,string path) {
        string folder=Path.GetDirectoryName(path);
        return selected.Where(r=>r.Action==DiskAction.File &&
            String.Equals(Path.GetDirectoryName(r.Path),folder,StringComparison.Ordinal)).ToArray();
    }
    internal static void ShowFiles(DiskItem[] group,Action<IntPtr,IntPtr[]> open=null) {
        if(group.Length==0 || InFolder(group,group[0].Path).Length!=group.Length) throw new IOException("Выберите файлы одной папки.");
        string folder=Path.GetDirectoryName(group[0].Path);
        CleanupFiles.WithDirectories(folder,()=>{
            var ids=new List<IntPtr>(group.Length);
            var directory=Parse(folder);
            try {
                foreach(var item in group) {
                    CleanupFiles.CheckFileForExplorer(item.Path,item.File.Snapshot);
                    ids.Add(Parse(item.Path));
                }
                var children=ids.Select(ILFindLastID).ToArray();
                if(open!=null) open(directory,children);
                else Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(directory,(uint)children.Length,children,0));
            } finally {
                foreach(var id in ids) Marshal.FreeCoTaskMem(id);
                Marshal.FreeCoTaskMem(directory);
            }
        },true);
    }
}
}
