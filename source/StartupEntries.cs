using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace WindowsPerformance {
sealed class StartupEntry {
    internal string Name,Location,Scope,Target,Status;
    internal RegData Value,DestinationBefore;
    internal bool IsFolder,IsTask,Duplicate;
    internal bool Saved { get {return Location==StartupEntries.PausedKey;} }
    internal bool Paused { get {return Saved && DestinationBefore!=null && !DestinationBefore.Exists;} }
    internal bool BothPresent { get {return DestinationBefore!=null && DestinationBefore.Exists;} }
    internal string Destination { get {return Saved ? StartupEntries.UserRun : StartupEntries.PausedKey;} }
    internal bool CanChange {
        get {return (Saved || Location==StartupEntries.UserRun) && DestinationBefore!=null &&
            (!BothPresent || Util.Equal(Value,DestinationBefore)) && StartupEntries.ValidValue(Name,Value);}
    }
}
sealed class StartupInventory {
    internal readonly List<StartupEntry> Rows=new List<StartupEntry>();
    internal readonly List<string> Issues=new List<string>();
}
sealed class StartupEntries {
    internal const string UserRun=@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string PausedKey=@"HKCU:\Software\WindowsPerformanceV2\PausedStartup";
    const string MachineRun=@"HKLM:\Software\Microsoft\Windows\CurrentVersion\Run";
    const string Machine32=@"HKLM:\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run";

    readonly ISystem system;
    readonly string personalFolder,commonFolder;
    internal StartupEntries(ISystem system,string personalFolder,string commonFolder) {
        this.system=system;this.personalFolder=personalFolder;this.commonFolder=commonFolder;
    }
    internal static bool ValidValue(string name,RegData v) {
        return !String.IsNullOrEmpty(name) && name.Length<=256 && !name.Any(Char.IsControl) && v!=null && v.Exists &&
            (v.Kind=="String" || v.Kind=="ExpandString") && !String.IsNullOrWhiteSpace(v.Text) && v.Text.Length<=4096 &&
            !v.Text.Any(Char.IsControl);
    }
    internal StartupInventory Scan(bool includeTasks=false,CancellationToken token=default(CancellationToken)) {
        var result=new StartupInventory();
        token.ThrowIfCancellationRequested();
        ReadKey(result,UserRun,"Пользователь",token);
        ReadKey(result,UserRun+"Once","Пользователь",token);
        ReadKey(result,MachineRun,"Все пользователи",token);
        ReadKey(result,MachineRun+"Once","Все пользователи",token);
        if(Environment.Is64BitOperatingSystem) {
            ReadKey(result,Machine32,"Все · 32 бита",token); ReadKey(result,Machine32+"Once","Все · 32 бита",token);
        }
        ReadKey(result,PausedKey,"Пользователь",token);
        ReadFolder(result,personalFolder,"Пользователь",token); ReadFolder(result,commonFolder,"Все пользователи",token);
        foreach(var group in result.Rows.Where(r=>!r.IsFolder && !r.Saved && ValidValue(r.Name,r.Value)).GroupBy(r=>r.Target,StringComparer.Ordinal))
            if(group.Count()>1) foreach(var row in group) row.Duplicate=true;
        if(includeTasks) StartupTasks.Read(result,token);
        return result;
    }
    void ReadKey(StartupInventory result,string key,string scope,CancellationToken token) {
        string[] names;
        try {names=system.RegistryNames(key);}
        catch(Exception ex) {if(!CleanupFiles.ItemError(ex)) throw;result.Issues.Add(key+" — "+ex.Message);return;}
        foreach(string name in names) {
            token.ThrowIfCancellationRequested();
            try {
                var value=system.ReadReg(key,name);
                if(!value.Exists || name=="") continue;
                var row=new StartupEntry {Location=key,Scope=scope,Name=name,Value=value,
                    Target=value.Kind=="String" || value.Kind=="ExpandString" ? value.Text??"" : "Тип "+value.Kind,
                    Status=key.EndsWith("RunOnce") ? "Однократный запуск" : "Зарегистрировано"};
                if(row.Saved || key==UserRun) ReadDestination(row,result);
                if(ValidValue(name,value) && RegistryCleanup.MissingExecutable(value.Text,value.Kind=="ExpandString")) row.Status+=" · EXE отсутствует";
                result.Rows.Add(row);
            } catch(Exception ex) {if(!CleanupFiles.ItemError(ex)) throw;result.Issues.Add(key+" · "+name+" — "+ex.Message);}
        }
    }
    void ReadDestination(StartupEntry row,StartupInventory result) {
        try {
            row.DestinationBefore=system.ReadReg(row.Destination,row.Name);
            if(row.BothPresent)
                row.Status=Util.Equal(row.Value,row.DestinationBefore)
                    ? (row.Saved ? "Копия активной команды · перенос не завершён" : "Активно в Run · перенос не завершён")
                    : (row.Saved ? "Конфликт · в Run другая команда" : "Активно в Run · конфликт с копией");
            else if(row.Saved) row.Status="Приостановлено здесь";
        } catch(Exception ex) {
            if(!CleanupFiles.ItemError(ex)) throw;
            row.Status=row.Saved ? "Состояние Run не проверено" : "Активно в Run · копия не проверена";
            result.Issues.Add(row.Destination+" · "+row.Name+" — "+ex.Message);
        }
    }
    static void ReadFolder(StartupInventory result,string path,string scope,CancellationToken token) {
        if(String.IsNullOrEmpty(path)) return;
        try {
            CleanupFiles.CanonicalPath(path);
            if(new DriveInfo(Path.GetPathRoot(path)).DriveType!=DriveType.Fixed) throw new IOException("Папка расположена вне локального диска.");
            CleanupFiles.WithDirectories(path,()=>{
                foreach(string file in Directory.EnumerateFiles(path)) {
                    token.ThrowIfCancellationRequested();
                    string name=Path.GetFileName(file);
                    if(String.Equals(name,"desktop.ini",StringComparison.OrdinalIgnoreCase)) continue;
                    result.Rows.Add(new StartupEntry {Location=path,Scope=scope,Name=name,Target=file,IsFolder=true,Status="В папке Startup"});
                }
            },true,true);
        } catch(Exception ex) { if(!CleanupFiles.ItemError(ex)) throw;result.Issues.Add(path+" — "+ex.Message); }
    }

    // Both locations are fixed HKCU keys. If interrupted after the copy, retry can finish the move.
    internal void Change(StartupEntry row) {
        if(row==null || !row.CanChange) throw new InvalidDataException("Доступно только для строковых записей Run текущего пользователя.");
        Util.WithChangeLock(()=>{
            string from=row.Location,to=row.Destination;
            if(!Util.Equal(system.ReadReg(from,row.Name),row.Value)) throw new IOException("Исходная запись изменилась. Обновите список.");
            var other=system.ReadReg(to,row.Name);
            if(!Util.Equal(other,row.DestinationBefore)) throw new IOException("Запись назначения изменилась. Обновите список и проверьте перенос ещё раз.");
            if(!other.Exists) system.WriteReg(to,row.Name,row.Value);
            if(!Util.Equal(system.ReadReg(to,row.Name),row.Value) || !Util.Equal(system.ReadReg(from,row.Name),row.Value))
                throw new IOException("Запись изменилась во время операции. Обновите список.");
            system.WriteReg(from,row.Name,new RegData());
            return true;
        });
    }
}
}
