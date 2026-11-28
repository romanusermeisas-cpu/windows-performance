using System;
using System.IO;
using System.Linq;
using System.Xml;

namespace WindowsPerformance {
public static partial class Tests {
    static RegData StringValue(string text) {return new RegData {Exists=true,Kind="String",Text=text};}
    static void TestRegistryCategories(string root) {
        var fake=new FakeSystem();
        var cleaner=new RegistryCleanup(fake,Path.Combine(root,"ExtraCategories"));
        string exe=Path.Combine(root,"missing fixture.exe");
        string apps=RegistryCleanup.Key(RegistryCleanup.AppPaths);
        string compat=RegistryCleanup.Key(RegistryCleanup.Compatibility);
        string history=RegistryCleanup.Key(RegistryCleanup.RemoteDesktop);
        fake.Reg[apps+@"\fixture.exe|"]=StringValue(exe);
        fake.Reg[apps+@"\configured.exe|"]=StringValue(exe);
        fake.Reg[apps+@"\configured.exe|Path"]=StringValue(root);
        fake.Reg[compat+"|"+exe]=StringValue("~ WIN8RTM");
        fake.Reg[compat+@"|\\server\share\prog.exe"]=StringValue("~ WIN8RTM");
        fake.Reg[history+"|MRU0"]=StringValue("workstation");
        fake.Reg[history+"|MRUList"]=StringValue("keep");
        string[] scope={RegistryCleanup.RemoteDesktop,RegistryCleanup.Compatibility,RegistryCleanup.AppPaths};
        var rows=cleaner.Scan(scope);
        Check(rows.Length==3 && fake.Writes==0 && rows.All(r=>r.State=="Pending"),"New categories select only eligible HKCU values, leaving siblings and remote targets alone");
        File.WriteAllText(exe,"fixture");
        cleaner.Remove(rows);
        Check(fake.ReadReg(apps+@"\fixture.exe","").Exists && fake.ReadReg(compat,exe).Exists && !fake.ReadReg(history,"MRU0").Exists,
            "Reappearing application protects both App Paths and compatibility values after preview");
        var copy=Directory.GetFiles(cleaner.Backups,"*.json").Single();
        fake.Reg[history+"|MRU0"]=StringValue("different");
        var original=cleaner.ReadBackup(copy);string fingerprint=Util.Fingerprint(original);
        var changed=cleaner.ReadBackup(copy);
        changed.Entries.Single(r=>r.Category==RegistryCleanup.RemoteDesktop).Before=StringValue("another host");
        Util.Save(copy,changed);
        Throws(()=>cleaner.Restore(copy,fingerprint),"Replacement of a registry backup after confirmation invalidates restoration");
        Util.Save(copy,original);
        cleaner.Restore(copy,fingerprint);
        Check(fake.ReadReg(history,"MRU0").Text=="different","Restoring RDP history preserves a newer connection");
        File.Delete(exe);
        rows=cleaner.Scan(new[]{RegistryCleanup.AppPaths,RegistryCleanup.Compatibility});
        cleaner.Remove(rows);
        Check(!fake.ReadReg(apps+@"\fixture.exe","").Exists && !fake.ReadReg(compat,exe).Exists && fake.ReadReg(apps+@"\configured.exe","Path").Exists,
            "App Paths cleanup removes only the selected default value and keeps other registrations intact");
        string second=Directory.GetFiles(cleaner.Backups,"*.json").Single(p=>p!=copy);
        fake.Reg[apps+@"\fixture.exe|Path"]=StringValue(root);
        cleaner.Restore(second);
        Check(!fake.ReadReg(apps+@"\fixture.exe","").Exists,"A newly configured App Paths key keeps its own registration on restore");
        fake.Reg.Remove(apps+@"\fixture.exe|Path");
        cleaner.Restore(second);
        Check(fake.ReadReg(apps+@"\fixture.exe","").Text==exe && fake.ReadReg(compat,exe).Text=="~ WIN8RTM",
            "Both new stale-application categories restore their exact original data");
        var bad=new RegistryCandidate {Category=RegistryCleanup.AppPaths,Name=@"nested\outside.exe",Before=StringValue(exe)};
        Throws(()=>cleaner.Remove(new[]{bad}),"Nested App Paths names are rejected before publication");
    }
    static void TestRegistryWithoutBackup(string root) {
        var fake=new FakeSystem();
        var cleaner=new RegistryCleanup(fake,Path.Combine(root,"WithoutBackup"));
        string history=RegistryCleanup.Key(RegistryCleanup.TypedPaths),run=RegistryCleanup.Key(RegistryCleanup.Startup);
        string exe=Path.Combine(root,"returning-app.exe");
        fake.Reg[run+"|Returning"]=StringValue("\""+exe+"\"");
        fake.Reg[history+"|url1"]=StringValue("changed later");
        fake.Reg[history+"|url2"]=StringValue("selected");
        fake.Reg[history+"|url3"]=StringValue("unselected");
        var selected=cleaner.Scan(new[]{RegistryCleanup.TypedPaths,RegistryCleanup.Startup}).Where(r=>r.Name!="url3").ToArray();
        fake.Reg[history+"|url1"]=StringValue("newer");
        File.WriteAllText(exe,"fixture");
        string result=cleaner.Remove(selected,saveBackup:false);
        Check(fake.Writes==1 && !fake.ReadReg(history,"url2").Exists && fake.ReadReg(history,"url1").Text=="newer" &&
            fake.ReadReg(history,"url3").Exists && fake.ReadReg(run,"Returning").Exists,
            "Backup-free cleanup checks the preview value and target again and preserves unselected values");
        Check(!Directory.Exists(cleaner.Backups) && result.Contains("Очистка без резервной копии") && result.Contains("Пропущено: 2"),
            "Backup-free cleanup reports skipped values without creating backup storage");
        var diagnostic=new RegistryCandidate {Category="Services",Name="ImagePath",Before=StringValue(exe)};
        Throws(()=>cleaner.Remove(new[]{diagnostic},saveBackup:false),"Backup-free mode rejects diagnostic-only registry entries");

        // An explicitly requested backup must succeed before the first deletion.
        string blocked=Path.Combine(root,"blocked-backup-store");
        File.WriteAllText(blocked,"fixture");
        var withoutStorage=new RegistryCleanup(fake,blocked);
        var one=withoutStorage.Scan(new[]{RegistryCleanup.TypedPaths}).Where(r=>r.Name=="url3").ToArray();
        Throws(()=>withoutStorage.Remove(one),"Failure to save a requested backup aborts cleanup");
        Check(fake.Writes==1 && fake.ReadReg(history,"url3").Exists,"Failure to save never silently switches to backup-free deletion");
        withoutStorage.Remove(one,saveBackup:false);
        Check(fake.Writes==2 && !fake.ReadReg(history,"url3").Exists,"Explicit backup-free deletion works with unavailable backup storage");
    }

    static void TestRegistrySearchScope(string root) {
        var fake=new FakeSystem();
        var cleaner=new RegistryCleanup(fake,Path.Combine(root,"Registry search"));
        string[] ids=RegistryCleanup.Rules.Select(r=>r.Id).ToArray();
        string[] excluded={"SharedDlls","Extensions","ComClasses","TypeLibraries","Applications","Fonts","Help","Installer","Obsolete","Sounds","Services"};
        Check(ids.Length==7 && !ids.Intersect(excluded).Any() && ids.All(id=>RegistryCleanup.Key(id).StartsWith(@"HKCU:\")),
            "All search scopes describe removable values of the current user");
        string run=RegistryCleanup.Key(RegistryCleanup.Startup),history=RegistryCleanup.Key(RegistryCleanup.TypedPaths);
        string shared=@"HKLM:\Software\Classes\CLSID\{12345678-1234-1234-1234-123456789ABC}\InprocServer32";
        fake.Reg[shared+"|"]=StringValue(Path.Combine(root,"missing.dll"));
        string command="\""+Path.Combine(root,"missing app.exe")+"\" /start";
        fake.Reg[run+"|Missing"]=StringValue(command);
        fake.Reg[run+"Once|Installer"]=StringValue(command);
        var token=System.Threading.CancellationToken.None;
        var warnings=new MaintenanceResult();
        var rows=cleaner.Find(ids.Concat(ids).ToArray(),warnings,token);
        Check(rows.Length==1 && rows[0].Name=="Missing" && fake.Writes==0,
            "All scopes skip missing COM and RunOnce registrations and emit the verified Run value only once");
        fake.ReadOnlyKeys.Add(run);
        Check(cleaner.Find(new[]{RegistryCleanup.Startup},warnings,token).Length==0,"Read-only values are excluded at discovery");
        cleaner.Remove(rows,false);
        Check(fake.Writes==0 && fake.ReadReg(run,"Missing").Exists,"Losing write access after search also blocks removal");
        fake.ReadOnlyKeys.Clear();
        var bad=new RegistryCandidate {Category="ComClasses",Name="server",Before=StringValue(command)};
        Throws(()=>cleaner.Remove(new[]{bad},false),"Out-of-scope system registrations cannot enter the removal engine");
        Check(fake.Writes==0 && fake.ReadReg(shared,"").Exists,"Search and rejected removal preserve the COM registration");
        for(int i=1;i<=450;i++) fake.Reg[history+"|url"+i]=StringValue("fixture");
        rows=cleaner.Find(new[]{RegistryCleanup.TypedPaths,RegistryCleanup.Startup},warnings,token);
        Check(rows.Length==451 && rows.Last().Category==RegistryCleanup.Startup,"Large searches include later categories beyond the 300-value confirmation limit");
        Throws(()=>cleaner.Find(ids,warnings,new System.Threading.CancellationToken(true)),"Cancellation stops a registry search before publishing results");
        string label="\"%LOCALAPPDATA%\\wp-fixture-"+Guid.NewGuid().ToString("N")+".exe\" /start";
        fake.Reg[run+"|Expanded"]=new RegData{Exists=true,Kind="ExpandString",Text=label};
        fake.Reg[run+"|Literal"]=StringValue(label);
        fake.Reg[run+"|Unknown"]=new RegData{Exists=true,Kind="ExpandString",Text=label.Replace("LOCALAPPDATA","UNKNOWN")};
        fake.Reg[run+"|Traversal"]=new RegData{Exists=true,Kind="ExpandString",Text=label.Replace("\\wp-fixture","\\..\\wp-fixture")};
        fake.Reg[run+"|AbsentParentThenDevice"]=StringValue("\""+Path.Combine(root,Guid.NewGuid().ToString("N"),"NUL","example.exe")+"\"");
        rows=cleaner.Scan(new[]{RegistryCleanup.Startup});
        Check(rows.Length==2 && rows.Single(r=>r.Name=="Expanded").Before.Text==label,
            "REG_EXPAND_SZ retains its original command and accepts only an unambiguous missing EXE under a known profile folder");
        cleaner.Remove(rows.Where(r=>r.Name=="Expanded").ToArray());
        cleaner.Restore(Directory.GetFiles(cleaner.Backups,"*.json").Single());
        Check(fake.ReadReg(run,"Expanded").Kind=="ExpandString" && fake.ReadReg(run,"Expanded").Text==label,
            "Expanded startup cleanup restores its exact unexpanded path, arguments and registry kind");
    }
    static void TestRegistryCacheCleanup(string root) {
        var fake=new FakeSystem();
        var menuRoots=new[]{"Private","Common"}.Select(n=>Directory.CreateDirectory(Path.Combine(root,"Menu fixtures",n)).FullName).ToArray();
        var cleaner=new RegistryCleanup(fake,Path.Combine(root,"Cache cleanup"),()=>menuRoots);
        var scopes=new[]{RegistryCleanup.MuiCache,RegistryCleanup.MenuOrder};
        string exe=Path.Combine(root,"absent cached app.exe");
        string title=exe+".FriendlyAppName", company=exe+".ApplicationCompany", mui=RegistryCleanup.Key(RegistryCleanup.MuiCache);
        fake.Reg[mui+"|"+title]=StringValue("Cached title");
        fake.Reg[mui+"|"+company]=StringValue("Publisher");
        fake.Reg[mui+"|"+exe+".Other"]=StringValue("Keep");
        fake.Reg[mui+"|"+Path.Combine(root,"oversize.exe.FriendlyAppName")]=StringValue(new string('x',4097));
        string windowsLabel=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"wp-"+Guid.NewGuid().ToString("N")+".exe.FriendlyAppName");
        fake.Reg[mui+"|"+windowsLabel]=StringValue("System label");
        const string relative=@"Tools\Retired";
        string menu=RegistryCleanup.Key(RegistryCleanup.MenuOrder)+"\\"+relative;
        var order=new RegData{Exists=true,Kind="Binary",Bytes="AAH/"};
        fake.Reg[menu+"|Order"]=order;
        string mixed=RegistryCleanup.Key(RegistryCleanup.MenuOrder)+@"\Other";
        fake.Reg[mixed+"|Order"]=order;
        fake.Reg[mixed+"|Keep"]=StringValue("sibling");
        fake.Reg[mixed+@"\Child|Keep"]=StringValue("child");
        var found=cleaner.Find(scopes,new MaintenanceResult(),System.Threading.CancellationToken.None);
        Check(found.Length==3 && found.Any(r=>r.Name==title) && found.Any(r=>r.Name==company) &&
            found.Any(r=>r.Name==relative) && fake.Writes==0,
            "Only the two known MUI labels and isolated MenuOrder are shown; Windows, oversized and mixed entries are excluded");
        var selected=found;
        var binary=selected.Single(c=>c.Category==RegistryCleanup.MenuOrder);
        Check(RegistryCleanup.Key(binary)==menu && RegistryCleanup.ValueName(binary)=="Order" && RegistryCleanup.DisplayData(binary).Contains(order.Bytes),
            "The cache preview identifies the exact nested Order value and its original binary bytes");
        string returned=Directory.CreateDirectory(Path.Combine(menuRoots[1],relative)).FullName;
        File.WriteAllText(exe,"fixture");
        cleaner.Remove(selected,false);
        Check(fake.Writes==0,"A returning EXE or a folder in the common Start menu blocks deletion after preview");
        File.Delete(exe);
        Directory.Delete(returned);
        returned=Directory.CreateDirectory(Path.Combine(menuRoots[0],relative)).FullName;
        cleaner.Remove(new[]{binary},false);
        Check(fake.Writes==0,"A returning folder in the personal Start menu also blocks deletion after preview");
        Directory.Delete(returned);
        fake.Reg[menu+"|Order"]=new RegData{Exists=true,Kind="Binary",Bytes="AQI="};
        cleaner.Remove(new[]{binary},false);
        Check(fake.Writes==0 && fake.ReadReg(menu,"Order").Bytes=="AQI=","Changed binary order data is preserved after preview");
        fake.Reg[menu+"|Order"]=order;
        fake.Reg[mui+"|"+title]=StringValue("New title");
        fake.Reg[menu+"|Keep"]=StringValue("added after preview");
        cleaner.Remove(selected,false);
        Check(fake.Writes==1 && !fake.ReadReg(mui,company).Exists && fake.ReadReg(mui,title).Text=="New title" && fake.ReadReg(menu,"Order").Exists,
            "Backup-free cache cleanup preserves a changed label and a newly configured MenuOrder branch");
        fake.Reg.Remove(menu+"|Keep");
        var plan=cleaner.Scan(scopes);
        cleaner.Remove(plan);
        string journal=Directory.GetFiles(cleaner.Backups,"*.json").Single();
        Check(!fake.ReadReg(mui,title).Exists && !fake.ReadReg(menu,"Order").Exists && fake.ReadReg(mixed,"Keep").Exists &&
            fake.ReadReg(mui,exe+".Other").Exists && cleaner.ReadBackup(journal).Entries.Length==2,
            "Confirmed cleanup removes exactly the two approved cache values and journals only those values");
        fake.Reg[menu+"|Keep"]=StringValue("new configuration");
        cleaner.Restore(journal);
        Check(!fake.ReadReg(menu,"Order").Exists && fake.ReadReg(mui,title).Text=="New title","Restoration preserves a new MenuOrder configuration");
        fake.Reg.Remove(menu+"|Keep");
        cleaner.Restore(journal);
        Check(Util.Equal(fake.ReadReg(menu,"Order"),order),"A retried restore reproduces the exact original binary Order");
        var invalid=new[]{
            new RegistryCandidate{Category=RegistryCleanup.MenuOrder,Name=@"..\Other",Before=order},
            new RegistryCandidate{Category=RegistryCleanup.MenuOrder,Name=@"C:\Other",Before=order},
            new RegistryCandidate{Category=RegistryCleanup.MenuOrder,Name=@"Old\NUL",Before=order},
            new RegistryCandidate{Category=RegistryCleanup.MenuOrder,Name=relative,Before=new RegData{Exists=true,Kind="Binary",Bytes="!!!"}},
            new RegistryCandidate{Category=RegistryCleanup.MenuOrder,Name=relative,Before=new RegData{Exists=true,Kind="Binary",Bytes=Convert.ToBase64String(new byte[8193])}},
            new RegistryCandidate{Category=RegistryCleanup.MuiCache,Name=exe+".Other",Before=StringValue("x")},
            new RegistryCandidate{Category=RegistryCleanup.MuiCache,Name=@"\\server\cache.exe.FriendlyAppName",Before=StringValue("x")}};
        int writes=fake.Writes;
        foreach(var item in invalid) Throws(()=>cleaner.Remove(new[]{item},false),"Unsupported cache snapshot is rejected before a write: "+item.Name);
        Check(fake.Writes==writes,"Malformed cache candidates leave all registry values intact");
        menuRoots[0]=Path.Combine(root,"unavailable Start menu");
        Check(!cleaner.Scan(scopes).Any(c=>c.Category==RegistryCleanup.MenuOrder),"An unavailable Start menu root cannot establish that a folder is stale");
    }
    static void TestStartupEntries(string root) {
        var fake=new FakeSystem();string personal=Directory.CreateDirectory(Path.Combine(root,"StartupFixture")).FullName;
        string common=Directory.CreateDirectory(Path.Combine(root,"CommonFixture")).FullName;
        File.WriteAllText(Path.Combine(personal,"fixture.lnk"),"inert");
        File.WriteAllText(Path.Combine(common,"desktop.ini"),"inert");
        var catalog=new StartupEntries(fake,personal,common);
        string active=StartupEntries.UserRun,paused=StartupEntries.PausedKey;
        var command=new RegData {Exists=true,Kind="ExpandString",Text=@"%LOCALAPPDATA%\fixture.exe"};
        fake.Reg[active+"|Worker"]=command;fake.Reg[active+"Once|Installer"]=command;
        var rows=catalog.Scan().Rows;
        Throws(()=>catalog.Scan(true,new System.Threading.CancellationToken(true)),"Cancelled startup discovery stops before reading sources");
        Check(rows.Count==3 && rows.Count(r=>r.Duplicate)==2 && rows.Count(r=>r.CanChange)==1 && fake.Writes==0,
            "Startup inventory reports folders, duplicates and read-only RunOnce without modifying the system");
        var row=rows.Single(r=>r.CanChange);
        fake.Reg[active+"|Worker"]=StringValue("changed");
        Throws(()=>catalog.Change(row),"Stale startup preview is rejected");
        fake.Reg[active+"|Worker"]=command;fake.Reg[paused+"|Worker"]=StringValue("different backup");
        Throws(()=>catalog.Change(row),"Pause refuses to overwrite a different saved startup command");
        fake.Reg.Remove(paused+"|Worker");
        fake.FailAt=fake.Writes+2;
        Throws(()=>catalog.Change(row),"An interrupted pause leaves a recoverable copy");
        Check(Util.Equal(fake.ReadReg(active,"Worker"),command) && Util.Equal(fake.ReadReg(paused,"Worker"),command),
            "An interrupted source removal retains both exact typed values");
        var interrupted=catalog.Scan().Rows.Where(r=>r.Name=="Worker").ToArray();
        Check(interrupted.Length==2 && interrupted.All(r=>!r.Paused && r.BothPresent && r.CanChange && r.Status.Contains("перенос не завершён")),
            "A copied startup value remains active in Run and is excluded from the paused filter");
        var finishPause=interrupted.Single(r=>!r.Saved);
        fake.Reg[paused+"|Worker"]=StringValue("different backup");
        Throws(()=>catalog.Change(finishPause),"A changed saved command prevents finishing an interrupted pause");
        var conflicts=catalog.Scan().Rows.Where(r=>r.Name=="Worker").ToArray();
        Check(conflicts.Length==2 && conflicts.All(r=>!r.CanChange && !r.Paused && r.Status.IndexOf("конфликт",StringComparison.OrdinalIgnoreCase)>=0),
            "Both conflicting startup registrations are reported and cannot be overwritten");
        fake.Reg[paused+"|Worker"]=command;
        catalog.Change(finishPause);
        var stopped=catalog.Scan().Rows.Single(r=>r.Paused);
        Check(!fake.ReadReg(active,"Worker").Exists && stopped.Target==command.Text,"Retry completes pause without expanding the original command");
        fake.Reg[active+"|Worker"]=StringValue("other application");
        Throws(()=>catalog.Change(stopped),"Resume preserves a re-registered command with the same name");
        fake.Reg.Remove(active+"|Worker");catalog.Change(stopped);
        Check(Util.Equal(fake.ReadReg(active,"Worker"),command) && !fake.ReadReg(paused,"Worker").Exists,"Resume restores the exact HKCU Run type and content");
        fake.Reg[paused+"|Worker"]=command;
        var keepActive=catalog.Scan().Rows.Single(r=>r.Saved);
        catalog.Change(keepActive);
        Check(Util.Equal(fake.ReadReg(active,"Worker"),command) && !fake.ReadReg(paused,"Worker").Exists,
            "Confirming an already active registration clears only its matching saved copy");
        Throws(()=>catalog.Change(rows.Single(r=>r.Name=="Installer")),"RunOnce is excluded from the mutation path");
        string xml="<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'><Triggers><LogonTrigger/><BootTrigger><Enabled>false</Enabled></BootTrigger></Triggers>"+
            "<Actions><Exec><Command>fixture.exe</Command><Arguments>-test</Arguments></Exec></Actions></Task>";
        var task=StartupTasks.Parse(@"\Vendor\Example",false,xml);
        Check(task.IsTask && !task.CanChange && task.Target=="fixture.exe -test" && task.Status.Contains("триггер отключён") && task.Status.Contains("задача отключена"),
            "Scheduled tasks report boot and logon triggers, action details and disabled states without execution");
        Check(StartupTasks.Parse(@"\Task",true,xml.Replace(">false<","> 0 <")).Status.Contains("триггер отключён") &&
            !StartupTasks.Parse(@"\Task",true,xml.Replace(">false<",">1<")).Status.Contains("триггер отключён"),
            "Task XML recognizes both numeric boolean spellings and surrounding whitespace");
        Check(StartupTasks.Parse(@"\Other",true,xml.Replace("LogonTrigger","TimeTrigger").Replace("BootTrigger","CalendarTrigger"))==null,
            "Unrelated scheduled task triggers are excluded");
        Throws(()=>StartupTasks.Parse(@"\Invalid",true,"<!DOCTYPE Task [<!ENTITY x 'x'>]>"+xml),"Task XML rejects document type declarations");
    }
}
}
