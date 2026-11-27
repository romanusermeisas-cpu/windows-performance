using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPerformance {
sealed class RegistryFinding {
    internal string Category,Path,Name,Data,Reason;
    internal bool View32;
    internal RegistryCandidate Cleanup;
    internal string Location {get {return Path+(View32 ? " [32 бита]" : "");}}
    internal string Label {get {return Name.Length==0 ? "(по умолчанию)" : Name;}}
    internal string Explanation {
        get {
            if(Cleanup!=null) return Reason;
            switch(Category) {
                case "Installer": return Reason+". Эта регистрация нужна установщику для ремонта и обновления.";
                case "Services": return Reason+". Параметры запуска службы следует проверять вместе с самой службой.";
                case "ComClasses": case "TypeLibraries": case "Extensions": case "Applications":
                    return Reason+". Этой регистрацией могут пользоваться другие приложения.";
                case RegistryCleanup.MenuOrder: case RegistryCleanup.MuiCache: return Reason;
                default: return Reason+". Данных проверки недостаточно для безопасного удаления этой регистрации.";
            }
        }
    }
    internal static RegistryFinding ForCleanup(RegistryCandidate item) {
        return new RegistryFinding {Category=item.Category,Path=RegistryCleanup.Key(item),Name=RegistryCleanup.ValueName(item),
            Data=item.Before.Text,Reason=RegistryCleanup.Definition(item.Category).Reason,Cleanup=item};
    }
}

// This reader cannot modify the registry. Each result describes one registration and the reference checked.
sealed class RegistryDiagnostics {
    const string Machine=@"HKLM:\Software", User=@"HKCU:\Software";
    const string Windows=@"\Microsoft\Windows", Current=Windows+@"\CurrentVersion";
    internal const string MachineClasses=Machine+@"\Classes", UserClasses=User+@"\Classes";
    internal const string Shared=Machine+Current+@"\SharedDLLs", Uninstall=Machine+Current+@"\Uninstall";
    internal const string Fonts=Machine+@"\Microsoft\Windows NT\CurrentVersion\Fonts", Help=Machine+Windows+@"\Help";
    internal const string Installer=Machine+Current+@"\Installer\UserData";
    internal const string Menu=User+Current+@"\Explorer\MenuOrder\Start Menu\Programs";
    internal const string Mui=UserClasses+@"\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    internal const string Sounds=@"HKCU:\AppEvents\Schemes\Apps", Services=@"HKLM:\SYSTEM\CurrentControlSet\Services";
    readonly IRegistryReader reader;
    readonly CancellationToken token;
    readonly MaintenanceResult warnings;
    readonly Action<RegistryFinding> add;
    readonly bool view32;
    readonly Func<RegistryCandidate,bool> canCleanCache;
    readonly Dictionary<string,bool> paths=new Dictionary<string,bool>(StringComparer.Ordinal);
    string category;

    internal RegistryDiagnostics(IRegistryReader reader, MaintenanceResult warnings, CancellationToken token, Action<RegistryFinding> add, bool view32=false,
        Func<RegistryCandidate,bool> canCleanCache=null) {
        this.reader=reader;this.warnings=warnings;this.token=token;this.add=add;this.view32=view32;
        this.canCleanCache=canCleanCache;
    }
    T Read<T>(string path,Func<T> read,T fallback) {
        token.ThrowIfCancellationRequested();
        try {return read();}
        catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex)) throw;
            warnings.Skip(path+(view32?" [32 бита]":""),ex);
            return fallback;
        }
    }
    string[] Children(string key) {return Read(key,()=>reader.RegistrySubkeys(key),new string[0]);}
    void VisitValues(string key,Action<string,RegistryValueKind> visit) {
        try {
            var streaming=reader as IRegistryValueVisitor;
            if(streaming!=null) {streaming.VisitValues(key,token,visit);return;}
            foreach(string name in Values(key)) {
                RegistryValueKind kind;
                if(Enum.TryParse(Value(key,name).Kind,out kind)) visit(name,kind);
            }
        }
        catch(Exception ex) {if(!CleanupFiles.ItemError(ex)) throw;warnings.Skip(key,ex);}
    }
    string[] Values(string key) {return Read(key,()=>reader.RegistryNames(key),new string[0]);}
    RegData Value(string key,string name) {return Read(key+" · "+name,()=>reader.ReadReg(key,name),new RegData());}
    static string RawString(RegData value) {
        return value.Exists && (value.Kind=="String" || value.Kind=="ExpandString") ? value.Text : null;
    }
    static string Expand(RegData value,bool wow) {
        string s=RawString(value);
        if(s==null || s.Length>32767 || s.Any(Char.IsControl)) return null;
        s=s.Trim();
        int start=s.StartsWith("\"%",StringComparison.Ordinal) ? 1 : 0;
        if(value.Kind=="ExpandString" && s.Length>start && s[start]=='%') {
            int end=s.IndexOf('%',start+1);
            if(end>1) {
                string variable=s.Substring(start+1,end-start-1);
                string basis=null;
                if(Equal(variable,"SystemRoot") || Equal(variable,"windir")) basis=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if(Equal(variable,"ProgramFiles")) basis=Environment.GetFolderPath(wow ? Environment.SpecialFolder.ProgramFilesX86 : Environment.SpecialFolder.ProgramFiles);
                if(Equal(variable,"ProgramFiles(x86)")) basis=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if(!String.IsNullOrEmpty(basis) && s.Length>end+1 && s[end+1]=='\\') s=s.Substring(0,start)+basis+s.Substring(end+1);
            }
        }
        return s;
    }
    static bool Equal(string a,string b) {return String.Equals(a,b,StringComparison.OrdinalIgnoreCase);}
    static bool Extension(string path,params string[] extensions) {
        return path!=null && extensions.Any(ext=>path.EndsWith(ext,StringComparison.OrdinalIgnoreCase));
    }
    static bool Component(string name) {
        return !String.IsNullOrWhiteSpace(name) && name.Length<=255 && name.IndexOfAny(Path.GetInvalidFileNameChars())<0 &&
            !name.EndsWith(".") && !name.EndsWith(" ");
    }
    static string Unquote(string path) {
        return path!=null && path.Length>1 && path[0]=='"' && path[path.Length-1]=='"' ? path.Substring(1,path.Length-2) : path;
    }
    static string Executable(string command) {
        if(String.IsNullOrEmpty(command)) return null;
        var m=Regex.Match(command,@"\A(?:""(?<exe>[^""]+\.exe)""(?:\s|\z)|(?<exe>[^\s""]+\.exe)(?:\s|\z))",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return m.Success ? m.Groups["exe"].Value : null;
    }
    bool MissingPhysical(string path) {
        if(String.IsNullOrEmpty(path)) return false;
        bool missing;
        if(paths.TryGetValue(path,out missing)) return missing;
        missing=RegistryCleanup.MissingPath(path);
        paths[path]=missing;
        return missing;
    }
    bool Missing(string path,bool win32Target=false) {
        if(!MissingPhysical(path)) return false;
        // A 32-bit registration can refer to the redirected system directory.
        string native=Environment.SystemDirectory+"\\";
        if((view32 || win32Target) && Environment.Is64BitOperatingSystem && path.StartsWith(native,StringComparison.OrdinalIgnoreCase)) {
            string alternate=Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
            return alternate.Length>0 && MissingPhysical(Path.Combine(alternate,path.Substring(native.Length)));
        }
        return true;
    }
    void Report(string key,string name,string data,string reason,RegistryCandidate cleanup=null) {
        add(new RegistryFinding {Category=category,Path=key,Name=name,Data=data,Reason=reason,View32=view32,Cleanup=cleanup});
    }
    void ReportCache(string key,string name,string target,string reason,RegistryCandidate candidate) {
        bool eligible=!view32 && canCleanCache!=null && RegistryCleanup.Key(candidate)==key && RegistryCleanup.ValueName(candidate)==name &&
            Read(key,()=>canCleanCache(candidate),false);
        if(!eligible) reason+=category==RegistryCleanup.MenuOrder
            ? ". Очистка доступна только для отдельного значения Order до 8 КиБ после проверки обеих папок меню."
            : ". Для очистки нужна строковая подпись до 4096 символов и проверенный локальный путь вне папки Windows.";
        Report(key,name,target,reason,eligible ? candidate : null);
    }
    void FileReference(string key,string name,string path,string reason, params string[] extensions) {
        if(Extension(path,extensions) && Missing(path)) Report(key,name,path,reason);
    }
    void Command(string key,string name,string reason) {
        FileReference(key,name,Executable(Expand(Value(key,name),view32)),reason,".exe");
    }
    internal void Scan(string id,string[] menuFolders=null) {
        category=id;
        switch(id) {
        case "SharedDlls":
            VisitValues(Shared,(name,kind)=>{
                if(kind==RegistryValueKind.DWord) FileReference(Shared,name,name,"Файл из счётчика общих DLL отсутствует",".dll");
            });
            break;
        case "ComClasses":
            foreach(var root in new[]{UserClasses,MachineClasses}) Com(root+@"\CLSID");
            break;
        case "Help":
            foreach(var root in SoftwareRoots()) {
                HelpFiles(root+Windows+@"\Help"); HelpFiles(root+Windows+@"\HTML Help");
            }
            break;
        case "Obsolete":
            foreach(var root in SoftwareRoots())
                foreach(var app in Children(root+Current+@"\Uninstall")) {
                    string key=root+Current+@"\Uninstall\"+app;
                    Command(key,"UninstallString","Файл программы удаления отсутствует");
                    string folder=Unquote(Expand(Value(key,"InstallLocation"),view32));
                    if(folder!=null && Missing(folder.TrimEnd('\\'))) Report(key,"InstallLocation",folder,"Зарегистрированная папка установки отсутствует");
                }
            break;
        case RegistryCleanup.Startup:
            foreach(var root in SoftwareRoots())
                foreach(var suffix in new[]{"Run","RunOnce"}) {
                    string key=root+Current+"\\"+suffix;
                    foreach(var name in Values(key)) Command(key,name,"Файл команды автозагрузки отсутствует");
                }
            break;
        default:
            if(!view32) ScanShared(id,menuFolders);
            break;
        }
    }
    IEnumerable<string> SoftwareRoots() {
        if(!view32) yield return User;
        yield return Machine;
    }
    void ScanShared(string id,string[] menuFolders) {
        switch(id) {
        case "Extensions": Extensions(); break;
        case "TypeLibraries":
            foreach(var root in new[]{UserClasses,MachineClasses}) TypeLibraries(root+@"\TypeLib");
            break;
        case "Applications":
            foreach(var root in new[]{UserClasses,MachineClasses}) {
                string apps=root+@"\Applications";
                foreach(var name in Children(apps)) {
                    if(!Extension(name,".exe")) continue;
                    string key=apps+"\\"+name+@"\shell\open\command";
                    if(!Value(key,"DelegateExecute").Exists) Command(key,"","Файл зарегистрированной команды открытия отсутствует");
                }
            }
            break;
        case RegistryCleanup.AppPaths:
            foreach(var root in SoftwareRoots()) {
                string apps=root+Current+@"\App Paths";
                foreach(var name in Children(apps)) {
                    if(!Extension(name,".exe")) continue;
                    string key=apps+"\\"+name;
                    FileReference(key,"",Unquote(Expand(Value(key,""),false)),"Зарегистрированный EXE отсутствует",".exe");
                }
            }
            break;
        case "Fonts":
            FontValues(Fonts,Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
            FontValues(User+@"\Microsoft\Windows NT\CurrentVersion\Fonts",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"Microsoft\Windows\Fonts"));
            break;
        case "Installer": InstallerFiles(); break;
        case RegistryCleanup.MenuOrder: MenuFolders(menuFolders ?? RegistryCleanup.ProgramFolders()); break;
        case RegistryCleanup.MuiCache:
            VisitValues(Mui,(name,kind)=>{
                if(kind!=RegistryValueKind.String) return;
                string exe=RegistryCleanup.MuiExecutable(name);
                if(exe!=null && Missing(exe)) ReportCache(Mui,name,exe,"EXE из кэша подписей отсутствует",
                    new RegistryCandidate {Category=category,Name=name,Before=Value(Mui,name)});
            });
            break;
        case "Sounds":
            foreach(var app in Children(Sounds))
                foreach(var evt in Children(Sounds+"\\"+app)) {
                    string key=Sounds+"\\"+app+"\\"+evt;
                    foreach(var scheme in Children(key)) {
                        string entry=key+"\\"+scheme;
                        FileReference(entry,"",Unquote(Expand(Value(entry,""),false)),"Файл звуковой схемы отсутствует",".wav");
                    }
                }
            break;
        case "Services": ServiceFiles(); break;
        }
    }
    void Extensions() {
        var classes=new Dictionary<string,string[]>();
        var available=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var root in new[]{UserClasses,MachineClasses}) {
            var names=Read(root,()=>reader.RegistrySubkeys(root),(string[])null);
            if(names==null) return; // The other hive may provide the handler.
            classes[root]=names;
            available.UnionWith(names);
        }
        foreach(var hive in classes)
            foreach(var ext in hive.Value.Where(n=>n.Length>1 && n[0]=='.')) {
                string key=hive.Key+"\\"+ext;
                string prog=RawString(Value(key,""));
                if(!String.IsNullOrWhiteSpace(prog) && prog.Length<=255 && prog.IndexOf('\\')<0 && !available.Contains(prog))
                    Report(key,"",prog,"Указанный класс файла (ProgID) отсутствует в HKCU и HKLM");
            }
    }
    void Com(string root) {
        foreach(var id in Children(root)) {
            Guid guid;
            if(!Guid.TryParseExact(id,"B",out guid)) continue;
            string key=root+"\\"+id;
            string library=key+@"\InprocServer32", server=key+@"\LocalServer32";
            FileReference(library,"",Unquote(Expand(Value(library,""),view32)),"Файл библиотеки COM отсутствует",".dll",".ocx",".ax");
            var explicitServer=Value(server,"ServerExecutable");
            if(explicitServer.Exists) FileReference(server,"ServerExecutable",Unquote(Expand(explicitServer,view32)),"EXE сервера COM отсутствует",".exe");
            else Command(server,"","EXE сервера COM отсутствует");
        }
    }
    void TypeLibraries(string root) {
        foreach(var id in Children(root)) {
            Guid guid;
            if(!Guid.TryParseExact(id,"B",out guid)) continue;
            foreach(var version in Children(root+"\\"+id)) {
                string parent=root+"\\"+id+"\\"+version;
                foreach(var locale in Children(parent).Where(n=>Regex.IsMatch(n,@"\A[0-9a-fA-F]+\z"))) {
                    foreach(var platform in new[]{"win32","win64"}) {
                        string key=parent+"\\"+locale+"\\"+platform;
                        string path=Unquote(Expand(Value(key,""),platform=="win32"));
                        if(path==null) continue;
                        path=Regex.Replace(path,@"(?<=\.(?:dll|exe|ocx))\\[0-9]+\z","",RegexOptions.IgnoreCase);
                        if(Extension(path,".tlb",".olb",".dll",".ocx",".exe") && Missing(path,platform=="win32"))
                            Report(key,"",path,"Файл зарегистрированной библиотеки типов отсутствует");
                    }
                }
            }
        }
    }
    void FontValues(string key,string folder) {
        foreach(var name in Values(key)) {
            string path=Unquote(Expand(Value(key,name),false));
            if(Component(path)) {
                if(String.IsNullOrEmpty(folder)) continue;
                if(!Equal(key,Fonts)) {
                    string common=Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
                    if(String.IsNullOrEmpty(common) || !Missing(Path.Combine(common,path))) continue;
                }
                path=Path.Combine(folder,path);
            }
            FileReference(key,name,path,"Зарегистрированный файл шрифта отсутствует",".ttf",".ttc",".otf",".fon",".fnt",".otc");
        }
    }
    void HelpFiles(string key) {
        foreach(var name in Values(key)) {
            if(!Component(name) || !Extension(name,".chm",".hlp",".cnt")) continue;
            string dir=Unquote(Expand(Value(key,name),view32));
            if(String.IsNullOrWhiteSpace(dir) || dir.IndexOfAny(Path.GetInvalidPathChars())>=0) continue;
            string path=Extension(dir,".chm",".hlp",".cnt") ? dir : Path.Combine(dir,name);
            FileReference(key,name,path,"Зарегистрированный файл справки отсутствует",".chm",".hlp",".cnt");
        }
    }
    void InstallerFiles() {
        foreach(var sid in Children(Installer)) {
            foreach(var branch in new[]{"Products","Patches"}) {
                string root=Installer+"\\"+sid+"\\"+branch;
                foreach(var id in Children(root)) {
                    if(!Regex.IsMatch(id,@"\A[0-9a-fA-F]{32}\z")) continue;
                    string key=root+"\\"+id+(branch=="Products" ? @"\InstallProperties" : "");
                    FileReference(key,"LocalPackage",Unquote(Expand(Value(key,"LocalPackage"),false)),"Локальный пакет Windows Installer отсутствует",".msi",".msp");
                }
            }
        }
    }
    void ServiceFiles() {
        foreach(var service in Children(Services)) {
            string key=Services+"\\"+service;
            var type=Value(key,"Type");
            if(!type.Exists || type.Kind!="DWord" || (type.Number & 0x30)==0) continue;
            Command(key,"ImagePath","Исполняемый файл службы отсутствует");
            string parameters=key+@"\Parameters";
            FileReference(parameters,"ServiceDll",Unquote(Expand(Value(parameters,"ServiceDll"),false)),"Библиотека службы отсутствует",".dll");
        }
    }
    void MenuFolders(string[] places) {
        if(places.Length!=2 || !places.All(Directory.Exists)) {
            warnings.Skip(Menu,new IOException("Для проверки нужны доступные папки личного и общего меню «Программы»."));
            return;
        }
        var queue=new Queue<string>();
        queue.Enqueue("");
        while(queue.Count>0) {
            string relative=queue.Dequeue();
            string parent=relative.Length==0 ? Menu : Menu+"\\"+relative;
            foreach(string name in Children(parent)) {
                token.ThrowIfCancellationRequested();
                if(!Component(name)) continue;
                string sub=Path.Combine(relative,name), key=Menu+"\\"+sub;
                queue.Enqueue(sub);
                if(places.All(dir=>Missing(Path.Combine(dir,sub)))) {
                    var order=Value(key,"Order");
                    if(order.Kind=="Binary") ReportCache(key,"Order",sub,"Папка отсутствует в личном и общем меню «Пуск»",
                        new RegistryCandidate {Category=category,Name=sub,Before=order});
                }
            }
        }
    }
}
}
