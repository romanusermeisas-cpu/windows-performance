using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace WindowsPerformance {
public static partial class Tests {
    static void TestSettingsSecurity(string root, Option[] options) {
        string fixture=Path.Combine(root,"SecurityFixture");
        Directory.CreateDirectory(fixture);
        var identity=new SecurityIdentifier(Util.Sid);
        var expected=SettingsBackupStore.SecurityFor(identity);
        SettingsBackupStore.RequireSecurity(expected,SettingsBackupStore.SecurityFor(identity));
        Check(expected.AreAccessRulesProtected,"Recovery ACL disables inherited grants and accepts the required administrators-owned policy");
        var hostile=SettingsBackupStore.SecurityFor(identity);
        hostile.AddAccessRule(new FileSystemAccessRule(identity,FileSystemRights.Write,AccessControlType.Allow));
        Throws(()=>SettingsBackupStore.RequireSecurity(hostile,expected),"User-writable recovery ACL is rejected");
        var userOwned=SettingsBackupStore.SecurityFor(identity);
        userOwned.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid,null));
        Throws(()=>SettingsBackupStore.RequireSecurity(userOwned,expected),"User-owned recovery root is rejected even with matching access rules");
        var ownerRights=new SecurityIdentifier("S-1-3-4");
        Check(expected.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
            rule.IdentityReference.Equals(ownerRights) && (rule.FileSystemRights & FileSystemRights.ChangePermissions)==0 &&
            rule.InheritanceFlags==(InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit)),
            "Implicit owner ACL changes are restricted for child journals under split tokens");

        var fake=new FakeSystem();
        var engine=new Engine(fake,fixture,options);
        var setting=engine.Get("menus");
        engine.Apply(new[]{Pick(setting.Id,"100")},false);
        string journal=engine.Latest();
        string legacy=Path.Combine(engine.Backups,"20000101-000000-000-fixture","journal.json");
        Util.Save(legacy,Util.Load<Journal>(journal));
        var realLayout=new Engine(new RealSystem(),fixture,options);
        Check(realLayout.Backups!=engine.Backups && realLayout.LegacyBackups==engine.Backups &&
            realLayout.History().Any(info => info.Path==legacy && info.Status.Contains("только просмотр")),
            "Legacy journals remain visible and separate from the real privileged rollback location");
        Throws(()=>realLayout.Restore(legacy),"A legacy user-writable journal cannot dispatch a privileged rollback");
        string reg=setting.Path+"|"+setting.Name;
        fake.Reg[reg]=new RegData{Exists=true,Kind="String",Text="333"};
        int changes=fake.Writes;
        Throws(()=>engine.Restore(journal),"Rollback detects a third-party registry change");
        Check(fake.Writes==changes && fake.Reg[reg].Text=="333","A conflicting registry value remains intact");
        fake.Reg[reg]=new RegData{Exists=true,Kind="String",Text="100"};
        engine.Restore(journal);
        Check(!fake.Reg.ContainsKey(reg),"Resolving a registry conflict allows rollback to resume");

        var power=new Engine(fake,Path.Combine(fixture,"power"),options);
        power.Apply(new[]{Pick("cpu_min","100")},false);
        string created=fake.Current;
        string later=Guid.NewGuid().ToString();
        fake.Power[later]=new System.Collections.Generic.Dictionary<string,uint>();
        fake.Current=later;
        power.Restore(power.Latest());
        Check(fake.Current==later && !fake.Power.ContainsKey(created),"Rollback preserves a different power plan selected later");

        string metadata=Path.Combine(fixture,"metadata.json");
        Util.Save(metadata,new Result {Message="ок"});
        var tooLarge=new Result {Message=new string('я',2100000)};
        Throws(()=>Util.Save(metadata,tooLarge),"JSON limit is enforced on UTF-8 bytes before replacing a file");
        Check(Util.Load<Result>(metadata).Message=="ок","Oversized output preserves the previous readable file");
        TestJournalCapacity(fixture, options);
        TestMidBatchChanges(Path.Combine(fixture,"mid-batch"),options);
        string a=Path.Combine(fixture,"original.lnk"),b=Path.Combine(fixture,"copy.lnk");
        File.WriteAllText(a,"fixture");
        Throws(()=>CleanupFiles.CopyShortcut(a,b,new string('0',64),true),"A changed shortcut is rejected before publication");
        Check(File.Exists(a)&&!File.Exists(b),"Rejected shortcut leaves the original in place");
    }
    static void TestMidBatchChanges(string root,Option[] options) {
        var fake=new FakeSystem();
        var engine=new Engine(fake,root,options);
        var menus=engine.Get("menus");string menuKey=menus.Path+"|"+menus.Name;
        var transparency=engine.Get("transparency");
        var external=new RegData{Exists=true,Kind="String",Text="357"};
        fake.OnWrite=index=>{if(index==1) fake.Reg[menuKey]=external;};
        Throws(()=>engine.Apply(new[]{Pick("transparency","0"),Pick(menus.Id,"125")},false),
            "An externally changed second setting aborts the transaction after the first write");
        Check(fake.ReadReg(menus.Path,menus.Name).Text=="357" && !fake.ReadReg(transparency.Path,transparency.Name).Exists && engine.Latest()==null,
            "Rollback preserves the conflicting registry value and undoes the earlier write");

        var service=engine.Get("search");
        fake.Services[service.Path]=new ServiceData{Exists=true,Running=false,Start=2};
        int trigger=fake.Writes+2;
        fake.OnWrite=index=>{if(index==trigger)fake.Services[service.Path].Running=true;};
        fake.FailAt=trigger;
        Throws(()=>engine.Apply(new[]{Pick(service.Id,"3"),Pick(menus.Id,"125")},false),
            "A later write can fail after a separate program starts a manually configured service");
        Check(fake.Services[service.Path].Start==2 && fake.Services[service.Path].Running && engine.Latest()==null,
            "Compensation restores only the changed startup type and leaves an external service start intact");
        fake.FailAt=-1;fake.OnWrite=null;
        engine.Apply(new[]{Pick(service.Id,"3")},false);
        string path=engine.Latest();fake.Services[service.Path].Start=4;
        int writes=fake.Writes;
        Throws(()=>engine.Restore(path),"A third-party change of service startup type blocks a conflicting restore");
        Check(fake.Writes==writes && fake.Services[service.Path].Start==4,"Conflicting service configuration remains untouched");
        fake.Services[service.Path].Start=3;engine.Restore(path);
        fake.Services[service.Path]=new ServiceData{Exists=true,Running=true,Start=4};
        engine.Apply(new[]{Pick(service.Id,"4")},false);path=engine.Latest();
        fake.FailAt=fake.Writes+2;
        Throws(()=>engine.Restore(path),"An interrupted restart of a formerly running disabled service can be retried");
        Check(fake.Services[service.Path].Start==3 && Util.Load<Journal>(path).Operations[0].State=="Starting",
            "Temporary manual startup is recorded before restoring an originally running disabled service");
        fake.FailAt=-1;engine.Restore(path);
        Check(fake.Services[service.Path].Running && fake.Services[service.Path].Start==4,"Retry completes the interrupted restart and puts back the disabled startup type");

        var max=engine.Get("cpu_max");
        trigger=fake.Writes+1;
        fake.OnWrite=index=>{if(index==trigger) fake.Power[fake.Current][max.Path+"|"+max.Name]=75;};
        Throws(()=>engine.Apply(new[]{Pick(menus.Id,"125"),Pick("cpu_min","50")},false),
            "Inherited processor limits changed during an earlier write require new confirmation");
        Check(fake.Power.Count==1 && fake.ReadReg(menus.Path,menus.Name).Text=="357","A stale power plan never activates and the earlier registry write is undone");
        fake.OnWrite=null;

        string original=fake.Current,externalScheme=Guid.NewGuid().ToString();
        fake.Power[externalScheme]=new System.Collections.Generic.Dictionary<string,uint>();
        trigger=fake.Writes+1;
        fake.OnWrite=index=>{if(index==trigger) fake.Current=externalScheme;};
        Throws(()=>engine.Apply(new[]{Pick("cpu_min","50")},false),"A plan changed while its copy is being customized prevents activation");
        Check(fake.Current==externalScheme && fake.Power.Count==2,"Rollback preserves the externally selected plan and removes just the transaction's copy");
        fake.OnWrite=null;fake.Current=original;

        fake.Reg[menuKey]=new RegData{Exists=true,Kind="String",Text="125"};
        engine.Apply(new[]{Pick(menus.Id,"125"),Pick("transparency","0"),Pick("cpu_min","50"),Pick("cpu_max","85")},false);
        path=engine.Latest();
        var plan=engine.PrepareRestore(path);
        Check(plan.Rows.Count==3 && !plan.Rows.Any(r=>r.Title==menus.Title) && plan.Rows.Any(r=>r.Title==transparency.Title && r.Effect.Contains("Удалить")) &&
            plan.Rows.Count(r=>r.Target.Contains("Исходная схема"))==2,"Restore preview excludes matching selections, names missing originals and lists each changed power setting");
        var journal=Util.Load<Journal>(path);
        journal.Operations.Single(o=>o.Id==transparency.Id).State="Restored";Util.Save(path,journal);
        writes=fake.Writes;
        Throws(()=>engine.RestoreConfirmed(path,plan.Digest),"Changing a journal after rollback preview invalidates confirmation");
        Check(fake.Writes==writes && engine.PrepareRestore(path).Rows.Count==2,"Already-restored rows disappear from the next preview without any system write");
        journal.Operations.Single(o=>o.Id==transparency.Id).State="Applied";Util.Save(path,journal);
        engine.Restore(path);
    }
    static void TestJournalCapacity(string fixture, Option[] options) {
        var fake=new FakeSystem();
        var engine=new Engine(fake,Path.Combine(fixture,"limits"),options);
        var selected=new[]{Pick("menus","100")};
        Option setting=engine.Get("menus");
        string key=setting.Path+"|"+setting.Name;
        fake.Reg[key]=new RegData{Exists=true,Kind="String",Text=""};
        engine.Apply(selected,false);
        var sample=Util.Load<Journal>(engine.Latest());
        engine.Restore(engine.Latest());
        int remaining=Util.JsonByteLimit-Encoding.UTF8.GetByteCount(Util.SerializeJson(sample));
        int reserve="RestoreFailed".Length-"Applied".Length + "Restored".Length-"Applied".Length;
        int padding=remaining-reserve;
        // Mixed-width text reaches the exact byte boundary well below the serializer character limit.
        string before=new string('я',padding/2)+new string('a',padding%2);
        fake.Reg[key].Text=before+"a";
        int writes=fake.Writes;
        Throws(()=>engine.Apply(selected,false),"A new settings journal one byte short of rollback capacity is rejected");
        Check(fake.Writes==writes && engine.Latest()==null,"Rollback capacity is checked before settings writes or journal publication");
        fake.Reg[key].Text=before;
        engine.Apply(selected,false);
        string path=engine.Latest();
        var active=Util.Load<Journal>(path);
        Check(Encoding.UTF8.GetByteCount(active.SerializeForRecovery())==Util.JsonByteLimit-reserve,
            "A settings journal with exactly enough recovery capacity is accepted");
        active.Operations[0].Before.Text+="a";
        Util.Save(path,active);
        writes=fake.Writes;
        Throws(()=>engine.Restore(path),"An existing unreserved settings journal is rejected before rollback");
        Check(fake.Writes==writes && Util.Load<Journal>(path).Status=="Applied","Oversized existing rollback leaves settings and journal untouched");
        active.Operations[0].Before.Text=before;
        Util.Save(path,active);
        engine.Restore(path);
        Check(fake.Reg[key].Text==before && Util.Load<Journal>(path).Status=="Restored","A boundary-sized settings journal restores its complete snapshot");

        var cleanup=new RegistryCleanup(fake,Path.Combine(fixture,"registry-limit"));
        var entries=Enumerable.Range(1,200).Select(i => new RegistryCandidate {
            Name="url"+i,Category=RegistryCleanup.TypedPaths,Before=new RegData{Exists=true,Kind="String",Text=""}
        }).ToArray();
        var registry=new RegistryCleanupJournal{UserSid=Util.Sid,Machine=Util.Machine,Entries=entries};
        int escapedWidth=Encoding.UTF8.GetByteCount(Util.SerializeJson("\u0001"))-2;
        remaining=Util.JsonByteLimit-entries.Length-Encoding.UTF8.GetByteCount(Util.SerializeJson(registry));
        foreach(var entry in entries) {
            int count=Math.Min(4096,remaining/escapedWidth);
            int plain=Math.Min(4096-count,remaining-count*escapedWidth);
            entry.Before.Text=new string('\u0001',count)+new string('a',plain);
            remaining-=count*escapedWidth+plain;
        }
        Check(remaining==0 && Encoding.UTF8.GetByteCount(registry.SerializeForRecovery(true))==Util.JsonByteLimit-entries.Length,
            "Escaped registry values leave exactly one recovery byte per entry");
        entries.Last().Before.Text+="a";
        string firstKey=RegistryCleanup.Key(RegistryCleanup.TypedPaths)+"|"+entries[0].Name;
        fake.Reg[firstKey]=entries[0].Before;
        writes=fake.Writes;
        Throws(()=>cleanup.Remove(entries),"Registry cleanup reserves restoration capacity before deleting entries");
        Check(fake.Writes==writes && fake.Reg.ContainsKey(firstKey) && !Directory.Exists(cleanup.Backups),
            "Rejected registry cleanup keeps the value and publishes no journal");
        foreach(var entry in entries) entry.State="Removed";
        string old=Path.Combine(cleanup.Backups,"legacy.json");
        Util.Save(old,registry);
        Throws(()=>cleanup.Restore(old),"An unreserved existing registry journal fails before any value is restored");
        Check(fake.Writes==writes && Util.Load<RegistryCleanupJournal>(old).Entries.All(entry=>entry.State=="Removed"),
            "Rejected registry rollback leaves its journal available for inspection");
    }
}
}
