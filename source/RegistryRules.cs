using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace WindowsPerformance {
sealed partial class RegistryCleanup {
    internal const string RemoteDesktop="RemoteDesktop",Compatibility="Compatibility",AppPaths="AppPaths";
    internal const string MuiCache="MuiCache",MenuOrder="MenuOrder";
    const string Current=@"HKCU:\Software\Microsoft\Windows\CurrentVersion\";
    internal sealed class Rule {
        internal readonly string Id,Title,Path,Reason;
        internal Rule(string id,string title,string path,string reason) { Id=id; Title=title; Path=path; Reason=reason; }
    }
    internal static readonly Rule[] Rules={
        new Rule(Startup,"Автозагрузка",Current+"Run","Локальный EXE отсутствует"),
        new Rule(TypedPaths,"История адресов Проводника",Current+@"Explorer\TypedPaths","Удалить адрес из истории"),
        new Rule(RemoteDesktop,"История подключений RDP",@"HKCU:\Software\Microsoft\Terminal Server Client\Default","Забыть адрес подключения"),
        new Rule(Compatibility,"Режимы совместимости",@"HKCU:\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers","EXE с настройкой совместимости отсутствует"),
        new Rule(AppPaths,"Пути запуска приложений",Current+"App Paths","Зарегистрированный EXE отсутствует"),
        new Rule(MenuOrder,"Порядок папок меню «Пуск»",Current+@"Explorer\MenuOrder\Start Menu\Programs","Папка отсутствует в личном и общем меню «Пуск»"),
        new Rule(MuiCache,"Кэш названий приложений (MUI)",@"HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache","EXE из кэша названий приложений отсутствует")
    };
    internal static Rule Definition(string category) {
        var rule=Rules.FirstOrDefault(r=>r.Id==category);
        if(rule==null) throw new InvalidDataException("Неизвестная категория очистки реестра.");
        return rule;
    }
    public static string Key(string category) { return Definition(category).Path; }
    internal static string Key(RegistryCandidate item) {
        return Key(item.Category)+(item.Category==AppPaths || item.Category==MenuOrder ? "\\"+item.Name : "");
    }
    internal static string ValueName(RegistryCandidate item) {
        if(item.Category==MenuOrder) return "Order";
        return item.Category==AppPaths ? "" : item.Name;
    }
    internal static string DisplayName(RegistryCandidate item) {
        return item.Category==AppPaths ? item.Name+" · (по умолчанию)" : ValueName(item);
    }
    internal static string DisplayData(RegistryCandidate item) {
        return item.Before.Kind=="Binary" ? "REG_BINARY (Base64)  "+item.Before.Bytes : item.Before.Display();
    }
    static bool Leaf(string name) {
        return !String.IsNullOrEmpty(name) && name.Length<=255 && name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) &&
            name.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !name.Any(Char.IsControl);
    }
    static bool Supported(RegistryCandidate item) {
        if(item==null || item.Name==null || item.Name.Length>32767 || item.Name.IndexOf('\0')>=0 || item.Before==null ||
            !item.Before.Exists) return false;
        if(item.Category==MenuOrder) return MenuLocation(item.Name) && MenuSnapshot(item.Before);
        if(item.Before.Text==null || item.Before.Text.Length>4096 || item.Before.Text.IndexOf('\0')>=0) return false;
        if(item.Category==MuiCache) {
            string exe=MuiExecutable(item.Name);
            return item.Before.Kind=="String" && exe!=null && exe.Substring(3).Split('\\').All(CachePathPart);
        }
        if(item.Category==AppPaths)
            return Leaf(item.Name) && item.Before.Kind=="String" && AbsoluteExe(item.Before.Text);
        if(item.Name.Length==0) return false;
        if(item.Category==Compatibility) return item.Before.Kind=="String" && AbsoluteExe(item.Name);
        if(item.Name.Length>256) return false;
        if(item.Category==Startup) {
            var match=StartupExe.Match(item.Before.Text);
            return match.Success && (item.Before.Kind=="ExpandString" || (item.Before.Kind=="String" && !match.Groups["folder"].Success));
        }
        if(item.Before.Kind!="String") return false;
        if(item.Category==TypedPaths) return Regex.IsMatch(item.Name,@"\Aurl[1-9][0-9]*\z",RegexOptions.IgnoreCase);
        return item.Category==RemoteDesktop && Regex.IsMatch(item.Name,@"\AMRU[0-9]+\z",RegexOptions.IgnoreCase);
    }
    static bool AbsoluteExe(string value) {
        return Regex.IsMatch(value,@"\A[A-Za-z]:\\") && value.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) &&
            value.IndexOfAny(new[]{'"','%','*','?','<','>','|'})<0 && value.IndexOf(':',2)<0 && !value.Any(Char.IsControl);
    }
    static readonly string[] MuiSuffixes={".FriendlyAppName",".ApplicationCompany"};
    internal static string MuiExecutable(string name) {
        foreach(string suffix in MuiSuffixes) {
            if(!name.EndsWith(suffix,StringComparison.OrdinalIgnoreCase)) continue;
            string exe=name.Substring(0,name.Length-suffix.Length);
            return AbsoluteExe(exe) ? exe : null;
        }
        return null;
    }

    static bool MenuLocation(string relative) {
        return relative.Length>0 && relative.Length<=2048 && relative.Split('\\').All(CachePathPart);
    }
    static bool CachePathPart(string part) {
        return part.Length>0 && part.Length<=255 && part.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !part.Any(Char.IsControl) &&
            !part.EndsWith(".",StringComparison.Ordinal) && !part.EndsWith(" ",StringComparison.Ordinal) &&
            !Regex.IsMatch(part,@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³]) *(?:\.|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }
    static bool MenuSnapshot(RegData data) {
        const int maxBytes=8192;
        if(data.Kind!="Binary" || String.IsNullOrEmpty(data.Bytes) || data.Bytes.Length>((maxBytes+2)/3)*4) return false;
        try {
            byte[] bytes=Convert.FromBase64String(data.Bytes);
            return bytes.Length<=maxBytes && Convert.ToBase64String(bytes)==data.Bytes;
        } catch(FormatException) {return false;}
    }
    internal static string[] ProgramFolders() {
        return new[]{Environment.SpecialFolder.Programs,Environment.SpecialFolder.CommonPrograms}
            .Select(f=>Environment.GetFolderPath(f,Environment.SpecialFolderOption.DoNotVerify)).ToArray();
    }
    bool CacheTargetMissing(RegistryCandidate item) {
        if(item.Category==MuiCache) {
            string exe=MuiExecutable(item.Name);
            return exe!=null && MissingApplication(exe);
        }
        if(item.Category!=MenuOrder) return false;
        string key=Key(item);
        var roots=programFolders();
        return roots.Length==2 && roots.All(folder=>Directory.Exists(folder) && MissingPath(Path.Combine(folder,item.Name))) &&
            system.RegistrySubkeys(key).Length==0 && system.RegistryNames(key).SequenceEqual(new[]{"Order"},StringComparer.OrdinalIgnoreCase);
    }
    internal RegistryCandidate[] Find(string[] categories,MaintenanceResult warnings,CancellationToken token,IProgress<string> progress=null) {
        var findings=new List<RegistryCandidate>();
        var writable=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        foreach(string category in categories.Distinct(StringComparer.OrdinalIgnoreCase)) {
            token.ThrowIfCancellationRequested();
            var rule=Definition(category);
            if(progress!=null) progress.Report(rule.Title);
            foreach(string name in CandidateNames(rule,warnings,token).Distinct(StringComparer.OrdinalIgnoreCase)) {
                token.ThrowIfCancellationRequested();
                if(rule.Id==AppPaths && !Leaf(name)) continue;
                if(rule.Id==MuiCache && MuiExecutable(name)==null) continue;
                var item=new RegistryCandidate {Category=rule.Id,Name=name};
                string key=Key(item);
                try {
                    item.Before=system.ReadReg(key,ValueName(item));
                    if(!Supported(item) || !EligibleTarget(item)) continue;
                    bool permitted;
                    if(!writable.TryGetValue(key,out permitted)) {
                        writable[key]=false;
                        permitted=system.CanRemoveRegistryValue(key);
                        writable[key]=permitted;
                    }
                    if(permitted) findings.Add(item);
                } catch(Exception ex) {
                    if(!CleanupFiles.ItemError(ex)) throw;
                    warnings.Skip(key+" · "+name,ex);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return findings.ToArray();
    }

    IEnumerable<string> CandidateNames(Rule rule,MaintenanceResult warnings,CancellationToken token) {
        if(rule.Id==MenuOrder) {
            var places=programFolders();
            if(places.Length!=2 || !places.All(Directory.Exists)) {
                warnings.Skip(rule.Path,new IOException("Для проверки нужны доступные папки личного и общего меню «Программы»."));
                yield break;
            }
            var queue=new Queue<string>();
            queue.Enqueue("");
            while(queue.Count>0) {
                token.ThrowIfCancellationRequested();
                string relative=queue.Dequeue();
                string key=relative.Length==0 ? rule.Path : rule.Path+"\\"+relative;
                string[] children;
                try {children=system.RegistrySubkeys(key);}
                catch(Exception ex) {
                    if(!CleanupFiles.ItemError(ex)) throw;
                    warnings.Skip(key,ex);
                    continue;
                }
                foreach(string child in children) {
                    token.ThrowIfCancellationRequested();
                    if(!CachePathPart(child)) continue;
                    string sub=Path.Combine(relative,child);
                    if(sub.Length>2048) continue;
                    queue.Enqueue(sub);
                    yield return sub;
                }
            }
            yield break;
        }
        string[] names;
        try {
            var reader=system as IRegistryValueVisitor;
            if(rule.Id==MuiCache && reader!=null) {
                var labels=new List<string>();
                reader.VisitValues(rule.Path,token,(name,kind)=>{
                    if(kind==Microsoft.Win32.RegistryValueKind.String) labels.Add(name);
                });
                names=labels.ToArray();
            } else names=rule.Id==AppPaths ? system.RegistrySubkeys(rule.Path) : system.RegistryNames(rule.Path);
        } catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex)) throw;
            warnings.Skip(rule.Path,ex);
            names=new string[0];
        }
        foreach(string name in names) yield return name;
    }
    bool EligibleTarget(RegistryCandidate item) {
        switch(item.Category) {
            case Startup: return MissingExecutable(item.Before.Text,item.Before.Kind=="ExpandString");
            case Compatibility: return MissingApplication(item.Name);
            case MuiCache: case MenuOrder: return CacheTargetMissing(item);
            case AppPaths:
                string key=Key(item);
                return MissingApplication(item.Before.Text) && system.RegistryNames(key).SequenceEqual(new[]{""}) && system.RegistrySubkeys(key).Length==0;
            case TypedPaths: case RemoteDesktop: return true;
            default: return false;
        }
    }
}
}
