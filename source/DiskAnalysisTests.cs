using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WindowsPerformance {
public static partial class Tests {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path,uint access,FileShare share,IntPtr security,
        uint disposition,uint flags,IntPtr template);

    static void TestActiveDirectoryScans(string root) {
        string profiles=Directory.CreateDirectory(Path.Combine(root,"ActiveProfiles")).FullName;
        string entries=Directory.CreateDirectory(Path.Combine(profiles,@"profile\cache2\entries")).FullName;
        string nested=Directory.CreateDirectory(Path.Combine(entries,"nested")).FullName;
        string file=Path.Combine(nested,"old.bin");
        File.WriteAllBytes(file,new byte[32]);
        DateTime cutoff=DateTime.UtcNow.AddDays(-7);
        File.SetLastWriteTimeUtc(file,cutoff.AddDays(-1));
        const uint addFile=2, openExisting=3, backupSemantics=0x02000000;
        var share=FileShare.ReadWrite | FileShare.Delete;
        using(var profileWriter=CreateFile(profiles,addFile,share,IntPtr.Zero,openExisting,backupSemantics,IntPtr.Zero))
        using(var nestedWriter=CreateFile(nested,addFile,share,IntPtr.Zero,openExisting,backupSemantics,IntPtr.Zero)) {
            if(profileWriter.IsInvalid || nestedWriter.IsInvalid) throw new IOException("Cannot open directory writer for scan fixture.");
            var rule=new CleanupFolder("Firefox",profiles,CacheLayout.Firefox);
            var manual=CleanupFiles.Scan(new[]{rule},cutoff);
            var bounded=CleanupFiles.ScanBounded(new[]{rule},cutoff,CancellationToken.None,10);
            Check(manual.Files.Count==1 && manual.Files[0].Path==file && manual.Result.Skipped==0 &&
                bounded.Files.Count==1 && bounded.Files[0].Path==file && bounded.Result.Skipped==0,
                "Cache discovery and nested scans include directories already open for writing");
            var map=SpaceUsage.Scan(profiles,CancellationToken.None);
            var summary=SpaceUsage.Summarize(profiles,CancellationToken.None,100);
            Check(map.Files==1 && map.Root.Bytes==32 && !map.Root.Partial && summary.Bytes==32 && !summary.Partial,
                "Disk maps and folder summaries include files under active directory writers");
            string manifest=Path.Combine(nested,"appmanifest_123.acf");
            Directory.CreateDirectory(Path.Combine(nested,@"common\Sample"));
            File.WriteAllText(manifest,"\"appid\" \"123\" \"name\" \"Fixture\" \"installdir\" \"Sample\" \"LastPlayed\" \"0\" \"SizeOnDisk\" \"2147483648\"");
            Check(SteamStorage.ReadGame(manifest).Id=="123","Steam metadata remains readable with its library open for writing");
        }
    }

    static void TestWeeklyCacheBudgets(string root) {
        string early=Directory.CreateDirectory(Path.Combine(root,"weekly-tiny")).FullName;
        string later=Directory.CreateDirectory(Path.Combine(root,"weekly-large")).FullName;
        var cutoff=DateTime.UtcNow.AddDays(-7);
        for(int i=0;i<6;i++) {
            string path=Path.Combine(early,"tiny-"+i);
            File.WriteAllBytes(path,new byte[1]);
            File.SetLastWriteTimeUtc(path,cutoff.AddDays(-1));
        }
        string large=Path.Combine(later,"larger");
        File.WriteAllBytes(large,new byte[4096]);
        File.SetLastWriteTimeUtc(large,cutoff.AddDays(-1));
        var rules=new[]{new CleanupFolder("early",early),new CleanupFolder("later",later)};
        Check(DiskReminders.WeeklyCacheBytes(rules,cutoff,CancellationToken.None,0,2,100)==4097,
            "A crowded first weekly source reserves a candidate slot for a later cache");
        Check(DiskReminders.WeeklyCacheBytes(rules,cutoff,CancellationToken.None,0,100,2)==4097,
            "The weekly entry traversal budget also reaches a later cache");
        Check(DiskReminders.WeeklyCacheBytes(new[]{rules[1],rules[1]},cutoff,CancellationToken.None,0,10,10)==4096,
            "Overlapping weekly sources count each measured path once");
    }
    static void TestDiskWarnings(string root) {
        string cache=Directory.CreateDirectory(Path.Combine(root,"TwoPassCache")).FullName;
        var now=DateTime.UtcNow;
        for(int i=0;i<5;i++) Directory.CreateDirectory(Path.Combine(cache,"entry-"+i));
        string[] order=Directory.GetFileSystemEntries(cache);
        for(int i=0;i<order.Length;i++) {
            if(i==0 || i==4) {
                string deep=order[i];
                for(int depth=0;depth<50;depth++) deep=Path.Combine(deep,"d");
                Directory.CreateDirectory(deep);
            } else {
                string file=Path.Combine(order[i],"old");
                File.WriteAllText(file,"fixture");
                File.SetLastWriteTimeUtc(file,now.AddDays(-14));
            }
        }
        var token=CancellationToken.None;
        var plan=new DiskPlan(Path.GetPathRoot(root),DiskScope.Caches,now.AddDays(-7));
        var rules=new[]{new CleanupFolder("cache",cache),new CleanupFolder("empty",Path.Combine(root,"MissingCache"))};
        DiskReview.CollectFiles(plan,token,rules);
        Check(plan.Items.Count==3 && !plan.Limited && plan.Warnings.Skipped==2 &&
            plan.Warnings.Issues.Any(x=>x.Contains(order[0])) && plan.Warnings.Issues.Any(x=>x.Contains(order[4])),
            "The full cache scan preserves skip reasons without truncating results from other directories");

        var warnings=new MaintenanceResult(true);
        bool limited=false;
        Func<string,string> entry=path=>"\"path\" \""+path.Replace(@"\",@"\\")+"\"\n";
        string other=Path.Combine(root,"Library");
        var paths=SteamStorage.ParseLibraries(root,entry("relative")+entry(other)+entry(other),token,warnings,()=>limited=true,2);
        Check(warnings.Skipped==1 && warnings.Issues.Single().Contains("relative") && paths.Length==2 && !limited,
            "An invalid Steam library is reported while valid and duplicate paths are handled correctly");
        paths=SteamStorage.ParseLibraries(root,entry(other)+entry(Path.Combine(root,"Overflow")),token,warnings,()=>limited=true,2);
        Check(limited && paths.Length==2 && paths.Contains(other),"Another distinct Steam library marks the scan partial at its cap");
        limited=false;
        paths=SteamStorage.ParseLibraries(root,String.Concat(Enumerable.Range(0,130).Select(i=>entry(Path.Combine(root,"steam"+i)))),token,warnings,()=>limited=true,null);
        Check(paths.Length==131 && !limited,"Shader cache discovery can use every configured Steam library");
    }

    static void TestCacheDiscoveryBudgets(string root) {
        var token=CancellationToken.None;
        string profiles=Directory.CreateDirectory(Path.Combine(root,"CacheDiscovery")).FullName;
        for(int i=0;i<1026;i++) Directory.CreateDirectory(Path.Combine(profiles,"profile-"+i));
        var firefox=new CleanupFolder("Firefox",profiles,CacheLayout.Firefox);
        bool partial=false;
        Check(firefox.Roots(token,()=>partial=true,true).Count()==512 && partial,
            "Background cache discovery retains its per-source budget");
        partial=false;
        Check(firefox.Roots(token,()=>partial=true,false).Count()==1026 && !partial,
            "Interactive cache discovery includes profiles beyond the former 512-directory limit");
        string last=Directory.GetDirectories(profiles).Last();
        string code=Directory.CreateDirectory(Path.Combine(last,"Code Cache")).FullName;
        Directory.CreateDirectory(Path.Combine(last,"GPUCache"));
        var launcher=new CleanupFolder("Launcher",profiles,CacheLayout.Launcher);
        var roots=launcher.Roots(token,()=>partial=true,false).ToArray();
        Check(roots.Contains(code) && !partial,"Launcher cache discovery reaches sources beyond its former traversal budget");
    }

    static void TestRoomyAdditions(string root) {
        var now=DateTime.UtcNow;
        string baseDir=Directory.CreateDirectory(Path.Combine(root,"BundleProtection")).FullName;
        string bundle=Directory.CreateDirectory(Path.Combine(baseDir,".NET")).FullName;
        string source=Path.Combine(baseDir,"old.dll");
        File.WriteAllText(source,"fixture");
        File.SetLastWriteTimeUtc(source,now.AddDays(-14));
        var rules=new[]{new CleanupFolder("fixture",baseDir)};
        var cutoff=now.AddDays(-7);
        var file=CleanupFiles.Scan(rules,cutoff).Files.Single();
        string dest=Path.Combine(bundle,"old.dll");
        File.Move(source,dest);
        file.Path=dest;
        Check(CleanupFiles.Scan(rules,cutoff).Files.Count==0 &&
            CleanupFiles.Remove(new[]{file},cutoff,rules).Completed==0 && File.Exists(dest),
            "Both the scan and execution exclude nested single-file .NET runtime directories");
        string configured=Directory.CreateDirectory(Path.Combine(baseDir,"custom")).FullName;
        file.Path=Path.Combine(configured,"old.dll");
        File.Move(dest,file.Path);
        file=CleanupFiles.Scan(rules,cutoff).Files.Single();
        string prior=Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        try {
            Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR",configured);
            Check(CleanupFiles.Scan(rules,cutoff).Files.Count==0 && CleanupFiles.Remove(new[]{file},cutoff,rules).Completed==0 &&
                File.Exists(file.Path),"Reconfigured .NET extraction path is protected even after a successful preview");
        } finally {Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR",prior);}

        string staleDir=Directory.CreateDirectory(Path.Combine(baseDir,"unused")).FullName;
        Directory.SetLastWriteTimeUtc(staleDir,now.AddDays(-100));
        DateTime oldCutoff=now.AddDays(-90);
        var preview=CleanupFiles.PreviewEmptyDirectory(staleDir,oldCutoff);
        Check(preview.HasValue && Directory.Exists(staleDir),"Preview of an old empty folder records identity and leaves it on disk");
        string newChild=Path.Combine(staleDir,"new.txt");
        File.WriteAllText(newChild,"keep");
        Directory.SetLastWriteTimeUtc(staleDir,preview.Value.Metadata.WrittenUtc);
        Check(!CleanupFiles.PreviewEmptyDirectory(staleDir,oldCutoff).HasValue,"An old non-empty folder is excluded from empty-directory cleanup");
        bool kept=false;
        try {CleanupFiles.RemoveEmptyDirectory(staleDir,preview.Value,oldCutoff);}
        catch(Exception ex) {if(!CleanupFiles.ItemError(ex)) throw; kept=true;}
        Check(kept && File.Exists(newChild),"A file arriving after preview survives even if the directory timestamp matches");
        File.Delete(newChild);
        Directory.SetLastWriteTimeUtc(staleDir,now.AddDays(-100));
        preview=CleanupFiles.PreviewEmptyDirectory(staleDir,oldCutoff);
        Directory.Move(staleDir,staleDir+"-old");
        Directory.CreateDirectory(staleDir); Directory.SetLastWriteTimeUtc(staleDir,preview.Value.Metadata.WrittenUtc);
        kept=false;
        try {CleanupFiles.RemoveEmptyDirectory(staleDir,preview.Value,oldCutoff);}
        catch(IOException) {kept=true;}
        Check(kept && Directory.Exists(staleDir),"A replacement empty directory at the previewed path survives");
        preview=CleanupFiles.PreviewEmptyDirectory(staleDir,oldCutoff);
        CleanupFiles.RemoveEmptyDirectory(staleDir,preview.Value,oldCutoff);
        Check(!Directory.Exists(staleDir) && Directory.Exists(staleDir+"-old"),"Only the exact reviewed empty directory is removed by handle");

        var homeFile=new DiskItem{Action=DiskAction.File,Path=Path.Combine(baseDir,"a.dat")};
        var nextFile=new DiskItem{Action=DiskAction.File,Path=Path.Combine(baseDir,"b.dat")};
        var otherFile=new DiskItem{Action=DiskAction.File,Path=Path.Combine(bundle,"a.dat")};
        Check(ExplorerSelection.InFolder(new[]{homeFile,nextFile,otherFile},nextFile.Path).SequenceEqual(new[]{homeFile,nextFile}),
            "Explorer handoff groups only reviewed files in the selected directory");
        string drive=Path.GetPathRoot(root);
        var empty=new DiskPlan(drive,DiskScope.Windows,now);
        empty.Items.Add(new DiskItem{Action=DiskAction.EnableHibernate,Bytes=0,Title="Включить",Path=drive});
        empty.Items.Add(new DiskItem{Action=DiskAction.WindowsDialog,Bytes=-1,Title="Категории",Path=drive});
        empty.Items.Add(new DiskItem{Action=DiskAction.Information,Bytes=0,Title="Пусто",Path=drive});
        var summary=new DiskOverview(drive,200,500);
        var row=new DiskCategoryResult(DiskScope.Windows,empty,null);
        Check(row.Count==0 && row.Bytes==0 && !row.Partial,"Windows actions of unknown size, enabling hibernation and empty bin do not increase overview totals");
        empty.Items.Add(new DiskItem{Action=DiskAction.WindowsDialog,Bytes=128,Partial=true,Title="Часть",Path=drive});
        row=new DiskCategoryResult(DiskScope.Windows,empty,null);
        summary.Categories.Add(row);
        summary.Categories.Add(new DiskCategoryResult(DiskScope.AppData,null,"нет доступа"));
        string report=summary.TextReport();
        Check(row.Count==1 && row.Bytes==128 && row.Partial && report.Contains("≥") && report.Contains("нет доступа") &&
            report.Contains("Часть") && report.Contains("Включить"),"Disk report includes measured lower bounds, unavailable categories and individual action details");
        bool stopped=false;
        try {DiskOverview.Scan(drive.Substring(0,2),new CancellationToken(true));} catch(OperationCanceledException) {stopped=true;}
        Check(stopped,"Cancelled overview does not begin reading categories");

        bool differentVolume=false;
        try {DiskOverview.Scan(drive.Substring(0,2),CancellationToken.None,expectedVolume:"different");}
        catch(IOException) {differentVolume=true;}
        Check(differentVolume,"A changed volume GUID invalidates overview before category discovery");
        var opts=DiskReminders.Read(Path.Combine(root,"missing-preferences.json"));
        string oversized=Path.Combine(root,"oversized-preferences.json");
        using(var preferences=File.Create(oversized)) preferences.SetLength(Util.JsonByteLimit+1);
        var defaults=DiskReminders.Read(oversized);
        Check(!defaults.Tray && !defaults.LowSpace && !defaults.Weekly && defaults.LoadWarning!=null && defaults.LoadWarning.Contains(oversized) &&
            new FileInfo(oversized).Length==Util.JsonByteLimit+1,
            "Oversized reminder preferences leave the main window usable, report the saved file and disable reminders");
        Check(defaults.LaunchMode(true)==DesktopLaunch.Foreground && opts.LaunchMode(true)==DesktopLaunch.Exit,
            "A background request displays damaged preferences, while a valid disabled tray exits silently");
        var tray=new ReminderOptions {Tray=true};
        Check(tray.LaunchMode(true)==DesktopLaunch.Tray && tray.LaunchMode(false)==DesktopLaunch.Foreground,
            "Valid tray preferences hide only explicit background launches");
        TestWeeklyCacheBudgets(root);
        Check(!opts.Tray && !opts.LowSpace && !opts.Weekly && opts.ThresholdGiB==10 && opts.IntervalMinutes==30,
            "Disk reminders and tray are opt-in when settings are absent");
        opts.ThresholdGiB=501; opts.IntervalMinutes=0; opts.Validate(); opts.LowSpace=true;
        Check(opts.Low((10L<<30)-1) && !opts.Low(10L<<30) && !opts.Low(-1) && opts.IntervalMinutes==30,
            "Low-space reminder validates settings and uses an exact GiB threshold");
        opts.SetWeekly(true,now);
        Check(!opts.WeeklyDue(now.AddDays(7).AddTicks(-1)) && opts.WeeklyDue(now.AddDays(7)),
            "First weekly reminder waits a full week");
        string saved=Path.Combine(root,"reminders.json");
        opts.Pause(now);
        Check(!opts.CanRemind(now.AddHours(23)) && opts.CanRemind(now.AddDays(1)),
            "Snooze and delivered reminders share a 24-hour cooldown");
        Util.Save(saved,opts);
        using(var reader=File.Open(saved,FileMode.Open,FileAccess.Read,FileShare.Read)) {
            var release=System.Threading.Tasks.Task.Run(()=>{Thread.Sleep(120); reader.Dispose();});
            try {Util.Save(saved,opts);} finally {release.Wait();}
        }
        Check(File.Exists(saved) && !Directory.EnumerateFiles(root,"reminders.json.*.tmp").Any(),
            "A brief sharing conflict during atomic preference publication is retried without a leftover temporary file");
        opts=DiskReminders.Read(saved);
        Check(opts.WeeklyDue(now.AddDays(7)) && opts.QuietUntilUtc==now.AddDays(1).Ticks,"Restart preserves weekly schedule and the shared reminder pause");
        opts.SetWeekly(false,now); opts.SetWeekly(true,now.AddDays(3));
        Check(!opts.WeeklyDue(now.AddDays(7)) && opts.WeeklyDue(now.AddDays(10)),"Re-enabling weekly reminders starts a fresh week");
        string testKey=@"Software\WindowsPerformanceTests-"+Guid.NewGuid().ToString("N");
        try {
            using(var key=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testKey)) {
                DiskReminders.WriteStartup(key,true);
                string name=key.GetValueNames().Single();
                Check((string)key.GetValue(name)=="\""+System.Windows.Forms.Application.ExecutablePath+"\" --background",
                    "Opt-in startup uses the quoted current executable and tray mode");
                DiskReminders.WriteStartup(key,false);
                Check(key.ValueCount==0,"Disabling startup removes the registered test value");
                key.SetValue(name,"other");
                bool refused=false;
                try { DiskReminders.WriteStartup(key,true); } catch(IOException) { refused=true; }
                Check(refused && (string)key.GetValue(name)=="other","Startup registration preserves another command using the same name");
            }
        } finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(testKey,false); }
        File.WriteAllText(saved,"{invalid");
        Check(!DiskReminders.Read(saved).Tray && !DiskReminders.Read(saved).Weekly,"Damaged reminder preferences default to inactive");
        var weekly=CacheCatalog.WeeklyFolders(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        Check(weekly.Any(r=>r.Layout==CacheLayout.Chromium) && weekly.All(r=>r.Layout!=CacheLayout.Downloads &&
            !r.Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows)+"\\",StringComparison.OrdinalIgnoreCase)),
            "Weekly check only scans user cache locations on its target volume");
        using(var self=System.Diagnostics.Process.GetCurrentProcess()) {
            file.Folder=new CleanupFolder("fixture",baseDir,CacheLayout.Folder,self.ProcessName);
            Check(CacheCatalog.RunningNote(new[]{file,file}).Contains(self.ProcessName) && CacheCatalog.RunningNote(new FileCandidate[0])=="",
                "A cache advisory names a running cache owner only when its files are present");
        }
    }

    static void TestInterruptedRegistryCleanup(string root) {
        var fake=new FakeSystem();
        string store=Path.Combine(root,"InterruptedRegistry");
        var cleaner=new RegistryCleanup(fake,store);
        string key=RegistryCleanup.Key(RegistryCleanup.TypedPaths);
        var entries=Enumerable.Range(1,3).Select(i=>new RegistryCandidate {Category=RegistryCleanup.TypedPaths,
            Name="url"+i,Before=new RegData {Exists=true,Kind="String",Text=new string((char)('a'+i),1400)}}).ToArray();
        foreach(var item in entries) fake.Reg[key+"|"+item.Name]=item.Before;
        string snapshotHash=null;
        fake.OnWrite=n=>{
            string saved=Directory.GetFiles(cleaner.Backups,"*.json").Single();
            if(n==1) snapshotHash=Util.Hash(saved);
            if(n==2) {
                Check(Util.Hash(saved)==snapshotHash && new FileInfo(saved+".progress").Length==64+entries.Length,
                    "Registry removal checkpoints only a bounded state vector and leaves the original snapshot intact");
                throw new OperationCanceledException();
            }
        };
        bool stopped=false;
        try {cleaner.Remove(entries);} catch(OperationCanceledException) { stopped=true; }
        fake.OnWrite=null;
        string file=Directory.GetFiles(cleaner.Backups,"*.json").Single();
        var restarted=new RegistryCleanup(fake,store);
        Check(stopped && restarted.ReadBackup(file).Entries.Select(e=>e.State).SequenceEqual(new[]{"Removed","Started","Pending"}),
            "A fresh process recovers confirmed, in-flight and untouched registry rows");
        string progress=File.ReadAllText(file+".progress");
        File.Delete(file+".progress");
        Throws(()=>restarted.ReadBackup(file),"An unfinished registry snapshot requires its progress file");
        Util.SaveText(file+".progress",new string('0',64)+progress.Substring(64));
        int writes=fake.Writes;
        Throws(()=>restarted.Restore(file),"Registry recovery rejects progress from another snapshot");
        Check(fake.Writes==writes,"Mismatched progress cannot restore any values");
        Util.SaveText(file+".progress",progress);
        fake.Reg.Remove(key+"|url3");
        restarted.Restore(file);
        Check(Util.Equal(fake.ReadReg(key,"url1"),entries[0].Before) && Util.Equal(fake.ReadReg(key,"url2"),entries[1].Before) &&
            !fake.ReadReg(key,"url3").Exists && !File.Exists(file+".progress") && Util.Load<RegistryCleanupJournal>(file).Version==1,
            "Crash recovery preserves untouched rows and publishes a standalone compatible registry backup");
    }

    static void TestDiskAnalysis(string root) {
        TestActiveDirectoryScans(root);
        TestInterruptedRegistryCleanup(root);
        var observed=new CleanupFiles.FileSnapshot {Identity=new CleanupFiles.FileIdentity {Volume=7,Low=9,High=1}};
        var replacement=observed;
        replacement.Identity.High=2;
        Check(!observed.Matches(replacement),"Different upper 64 file-ID bits prevent a ReFS identity match");
        replacement=observed;replacement.Identity.Volume+=1UL<<32;
        Check(!observed.Matches(replacement) && !new CleanupFiles.FileSnapshot().Matches(new CleanupFiles.FileSnapshot()),
            "Object identity includes the full volume serial and rejects missing IDs");
        TestDiskWarnings(root);
        TestCacheDiscoveryBudgets(root);
        TestRoomyAdditions(root);
        string folder = Path.Combine(root, "SummaryFixture");
        string nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);
        string first = Path.Combine(folder, "first.bin"), last = Path.Combine(nested, "last.bin");
        File.WriteAllBytes(first, new byte[32]);
        File.WriteAllBytes(last, new byte[64]);
        DateTime activity = DateTime.UtcNow.AddDays(-100);
        File.SetLastWriteTimeUtc(first, activity.AddDays(-1));
        File.SetLastWriteTimeUtc(last, activity);
        Directory.SetLastWriteTimeUtc(nested, activity.AddDays(-2));
        Directory.SetLastWriteTimeUtc(folder, activity.AddDays(-2));
        activity = File.GetLastWriteTimeUtc(last);

        var full = SpaceUsage.Scan(folder, CancellationToken.None).Root;
        string identity=DiskMaintenance.VolumeName(Path.GetPathRoot(folder));
        Throws(()=>SpaceUsage.Scan(folder,CancellationToken.None,expectedVolume:Guid.NewGuid().ToString()),
            "Disk mapping rejects a drive letter that no longer identifies the selected volume");
        string mapText=SpaceUsage.Scan(folder,CancellationToken.None,expectedVolume:identity,volumeLabel:"selected fixture").TextReport();
        Check(mapText.Contains(identity) && mapText.Contains("selected fixture"),"Export labels the map with the captured volume identity");
        var totals = SpaceUsage.Summarize(folder, CancellationToken.None, 100, activity);
        Check(totals != null && totals.Measured && !totals.Partial && totals.Bytes == 96 &&
            totals.Bytes == full.Bytes && totals.DirectBytes == full.DirectBytes && totals.NewestUtc == full.NewestUtc,
            "Summary scan preserves measured sizes and newest nested timestamp at the age boundary");
        Check(totals.Children.Count == 0 && full.Children.Count == 1, "Only a full disk map retains its directory tree");
        Check(SpaceUsage.Summarize(folder, CancellationToken.None, 100, activity.AddMinutes(-1)) == null,
            "A recently modified nested file disqualifies the entire inactive folder");
        var partial = SpaceUsage.Summarize(folder, CancellationToken.None, 2);
        Check(partial.Partial && partial.Bytes < full.Bytes, "A bounded folder summary reports partial totals");
        string ranking = Directory.CreateDirectory(Path.Combine(root, "LargestFixture")).FullName;
        int[] lengths = Enumerable.Range(0, 83).Select(index => index % 17).ToArray();
        for (int index = 0; index < lengths.Length; index++)
            File.WriteAllBytes(Path.Combine(ranking, index.ToString("D2") + ".bin"), new byte[lengths[index]]);
        var largest = SpaceUsage.Scan(ranking, CancellationToken.None).Largest;
        Check(largest.Select(file => file.Bytes).SequenceEqual(lengths.Select(n => (long)n).OrderByDescending(n => n).Take(40)) &&
            largest.Select(file => file.Path).Distinct().Count() == 40,
            "The disk map ranks the largest forty distinct paths correctly across equal sizes and evictions");
        using (var cancelled = new CancellationTokenSource()) {
            cancelled.Cancel();
            bool stopped = false;
            try { SpaceUsage.Summarize(folder, cancelled.Token, 100); }
            catch (OperationCanceledException) { stopped = true; }
            Check(stopped, "A cancelled summary terminates before enumeration");
        }
    }
}
}
