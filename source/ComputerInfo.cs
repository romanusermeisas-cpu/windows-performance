using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WindowsPerformance {
sealed class ComputerInfo {
    internal static readonly string[] Sections={"ОС","CPU","RAM","GPU"};
    internal readonly List<string[]> Details=new List<string[]>();
    internal readonly string[] Summary=new string[Sections.Length];
    const string Unknown="Нет данных";

    internal static ComputerInfo Read() {
        return Read(Query,VideoMemory,name=>RegistryText(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion",name));
    }

    static IEnumerable<IDictionary<string,object>> Query(string statement) {
        using(var search=new ManagementObjectSearcher(@"root\CIMV2",statement)) {
            search.Options.Timeout=TimeSpan.FromSeconds(5);
            search.Options.ReturnImmediately=true;
            search.Options.Rewindable=false;
            using(var result=search.Get()) {
                foreach(ManagementObject device in result) {
                    Dictionary<string,object> values;
                    using(device) values=device.Properties.Cast<PropertyData>().ToDictionary(p=>p.Name,p=>p.Value,StringComparer.OrdinalIgnoreCase);
                    yield return values;
                }
            }
        }
    }
    static bool SourceUnavailable(Exception error) {
        return error is ManagementException || error is COMException || error is UnauthorizedAccessException ||
            error is SecurityException || error is TimeoutException || error is IOException;
    }
    static string RegistryText(string path,string name) {
        try {
            using(var key=Registry.LocalMachine.OpenSubKey(path,false))
                return key==null ? "" : Convert.ToString(key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames),CultureInfo.InvariantCulture).Trim();
        } catch(Exception ex) { if(!SourceUnavailable(ex)) throw; return ""; }
    }
    static ulong VideoMemory(string pnpId) {
        // Some display drivers expose the full byte count. AdapterRAM in Win32_VideoController is only a DWORD.
        if(String.IsNullOrWhiteSpace(pnpId) || pnpId.IndexOf('\0')>=0) return 0;
        string driver=RegistryText(@"SYSTEM\CurrentControlSet\Enum\"+pnpId,"Driver");
        if(!Regex.IsMatch(driver,@"\A\{4d36e968-e325-11ce-bfc1-08002be10318\}\\[0-9]{4}\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)) return 0;
        ulong bytes;
        return UInt64.TryParse(RegistryText(@"SYSTEM\CurrentControlSet\Control\Class\"+driver,"HardwareInformation.qwMemorySize"),
            NumberStyles.None,CultureInfo.InvariantCulture,out bytes) ? bytes : 0;
    }
    static string Text(IDictionary<string,object> row,string name) {
        object value;
        return row.TryGetValue(name,out value) ? Convert.ToString(value,CultureInfo.InvariantCulture).Trim() : "";
    }
    static ulong Number(IDictionary<string,object> row,string name) {
        ulong value;
        return UInt64.TryParse(Text(row,name),NumberStyles.None,CultureInfo.InvariantCulture,out value) ? value : 0;
    }
    static string Size(decimal bytes) {
        if(bytes<=0) return "";
        if(bytes<1073741824m) return (bytes/1048576m).ToString("0.##",CultureInfo.CurrentCulture)+" МиБ";
        return (bytes/1073741824m).ToString("0.##",CultureInfo.CurrentCulture)+" ГиБ";
    }
    static string Metric(ulong value,string unit="") { return value==0 ? "" : value.ToString(CultureInfo.CurrentCulture)+unit; }
    static string RamType(ulong code) {
        switch(code) {
            case 0: case 1: case 2: return "";
            case 20:return "DDR"; case 21:return "DDR2"; case 22:return "DDR2 FB-DIMM"; case 24:return "DDR3";
            case 26:return "DDR4"; case 27:return "LPDDR"; case 28:return "LPDDR2"; case 29:return "LPDDR3";
            case 30:return "LPDDR4"; case 34:return "DDR5"; case 35:return "LPDDR5";
            default:return "SMBIOS "+code;
        }
    }
    void Add(string device,string field,string value) { Details.Add(new[]{device,field,String.IsNullOrWhiteSpace(value)?Unknown:value}); }
    static string Join(params string[] parts) { return String.Join(" · ",parts.Where(s=>!String.IsNullOrWhiteSpace(s))); }
    bool ReadSection(Func<string,IEnumerable<IDictionary<string,object>>> query,int section,string statement,
        Func<IDictionary<string,object>,int,string> describe) {
        var names=new List<string>();
        bool completed=true;
        try {
            foreach(var row in query(statement)) names.Add(describe(row,names.Count+1));
        } catch(Exception ex) {
            if(!SourceUnavailable(ex)) throw;
            completed=false;
            Add(Sections[section],"Ошибка чтения",ex.Message);
        }
        if(names.Count==0) Add(Sections[section],"Состояние","Windows не предоставила сведения.");
        Summary[section]=names.Count==0 ? Unknown : String.Join("; ",names.GroupBy(n=>String.IsNullOrWhiteSpace(n)?Unknown:n).Select(g=>g.Count()==1 ? g.Key : g.Count()+" × "+g.Key));
        return completed;
    }
    internal static ComputerInfo Read(Func<string,IEnumerable<IDictionary<string,object>>> query,Func<string,ulong> videoMemory,
        Func<string,string> windowsValue) {
        var info=new ComputerInfo();
        string visible="";
        info.ReadSection(query,0,"SELECT Caption,Version,BuildNumber,OSArchitecture,TotalVisibleMemorySize FROM Win32_OperatingSystem",(r,i)=>{
            string name=Text(r,"Caption"), release=windowsValue("DisplayVersion"), build=Text(r,"BuildNumber"), revision=windowsValue("UBR");
            if(build!="" && revision!="") build+="."+revision;
            info.Add("ОС","Редакция",name);info.Add("ОС","Выпуск",release);info.Add("ОС","Версия",Text(r,"Version"));
            info.Add("ОС","Сборка",build);info.Add("ОС","Архитектура",Text(r,"OSArchitecture"));
            visible=Size((decimal)Number(r,"TotalVisibleMemorySize")*1024);
            return Join(name,release);
        });
        info.ReadSection(query,1,"SELECT Name,SocketDesignation,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed FROM Win32_Processor",(r,i)=>{
            string device="CPU "+i, name=Text(r,"Name");
            info.Add(device,"Модель",name);info.Add(device,"Сокет",Text(r,"SocketDesignation"));
            info.Add(device,"Физические ядра",Metric(Number(r,"NumberOfCores")));
            info.Add(device,"Логические процессоры",Metric(Number(r,"NumberOfLogicalProcessors")));
            info.Add(device,"Максимальная частота по данным Windows",Metric(Number(r,"MaxClockSpeed")," МГц"));
            return name=="" ? device : name;
        });
        decimal installed=0;
        int modules=0;
        bool complete=true;
        bool allModules=info.ReadSection(query,2,"SELECT DeviceLocator,Manufacturer,PartNumber,Capacity,SMBIOSMemoryType,ConfiguredClockSpeed FROM Win32_PhysicalMemory",(r,i)=>{
            string device="RAM "+i;
            ulong capacity=Number(r,"Capacity");
            modules++;installed+=capacity;complete&=capacity>0;
            info.Add(device,"Слот",Text(r,"DeviceLocator"));info.Add(device,"Объём",Size(capacity));info.Add(device,"Тип",RamType(Number(r,"SMBIOSMemoryType")));
            info.Add(device,"Настроенная частота по данным Windows",Metric(Number(r,"ConfiguredClockSpeed")," МГц"));
            info.Add(device,"Производитель",Text(r,"Manufacturer"));info.Add(device,"Обозначение модуля",Text(r,"PartNumber"));
            return device;
        });
        if(modules>0 && complete && allModules) {
            info.Summary[2]=Join(Size(installed),"модулей: "+modules);
            info.Add("RAM","Суммарный объём модулей",Size(installed));
        } else info.Summary[2]=visible=="" ? Unknown : visible+" видит ОС";
        info.Add("RAM","Объём, видимый Windows",visible);
        info.ReadSection(query,3,"SELECT Name,VideoProcessor,PNPDeviceID,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution FROM Win32_VideoController",(r,i)=>{
            string device="GPU "+i,name=Text(r,"Name"),memory=Size(videoMemory(Text(r,"PNPDeviceID")));
            string width=Metric(Number(r,"CurrentHorizontalResolution")),height=Metric(Number(r,"CurrentVerticalResolution"));
            info.Add(device,"Модель",name);info.Add(device,"Графический процессор",Text(r,"VideoProcessor"));
            info.Add(device,"Объём видеопамяти по данным драйвера",memory);info.Add(device,"Версия драйвера",Text(r,"DriverVersion"));
            info.Add(device,"Текущее разрешение",width!="" && height!="" ? width+" × "+height : "");
            return Join(name=="" ? device : name,memory);
        });
        return info;
    }
}
}
