using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Windows Performance")]
[assembly: AssemblyDescription("Local, transparent Windows configuration utility with previews and rollback")]
[assembly: AssemblyProduct("Windows Performance")]
[assembly: AssemblyVersion(WindowsPerformance.Program.ProductVersion+".0")]
[assembly: AssemblyFileVersion(WindowsPerformance.Program.ProductVersion+".0")]
[assembly: AssemblyInformationalVersion(WindowsPerformance.Program.ProductVersion)]

namespace WindowsPerformance {
public class Choice { public string Value, Label; public override string ToString() { return Label; } }
public class Option {
    public string Id,Title,Tab,Group,Detail,Kind,Path,Name,Default,Risk,Source,Restart,AppliesTo;
    public string Edition,Feature,AlternateName;
    public int MinBuild,MaxBuild,MinEdge;
    public bool Retired,RequiresBattery;
    public Choice[] Choices; public long Min,Max;
    public bool Experimental { get { return Risk=="Экспериментальная" || Risk=="Недокументированная"; } }
    public string Validate(string value) {
        if (Choices.Any(x=>x.Value==value)) return value;
        long n;
        if (Max>Min && Int64.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out n) && n>=Min && n<=Max) return n.ToString(CultureInfo.InvariantCulture);
        throw new InvalidDataException("Недопустимое значение для "+Title);
    }
    public string ValueLabel(string value) { Choice c=Choices.FirstOrDefault(x=>x.Value==value); return c==null ? value : c.Label; }
}
public class RegData {
    public bool Exists; public string Kind,Text,Bytes; public long Number; public string[] Strings;
    public string Display() {
        if(!Exists) return "не задано";
        if(Kind=="DWord" || Kind=="QWord") return Number.ToString(CultureInfo.InvariantCulture);
        if(Kind=="Binary") return Bytes;
        if(Kind=="MultiString") return String.Join("; ",Strings??new string[0]);
        return Text??"";
    }
}
public class ServiceData { public bool Exists,Running; public int Start; public RegData Delayed=new RegData(); }
public class TaskData { public bool Exists,Enabled; }
public class Selection { public string Id,Value; }
public class Operation {
    public string Type,Id,Path,Name,State="Pending",Previous,Created,Hash;
    public RegData Before; public ServiceData ServiceBefore; public bool EnabledBefore;
    public Selection[] Changes;
    internal uint PowerValue; // Used while preparing the plan, before power selections are grouped.
}
public class Journal {
    public int Version=4; public string UserSid,Machine,CreatedUtc,Status="Pending";
    public Selection[] Selected; public List<Operation> Operations=new List<Operation>();
    internal bool NeedsUndo(Operation op) {
        return op.State!="Restored" && (Version<3 || op.State!="Pending");
    }

    internal string SerializeForRecovery() {
        // Only these ASCII state fields grow after the journal is written.
        int reserve=Math.Max(0,"RestoreFailed".Length-(Status??"").Length);
        reserve+=Operations.Sum(op => "Restored".Length-op.State.Length);
        return Util.SerializeJson(this,reserve);
    }
}
internal sealed class SettingPreview {
    public string Title,Risk,Current,Target,Path,Effect;
}
public sealed class SettingsPlan {
    internal readonly List<SettingPreview> Rows=new List<SettingPreview>();
    internal string Summary;
    internal readonly List<Operation> Operations=new List<Operation>();
    internal readonly Dictionary<Option,uint> PowerValues=new Dictionary<Option,uint>();
    public string Text { get; internal set; }
    public string Digest { get; internal set; }
}
public class Request {
    public string UserSid,Machine,Action,Backup,Drive,VolumeGuid,PreviewDigest; public Selection[] Selected; public bool ExperimentalAllowed,NormalPriority;
}
public class Result { public bool Success,Cancelled; public string Message; }
public class Status { public bool Available=true,Done; public string Text,Raw; }
public class Profile { public int Version=2; public Selection[] Values; public string[] Checked; }
public class BackupInfo { public string Path,CreatedUtc,Status,Error; public int Changes; }
public class InventoryItem { public string Id,Title,Tab,Group,Target,TargetLabel,Risk,Restart,AppliesTo; public bool Selected; public Status State; }
public class InventoryReport { public string Version=Program.ProductVersion,CreatedUtc; public InventoryItem[] Settings; }
internal interface IRegistryValueVisitor {
    void VisitValues(string path,CancellationToken token,Action<string,RegistryValueKind> visit);
}
public interface IRegistryReader {
    RegData ReadReg(string path,string name);
    string[] RegistryNames(string path);
    string[] RegistrySubkeys(string path);
}
public interface ISystem : IRegistryReader {
    bool CanRemoveRegistryValue(string path);
    void WriteReg(string path,string name,RegData value);
    ServiceData ReadService(string name);
    void SetServiceStart(string name,int start,bool? delayed);
    void SetServiceRunning(string name,bool running);
    TaskData ReadTask(string path);
    void SetTask(string path,bool enabled);
    string ActivePower();
    uint ReadPower(string scheme,string sub,string setting,bool dc);
    void ClonePower(string previous,string created);
    void SetPower(string scheme,string sub,string setting,uint value,bool dc);
    void ActivatePower(string scheme);
    void DeletePowerIfExists(string scheme);
}
public static class Util {
    internal const int JsonByteLimit=4*1024*1024;
    public static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=JsonByteLimit, RecursionLimit=80 }; }
    static FileStream OpenSnapshotFile(string path) {
        return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
    }
    internal static FileStream OpenSnapshot(string path) {
        try { return OpenSnapshotFile(path); }
        catch(IOException ex) {
            int code=ex.HResult & 0xffff;
            if(code!=2 && code!=32 && code!=33) throw;
        }
        // During replacement the name may briefly be missing or held exclusively. Open between publications.
        return WithPublicationLock(path, () => {
            for(int attempt=0; ; attempt++) {
                try { return OpenSnapshotFile(path); }
                catch(IOException ex) {
                    int code=ex.HResult & 0xffff;
                    if((code!=32 && code!=33) || attempt==5) throw;
                    Thread.Sleep(25 << attempt);
                }
            }
        });
    }
    public static T Load<T>(string path) {
        using(var input=OpenSnapshot(path)) {
            if(input.Length>JsonByteLimit) throw new InvalidDataException("Файл слишком большой.");
            using(var reader=new StreamReader(input,Encoding.UTF8,true)) return Json().Deserialize<T>(reader.ReadToEnd());
        }
    }
    internal static string SerializeJson(object obj,int reservedBytes=0) {
        string text=Json().Serialize(obj);
        if(Encoding.UTF8.GetByteCount(text)>JsonByteLimit-reservedBytes)
            throw new InvalidDataException("Файл слишком большой для сохранения и восстановления.");
        return text;
    }
    public static void Save(string path,object obj) {
        SaveText(path,SerializeJson(obj));
    }
    internal static void SaveText(string path,string text) {
        path=System.IO.Path.GetFullPath(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
        byte[] data=Encoding.UTF8.GetBytes(text);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                stream.Write(data,0,data.Length);
                stream.Flush(true);
            }
            WithPublicationLock(path, () => { PublishFile(temp,path); return true; });
        } finally { DeleteTemporary(temp); }
    }
    static T WithPublicationLock<T>(string path,Func<T> action) {
        string name=@"Global\WindowsPerformance-Publish-"+Sid+"-"+Fingerprint(System.IO.Path.GetFullPath(path).ToUpperInvariant());
        using(var mutex=new Mutex(false,name)) {
            try {
                if(!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Файл всё ещё сохраняется: "+path);
            } catch(AbandonedMutexException) { /* The previous writer exited. We own the mutex. */ }
            try { return action(); }
            finally { mutex.ReleaseMutex(); }
        }
    }
    static void PublishFile(string temp,string path) {
        // Other programs may briefly hold or create the destination between the check and the rename.
        for(int attempt=0; ; attempt++) {
            bool replacing=File.Exists(path);
            try {
                if(replacing) File.Replace(temp,path,null); else File.Move(temp,path);
                return;
            } catch(IOException ex) {
                int code=ex.HResult & 0xffff;
                bool destinationChanged=replacing ? code==2 && File.Exists(temp) : code==80 || code==183;
                // ERROR_UNABLE_TO_REMOVE_REPLACED leaves both files in place.
                bool busy=code==32 || code==33 || (replacing && code==1175);
                if((!destinationChanged && !busy) || attempt==5) throw;
                Thread.Sleep(25 << attempt);
            }
        }
    }
    public static void DeleteTemporary(string path) {
        try { File.Delete(path); }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }
    public static string Sid { get { using(var identity=WindowsIdentity.GetCurrent()) return identity.User.Value; } }
    public static string Machine { get { return Convert.ToString(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography","MachineGuid","")); } }
    public static bool Admin { get { using(var identity=WindowsIdentity.GetCurrent()) return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); } }
    public static T WithChangeLock<T>(Func<T> action) {
        using(var mutex=new Mutex(false,@"Local\WindowsPerformanceV2-"+Sid)) {
            bool locked;
            try { locked=mutex.WaitOne(0); } catch(AbandonedMutexException) { locked=true; }
            if(!locked) throw new IOException("Другая операция уже выполняется.");
            try { return action(); } finally { mutex.ReleaseMutex(); }
        }
    }
    public static string Store { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WindowsPerformanceV2"); } }
    public static string Hash(string path) {
        using(var file=File.OpenRead(path)) return Hash(file);
    }
    internal static string Hash(Stream input) {
        using(var sha=System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","");
    }
    internal static string Fingerprint(object value) {
        using(var bytes=new MemoryStream(Encoding.UTF8.GetBytes(Json().Serialize(value)))) return Hash(bytes);
    }
    // A preview and its elevated worker may enumerate CLR members in different orders.
    internal static string PreviewFingerprint(object value) {
        return Fingerprint(OrderedJson(Json().DeserializeObject(Json().Serialize(value))));
    }
    static object OrderedJson(object value) {
        var fields=value as IDictionary<string,object>;
        if(fields!=null) {
            var result=new SortedDictionary<string,object>(StringComparer.Ordinal);
            foreach(var pair in fields) result.Add(pair.Key,OrderedJson(pair.Value));
            return result;
        }
        var array=value as object[];
        return array==null ? value : array.Select(OrderedJson).ToArray();
    }
    public static bool Equal(RegData a,RegData b) {
        if(a==null || b==null) return a==b;
        if(a.Exists!=b.Exists) return false;
        if(!a.Exists) return true;
        if(a.Kind!=b.Kind) return false;
        if(a.Kind=="MultiString") return a.Strings!=null && b.Strings!=null && a.Strings.SequenceEqual(b.Strings);
        return a.Display()==b.Display();
    }
    public static RegData Desired(Option o,string value) {
        value=o.Validate(value);
        if(value=="@default") return new RegData();
        if(o.Kind=="String") return new RegData {Exists=true,Kind="String",Text=value};
        return new RegData {Exists=true,Kind="DWord",Number=Int64.Parse(value,CultureInfo.InvariantCulture)};
    }
    public static void Under(string file,string root) {
        string full=System.IO.Path.GetFullPath(file), basis=System.IO.Path.GetFullPath(root).TrimEnd('\\')+"\\";
        if(!full.StartsWith(basis,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Путь выходит за пределы папки программы.");
        string p=full;
        while(!String.IsNullOrEmpty(p) && p.Length>=basis.TrimEnd('\\').Length) {
            try {
                if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Ссылки и перенаправления в служебных путях не поддерживаются.");
            } catch(FileNotFoundException) { } catch(DirectoryNotFoundException) { }
            p=System.IO.Path.GetDirectoryName(p);
        }
    }
}
public class WindowsRegistryReader : IRegistryReader, IRegistryValueVisitor {
    readonly RegistryView view;
    internal WindowsRegistryReader(RegistryView view) {this.view=view;}
    protected static string Sub(string path,out RegistryHive hive) {
        if(path.StartsWith(@"HKCU:\",StringComparison.OrdinalIgnoreCase)) { hive=RegistryHive.CurrentUser; return path.Substring(6); }
        if(path.StartsWith(@"HKLM:\",StringComparison.OrdinalIgnoreCase)) { hive=RegistryHive.LocalMachine; return path.Substring(6); }
        throw new InvalidDataException("Недопустимый раздел реестра.");
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegEnumValueW(Microsoft.Win32.SafeHandles.SafeRegistryHandle key,uint index,StringBuilder name,
        ref uint nameLength,IntPtr reserved,out uint type,IntPtr data,IntPtr dataLength);

    public void VisitValues(string path,CancellationToken token,Action<string,RegistryValueKind> visit) {
        RegistryHive hive;
        string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,view))
        using(var key=root.OpenSubKey(sub,false)) {
            if(key==null) return;
            // RegEnumValue returns the type together with the name. No value payload is needed.
            var buffer=new StringBuilder(256);
            for(uint index=0;;index++) {
                token.ThrowIfCancellationRequested();
                uint length=(uint)buffer.Capacity, type;
                int error=RegEnumValueW(key.Handle,index,buffer,ref length,IntPtr.Zero,out type,IntPtr.Zero,IntPtr.Zero);
                if(error==259) return; // ERROR_NO_MORE_ITEMS
                if(error==234 && buffer.Capacity<16384) { // ERROR_MORE_DATA, names are at most 16383 UTF-16 units.
                    buffer.EnsureCapacity(16384);
                    length=(uint)buffer.Capacity;
                    error=RegEnumValueW(key.Handle,index,buffer,ref length,IntPtr.Zero,out type,IntPtr.Zero,IntPtr.Zero);
                    if(error==259) return;
                }
                if(error!=0) throw new Win32Exception(error);
                visit(buffer.ToString(),(RegistryValueKind)type);
            }
        }
    }
    public RegData ReadReg(string path,string name) {
        RegistryHive hive; string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,view))
        using(var key=root.OpenSubKey(sub,false)) {
            if(key==null) return new RegData();
            object v=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
            if(v==null) {
                // Preserve unsupported kinds for preflight validation when a value exists.
                if(!key.GetValueNames().Contains(name,StringComparer.OrdinalIgnoreCase)) return new RegData();
            }
            var r=new RegData {Exists=true,Kind=key.GetValueKind(name).ToString()};
            switch(r.Kind) {
                case "DWord": r.Number=unchecked((uint)Convert.ToInt32(v)); break;
                case "QWord": r.Number=Convert.ToInt64(v); break;
                case "Binary": r.Bytes=Convert.ToBase64String((byte[])v); break;
                case "MultiString": r.Strings=(string[])v; break;
                default: r.Text=Convert.ToString(v); break;
            } return r;
        }
    }
    public string[] RegistrySubkeys(string path) {
        RegistryHive hive; string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,view))
        using(var key=root.OpenSubKey(sub,false)) return key==null?new string[0]:key.GetSubKeyNames();
    }
    public string[] RegistryNames(string path) {
        RegistryHive hive; string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,view))
        using(var key=root.OpenSubKey(sub,false)) return key==null?new string[0]:key.GetValueNames();
    }
}
public class RealSystem : WindowsRegistryReader, ISystem, INvidiaProfile {
    RegData INvidiaProfile.ReadNvidia(string name) { return NvidiaProfile.Access(name,null); }
    void INvidiaProfile.WriteNvidia(string name,RegData value) { NvidiaProfile.Access(name,value); }
    public RealSystem() : base(RegistryView.Registry64) { }
    public bool CanRemoveRegistryValue(string path) {
        RegistryHive hive; string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,RegistryView.Registry64))
        using(var key=root.OpenSubKey(sub,true)) return key!=null;
    }
    public void WriteReg(string path,string name,RegData r) {
        RegistryHive hive; string sub=Sub(path,out hive);
        using(var root=RegistryKey.OpenBaseKey(hive,RegistryView.Registry64)) {
            if(!r.Exists) { using(var key=root.OpenSubKey(sub,true)) { if(key!=null) key.DeleteValue(name,false); } }
            else using(var key=root.CreateSubKey(sub,RegistryKeyPermissionCheck.ReadWriteSubTree)) {
                object value;
                switch(r.Kind) {
                    case "DWord": value=unchecked((int)r.Number); break;
                    case "QWord": value=r.Number; break;
                    case "Binary": value=Convert.FromBase64String(r.Bytes); break;
                    case "MultiString": value=r.Strings; break;
                    case "String": case "ExpandString": value=r.Text; break;
                    default: throw new InvalidDataException("Недопустимый тип данных реестра.");
                }
                key.SetValue(name,value,(RegistryValueKind)Enum.Parse(typeof(RegistryValueKind),r.Kind));
            }
        }
        if(!Util.Equal(ReadReg(path,name),r)) throw new IOException("Не прошла проверка записи: "+path+" : "+name);
    }
    public ServiceData ReadService(string name) {
        string path=@"HKLM:\SYSTEM\CurrentControlSet\Services\"+name;
        RegData start=ReadReg(path,"Start");
        if(!start.Exists) return new ServiceData();
        using(var service=new ServiceController(name)) {
            var state=service.Status;
            if(state!=ServiceControllerStatus.Running && state!=ServiceControllerStatus.Stopped) throw new IOException("Служба "+name+" меняет состояние. Повторите позже.");
            return new ServiceData { Exists=true,Start=(int)start.Number,Running=state==ServiceControllerStatus.Running,Delayed=ReadReg(path,"DelayedAutoStart") };
        }
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenSCManager(string machine,string database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenService(IntPtr manager,string name,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool ChangeServiceConfig(IntPtr service,uint type,uint start,uint error,string path,string group,IntPtr tag,string depends,string user,string password,string display);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool CloseServiceHandle(IntPtr handle);
    public void SetServiceStart(string name,int start,bool? delayed) {
        IntPtr manager=OpenSCManager(null,null,1);
        if(manager==IntPtr.Zero) throw new Win32Exception();
        try {
            IntPtr service=OpenService(manager,name,2);
            if(service==IntPtr.Zero) throw new Win32Exception();
            try { if(!ChangeServiceConfig(service,0xffffffff,(uint)start,0xffffffff,null,null,IntPtr.Zero,null,null,null,null)) throw new Win32Exception(); }
            finally { CloseServiceHandle(service); }
        } finally { CloseServiceHandle(manager); }
        if(start==2 && delayed.HasValue) WriteReg(@"HKLM:\SYSTEM\CurrentControlSet\Services\"+name,"DelayedAutoStart",new RegData { Exists=true,Kind="DWord",Number=delayed.Value?1:0 });
        if(ReadService(name).Start!=start) throw new IOException("Тип запуска службы не изменился.");
    }
    public void SetServiceRunning(string name,bool running) {
        using(var service=new ServiceController(name)) {
            if(running) { if(service.Status!=ServiceControllerStatus.Running) service.Start(); }
            else if(service.Status!=ServiceControllerStatus.Stopped) {
                if(service.DependentServices.Any(x=>x.Status!=ServiceControllerStatus.Stopped)) throw new InvalidOperationException("У службы "+name+" есть работающие зависимые службы. Принудительная остановка не выполняется.");
                service.Stop();
            }
            service.WaitForStatus(running?ServiceControllerStatus.Running:ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(25));
        }
    }
    static T WithTask<T>(string path,Func<dynamic,T> use) {
        object svc=null,folder=null,task=null;
        try {
            dynamic scheduler=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            svc=scheduler; scheduler.Connect();
            dynamic f=scheduler.GetFolder(@"\"); folder=f;
            dynamic t=f.GetTask(path); task=t;
            return use(t);
        } finally {
            foreach(object x in new[]{task,folder,svc}) if(x!=null && Marshal.IsComObject(x)) Marshal.FinalReleaseComObject(x);
        }
    }
    public TaskData ReadTask(string path) {
        try { return WithTask<TaskData>(path,t=>new TaskData {Exists=true,Enabled=(bool)t.Enabled}); }
        catch(FileNotFoundException) { return new TaskData(); }
        catch(DirectoryNotFoundException) { return new TaskData(); }
        catch(COMException ex) {
            if(ex.ErrorCode==unchecked((int)0x80070002) || ex.ErrorCode==unchecked((int)0x80070003)) return new TaskData();
            throw;
        }
    }
    public void SetTask(string path,bool enabled) {
        WithTask<bool>(path,t=>{t.Enabled=enabled; return true;});
        TaskData after=ReadTask(path);
        if(!after.Exists || after.Enabled!=enabled) throw new IOException("Состояние задачи не изменилось.");
    }
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root,out IntPtr scheme);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root,ref Guid scheme,ref Guid sub,ref Guid setting,out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root,ref Guid scheme,ref Guid sub,ref Guid setting,out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerReadPossibleValue(IntPtr root,ref Guid sub,ref Guid setting,
        out uint type,uint index,out uint value,ref uint size);
    internal static bool HasDriverPowerModes(Option option) {
        var group=new Guid(option.Path);var setting=new Guid(option.Name);
        foreach(Choice choice in option.Choices) {
            uint index=UInt32.Parse(choice.Value,CultureInfo.InvariantCulture),size=4,type,value;
            if(PowerReadPossibleValue(IntPtr.Zero,ref group,ref setting,out type,index,out value,ref size)!=0 ||
                    type!=4 || size!=4 || value!=index) return false;
        }
        return true;
    }
    public string ActivePower() {
        IntPtr p; uint error=PowerGetActiveScheme(IntPtr.Zero,out p);
        if(error!=0) throw new Win32Exception((int)error);
        try { return ((Guid)Marshal.PtrToStructure(p,typeof(Guid))).ToString(); } finally { LocalFree(p); }
    }
    public uint ReadPower(string scheme,string sub,string setting,bool dc) {
        Guid a=Guid.Parse(scheme),b=Guid.Parse(sub),c=Guid.Parse(setting); uint value;
        uint error=dc?PowerReadDCValueIndex(IntPtr.Zero,ref a,ref b,ref c,out value):PowerReadACValueIndex(IntPtr.Zero,ref a,ref b,ref c,out value);
        if(error!=0) throw new Win32Exception((int)error);
        return value;
    }
    static string Power(params string[] args) {
        var psi=new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory,"powercfg.exe"),String.Join(" ",args.Select(x=>"\""+x.Replace("\"","")+"\"")));
        psi.UseShellExecute=false; psi.CreateNoWindow=true; psi.RedirectStandardOutput=true; psi.RedirectStandardError=true;
        using(var p=Process.Start(psi)) {
            Task<string> output=p.StandardOutput.ReadToEndAsync(),errors=p.StandardError.ReadToEndAsync();
            if(!p.WaitForExit(30000)) { p.Kill(); throw new System.TimeoutException("powercfg не ответил за 30 секунд."); }
            Task.WaitAll(output,errors);
            if(p.ExitCode!=0) throw new IOException("powercfg: "+output.Result+" "+errors.Result);
            return output.Result;
        }
    }
    public void ClonePower(string previous,string created) { Power("/duplicatescheme",previous,created); Power("/changename",created,"Windows Performance v2"); }
    public void SetPower(string scheme,string sub,string setting,uint value,bool dc) {
        Power(dc?"/setdcvalueindex":"/setacvalueindex",scheme,sub,setting,value.ToString(CultureInfo.InvariantCulture));
        if(ReadPower(scheme,sub,setting,dc)!=value) throw new IOException("Параметр питания не изменился.");
    }
    public void ActivatePower(string scheme) { Power("/setactive",scheme); if(ActivePower()!=scheme) throw new IOException("Схема питания не активирована."); }
    public void DeletePowerIfExists(string scheme) { if(Power("/list").IndexOf(scheme,StringComparison.OrdinalIgnoreCase)>=0) Power("/delete",scheme); }
}
public class Engine {
    public readonly Option[] Options;
    readonly Dictionary<string,Option> byId;
    public ISystem Sys; public string Store,CommonStartup;
    readonly SettingsBackupStore recovery;
    readonly Func<SystemCapabilities> detect;
    Lazy<SystemCapabilities> capabilities;
    public string Backups { get { return recovery.Root; } }
    public string LegacyBackups { get { return recovery.Legacy; } }
    public Engine(ISystem system,string store,Option[] options) : this(system,store,options,
        system is RealSystem ? (Func<SystemCapabilities>)SystemCapabilities.Detect : null) { }
    internal Engine(ISystem system,string store,Option[] options,Func<SystemCapabilities> detect) {
        Sys=system; Store=store; Options=options;
        this.detect=detect;
        RefreshCapabilities();
        recovery=new SettingsBackupStore(store, system is RealSystem);
        byId=options.ToDictionary(o=>o.Id,StringComparer.Ordinal);
        CommonStartup=Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
    }
    public static bool IsPower(Option o) { return o.Kind=="Power" || o.Kind=="PowerDC"; }
    RegData ReadValue(Option o) {
        return o.Kind=="NvidiaDword" ? ((INvidiaProfile)Sys).ReadNvidia(o.Name) : Sys.ReadReg(o.Path,o.Name);
    }
    void WriteValue(Option o,RegData value) {
        if(o.Kind=="NvidiaDword") ((INvidiaProfile)Sys).WriteNvidia(o.Name,value);
        else Sys.WriteReg(o.Path,o.Name,value);
    }
    void RefreshCapabilities() {
        if(detect!=null) capabilities=new Lazy<SystemCapabilities>(detect);
    }
    internal bool SupportedValue(Option option,string value) {
        return option.Id!="telemetry" || value!="0" || capabilities==null || capabilities.Value.Enterprise;
    }
    public Option Get(string id) {
        Option option;
        if(id==null || !byId.TryGetValue(id,out option)) throw new InvalidDataException("Неизвестная опция: "+id);
        return option;
    }
    public Dictionary<string,string> ProfileValues(Profile p) {
        if(p==null || p.Version!=2 || p.Values==null || p.Values.Length>Options.Length || p.Values.Any(x=>x==null || String.IsNullOrEmpty(x.Id)) || p.Values.Select(x=>x.Id).Distinct().Count()!=p.Values.Length)
            throw new InvalidDataException("Некорректный конфиг.");
        var result=Options.ToDictionary(o=>o.Id,o=>o.Default);
        foreach(Selection s in p.Values) result[s.Id]=Get(s.Id).Validate(s.Value);
        string[] selected=p.Checked??new string[0];
        if(selected.Length>p.Values.Length || selected.Distinct().Count()!=selected.Length || selected.Any(id=>id==null || !p.Values.Any(s=>s.Id==id)))
            throw new InvalidDataException("Отмеченный пункт должен иметь явную цель в конфиге.");
        return result;
    }
    public InventoryReport Inventory(IDictionary<string,string> values,ISet<string> selected) {
        var targets=Options.ToDictionary(o=>o.Id,o=>o.Validate(values[o.Id]));
        var states=ProbeAll(targets);
        return new InventoryReport { CreatedUtc=DateTime.UtcNow.ToString("o"),Settings=Options.Where(o=>states[o.Id].Available).Select(o=>{
            string value=targets[o.Id];
            return new InventoryItem {Id=o.Id,Title=o.Title,Tab=o.Tab,Group=o.Group,Target=value,TargetLabel=o.ValueLabel(value),Risk=o.Risk,Restart=o.Restart,AppliesTo=o.AppliesTo,Selected=selected.Contains(o.Id),State=states[o.Id]};
        }).ToArray() };
    }
    public Dictionary<string,Status> ProbeAll(IDictionary<string,string> values) {
        RefreshCapabilities();
        var scheme=new Lazy<string>(Sys.ActivePower);
        var driver=Sys is RealSystem ? new Lazy<NvidiaProfile>(()=>new NvidiaProfile()) : null;
        try { return Options.ToDictionary(o=>o.Id,o=>Probe(o,values[o.Id],scheme,null,driver)); }
        finally { if(driver!=null && driver.IsValueCreated) driver.Value.Dispose(); }
    }
    public static string InventoryText(InventoryReport report) {
        var text=new StringBuilder("Windows Performance "+report.Version+" — отчёт о настройках\r\nUTC: "+report.CreatedUtc+"\r\nОтчёт содержит результат чтения; настройки не применялись при экспорте.\r\nСовпадение записи не доказывает поддержку функции.\r\n");
        foreach(InventoryItem item in report.Settings) {
            text.AppendLine("\r\n["+item.Tab+" / "+item.Group+"] "+item.Title+" ("+item.Id+")");
            text.AppendLine(item.State.Text+" -> "+item.TargetLabel);
            text.AppendLine("Доступно: "+item.State.Available+"; совпадает: "+item.State.Done+"; отмечено: "+item.Selected+"; риск: "+item.Risk);
            text.AppendLine(item.State.Raw); if(!String.IsNullOrEmpty(item.AppliesTo)) text.AppendLine(item.AppliesTo);
        } return text.ToString();
    }
    public BackupInfo[] History() { return recovery.History(); }
    public string Shortcut(Option o) {
        string local=System.IO.Path.Combine(CommonStartup,o.Name);
        if(o.AlternateName==null || File.Exists(local)) return local;
        string alternate=System.IO.Path.Combine(CommonStartup,o.AlternateName);
        return File.Exists(alternate)?alternate:local;
    }
    string RecordedShortcut(Operation op) { return System.IO.Path.Combine(CommonStartup,op.Name); }
    public static bool ServiceMatches(ServiceData s,string value) {
        return s.Exists && s.Start==Int32.Parse(value=="2d"?"2":value) && (value!="4" || !s.Running) && (value!="2" || !s.Delayed.Exists || s.Delayed.Number==0) && (value!="2d" || s.Delayed.Exists && s.Delayed.Number==1);
    }
    public Status Probe(Option o,string value) {
        return Probe(o,value,new Lazy<string>(Sys.ActivePower),null);
    }
    Status Probe(Option o,string value,Lazy<string> scheme,Operation snapshot,Lazy<NvidiaProfile> driver=null) {
        try {
            value=o.Validate(value);
            if(capabilities!=null && !capabilities.Value.Supports(o))
                return new Status {Available=false,Text="Настройка не поддерживается на этом компьютере"};
            if(!SupportedValue(o,value)) return new Status {Available=false,Text="Значение не поддерживается этой редакцией Windows"};
            if(o.Kind=="DWord" || o.Kind=="String" || o.Kind=="NvidiaDword") {
                RegData r=o.Kind=="NvidiaDword" && driver!=null ? driver.Value.AccessSetting(o.Name,null) : ReadValue(o);
                if(snapshot!=null) snapshot.Before=r;
                if(o.Kind=="NvidiaDword") return new Status {Done=Util.Equal(r,Util.Desired(o,value)),
                    Text=(r.Exists?"Сейчас: ":"По умолчанию: ")+o.ValueLabel(r.Number.ToString(CultureInfo.InvariantCulture)),Raw=o.Path+" · "+o.Name};
                return new Status {Done=Util.Equal(r,Util.Desired(o,value)),Text=r.Exists?"Сейчас: "+r.Display():"Параметр явно не задан",Raw=o.Path+" : "+o.Name+" ["+(r.Kind??"нет значения")+"]"};
            }
            if(o.Kind=="Service") {
                ServiceData s=Sys.ReadService(o.Path);
                if(snapshot!=null) snapshot.ServiceBefore=s;
                if(!s.Exists) return new Status {Available=false,Text="Служба отсутствует в этой системе"};
                string start=s.Start==4?"отключена":s.Start==3?"вручную":s.Start==2?(s.Delayed.Exists&&s.Delayed.Number==1?"автоматически с задержкой":"автоматически"):"тип "+s.Start;
                return new Status {Done=ServiceMatches(s,value),Text=(s.Running?"Работает":"Остановлена")+"; "+start,Raw="Служба: "+o.Path};
            }
            if(o.Kind=="Task") {
                TaskData t=Sys.ReadTask(o.Path);
                if(snapshot!=null) snapshot.EnabledBefore=t.Enabled;
                return new Status {Available=t.Exists,Done=t.Exists && t.Enabled==(value=="1"),Text=!t.Exists?"Задача отсутствует":t.Enabled?"Запуски разрешены":"Запуски запрещены",Raw=o.Path};
            }
            if(IsPower(o)) {
                if(o.Feature!=null && Sys is RealSystem && !RealSystem.HasDriverPowerModes(o))
                    return new Status {Available=false,Text="Драйвер не предоставил эти режимы питания"};
                bool dc=o.Kind=="PowerDC"; uint n=Sys.ReadPower(scheme.Value,o.Path,o.Name,dc);
                if(snapshot!=null) snapshot.PowerValue=n;
                return new Status {Done=n==UInt32.Parse(value,CultureInfo.InvariantCulture),Text=(dc?"От батареи: ":"От сети: ")+n.ToString(CultureInfo.InvariantCulture),Raw=(dc?"DC; ":"AC; ")+o.Path+" / "+o.Name};
            }
            if(o.Kind=="Shortcut") {
                string shortcut=Shortcut(o);
                bool present=File.Exists(shortcut);
                if(present && snapshot!=null) {
                    snapshot.Name=System.IO.Path.GetFileName(shortcut);
                    snapshot.Hash=Util.Hash(shortcut);
                }
                return new Status {Available=present,Text=present?"Ярлык есть в общей автозагрузке":"Этого ярлыка в автозагрузке нет",Raw=shortcut};
            }
            throw new InvalidDataException("Неизвестный тип настройки.");
        } catch(Exception ex) { return new Status {Available=false,Text="Не удалось проверить: "+ex.Message}; }
    }
    public void ValidateSelections(Selection[] selected,bool allowExperimental) {
        ValidateSelections(selected,allowExperimental,new Lazy<string>(Sys.ActivePower),null,null);
    }
    void ValidateSelections(Selection[] selected,bool allowExperimental,Lazy<string> scheme,List<string> ranges,Dictionary<Option,uint> powerValues) {
        if(selected==null || selected.Length==0 || selected.Length>Options.Length || selected.Any(x=>x==null || String.IsNullOrEmpty(x.Id)) || selected.Select(x=>x.Id).Distinct().Count()!=selected.Length) throw new InvalidDataException("Пустой или повторяющийся список опций.");
        foreach(Selection s in selected) {
            Option o=Get(s.Id); o.Validate(s.Value);
            if(o.Experimental && !allowExperimental) throw new InvalidDataException("Не разрешён экспериментальный режим: "+o.Title);
            if(capabilities!=null && (!capabilities.Value.Supports(o) || !SupportedValue(o,s.Value)))
                throw new InvalidDataException("Настройка недоступна на этом компьютере: "+o.Title);
        }
        foreach(bool dc in new[]{false,true}) {
            string range=ProcessorBounds(selected,scheme,dc,powerValues);
            if(ranges!=null && range!=null) ranges.Add(range);
        }
    }
    string ProcessorBounds(Selection[] selected, Lazy<string> scheme, bool dc,Dictionary<Option,uint> powerValues) {
        string suffix=dc?"_dc":"";
        Selection min=selected.FirstOrDefault(s=>s.Id=="cpu_min"+suffix);
        Selection max=selected.FirstOrDefault(s=>s.Id=="cpu_max"+suffix);
        if(min==null && max==null) return null;
        Option lo=Get("cpu_min"+suffix), hi=Get("cpu_max"+suffix);
        uint lower=min==null?Sys.ReadPower(scheme.Value,lo.Path,lo.Name,dc):UInt32.Parse(min.Value,CultureInfo.InvariantCulture);
        uint upper=max==null?Sys.ReadPower(scheme.Value,hi.Path,hi.Name,dc):UInt32.Parse(max.Value,CultureInfo.InvariantCulture);
        if(powerValues!=null) {
            if(min==null) powerValues[lo]=lower;
            if(max==null) powerValues[hi]=upper;
        }
        if(lower>upper) throw new InvalidDataException("Минимальное состояние CPU превышает максимальное. Проверьте оба предела "+(dc?"для батареи.":"для сети."));
        return (dc?"CPU от батареи":"CPU от сети")+" после применения: "+lower+"–"+upper+" %.";
    }
    public SettingsPlan Prepare(Selection[] selected,bool allowExperimental) {
        RefreshCapabilities();
        var plan=new SettingsPlan();
        var power=new List<Selection>();
        var fingerprints=new List<string>();
        var scheme=new Lazy<string>(Sys.ActivePower);
        var ranges=new List<string>();
        ValidateSelections(selected,allowExperimental,scheme,ranges,plan.PowerValues);
        fingerprints.Add(Util.Fingerprint(ranges));
        var text=new StringBuilder("ПРЕДПРОСМОТР. Настройки ещё не изменены.\r\nСовпадающие значения пропускаются.\r\n\r\n");
        plan.Summary="Совпадающие значения будут пропущены."+ (ranges.Count==0?"":Environment.NewLine+String.Join(Environment.NewLine,ranges));
        foreach(string range in ranges) text.AppendLine(range);
        foreach(Selection s in selected) {
            Option o=Get(s.Id);
            var op=new Operation {Type=o.Kind,Id=o.Id,Path=o.Path,Name=o.Name,Changes=new[]{s}};
            Status status=Probe(o,s.Value,scheme,op);
            if(!status.Available) throw new IOException(o.Title+": "+status.Text);
            // The text, fingerprint and operation all describe the same read.
            fingerprints.Add(Util.PreviewFingerprint(new { Snapshot=op, status.Done, PowerValue=IsPower(o)?status.Text:null, Scheme=IsPower(o)?scheme.Value:null }));
            if(IsPower(o)) plan.PowerValues[o]=op.PowerValue;
            plan.Rows.Add(new SettingPreview {Title=o.Title,Risk=o.Risk,Current=status.Text,Target=o.ValueLabel(s.Value),Path=status.Raw,
                Effect=status.Done?"Пропустить":"Сохранить исходное значение и применить"});
            text.AppendLine(o.Title+" ["+o.Risk+"]");
            text.AppendLine("  "+status.Text+" -> "+o.ValueLabel(s.Value));
            text.AppendLine("  "+(status.Raw??""));
            text.AppendLine(status.Done?"  Уже совпадает: изменений не будет.":"  Будет сохранено исходное состояние.").AppendLine();
            if(status.Done) continue;
            if(IsPower(o)) power.Add(s); else plan.Operations.Add(op);
        }
        if(power.Count>0) plan.Operations.Add(new Operation {Type="Power",Id=power[0].Id,Previous=scheme.Value,Created=Guid.NewGuid().ToString(),Changes=power.ToArray()});
        plan.Text=text.ToString();
        plan.Digest=Util.Fingerprint(fingerprints);
        return plan;
    }
    public string Preview(Selection[] selected,bool allowExperimental) {
        if(selected!=null && selected.Length==0) return "Нет выбранных изменений.";
        return Prepare(selected,allowExperimental).Text;
    }
    void ValidateOp(Operation op) {
        if(op==null || (op.State!="Pending" && op.State!="Started" && op.State!="Applied" && op.State!="Restored" &&
            !((op.State=="Stopping" || op.State=="Starting") && op.Type=="Service"))) throw new InvalidDataException("Неверное состояние операции.");
        Option o=Get(op.Id);
        if(op.Type!=o.Kind && !(op.Type=="Power" && IsPower(o))) throw new InvalidDataException("Не совпадает тип операции.");
        if(op.Type=="Power") {
            Guid before,created;
            if(!Guid.TryParse(op.Previous,out before)||!Guid.TryParse(op.Created,out created)||before==created||op.Changes==null||op.Changes.Length==0) throw new InvalidDataException("Некорректная схема питания.");
            foreach(Selection s in op.Changes) { Option p=Get(s.Id); if(!IsPower(p)) throw new InvalidDataException("Недопустимая настройка питания."); p.Validate(s.Value); }
        } else {
            bool matchesName=op.Name==o.Name || op.Type=="Shortcut" && o.AlternateName!=null && op.Name==o.AlternateName;
            if(op.Path!=o.Path || !matchesName || op.Changes==null || op.Changes.Length!=1 || op.Changes[0].Id!=o.Id) throw new InvalidDataException("Путь или опция не совпадают с встроенным каталогом.");
            o.Validate(op.Changes[0].Value);
            if((op.Type=="DWord"||op.Type=="String") && (op.Before==null || op.Before.Exists && !new[]{"DWord","QWord","Binary","String","ExpandString","MultiString"}.Contains(op.Before.Kind))) throw new InvalidDataException("Повреждён снимок реестра.");
            if(op.Type=="NvidiaDword" && (op.Before==null || op.Before.Exists && (op.Before.Kind!="DWord" || op.Before.Number<0 || op.Before.Number>UInt32.MaxValue))) throw new InvalidDataException("Повреждён снимок профиля NVIDIA.");
            if(op.Type=="Service" && (op.ServiceBefore==null || !op.ServiceBefore.Exists || op.ServiceBefore.Delayed==null || !new[]{2,3,4}.Contains(op.ServiceBefore.Start))) throw new InvalidDataException("Повреждён снимок службы.");
            if(op.Type=="Shortcut" && (op.Hash==null || !System.Text.RegularExpressions.Regex.IsMatch(op.Hash,"^[A-Fa-f0-9]{64}$"))) throw new InvalidDataException("Повреждён снимок ярлыка.");
        }
    }
    void RequireBaseline(Operation op,SettingsPlan plan) {
        bool matches;
        switch(op.Type) {
            case "DWord": case "String": case "NvidiaDword": matches=Util.Equal(ReadValue(Get(op.Id)),op.Before);break;
            case "Service":
                ServiceData service=Sys.ReadService(op.Path), old=op.ServiceBefore;
                matches=service.Exists && service.Start==old.Start && service.Running==old.Running && Util.Equal(service.Delayed,old.Delayed);break;
            case "Task":
                TaskData task=Sys.ReadTask(op.Path);matches=task.Exists && task.Enabled==op.EnabledBefore;break;
            case "Shortcut": matches=String.Equals(Util.Hash(RecordedShortcut(op)),op.Hash,StringComparison.OrdinalIgnoreCase);break;
            case "Power":
                matches=String.Equals(Sys.ActivePower(),op.Previous,StringComparison.OrdinalIgnoreCase) &&
                    plan.PowerValues.All(v=>Sys.ReadPower(op.Previous,v.Key.Path,v.Key.Name,v.Key.Kind=="PowerDC")==v.Value);break;
            default: throw new InvalidDataException("Неизвестная операция транзакции.");
        }
        if(!matches) throw new IOException("Состояние изменилось после предпросмотра: "+Get(op.Id).Title+". Повторите проверку.");
    }
    void Execute(Operation op,Journal journal,string path,SettingsPlan plan) {
        Option o=Get(op.Id); string value=op.Changes[0].Value;
        switch(op.Type) {
            case "DWord": case "String": case "NvidiaDword": WriteValue(o,Util.Desired(o,value)); break;
            case "Service":
                Sys.SetServiceStart(o.Path,Int32.Parse(value=="2d"?"2":value),value=="2d");
                if(value=="4" && op.ServiceBefore.Running) {
                    op.State="Stopping";
                    try {
                        Util.Save(path,journal);
                        var service=Sys.ReadService(o.Path);
                        if(!service.Exists || !service.Running || service.Start!=4)
                            throw new IOException("Состояние службы изменилось перед остановкой.");
                    } catch { op.State="Started";throw; } // Only the startup configuration was touched.
                    Sys.SetServiceRunning(o.Path,false);
                }
                break;
            case "Task": Sys.SetTask(o.Path,value=="1"); break;
            case "Shortcut":
                string shortcut=RecordedShortcut(op);
                CleanupFiles.CopyShortcut(shortcut,System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path),o.Id+".lnk"),op.Hash,true);
                if(File.Exists(shortcut)) throw new IOException("Ярлык остался в автозагрузке.");
                return;
            case "Power":
                Sys.ClonePower(op.Previous,op.Created);
                foreach(Selection s in op.Changes) { Option p=Get(s.Id); Sys.SetPower(op.Created,p.Path,p.Name,UInt32.Parse(s.Value,CultureInfo.InvariantCulture),p.Kind=="PowerDC"); }
                RequireBaseline(op,plan);
                Sys.ActivatePower(op.Created); break;
        }
        if(op.Type!="Power" && !Probe(o,value).Done) throw new IOException("Проверка результата не пройдена: "+o.Title);
    }
    static bool RestoresRunning(Journal journal,Operation op) {
        return op.Changes[0].Value=="4" && op.ServiceBefore.Running &&
            (journal.Version<4 || op.State=="Stopping" || op.State=="Applied" || op.State=="Starting");
    }
    void RestoreService(Journal journal,Operation op,string path) {
        var old=op.ServiceBefore;
        var now=Sys.ReadService(op.Path);
        string value=op.Changes[0].Value;
        int applied=Int32.Parse(value=="2d"?"2":value);
        var delay=new RegData{Exists=true,Kind="DWord",Number=value=="2d"?1:0};
        bool restart=RestoresRunning(journal,op) && !now.Running;
        bool temporaryManual=restart && old.Start==4;
        if(!now.Exists || (now.Start!=old.Start && now.Start!=applied && !(op.State=="Starting" && now.Start==3)) ||
                (applied==2 && !Util.Equal(now.Delayed,old.Delayed) && !Util.Equal(now.Delayed,delay)))
            throw new IOException("Конфигурация службы изменилась после применения. Проверьте её перед откатом.");
        int start=temporaryManual ? 3 : old.Start;
        if(temporaryManual && op.State!="Starting") { op.State="Starting";Util.Save(path,journal); }
        if(now.Start!=start) Sys.SetServiceStart(op.Path,start,null);
        if(applied==2 && !Util.Equal(now.Delayed,old.Delayed))
            Sys.WriteReg(@"HKLM:\SYSTEM\CurrentControlSet\Services\"+op.Path,"DelayedAutoStart",old.Delayed);
        if(restart) Sys.SetServiceRunning(op.Path,true);
        if(temporaryManual) Sys.SetServiceStart(op.Path,4,null);
        var after=Sys.ReadService(op.Path);
        if(!after.Exists || after.Start!=old.Start || (restart && !after.Running) || (applied==2 && !Util.Equal(after.Delayed,old.Delayed)))
            throw new IOException("Не прошла проверка восстановления службы.");
    }
    void Undo(Journal journal,Operation op,string path) {
        ValidateOp(op); Option o=Get(op.Id);
        switch(op.Type) {
            case "DWord": case "String": case "NvidiaDword":
                RegData current=ReadValue(o);
                if(Util.Equal(current,op.Before)) break;
                if(!Util.Equal(current,Util.Desired(o,op.Changes[0].Value)))
                    throw new IOException("Значение изменилось после применения. Текущее значение сохранено.");
                WriteValue(o,op.Before);
                if(op.Type=="NvidiaDword" && !Util.Equal(ReadValue(o),op.Before)) throw new IOException("Не удалось восстановить параметр NVIDIA.");
                break;
            case "Task":
                TaskData task=Sys.ReadTask(o.Path);
                if(!task.Exists) throw new IOException("Задача отсутствует. Восстановить её состояние невозможно.");
                if(task.Enabled!=op.EnabledBefore) Sys.SetTask(o.Path,op.EnabledBefore);
                break;
            case "Service": RestoreService(journal,op,path);break;
            case "Shortcut":
                string saved=System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path),o.Id+".lnk"),target=RecordedShortcut(op);
                if(File.Exists(target)) { if(Util.Hash(target)!=op.Hash) throw new IOException("Другой ярлык уже существует. Перезапись отменена."); }
                else CleanupFiles.CopyShortcut(saved,target,op.Hash,false);
                break;
            case "Power":
                if(String.Equals(Sys.ActivePower(),op.Created,StringComparison.OrdinalIgnoreCase)) Sys.ActivatePower(op.Previous);
                Sys.DeletePowerIfExists(op.Created);
                break;
        }
    }
    void Log(string path,string message) {
        // The JSON journal drives recovery. A text log failure must not interrupt rollback.
        try {
            File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path),"log.txt"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+" "+message+Environment.NewLine,Encoding.UTF8);
        } catch(IOException) { } catch(UnauthorizedAccessException) { }
    }
    void UndoJournal(Journal j,string path) {
        var errors=new List<string>();
        foreach(Operation op in j.Operations.AsEnumerable().Reverse()) {
            if(op.State=="Restored") continue;
            if(!j.NeedsUndo(op)) { op.State="Restored";continue; }
            try { Undo(j,op,path); op.State="Restored"; Util.Save(path,j); Log(path,"Восстановлено: "+op.Id); }
            catch(Exception ex) { errors.Add(op.Id+": "+ex.Message); Log(path,"ОШИБКА ОТКАТА: "+op.Id+" "+ex.Message); }
        }
        j.Status=errors.Count==0?"Restored":"RestoreFailed"; Util.Save(path,j);
        if(errors.Count>0) throw new IOException("Неполный откат: "+String.Join("; ",errors)+". Журнал сохранён: "+path);
    }
    public string Latest() { return recovery.Access(false,LatestInStore); }
    string LatestInStore() {
        foreach(string file in SettingsBackupStore.Journals(Backups)) {
            Util.Under(file,Backups);
            Journal j;
            try { j=Util.Load<Journal>(file); }
            catch(FileNotFoundException) { continue; }
            catch(DirectoryNotFoundException) { continue; }
            if(j.Status!="Restored" && j.Operations.Any(x=>x.State!="Restored")) return file;
        } return null;
    }
    public string ApplyConfirmed(Selection[] selected,bool allowExperimental,string digest) {
        if(String.IsNullOrEmpty(digest)) throw new InvalidDataException("Требуется подтверждённый предпросмотр.");
        return recovery.WithWriter(()=>recovery.Access(true, () => ApplyInStore(selected,allowExperimental,digest)));
    }
    string ApplyInStore(Selection[] selected,bool allowExperimental,string digest) {
        string latest=LatestInStore();
        if(latest!=null && Util.Load<Journal>(latest).Status!="Applied") throw new IOException("Сначала откатите незавершённое применение. Журнал: "+latest);
        SettingsPlan plan=Prepare(selected,allowExperimental);
        if(!String.Equals(plan.Digest,digest,StringComparison.Ordinal))
            throw new IOException("Настройки изменились после предпросмотра. Откройте предпросмотр ещё раз.");
        List<Operation> ops=plan.Operations;
        foreach(Operation op in ops) ValidateOp(op);
        if(ops.Count==0) return "Все выбранные значения уже совпадают. Ничего не изменено.";
        string dir=recovery.ReserveDirectory();
        string path=System.IO.Path.Combine(dir,"journal.json"); Util.Under(path,Backups);
        var j=new Journal { UserSid=Util.Sid,Machine=Util.Machine,CreatedUtc=DateTime.UtcNow.ToString("o"),Selected=selected,Operations=ops };
        Util.SaveText(path,j.SerializeForRecovery()); Log(path,"Исходные состояния записаны до первого изменения.");
        try {
            foreach(Operation op in ops) {
                RequireBaseline(op,plan);
                op.State="Started";
                try {
                    Util.Save(path,j);
                    RequireBaseline(op,plan);
                }
                catch { op.State="Pending";throw; } // No mutating call has been issued for this operation.
                Execute(op,j,path,plan);
                op.State="Applied"; Util.Save(path,j); Log(path,"Применено и проверено: "+op.Id);
            }
            j.Status="Applied"; Util.Save(path,j);
        } catch(Exception ex) {
            Log(path,"Ошибка применения: "+ex.Message);
            try { UndoJournal(j,path); } catch(Exception rollback) { throw new IOException(ex.Message+" "+rollback.Message); }
            throw new IOException(ex.Message+" Выполнен автоматический откат. Журнал: "+path);
        }
        return "Применено операций: "+ops.Count+". Резервная копия: "+dir+". Сохраните работу и перезагрузите ПК в удобное время: часть настроек требует перезапуска.";
    }
    internal SettingsPlan PrepareRestore(string path) {
        Util.Under(path,Backups);
        var plan=recovery.Access(false,()=>DescribeRestore(ReadRestoreJournal(path)));
        if(plan==null) throw new InvalidDataException("Защищённых резервных копий для отката пока нет.");
        return plan;
    }
    SettingsPlan DescribeRestore(Journal journal) {
        var plan=new SettingsPlan {Digest=Util.PreviewFingerprint(journal)};
        plan.Summary="Восстановление по снимку "+journal.CreatedUtc+". Изменённые извне значения могут потребовать разрешения конфликта.";
        foreach(Operation op in journal.Operations.AsEnumerable().Reverse().Where(journal.NeedsUndo)) {
            foreach(Selection change in op.Changes) {
                Option o=Get(change.Id);
                string target,action;
                switch(op.Type) {
                    case "NvidiaDword":
                        target=op.Before.Exists?o.ValueLabel(op.Before.Display()):"По умолчанию в драйвере";
                        action="Восстановить параметр профиля NVIDIA";break;
                    case "DWord":case "String":
                        target=op.Before.Exists ? op.Before.Display()+" ("+op.Before.Kind+")" : "Значение отсутствует";
                        action=op.Before.Exists ? "Вернуть исходное значение" : "Удалить добавленный параметр";break;
                    case "Service":
                        var old=op.ServiceBefore;
                        string start=old.Start==2 && old.Delayed.Exists && old.Delayed.Number==1 ? "2d" : old.Start.ToString(CultureInfo.InvariantCulture);
                        target=o.ValueLabel(start);action=RestoresRunning(journal,op) ? "Вернуть тип запуска и запустить ранее остановленную службу" : "Вернуть тип запуска";break;
                    case "Task": target=op.EnabledBefore ? "Разрешены" : "Запрещены";action="Вернуть разрешение запусков";break;
                    case "Shortcut":target=RecordedShortcut(op);action="Восстановить ярлык";break;
                    case "Power":target="Исходная схема "+op.Previous;
                        action="Удалить копию "+op.Created+". Если она активна, сначала вернуть исходную схему.";break;
                    default:throw new InvalidDataException("Неизвестный тип операции.");
                }
                plan.Rows.Add(new SettingPreview {Title=o.Title,Current=o.ValueLabel(change.Value),Target=target,Effect=action});
            }
        }
        if(plan.Rows.Count==0) plan.Summary+=" Изменений системы не требуется. Подтверждение завершит незаконченный журнал.";
        return plan;
    }
    Journal ReadRestoreJournal(string path) {
        Journal j=Util.Load<Journal>(path);
        if(j==null || j.Version<2 || j.Version>4 || j.UserSid!=Util.Sid || j.Machine!=Util.Machine || j.Operations==null ||
            j.Operations.Count>Options.Length+1) throw new InvalidDataException("Резервная копия другого компьютера, пользователя или формата.");
        foreach(Operation op in j.Operations) ValidateOp(op);
        j.SerializeForRecovery();
        return j;
    }
    public string Restore(string path) {
        return RestoreConfirmed(path,PrepareRestore(path).Digest);
    }
    public string RestoreConfirmed(string path,string digest) {
        Util.Under(path,Backups);
        if(String.IsNullOrEmpty(digest)) throw new InvalidDataException("Требуется подтверждённый предпросмотр отката.");
        string restored = recovery.WithWriter(()=>recovery.Access(false, () => RestoreInStore(path,digest)));
        if (restored == null) throw new InvalidDataException("Защищённых резервных копий для отката пока нет.");
        return restored;
    }
    string RestoreInStore(string path,string digest) {
        if(!String.Equals(System.IO.Path.GetFullPath(path),LatestInStore(),StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Восстанавливайте от новой резервной копии к старым.");
        Journal j=ReadRestoreJournal(path);
        if(Util.PreviewFingerprint(j)!=digest) throw new IOException("Журнал изменился после предпросмотра отката. Проверьте список ещё раз.");
        recovery.CheckOtherUsers(path,j);
        UndoJournal(j,path);
        return "Исходные значения последнего применения восстановлены. Для полного вступления в силу может требоваться перезагрузка.";
    }
}
}
