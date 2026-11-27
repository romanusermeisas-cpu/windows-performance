using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WindowsPerformance {
// Settings rollback can write machine-wide state. Only elevated writers may supply its journals and shortcut backups.
internal sealed class SettingsBackupStore {
    internal readonly string Root, Legacy;
    readonly string coordination;
    readonly bool machineStore;
    readonly SecurityIdentifier reader;
    static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier SystemAccount = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier OwnerRights = new SecurityIdentifier("S-1-3-4");

    internal SettingsBackupStore(string store, bool machineStore) {
        Legacy = Path.Combine(store,"Backups");
        this.machineStore = machineStore;
        reader = new SecurityIdentifier(Util.Sid);
        coordination = machineStore ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"WindowsPerformanceV2-Transactions") : Path.Combine(store,"TransactionOrder");
        Root = machineStore ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "WindowsPerformanceV2-Recovery-" + reader.Value) : Legacy;
    }

    internal static DirectorySecurity SecurityFor(SecurityIdentifier user) {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var account in new[]{Administrators, SystemAccount, user, OwnerRights}.Distinct()) {
            // OWNER RIGHTS also applies to children owned by the interactive account under a split token.
            var rights = account == Administrators || account == SystemAccount ? FileSystemRights.FullControl : FileSystemRights.ReadAndExecute;
            security.AddAccessRule(new FileSystemAccessRule(account, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        return security;
    }

    static IEnumerable<string> Entries(DirectorySecurity security) {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl == null) throw new InvalidDataException("У хранилища нет списка прав доступа.");
        return descriptor.DiscretionaryAcl.Cast<GenericAce>().Select(ace => {
            var bytes = new byte[ace.BinaryLength];
            ace.GetBinaryForm(bytes, 0);
            return Convert.ToBase64String(bytes);
        }).OrderBy(value => value, StringComparer.Ordinal);
    }

    internal static void RequireSecurity(DirectorySecurity actual, DirectorySecurity expected) {
        if (!actual.AreAccessRulesProtected || !Administrators.Equals(actual.GetOwner(typeof(SecurityIdentifier))) ||
                !Entries(actual).SequenceEqual(Entries(expected)))
            throw new InvalidDataException("Небезопасные права доступа к хранилищу восстановления. Обратитесь к администратору.");
    }

    internal T Access<T>(bool create, Func<T> action) {
        if (!machineStore) return action();
        return ProtectedAccess(Root,reader,create,action);
    }

    static T ProtectedAccess<T>(string directory,SecurityIdentifier principal,bool create,Func<T> action) {
        T result = default(T);
        string parent = Path.GetDirectoryName(directory);
        CleanupFiles.WithDirectories(parent, () => {
            if (create) {
                if (!Util.Admin) throw new UnauthorizedAccessException("Для записи копии требуются права администратора.");
                Directory.CreateDirectory(directory, SecurityFor(principal));
            } else {
                try { File.GetAttributes(directory); }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
            }
            CleanupFiles.WithDirectories(directory, () => {
                RequireSecurity(Directory.GetAccessControl(directory), SecurityFor(principal));
                result = action();
            }, true);
        }, true);
        return result;
    }

    internal T WithWriter<T>(Func<T> action) {
        if(machineStore) return ProtectedAccess(coordination,Administrators,true,()=>Exclusive(coordination,action));
        Directory.CreateDirectory(coordination);
        return Exclusive(coordination,action);
    }

    internal static T Exclusive<T>(string directory,Func<T> action) {
        FileStream handle;
        try { handle=new FileStream(Path.Combine(directory,"writer.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
        catch(IOException ex) {
            if((ex.HResult & 0xffff)!=32) throw;
            throw new IOException("Другая операция изменения настроек уже выполняется.",ex);
        }
        using(handle) return action();
    }

    // Called while holding the machine writer lock. Reserve the number durably before publishing a journal.
    internal string ReserveDirectory() {
        string counter=Path.Combine(coordination,"sequence");
        long previous;
        try { previous=Int64.Parse(File.ReadAllText(counter),NumberStyles.None,CultureInfo.InvariantCulture); }
        catch(FileNotFoundException) { previous=0; }
        long sequence=checked(previous+1);
        Util.SaveText(counter,sequence.ToString(CultureInfo.InvariantCulture));
        if(machineStore) {
            using(File.Open(Path.Combine(coordination,reader.Value+".account"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None)) { }
        }
        return Path.Combine(Root,"txn-"+sequence.ToString("D19",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N"));
    }

    static string SharedTarget(Operation op) {
        if(op.Type=="Power") return "Power";
        if(op.Path!=null && op.Path.StartsWith(@"HKCU:\",StringComparison.OrdinalIgnoreCase)) return null;
        return op.Type+"|"+op.Path+"|"+op.Name;
    }

    internal static bool HasNewerConflict(string otherRoot,string currentName,Journal current) {
        var targets=new HashSet<string>(current.Operations.Where(current.NeedsUndo).Select(SharedTarget)
            .Where(key=>key!=null),StringComparer.OrdinalIgnoreCase);
        if(targets.Count==0) return false;
        foreach(string file in Journals(otherRoot)) {
            if(String.CompareOrdinal(Path.GetFileName(Path.GetDirectoryName(file)),currentName)<=0) break;
            Journal later;
            try { later=Util.Load<Journal>(file); }
            catch(FileNotFoundException) { continue; }
            if(later==null || later.Version<2 || later.Version>4 || later.Operations==null) throw new InvalidDataException("Неизвестный формат или повреждение журнала другого сеанса.");
            if(later.Status!="Restored" && later.Operations.Any(op=>later.NeedsUndo(op) && targets.Contains(SharedTarget(op))))
                return true;
        }
        return false;
    }

    internal void CheckOtherUsers(string path,Journal current) {
        if(!machineStore) return;
        foreach(string account in Directory.EnumerateFiles(coordination,"*.account")) {
            var sid=new SecurityIdentifier(Path.GetFileNameWithoutExtension(account));
            if(sid.Equals(reader)) continue;
            string other=Path.Combine(Path.GetDirectoryName(Root),"WindowsPerformanceV2-Recovery-"+sid.Value);
            string currentName=Path.GetFileName(Path.GetDirectoryName(path));
            if(ProtectedAccess(other,sid,false,()=>HasNewerConflict(other,currentName,current)))
                throw new IOException("Другой пользователь позднее изменил те же настройки. Сначала откатите более новую операцию.");
        }
    }

    internal static IEnumerable<string> Journals(string root) {
        string[] directories;
        try { directories = Directory.GetDirectories(root); }
        catch (DirectoryNotFoundException) { return Enumerable.Empty<string>(); }
        return directories.OrderByDescending(path => path, StringComparer.Ordinal)
            .Select(dir => Path.Combine(dir,"journal.json"));
    }

    internal BackupInfo[] History() {
        var result = new List<BackupInfo>();
        try { Access(false, () => { ReadHistory(Root, false, result); return true; }); }
        catch (Exception ex) { result.Add(new BackupInfo {Path = Root, Status = "Ошибка чтения", Error = ex.Message}); }
        if (machineStore) ReadHistory(Legacy, true, result);
        return result.OrderByDescending(item => Path.GetFileName(Path.GetDirectoryName(item.Path)), StringComparer.Ordinal).ToArray();
    }

    internal static void ReadHistory(string root, bool legacy, List<BackupInfo> result) {
        try {
            foreach (string file in Journals(root)) {
                BackupInfo info = ReadJournal(file,root,legacy);
                if (info != null) result.Add(info);
            }
        } catch (Exception ex) {
            if (!CleanupFiles.ItemError(ex)) throw;
            result.Add(new BackupInfo {Path = root, Status = "Ошибка чтения", Error = ex.Message});
        }
    }

    static BackupInfo ReadJournal(string file, string root, bool legacy) {
        var info = new BackupInfo {Path = file};
        try {
            Util.Under(file,root);
            Journal journal = Util.Load<Journal>(file);
            if (journal == null || journal.Operations == null) throw new InvalidDataException("Журнал повреждён.");
            info.CreatedUtc = journal.CreatedUtc;
            info.Status = legacy ? "Архив до 2.5 · только просмотр" : journal.Status;
            info.Changes = journal.Selected == null ? 0 : journal.Selected.Length;
        } catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) { info.Status = "Ошибка чтения"; info.Error = ex.Message; }
        return info;
    }
}
}
