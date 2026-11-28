using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace WindowsPerformance {
internal static class TestSettingsExtensions {
    internal static string Apply(this Engine engine,Selection[] selected,bool allowExperimental) {
        if(!(engine.Sys is FakeSystem)) throw new InvalidOperationException("Test fixture required");
        return engine.ApplyConfirmed(selected,allowExperimental,engine.Prepare(selected,allowExperimental).Digest);
    }
}
public class FakeSystem : ISystem, INvidiaProfile {
    RegData INvidiaProfile.ReadNvidia(string name) { return ReadReg("NVIDIA",name); }
    void INvidiaProfile.WriteNvidia(string name,RegData value) { WriteReg("NVIDIA",name,value); }
    public Dictionary<string,RegData> Reg=new Dictionary<string,RegData>();
    public Dictionary<string,ServiceData> Services=new Dictionary<string,ServiceData>();
    public Dictionary<string,TaskData> Tasks=new Dictionary<string,TaskData>();
    public Dictionary<string,Dictionary<string,uint>> Power=new Dictionary<string,Dictionary<string,uint>>();
    public string Current="381b4222-f694-41f0-9685-ff5bb260df2e";
    public int Writes,FailAt=-1;
    internal Action<int> OnWrite;
    void Tick(){Writes++;if(OnWrite!=null) OnWrite(Writes);if(Writes==FailAt)throw new IOException("Injected write failure");}
    static T Copy<T>(T value){return Util.Json().Deserialize<T>(Util.Json().Serialize(value));}
    public FakeSystem(){Power[Current]=new Dictionary<string,uint>();}
    public RegData ReadReg(string p,string n){RegData r;return Reg.TryGetValue(p+"|"+n,out r)?Copy(r):new RegData();}
    public string[] RegistrySubkeys(string p) {
        string prefix=p+"\\";
        return Reg.Keys.Where(k=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
            .Select(k=>k.Substring(prefix.Length).Split('\\','|')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    internal readonly HashSet<string> ReadOnlyKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool CanRemoveRegistryValue(string path) {return !ReadOnlyKeys.Contains(path);}
    public string[] RegistryNames(string p){return Reg.Keys.Where(k=>k.StartsWith(p+"|",StringComparison.Ordinal)).Select(k=>k.Substring(p.Length+1)).ToArray();}
    public void WriteReg(string p,string n,RegData r){Tick();if(r.Exists)Reg[p+"|"+n]=Copy(r);else Reg.Remove(p+"|"+n);
        if(n=="DelayedAutoStart" && p.StartsWith(@"HKLM:\SYSTEM\CurrentControlSet\Services\")){string name=p.Substring(p.LastIndexOf('\\')+1);if(Services.ContainsKey(name))Services[name].Delayed=Copy(r);}
    }
    public ServiceData ReadService(string n){ServiceData s;return Services.TryGetValue(n,out s)?Copy(s):new ServiceData();}
    public void SetServiceStart(string n,int start,bool? delayed){Tick();Services[n].Start=start;if(start==2 && delayed.HasValue)Services[n].Delayed=new RegData{Exists=true,Kind="DWord",Number=delayed.Value?1:0};}
    public void SetServiceRunning(string n,bool running){Tick();if(running&&Services[n].Start==4)throw new IOException("Disabled service");Services[n].Running=running;}
    public TaskData ReadTask(string p){TaskData t;return Tasks.TryGetValue(p,out t)?Copy(t):new TaskData();}
    public void SetTask(string p,bool enabled){Tick();Tasks[p].Enabled=enabled;}
    public int ActivePowerReads;
    public string ActivePower(){ActivePowerReads++;return Current;}
    public uint ReadPower(string a,string b,string c,bool dc){uint n;return Power[a].TryGetValue((dc?"DC|":"")+b+"|"+c,out n)?n:(c=="bc5038f7-23e0-4960-96da-33abaf5935ec"?100u:0u);}
    public void ClonePower(string a,string b){Tick();Power[b]=new Dictionary<string,uint>(Power[a]);}
    public void SetPower(string a,string b,string c,uint n,bool dc){Tick();Power[a][(dc?"DC|":"")+b+"|"+c]=n;}
    public void ActivatePower(string a){Tick();if(!Power.ContainsKey(a))throw new IOException("Missing scheme");Current=a;}
    public void DeletePowerIfExists(string a){Tick();Power.Remove(a);}
}
public static partial class Tests {
    static void TestComputerInfo() {
        var os=new Dictionary<string,object>{{"Caption","Windows 11 Pro"},{"BuildNumber","26100"},{"TotalVisibleMemorySize",15UL<<20}};
        var cpu=new Dictionary<string,object>{{"Name","Test CPU"},{"NumberOfCores",8},{"NumberOfLogicalProcessors",16}};
        var ram=new Dictionary<string,object>{{"Capacity",8UL<<30},{"PartNumber"," DIMM-8 "},{"SMBIOSMemoryType",26}};
        var integrated=new Dictionary<string,object>{{"Name","Integrated"},{"PNPDeviceID","A"}};
        var discrete=new Dictionary<string,object>{{"Name","Discrete"},{"PNPDeviceID","B"},{"DriverVersion","1.2"}};
        Func<string,IEnumerable<IDictionary<string,object>>> query=statement=>{
            if(statement.EndsWith("Win32_OperatingSystem")) return new[]{os};
            if(statement.EndsWith("Win32_Processor")) return new[]{cpu,cpu};
            if(statement.EndsWith("Win32_PhysicalMemory")) return new[]{ram,ram};
            return new[]{integrated,discrete};
        };
        var snapshot=ComputerInfo.Read(query,id=>id=="B" ? 24UL<<30 : 0UL,key=>key=="UBR"?"123":"24H2");
        Check(snapshot.Summary[1]=="2 × Test CPU" && snapshot.Details.Any(row=>row[0]=="CPU 2" && row[2]=="16"),
            "Identical CPU packages retain separate core and thread records");
        Check(snapshot.Summary[2].Contains("16 ГиБ") && snapshot.Details.Any(row=>row[0]=="RAM 2" && row[2]=="DIMM-8") &&
            snapshot.Details.Any(row=>row[0]=="RAM" && row[2]=="15 ГиБ"),"Installed modules and OS-visible memory are distinguished");
        Check(snapshot.Summary[3]=="Integrated; Discrete · 24 ГиБ" && snapshot.Details.Any(row=>row[0]=="GPU 1" && row[2]=="Нет данных") &&
            snapshot.Details.Any(row=>row[2]=="26100.123"),"All GPUs, 64-bit driver memory and OS build revision are retained");
        var partial=ComputerInfo.Read(statement=>{
            if(statement.EndsWith("Win32_PhysicalMemory")) throw new UnauthorizedAccessException("fixture");
            if(statement.EndsWith("Win32_VideoController")) return new IDictionary<string,object>[0];
            return query(statement);
        },id=>0,key=>"");
        Check(partial.Summary[0]=="Windows 11 Pro" && partial.Summary[2]=="15 ГиБ видит ОС" && partial.Summary[3]=="Нет данных" &&
            partial.Details.Any(row=>row[0]=="RAM" && row[1]=="Ошибка чтения"),"Unavailable WMI sources preserve other sections and label the memory fallback");
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
    static extern bool CreateHardLink(string name,string existing,IntPtr security);
    static int passed;
    static readonly StringBuilder log=new StringBuilder();
    static void Check(bool yes,string name){if(!yes)throw new Exception("FAILED: "+name);passed++;log.AppendLine("PASS: "+name);}
    static void Throws(Action action,string name){bool caught=false;try{action();}catch{caught=true;}Check(caught,name);}
    static Selection Pick(string id,string value){return new Selection{Id=id,Value=value};}
    static void TestReviewedSettings(string root,Option[] options) {
        var fake=new FakeSystem();
        var engine=new Engine(fake,Path.Combine(root,"ReviewedSettings"),options);
        Option toggle=engine.Get("transparency");
        string key=toggle.Path+"|"+toggle.Name;
        fake.Reg[key]=new RegData{Exists=true,Kind="DWord",Number=0};
        var selected=new[]{Pick("menus","125"),Pick(toggle.Id,"0")};
        var preview=engine.Prepare(selected,false);
        Check(preview.Text.Contains("Уже совпадает"),"Preview identifies a selected setting that will be skipped");
        var request=Util.Json().Deserialize<Request>(Util.Json().Serialize(new Request{Selected=selected,PreviewDigest=preview.Digest}));
        fake.Reg[key].Number=1;
        Throws(()=>engine.ApplyConfirmed(request.Selected,false,request.PreviewDigest),"A formerly matching setting invalidates the complete confirmed batch");
        Check(fake.Writes==0 && engine.Latest()==null,"A stale preview performs no writes and publishes no recovery journal");
        Throws(()=>engine.ApplyConfirmed(selected,false,null),"An apply request without a preview is rejected");
        preview=engine.Prepare(selected,false);
        fake.Reg[key].Number=2;
        Throws(()=>engine.ApplyConfirmed(selected,false,preview.Digest),"A changed baseline is detected even when the setting still needs applying");
        engine.ApplyConfirmed(selected,false,engine.Prepare(selected,false).Digest);
        Check(fake.Writes==2 && engine.Latest()!=null,"A fresh preview applies the exact confirmed batch");
        foreach(bool dc in new[]{false,true}) {
            string suffix=dc?"_dc":"";
            var min=engine.Get("cpu_min"+suffix); var max=engine.Get("cpu_max"+suffix);
            fake.Power[fake.Current][(dc?"DC|":"")+min.Path+"|"+min.Name]=55;
            fake.Power[fake.Current][(dc?"DC|":"")+max.Path+"|"+max.Name]=75;
            int writes=fake.Writes;
            Throws(()=>engine.Prepare(new[]{Pick(min.Id,"90")},false),"Inherited upper CPU bound is enforced for "+(dc?"DC":"AC"));
            Throws(()=>engine.Prepare(new[]{Pick(max.Id,"50")},false),"Inherited lower CPU bound is enforced for "+(dc?"DC":"AC"));
            var valid=new[]{Pick(min.Id,"75")};
            preview=engine.Prepare(valid,false);
            string upperKey=(dc?"DC|":"")+max.Path+"|"+max.Name;
            fake.Power[fake.Current][upperKey]=80;
            Throws(()=>engine.ApplyConfirmed(valid,false,preview.Digest),"A changed inherited CPU bound requires a new preview");
            fake.Power[fake.Current][upperKey]=75;
            string before=fake.Current;
            fake.Current=Guid.NewGuid().ToString();
            fake.Power[fake.Current]=new Dictionary<string,uint>(fake.Power[before]);
            Throws(()=>engine.ApplyConfirmed(valid,false,preview.Digest),"A changed active power scheme requires a new preview");
            Check(fake.Writes==writes,"Rejected power plans do not clone or activate a scheme");
        }

        string blocked=Path.Combine(root,"not-a-report-directory");
        string output;
        Check(!Program.ValidArguments(new[]{"--report"},out output) && output==null &&
            !Program.ValidArguments(new[]{"--scan-report","C:"," "},out output) && output==null &&
            !Program.ValidArguments(new[]{"--unknown"},out output),
            "Invalid command lines terminate before opening a window or writing a report");
        Check(Program.ValidArguments(new[]{"--scan-report","C:","disk report.txt"},out output) && output=="disk report.txt" &&
            Program.ValidArguments(new[]{"--render","interface.png"},out output) && output=="interface.png",
            "Diagnostic errors are routed to the explicit output selected by the caller");
        File.WriteAllText(blocked,"fixture");
        var error=new StringWriter();
        Check(Program.ReportFailure(Path.Combine(blocked,"report.txt"),new IOException("original export error"),error)==1 &&
            error.ToString().Contains("original export error"),"Report and sidecar failure preserve the original message and exit code");
    }
    static void TestMaintenance(string root) {
        string temp=Path.Combine(root,"CleanupFixture");
        Directory.CreateDirectory(temp);
        string old=Path.Combine(temp,"old.tmp"), recent=Path.Combine(temp,"recent.tmp"),
            replaced=Path.Combine(temp,"replaced.tmp"), locked=Path.Combine(temp,"locked.tmp"),
            readOnly=Path.Combine(temp,"readonly.tmp"), outside=Path.Combine(root,"outside.tmp");
        DateTime oldTime=DateTime.UtcNow.AddDays(-14), cutoff=DateTime.UtcNow.AddDays(-7);
        foreach(string file in new[]{old,recent,replaced,locked,readOnly,outside}) {
            File.WriteAllText(file,"fixture");
            if(file!=recent) File.SetLastWriteTimeUtc(file,oldTime);
        }
        File.SetAttributes(readOnly,FileAttributes.ReadOnly);
        try {
            var folder=new CleanupFolder("Fixture",temp);
            FileScan preview=CleanupFiles.Scan(new[]{folder},cutoff);
            Check(preview.Files.Select(f=>f.Path).OrderBy(x=>x).SequenceEqual(new[]{old,replaced,locked}.OrderBy(x=>x)),
                "File preview selects only old eligible files. " + preview.Result.Summary("Found"));
            Check(File.Exists(old)&&File.Exists(replaced)&&File.Exists(locked),"File preview leaves candidates intact");
            File.Move(replaced,replaced+".moved");
            File.Copy(replaced+".moved",replaced);
            File.SetLastWriteTimeUtc(replaced,oldTime);
            preview.Files.Add(new FileCandidate{Folder=folder,Path=outside});
            using(File.Open(locked,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                var result=CleanupFiles.Remove(preview.Files.ToArray(),cutoff,new[]{folder});
                Check(result.Completed==1&&result.Skipped==3,"Handle deletion skips changed, locked and out-of-scope files. "+result.Summary("Removed"));
            }
            Check(!File.Exists(old)&&File.Exists(recent)&&File.Exists(replaced)&&File.Exists(locked)&&File.Exists(outside),
                "Only the unchanged previewed file was removed");
            Check(CleanupFiles.Remove(CleanupFiles.Scan(new[]{folder},cutoff).Files.ToArray(),cutoff).Completed==0 &&
                File.Exists(locked),"Production removal rejects roots outside the built-in catalog");
        } finally { File.SetAttributes(readOnly,FileAttributes.Normal); }

        var fake=new FakeSystem();
        var registry=new RegistryCleanup(fake,Path.Combine(root,"Maintenance"));
        string run=RegistryCleanup.Key(RegistryCleanup.Startup), history=RegistryCleanup.Key(RegistryCleanup.TypedPaths);
        string missing=Path.Combine(temp,"missing test.exe"), present=Path.Combine(temp,"present.exe");
        File.WriteAllText(present,"fixture");
        string broken="\""+missing+"\" --flag";
        Check(RegistryCleanup.MissingExecutable(broken),"Missing absolute executable is detected");
        Check(!RegistryCleanup.MissingExecutable("\""+present+"\"")&&!RegistryCleanup.MissingExecutable(@"%TEMP%\missing.exe")&&
            !RegistryCleanup.MissingExecutable(@"\\server\share\missing.exe")&&!RegistryCleanup.MissingExecutable(@"C:\Program Files\Missing.exe")&&
            !RegistryCleanup.MissingExecutable(Path.Combine(temp,"missing.exe")+" /flag"),
            "Present, ambiguous, environment-dependent and remote startup commands are excluded");
        fake.Reg[run+"|Orphan"]=new RegData{Exists=true,Kind="ExpandString",Text=broken};
        fake.Reg[run+"|Existing"]=new RegData{Exists=true,Kind="String",Text="\""+present+"\""};
        fake.Reg[history+"|url1"]=new RegData{Exists=true,Kind="String",Text=@"C:\old-folder"};
        fake.Reg[history+"|url2"]=new RegData{Exists=true,Kind="String",Text=@"C:\another-folder"};
        fake.Reg[history+"|Other"]=new RegData{Exists=true,Kind="String",Text="preserve"};
        var entries=registry.Scan(new[]{RegistryCleanup.Startup,RegistryCleanup.TypedPaths});
        Check(entries.Length==3&&fake.Writes==0,"Registry preview is read-only and limited to supported HKCU values");
        fake.Reg[history+"|url2"].Text="changed after scan";
        registry.Remove(entries);
        string backup=Directory.GetFiles(registry.Backups,"*.json").Single();
        var saved=Util.Load<RegistryCleanupJournal>(backup);
        Check(saved.Entries.Single(x=>x.Name=="Orphan").State=="Removed"&&saved.Entries.Single(x=>x.Name=="url2").State=="Pending",
            "Registry journal distinguishes removed values from changed values");
        Check(!fake.ReadReg(run,"Orphan").Exists&&fake.ReadReg(run,"Existing").Exists&&fake.ReadReg(history,"url2").Text=="changed after scan",
            "Registry cleanup rechecks scanned values and keeps unrelated values");
        fake.Reg[history+"|url1"]=new RegData{Exists=true,Kind="String",Text="conflict"};
        registry.Restore(backup);
        Check(fake.ReadReg(run,"Orphan").Kind=="ExpandString"&&fake.ReadReg(run,"Orphan").Text==broken&&fake.ReadReg(history,"url1").Text=="conflict",
            "Registry restore preserves value types and does not overwrite a conflict");
        fake.Reg.Remove(history+"|url1");
        registry.Restore(backup);
        Check(fake.ReadReg(history,"url1").Text==@"C:\old-folder","Registry restore can retry a previously conflicting value");
        saved.Entries[0].Category="Arbitrary";Util.Save(backup,saved);
        Throws(()=>registry.Restore(backup),"Registry backup outside the supported category list rejected");

        string stable=DiskMaintenance.VolumeName(Path.GetPathRoot(root));
        Check(DiskMaintenance.Arguments(stable,stable,false,false)==stable+" /A /V","Disk analysis uses the read-only defrag mode");
        Check(DiskMaintenance.Arguments(stable,stable,true,true)==stable+" /O /V /H","Disk optimization delegates media selection to Windows");
        string anotherVolume=@"\\?\Volume"+Guid.NewGuid().ToString("B")+@"\";
        Throws(()=>DiskMaintenance.Arguments(stable,anotherVolume,true,false),"Reassigned drive letter rejects optimization");
        Throws(()=>DiskMaintenance.Arguments("C: /C","C: /C",true,false),"Disk arguments reject extra switches and all-volume actions");
        var command=DiskMaintenance.CleanupCommand("d:");
        Check(command.FileName==Path.Combine(Environment.SystemDirectory,"cleanmgr.exe") && command.Arguments=="/d D" &&
            !command.UseShellExecute,"Disk cleanup opens the interactive Windows tool on one drive");
        Throws(()=>DiskMaintenance.CleanupCommand("C: /sagerun:1"),"Disk cleanup rejects additional arguments");
        TestSpaceUsage(root);
        TestDiskReview(root);
    }

    static void TestDiskReview(string root) {
        var token=System.Threading.CancellationToken.None;
        string basis=Path.Combine(root,"ReviewFixture");
        string firefox=Path.Combine(basis,"Firefox");
        string cache=Path.Combine(firefox,@"test.default\cache2\entries");
        Directory.CreateDirectory(cache);
        string cached=Path.Combine(cache,"entry");
        string login=Path.Combine(firefox,@"test.default\logins.json");
        File.WriteAllText(cached,"cache"); File.WriteAllText(login,"private");
        DateTime now=DateTime.UtcNow, old=now.AddDays(-45);
        File.SetLastWriteTimeUtc(cached,old); File.SetLastWriteTimeUtc(login,old);
        var rule=new CleanupFolder("Firefox",firefox,CacheLayout.Firefox);
        var scan=CleanupFiles.Scan(new[]{rule},now.AddDays(-7),token);
        Check(scan.Files.Count==1 && scan.Files[0].Path==cached && File.Exists(login),"Firefox preview excludes login data");
        Check(!rule.AllowsRoot(Path.GetDirectoryName(login)) && rule.AllowsRoot(cache),"Firefox cleanup scope is the profile HTTP cache");
        var chromium=new CleanupFolder("Chromium",basis,CacheLayout.Chromium);
        Check(chromium.AllowsRoot(Path.Combine(basis,@"Guest Profile\Code Cache")) &&
            chromium.AllowsRoot(Path.Combine(basis,@"Profile 7\GPUCache")) && chromium.AllowsRoot(Path.Combine(basis,"ShaderCache")) &&
            !chromium.AllowsRoot(Path.Combine(basis,@"Default\Local Storage")),"Chromium cache rules exclude profile storage");
        string stamp=Path.Combine(basis,"Downloads");
        Directory.CreateDirectory(stamp);
        string installer=Path.Combine(stamp,"setup.exe"), fresh=Path.Combine(stamp,"new.exe");
        foreach(string path in new[]{installer,fresh}) { File.WriteAllText(path,"fixture"); File.SetLastWriteTimeUtc(path,old); }
        File.SetCreationTimeUtc(installer,old);
        var downloads=new CleanupFolder("Загрузки",stamp,CacheLayout.Downloads);
        var preview=CleanupFiles.Scan(new[]{downloads},now.AddDays(-7),token);
        Check(preview.Files.Count==1 && preview.Files.Single().Path==installer,"Downloads preview excludes newly created copies with old modification dates");
        var info=preview.Files[0].Info;
        Check(CleanupFiles.DownloadKind(stamp,Path.Combine(stamp,@"portable\app.exe"),info,now)==null,"Nested portable executables excluded");
        long ft=old.ToFileTimeUtc();
        info.SizeLow=250*1024*1024; info.AccessedHigh=(uint)(ft>>32); info.AccessedLow=unchecked((uint)ft);
        Check(CleanupFiles.DownloadKind(stamp,Path.Combine(stamp,"movie.bin"),info,now)!=null,"Old 250 MiB download qualifies");
        ft=now.ToFileTimeUtc(); info.AccessedHigh=(uint)(ft>>32); info.AccessedLow=unchecked((uint)ft);
        Check(CleanupFiles.DownloadKind(stamp,Path.Combine(stamp,"movie.bin"),info,now)==null,"Recently used large downloads are protected");
        Check(!DiskReview.SafeDownloads(Path.GetPathRoot(root)) && !DiskReview.SafeDownloads(Environment.SystemDirectory),
            "Redirected Downloads cannot authorize cleanup of drive or Windows roots");
        File.SetCreationTimeUtc(installer,now);
        Check(CleanupFiles.Remove(preview.Files.ToArray(),now.AddDays(-7),new[]{downloads}).Completed==0 && File.Exists(installer),
            "Changed download is rejected after preview");
        var known=new HashSet<string>{"myeditor"};
        Check(AppDataReview.LocationName("\"C:\\Apps\\Fixture\\\"")=="Fixture" &&
            AppDataReview.LocationName("bad|data")=="bad|data","Unusual uninstall metadata is treated as text without breaking AppData analysis");
        Check(!AppDataReview.UnknownName("MyEditor Settings",known) && !AppDataReview.UnknownName("Microsoft",known) &&
            !AppDataReview.UnknownName("WindowsPerformanceV2",known) && AppDataReview.UnknownName("OldFixtureVendor",known),
            "Installed names, Windows and backup folders are excluded from AppData suggestions");
        string acf=Path.Combine(basis,"appmanifest_123.acf");
        string manifest="\"appid\" \"123\" \"name\" \"Fixture\" \"installdir\" \"Sample\" \"LastPlayed\" \"0\" \"SizeOnDisk\" \"2147483648\"";
        Check(SteamStorage.Parse(acf,manifest,now).Id=="123" && SteamStorage.Parse(acf,manifest.Replace("Sample",@"..\other"),now)==null &&
            SteamStorage.Parse(acf,manifest.Replace("123","456"),now)==null && SteamStorage.Parse(acf,manifest.Replace("LastPlayed","Other"),now)==null,
            "Steam preview binds app ID to manifest and rejects unsafe or incomplete metadata");
        var plan=new DiskPlan(Path.GetPathRoot(root),DiskScope.Caches,now.AddDays(-7));
        var row=new DiskItem{Title="Sample",Path=cached,Action=DiskAction.File};
        plan.Items.Add(row);
        Throws(()=>plan.CheckSelection(new DiskItem[0]),"Empty cleanup plans are rejected");
        Throws(()=>plan.CheckSelection(new[]{new DiskItem()}),"Unpreviewed rows are rejected");
        Throws(()=>plan.CheckSelection(new[]{row,row}),"Duplicate selections are rejected");
        var system=new DiskItem{Action=DiskAction.WindowsDialog}; plan.Items.Add(system);
        Throws(()=>plan.CheckSelection(new[]{row,system}),"System actions cannot be mixed with file deletion");
        plan.CheckSelection(new[]{row});
        Check(File.Exists(cached),"Validating the selected disk plan is read-only");
        string app=Path.Combine(basis,"AppDataFixture");
        Directory.CreateDirectory(app);
        string big=Path.Combine(app,"big.dat"), keep=Path.Combine(app,"keep.txt");
        using(var stream=new FileStream(big,FileMode.CreateNew,FileAccess.Write,FileShare.None))stream.SetLength(50L*1024*1024);
        File.WriteAllText(keep,"keep");
        DateTime idle=now.AddDays(-120);
        File.SetLastWriteTimeUtc(big,idle);File.SetLastWriteTimeUtc(keep,idle);Directory.SetLastWriteTimeUtc(app,idle);
        Check(AppDataReview.MeasureCandidate(app,token)!=null && AppDataReview.Inspect(app,known,token)==null,
            "An old 50 MiB fixture qualifies by size and age but cannot authorize a folder outside AppData");
        var appRule=new CleanupFolder("Тестовая папка",app);
        var appFiles=CleanupFiles.Scan(new[]{appRule},now.AddDays(-90),token);
        File.SetLastWriteTimeUtc(keep,now);
        Check(AppDataReview.MeasureCandidate(app,token)==null && File.Exists(big),"New activity in an unselected sibling invalidates the folder");
        File.SetLastWriteTimeUtc(keep,idle);Directory.SetLastWriteTimeUtc(app,idle);
        Check(AppDataReview.MeasureCandidate(app,token)!=null && appFiles.Files.Count==2,"Old inactive folder can be previewed again");
        var removal=CleanupFiles.Remove(new[]{appFiles.Files.Single(f=>f.Path==big)},now.AddDays(-90),new[]{appRule});
        Check(removal.Completed==1 && removal.RemovedBytes==50L*1024*1024 && !File.Exists(big) && File.Exists(keep),
            "File-level AppData cleanup retains the unselected sibling and reports logical bytes removed");
    }

    static void TestSpaceUsage(string root) {
        string data=Path.Combine(root,"BrowserFixture");
        var browser=new CleanupFolder("Browser fixture",data,CacheLayout.Chromium);
        var allow=new[]{browser};
        var expected=new List<string>();
        foreach(string profile in new[]{"Default","Profile 2","Guest Profile","Profile 1 extra"}) {
            string cache=Path.Combine(data,profile,@"Cache\Cache_Data");
            Directory.CreateDirectory(cache);
            string cached=Path.Combine(cache,"old.bin");
            File.WriteAllText(cached,"cache");
            File.SetLastWriteTimeUtc(cached,DateTime.UtcNow.AddDays(-30));
            string saved=Path.Combine(data,profile,"Bookmarks");
            File.WriteAllText(saved,"fixture");
            File.SetLastWriteTimeUtc(saved,DateTime.UtcNow.AddDays(-30));
            if(profile=="Default"||profile=="Profile 2"||profile=="Guest Profile")expected.Add(cached);
        }
        DateTime cutoff=DateTime.UtcNow.AddDays(-7);
        var scan=CleanupFiles.Scan(allow,cutoff);
        Check(scan.Files.Select(f=>f.Path).OrderBy(x=>x).SequenceEqual(expected.OrderBy(x=>x)),
            "Browser preview is restricted to Cache_Data inside recognized profiles");
        Throws(()=>CleanupFiles.CanonicalPath(Path.Combine(data,"Default","..","other")),"Cleanup rejects parent traversal before normalization");
        Throws(()=>CleanupFiles.CanonicalPath(Path.Combine(data,"alias.")),"Cleanup rejects names Win32 would normalize");
        string protectedDir=Path.Combine(data,"Default")+Path.DirectorySeparatorChar;
        Check(CleanupFiles.Protected(protectedDir,new[]{protectedDir}) &&
            CleanupFiles.Protected(expected[0],new[]{protectedDir}) &&
            !CleanupFiles.Protected(protectedDir.TrimEnd('\\')+"Other",new[]{protectedDir}),
            "Redirected personal folders are protected by component boundaries");
        var personal = CleanupFiles.PersonalFolders();
        Check(personal.Length > 0 && personal.All(p => {
            string folder = p.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return CleanupFiles.Protected(folder,personal) && CleanupFiles.Protected(Path.Combine(folder,"sample.tmp"),personal);
        }), "Windows known folders and their children are protected using the production prefix list");
        string downloadsPath = CleanupFiles.DownloadsPath();
        var knownDownload = new CleanupFolder("Known folder fixture",Path.Combine(downloadsPath,"WindowsPerformance-Nonexistent-"+Guid.NewGuid().ToString("N")));
        var protectedScan = CleanupFiles.Scan(new[]{knownDownload},cutoff);
        Check(protectedScan.Files.Count == 0 && protectedScan.Result.Skipped == 1,
            "Ordinary cache scan rejects a child of the real Downloads folder before enumeration");
        Check(!browser.AllowsRoot(data) && !browser.AllowsRoot(Path.Combine(data,"Default")) &&
            !browser.AllowsRoot(Path.Combine(data,@"Default\IndexedDB")) &&
            !browser.AllowsRoot(Path.Combine(data,@"Profile 1 extra\Cache\Cache_Data")),"Browser root policy rejects profile data");
        var usage=SpaceUsage.Scan(data,System.Threading.CancellationToken.None);
        string text=usage.TextReport();
        Check(text.Contains(usage.Root.Path) && text.Contains(usage.Largest[0].Path) && text.Contains("Крупнейшие"),
            "Exported space report contains the scanned root and ranked file paths");
        Check(usage.Files==8 && usage.Root.Children.Count==4 && usage.Root.Bytes==48 &&
            usage.Root.Children.All(c=>c.Bytes==12 && c.Parent==usage.Root && c.DirectBytes==7),
            "Disk map sums nested logical sizes by folder");
        Check(usage.Largest.Count==8 && usage.Largest[0].Bytes==7 && usage.Largest[7].Bytes==5 &&
            Directory.GetFiles(data,"*",SearchOption.AllDirectories).Length==8,"Largest-file report is ordered and read-only");
        var partial=SpaceUsage.Scan(data,System.Threading.CancellationToken.None,2);
        Check(partial.Limited && partial.Root.Partial && partial.Root.Children.All(c=>!c.Measured),
            "Truncated disk maps distinguish unmeasured folders from empty folders");
        using(var cancelled=new System.Threading.CancellationTokenSource()) {
            cancelled.Cancel();
            Throws(()=>SpaceUsage.Scan(data,cancelled.Token),"Disk map honors cancellation");
            Throws(()=>CleanupFiles.Scan(allow,cutoff,cancelled.Token),"Cache analysis honors cancellation");
        }
        var removed=CleanupFiles.Remove(new[]{scan.Files.First()},cutoff,allow);
        Check(removed.Completed==1 && Directory.GetFiles(data,"Bookmarks",SearchOption.AllDirectories).Length==4 &&
            expected.Count(File.Exists)==2,"Browser cleanup removes only explicitly selected cache files");
        if(new DriveInfo(Path.GetPathRoot(data)).DriveFormat=="NTFS") {
            string candidate=expected.First(File.Exists);
            string link=Path.Combine(root,"cache-hardlink");
            Check(CreateHardLink(link,candidate,IntPtr.Zero),"NTFS hard link fixture created");
            Check(!CleanupFiles.Scan(allow,cutoff).Files.Any(f=>f.Path==candidate),"Preview excludes multiply linked cache files");
            var stale=scan.Files.Single(f=>f.Path==candidate);
            Check(CleanupFiles.Remove(new[]{stale},cutoff,allow).Completed==0 && File.Exists(candidate) && File.Exists(link),
                "Cleanup rechecks link count after preview");
        }
    }
    public static void Run(Option[] options,string report){
        string root=null;
        try{
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report)));
            root=Path.Combine(Path.GetTempPath(),"v2-test-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var fake=new FakeSystem();var e=new Engine(fake,root,options);e.CommonStartup=Path.Combine(root,"Startup");Directory.CreateDirectory(e.CommonStartup);
            Check(options.Length>=90,"At least 90 options");
            Check(options.Select(x=>x.Id).Distinct().Count()==options.Length,"Unique IDs");
            Check(options.Select(x=>x.Tab).Distinct().Count()==7,"Seven tabs");
            Check(options.Where(Engine.IsPower).Select(x=>x.Kind+"|"+x.Path+"|"+x.Name).Distinct().Count()==options.Count(Engine.IsPower),"Unique power source and setting pairs");
            foreach(Option o in options){
                o.Validate(o.Default);
                Check(o.Detail.Length>=60 && o.Choices.Length>0,"Catalog description and target: "+o.Id);
            }
            Throws(()=>e.Get("arbitrary"),"Unknown ID rejected");
            Throws(()=>e.ValidateSelections(new[]{Pick("hags","2")},false),"Experimental mode enforced by backend");
            Throws(()=>e.ValidateSelections(new[]{Pick("menus","1001")},true),"Numeric upper limit");
            Throws(()=>e.ValidateSelections(new[]{Pick("cpu_min","-1")},true),"Numeric lower limit");
            Throws(()=>e.ValidateSelections(new[]{Pick("transparency","evil")},true),"Unlisted target rejected");
            Throws(()=>e.ValidateSelections(new[]{Pick("menus","100"),Pick("menus","200")},true),"Duplicate options rejected");
            Throws(()=>e.ValidateSelections(new Selection[]{null},true),"Null selections rejected");
            Throws(()=>e.ValidateSelections(new[]{Pick("cpu_min","100"),Pick("cpu_max","50")},true),"Contradictory AC processor bounds rejected");
            Throws(()=>e.ValidateSelections(new[]{Pick("cpu_min_dc","100"),Pick("cpu_max_dc","50")},true),"Contradictory DC processor bounds rejected");
            Throws(()=>e.ValidateSelections(new[]{Pick("edge_sleep_timeout","301")},true),"Unsupported Edge sleep interval rejected");
            Check(!Util.Equal(new RegData{Exists=true,Kind="MultiString",Strings=new[]{"a; b"}},new RegData{Exists=true,Kind="MultiString",Strings=new[]{"a","b"}}),"Multi-string equality preserves element boundaries");
            var profile=new Profile{Values=new[]{Pick("menus","250")},Checked=new[]{"menus"}};
            var loaded=e.ProfileValues(profile);
            Check(loaded["menus"]=="250"&&loaded["cpu_min_dc"]==e.Get("cpu_min_dc").Default,"Old partial profile receives catalog defaults for omitted settings");
            Throws(()=>e.ProfileValues(new Profile{Values=new[]{Pick("menus","100")},Checked=new[]{"transparency"}}),"Checked profile item requires an explicit target");
            Throws(()=>e.ProfileValues(new Profile{Values=new Selection[]{null}}),"Null profile entries rejected");
            Throws(()=>e.ProfileValues(new Profile{Values=new[]{Pick("menus","1001")}}),"Profile numeric bounds validated before use");
            Throws(()=>e.ProfileValues(null),"Null profile rejected");
            Check(!e.Probe(e.Get("transparency"),"0").Done,"Missing DWORD not treated as explicit zero");
            Check(!e.Probe(e.Get("search"),"4").Available,"Missing service unavailable");
            Check(!e.Probe(e.Get("task_appraiser"),"0").Available,"Missing task unavailable");
            var trans=e.Get("transparency");
            fake.Reg[trans.Path+"|"+trans.Name]=new RegData{Exists=true,Kind="None"};
            int invalidWrites=fake.Writes;
            Throws(()=>e.Apply(new[]{Pick("menus","100"),Pick("transparency","0")},false),"Unsupported original registry type rejected before execution");
            Check(fake.Writes==invalidWrites,"Snapshot preflight rejection performs no writes to other settings");
            fake.Reg[trans.Path+"|"+trans.Name]=new RegData{Exists=true,Kind="DWord",Number=1};
            e.Apply(new[]{Pick("transparency","0"),Pick("menus","125")},false);
            Check(e.Probe(trans,"0").Done,"Applied value detected without ownership flag");
            Check(fake.ReadReg(e.Get("menus").Path,e.Get("menus").Name).Text=="125","Custom string number applied");
            string first=e.Latest();
            int writes=fake.Writes;e.Apply(new[]{Pick("transparency","0")},false);
            Check(fake.Writes==writes,"Already matching selection produces no writes");
            e.Restore(first);
            Check(fake.ReadReg(trans.Path,trans.Name).Number==1,"Existing original value restored");
            Check(!fake.ReadReg(e.Get("menus").Path,e.Get("menus").Name).Exists,"Absent original value restored to absence");
            Check(e.Latest()==null,"Restored transaction removed from active rollback stack");
            fake.FailAt=fake.Writes+2;
            Throws(()=>e.Apply(new[]{Pick("transparency","0"),Pick("menus","150")},false),"Injected failure propagated");
            Check(fake.ReadReg(trans.Path,trans.Name).Number==1,"Automatic rollback of partial change");
            Check(!fake.ReadReg(e.Get("menus").Path,e.Get("menus").Name).Exists,"Automatic rollback of pending operation");
            Check(e.Latest()==null,"Failed apply fully restored");
            fake.FailAt=-1;
            var future=e.Get("search");fake.Services[future.Path]=new ServiceData{Exists=true,Running=true,Start=2};
            writes=fake.Writes;fake.FailAt=writes+2;
            Throws(()=>e.Apply(new[]{Pick("transparency","0"),Pick("menus","150"),Pick("search","4")},false),"Failure before a planned service operation");
            Check(fake.Writes==writes+3&&fake.Services[future.Path].Running&&fake.Services[future.Path].Start==2,"Rollback never writes operations that have not started");
            fake.FailAt=-1;
            e.Apply(new[]{Pick("menus","100")},false);first=e.Latest();
            Journal pending=Util.Load<Journal>(first);pending.Status="Pending";pending.Operations[0].State="Started";Util.Save(first,pending);
            writes=fake.Writes;
            Throws(()=>e.Apply(new[]{Pick("transparency","0")},false),"Incomplete transaction blocks another apply");
            Check(fake.Writes==writes,"Incomplete transaction rejection performs no writes");
            e.Restore(first);Check(!fake.ReadReg(e.Get("menus").Path,e.Get("menus").Name).Exists,"Started operation recovered after interruption");
            e.Apply(new[]{Pick("menus","100")},false);first=e.Latest();
            pending=Util.Load<Journal>(first);pending.Version=2;pending.Status="Pending";pending.Operations[0].State="Pending";Util.Save(first,pending);
            e.Restore(first);Check(!fake.ReadReg(e.Get("menus").Path,e.Get("menus").Name).Exists,"Legacy version 2 pending journals remain recoverable");
            e.Apply(new[]{Pick("transparency","0")},false);first=e.Latest();
            e.Apply(new[]{Pick("menus","100")},false);string second=e.Latest();
            Throws(()=>e.Restore(first),"Out-of-order rollback blocked");
            e.Restore(second);e.Restore(first);
            Check(e.Latest()==null,"Stacked rollback returns original state");
            var search=e.Get("search");
            fake.Services[search.Path]=new ServiceData{Exists=true,Running=true,Start=2,Delayed=new RegData{Exists=true,Kind="DWord",Number=1}};
            fake.Reg[@"HKLM:\SYSTEM\CurrentControlSet\Services\"+search.Path+"|DelayedAutoStart"]=fake.Services[search.Path].Delayed;
            e.Apply(new[]{Pick("search","4")},false);
            Check(e.Probe(search,"4").Done,"Service disabled and stopped");
            e.Restore(e.Latest());ServiceData sd=fake.ReadService(search.Path);
            Check(sd.Start==2&&sd.Running&&sd.Delayed.Number==1,"Service running state and delayed autostart restored");
            e.Apply(new[]{Pick("search","3")},false);
            Check(fake.ReadService(search.Path).Running&&fake.ReadService(search.Path).Start==3,"Manual mode preserves currently running state");
            e.Restore(e.Latest());
            fake.Services[search.Path].Start=4;fake.Services[search.Path].Running=true;
            e.Apply(new[]{Pick("search","4")},false);e.Restore(e.Latest());
            Check(fake.ReadService(search.Path).Running&&fake.ReadService(search.Path).Start==4,"Running-disabled service baseline restored");
            var task=e.Get("task_appraiser");fake.Tasks[task.Path]=new TaskData{Exists=true,Enabled=true};
            e.Apply(new[]{Pick(task.Id,"0")},false);
            Check(e.Probe(task,"0").Done,"Scheduled task disabled");
            e.Restore(e.Latest());Check(fake.Tasks[task.Path].Enabled,"Scheduled task enabled state restored");
            fake.Tasks[task.Path].Enabled=false;
            e.Apply(new[]{Pick(task.Id,"1")},false);first=e.Latest();
            fake.Tasks.Remove(task.Path);
            Throws(()=>e.Restore(first),"A missing task does not count as a successfully restored disabled task");
            fake.Tasks[task.Path]=new TaskData{Exists=true,Enabled=true};e.Restore(first);
            string powerBefore=fake.Current;fake.Power[powerBefore]["unrelated"]=42;
            e.Apply(new[]{Pick("cpu_min","100"),Pick("cpu_max","100"),Pick("unpark","100")},true);
            Check(fake.Current!=powerBefore,"Power changes isolated in cloned plan");
            Check(fake.Power[fake.Current]["unrelated"]==42,"Unselected power values preserved");
            Check(e.Probe(e.Get("cpu_min"),"100").Done,"Actual power value detects existing configuration");
            Check(fake.Power[powerBefore].Count==1,"Original power plan unchanged");
            e.Restore(e.Latest());Check(fake.Current==powerBefore&&fake.Power.Count==1,"Power rollback restores original and deletes only created plan");
            var dc=e.Get("cpu_min_dc");
            fake.Power[powerBefore][dc.Path+"|"+dc.Name]=65;
            fake.Power[powerBefore]["DC|"+dc.Path+"|"+dc.Name]=12;
            e.Apply(new[]{Pick(dc.Id,"5")},false);
            Check(e.Probe(dc,"5").Done&&fake.ReadPower(fake.Current,dc.Path,dc.Name,false)==65,"Battery-only change preserves AC values");
            Check(fake.ReadPower(powerBefore,dc.Path,dc.Name,true)==12,"Battery-only change preserves original scheme");
            e.Restore(e.Latest());Check(fake.Current==powerBefore&&fake.Power.Count==1,"Battery-only transaction restores original scheme");
            e.Apply(new[]{Pick("cpu_min","50"),Pick(dc.Id,"25")},false);
            Check(fake.Power.Count==2&&fake.ReadPower(fake.Current,dc.Path,dc.Name,false)==50&&fake.ReadPower(fake.Current,dc.Path,dc.Name,true)==25,"Mixed AC and DC selections use one isolated scheme");
            e.Restore(e.Latest());
            int beforeInventory=fake.Writes;
            int beforePowerReads=fake.ActivePowerReads;
            InventoryReport inventory=e.Inventory(options.ToDictionary(o=>o.Id,o=>o.Default),new HashSet<string>{"menus"});
            Check(fake.ActivePowerReads==beforePowerReads+1,"One active power scheme snapshot for a full inventory");
            Check(inventory.Settings.All(item=>item.State.Available) && !inventory.Settings.Any(item=>item.Id=="sw2020") &&
                inventory.Settings.Single(x=>x.Id=="menus").Selected,"Inventory includes applicable settings and explicit selection");
            Check(Engine.InventoryText(inventory).Contains("От батареи"),"Text inventory identifies battery values");
            Check(fake.Writes==beforeInventory,"Inventory export performs no system writes");
            var invalidTargets=options.ToDictionary(o=>o.Id,o=>o.Default);
            invalidTargets["sw2020"]="invalid";
            Throws(()=>e.Inventory(invalidTargets,new HashSet<string>()),"A malformed target cannot silently disappear from an inventory export");
            var history=e.History();
            Check(history.Length>0&&history.All(x=>x.Status=="Restored"),"History includes restored transactions");
            string damaged=Path.Combine(e.Backups,"zz-damaged","journal.json");Directory.CreateDirectory(Path.GetDirectoryName(damaged));File.WriteAllText(damaged,"{");
            Check(e.History().Any(x=>x.Path==damaged&&x.Error!=null),"History reports a corrupt journal without hiding valid entries");File.Delete(damaged);
            var policy=e.Get("edge_sleep");
            fake.Reg[policy.Path+"|"+policy.Name]=new RegData{Exists=true,Kind="DWord",Number=0};
            e.Apply(new[]{Pick(policy.Id,"@default")},false);
            Check(!fake.ReadReg(policy.Path,policy.Name).Exists,"Policy override can be removed explicitly");e.Restore(e.Latest());
            Check(fake.ReadReg(policy.Path,policy.Name).Number==0,"Policy removal can be rolled back");
            var shortcut=e.Get("sw2020");string file=e.Shortcut(shortcut);File.WriteAllText(file,"fixture");
            e.Apply(new[]{Pick(shortcut.Id,"0")},false);first=e.Latest();
            Check(!File.Exists(file)&&!e.Probe(shortcut,"0").Available,"Removed startup shortcut disappears from applicable settings");
            File.WriteAllText(file,"conflict");
            Throws(()=>e.Restore(first),"Conflicting startup shortcut not overwritten");
            Check(File.ReadAllText(file)=="conflict","Conflicting shortcut contents preserved");
            File.Delete(file);e.Restore(first);Check(File.ReadAllText(file)=="fixture","Original shortcut restored after resolving conflict");
            Throws(()=>Util.Under(Path.Combine(root,"outside.json"),e.Backups),"Recovery directory boundary enforced");
            e.Apply(new[]{Pick("menus","100")},false);first=e.Latest();
            Journal journal=Util.Load<Journal>(first);journal.Operations[0].Path=@"HKLM:\SOFTWARE\Unrelated";
            Util.Save(first,journal);
            Throws(()=>e.Restore(first),"Tampered registry target rejected");
            Check(!fake.ReadReg(@"HKLM:\SOFTWARE\Unrelated","MenuShowDelay").Exists,"Tampered path never written");
            var real=new RealSystem();string key=@"HKCU:\Software\WindowsPerformanceV2_Test_"+Guid.NewGuid().ToString("N");
            try{
                real.WriteReg(key,"Keep",new RegData{Exists=true,Kind="String",Text="preserve"});
                real.WriteReg(key,"DWORD",new RegData{Exists=true,Kind="DWord",Number=4294967295});
                Check(real.ReadReg(key,"DWORD").Number==4294967295,"Native unsigned DWORD roundtrip");
                Check(real.ReadReg(key,"Keep").Text=="preserve","Native write preserves unrelated values");
                string longName=new string('x',500);
            real.WriteReg(key,longName,new RegData{Exists=true,Kind="String",Text="fixture"});
            var kinds=new Dictionary<string,RegistryValueKind>();
            real.VisitValues(key,System.Threading.CancellationToken.None,(name,kind)=>kinds.Add(name,kind));
            Check(kinds.Count==3 && kinds[longName]==RegistryValueKind.String && kinds["DWORD"]==RegistryValueKind.DWord,
                "Native streaming registry enumeration retains long names and exact types");
            using(var stop=new System.Threading.CancellationTokenSource()) {
                int visited=0;
                try {real.VisitValues(key,stop.Token,(name,kind)=>{visited++;stop.Cancel();});}
                catch(OperationCanceledException) { }
                Check(visited==1,"Streaming registry enumeration can stop inside a key");
            }
            real.WriteReg(key,"DWORD",new RegData());Check(!real.ReadReg(key,"DWORD").Exists,"Native absent-value restoration");
            }finally{using(var hive=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))hive.DeleteSubKey(key.Substring(6),false);}
            Check(!real.ReadReg(key,"Keep").Exists,"Temporary native registry fixture cleaned");
            TestReviewedSettings(root,options);
            TestCompatibility(root,options);
            TestWorkerChannel();
            TestSettingsSecurity(root,options);
            TestHistoryIsolation(root);
            TestDiskAnalysis(root);
            TestRegistryCategories(root);
        TestRegistryWithoutBackup(root);
        TestRegistrySearchScope(root);
        TestRegistryCacheCleanup(root);
            TestStartupEntries(root);
            TestComputerInfo();
            TestMaintenance(root);
            log.AppendLine("COMPLETE: "+passed+" checks passed. No system optimizations applied.");
            File.WriteAllText(report,log.ToString(),Encoding.UTF8);
        }catch(Exception ex){
            log.AppendLine(ex.ToString());
            try { File.WriteAllText(report,log.ToString(),Encoding.UTF8); }
            catch(Exception secondary) { if(!CleanupFiles.ItemError(secondary)) throw; }
            throw;
        }
        finally{if(root!=null&&Directory.Exists(root)){Util.Under(root,Path.GetTempPath());Directory.Delete(root,true);}}
    }
}
}
