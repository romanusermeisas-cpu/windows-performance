using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace WindowsPerformance {
public static partial class Tests {
    static void TestConcurrentPublication(string fixture) {
        string path = Path.Combine(fixture,"shared.json");
        Util.Save(path,"original");
        using(var reader = new StreamReader(Util.OpenSnapshot(path))) {
            Util.Save(path,"updated");
            Check(reader.ReadToEnd()==Util.SerializeJson("original") && Util.Load<string>(path)=="updated",
                "An open snapshot retains the original bytes while a new reader sees the replacement");
        }
        using(var writer=File.Open(path,FileMode.Open,FileAccess.Write,FileShare.None)) {
            var release=Task.Run(()=>{System.Threading.Thread.Sleep(100); writer.Dispose();});
            try {
                Check(Util.Load<string>(path)=="updated","A reader can open the snapshot after a brief exclusive write");
            } finally {release.Wait();}
        }

        string export = Path.Combine(fixture,"export.json");
        string[] values = Enumerable.Range(0,8).Select(i=>new string((char)('A'+i),4096)).ToArray();
        Parallel.ForEach(values,value => {
            for(int i=0;i<5;i++) {
                Util.Save(export,value);
                if(!values.Contains(Util.Load<string>(export))) throw new InvalidDataException("Incomplete concurrent export.");
            }
        });
        Check(values.Contains(Util.Load<string>(export)) && !Directory.EnumerateFiles(fixture,"*.tmp").Any(),
            "Concurrent exports to one new path publish complete documents and release all temporary files");
    }

    static void TestHistoryIsolation(string root) {
        string fixture = Directory.CreateDirectory(Path.Combine(root,"HistoryIsolation")).FullName;
        TestConcurrentPublication(fixture);
        string current = Path.Combine(fixture,"Current");
        string journal = Path.Combine(current,"20200101-fixture","journal.json");
        Util.Save(journal,new Journal { Status = "Applied", Operations = new List<Operation>() });
        string unavailable = Path.Combine(fixture,"Legacy");
        File.WriteAllText(unavailable,"A regular file cannot be enumerated as a directory.");

        var coordination = new SettingsBackupStore(fixture,false);
        string counters = Directory.CreateDirectory(Path.Combine(fixture,"TransactionOrder")).FullName;
        string first = null, second = null;
        CleanupFiles.WithDirectories(fixture, () => CleanupFiles.WithWritableDirectory(counters, () => {
            first = coordination.WithWriter(coordination.ReserveDirectory);
            second = coordination.WithWriter(coordination.ReserveDirectory);
            Check(File.ReadAllText(Path.Combine(counters,"sequence"))=="2",
                "A pinned transaction directory allows atomic creation and replacement of the sequence file");
            bool pinned = false;
            try { Directory.Move(counters,counters+"-moved"); }
            catch (IOException ex) { pinned = (ex.HResult & 0xffff)==32; }
            Check(pinned,"The transaction directory still rejects renames while in use");
        }), verifyLeaf:true);
        var setting = new Operation {Type="Service",Path="ExampleSvc",State="Applied"};
        var older = new Journal {Status="Applied",CreatedUtc="2099-12-31",Operations=new List<Operation>{setting}};
        var newer = new Journal {Status="Applied",CreatedUtc="2000-01-01",Operations=new List<Operation>{setting}};
        Util.Save(Path.Combine(first,"journal.json"),older);
        Util.Save(Path.Combine(second,"journal.json"),newer);
        var recoveryEngine = new Engine(new FakeSystem(),fixture,Program.Catalog());
        Check(recoveryEngine.Latest()==Path.Combine(second,"journal.json"),"A backwards clock leaves the most recent transaction at the top of the rollback stack");
        string otherUser = Path.Combine(fixture,"OtherAccount");
        string otherJournal = Path.Combine(otherUser,Path.GetFileName(second),"journal.json");
        Util.Save(otherJournal,newer);
        Check(SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"A newer overlapping machine change in another account blocks rollback");
        var pending=new Operation{Type="Service",Path="ExampleSvc",State="Pending"};
        newer.Version=3;newer.Operations=new List<Operation>{pending};Util.Save(otherJournal,newer);
        Check(!SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"An overlapping but unstarted v3 operation in a later journal does not block recovery");
        newer.Version=2;Util.Save(otherJournal,newer);
        Check(SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"Legacy v2 pending operations retain their recovery conflict protection");
        older.Operations=new List<Operation>{pending};
        Check(!SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"The current journal also excludes its unstarted operations from machine conflicts");
        older.Operations=new List<Operation>{setting};
        newer.Operations=new List<Operation>{setting};
        newer.Status="Restored";Util.Save(otherJournal,newer);
        Check(!SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"Rollback is available after the other account restores its later change");
        newer.Status="Applied";newer.Operations=new List<Operation>{new Operation{Type="Service",Path="SeparateSvc",State="Applied"}};
        Util.Save(otherJournal,newer);
        Check(!SettingsBackupStore.HasNewerConflict(otherUser,Path.GetFileName(first),older),"Different machine targets do not block independent rollback");
        int admitted=0;
        SettingsBackupStore.Exclusive(fixture,()=>{
            Throws(()=>SettingsBackupStore.Exclusive(fixture,()=>++admitted),"Concurrent writers cannot enter the same machine lock");
            return true;
        });
        Check(SettingsBackupStore.Exclusive(fixture,()=>++admitted)==1,"A released writer lock admits the next transaction exactly once");

        var entries = new List<BackupInfo>();
        SettingsBackupStore.ReadHistory(current,false,entries);
        SettingsBackupStore.ReadHistory(unavailable,true,entries);
        Check(entries.Count == 2 && entries.Any(item => item.Path == journal && item.Status == "Applied") &&
            entries.Any(item => item.Path == unavailable && !string.IsNullOrEmpty(item.Error)),
            "Unreadable legacy storage adds a diagnostic and preserves modern backup history");

        entries.Clear();
        SettingsBackupStore.ReadHistory(unavailable,false,entries);
        SettingsBackupStore.ReadHistory(current,true,entries);
        SettingsBackupStore.ReadHistory(Path.Combine(fixture,"Missing"),true,entries);
        Check(entries.Count == 2 && entries.Any(item => item.Path == journal && item.Status.Contains("только просмотр")),
            "Unreadable modern storage preserves legacy journals while a missing store contributes no rows");
    }
}
}
