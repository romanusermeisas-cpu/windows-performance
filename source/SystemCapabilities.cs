using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindowsPerformance {
// A read-only snapshot. Failed optional probes only remove the features that depend on them.
internal sealed class SystemCapabilities {
    internal int Build, Revision, EdgeVersion;
    internal bool Business, Enterprise, Battery;
    internal readonly HashSet<string> Features=new HashSet<string>(StringComparer.Ordinal);

    internal bool Supports(Option option) {
        return !option.Retired && Build>=10240 && Build>=option.MinBuild && (option.MaxBuild==0 || Build<=option.MaxBuild) &&
            EdgeVersion>=option.MinEdge && (option.Edition==null || (option.Edition=="Business" && Business) ||
            (option.Edition=="Enterprise" && Enterprise)) && (option.Feature==null || Features.Contains(option.Feature)) &&
            (Battery || (!option.RequiresBattery && option.Kind!="PowerDC"));
    }

    internal static SystemCapabilities Detect() {
        var caps=new SystemCapabilities();
        using(var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) {
            if(key==null || !String.Equals(key.GetValue("InstallationType") as string,"Client",StringComparison.OrdinalIgnoreCase) ||
                    !Object.Equals(key.GetValue("CurrentMajorVersionNumber"),10)) return caps;
            Int32.TryParse(key.GetValue("CurrentBuildNumber") as string,out caps.Build);
            caps.Revision=Convert.ToInt32(key.GetValue("UBR",0),CultureInfo.InvariantCulture);
            string edition=Convert.ToString(key.GetValue("EditionID"),CultureInfo.InvariantCulture);
            caps.Enterprise=edition.IndexOf("Enterprise",StringComparison.OrdinalIgnoreCase)>=0 ||
                edition.IndexOf("Education",StringComparison.OrdinalIgnoreCase)>=0 && !edition.StartsWith("Professional",StringComparison.OrdinalIgnoreCase);
            caps.Business=caps.Enterprise || edition.StartsWith("Professional",StringComparison.OrdinalIgnoreCase);
        }
        var charge=SystemInformation.PowerStatus.BatteryChargeStatus;
        caps.Battery=charge!=BatteryChargeStatus.Unknown && (charge & BatteryChargeStatus.NoSystemBattery)==0;
        if(caps.Build>=22621 || caps.Build==22000 && caps.Revision>=1761 ||
            caps.Build>=19042 && caps.Build<22000 && (caps.Build>=19045 || caps.Revision>=1620)) caps.Features.Add("SearchHighlights");
        caps.EdgeVersion=DetectEdge();
        ReadSolidWorks(caps.Features);
        if(HasPackage("Microsoft.XboxGamingOverlay_8wekyb3d8bbwe") || HasPackage("Microsoft.XboxGameOverlay_8wekyb3d8bbwe")) caps.Features.Add("GameBar");
        if(caps.Build>=22000 && HasPackage("MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy")) caps.Features.Add("Widgets");
        if(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),@"PolicyDefinitions\Feeds.admx"))) caps.Features.Add("Feeds");
        try { GraphicsCapabilities.Detect(caps.Features); }
        catch(EntryPointNotFoundException) { }
        catch(DllNotFoundException) { }
        catch(BadImageFormatException) { }
        return caps;
    }

    static bool Unreadable(Exception ex) {
        return ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException ||
            ex is ArgumentException || ex is System.ComponentModel.Win32Exception;
    }

    static int EdgeMajor(string file) {
        try {
            if(String.IsNullOrEmpty(file)) return 0;
            file=file.Trim('"');
            if(!Path.IsPathRooted(file) || file.StartsWith(@"\\",StringComparison.Ordinal) ||
                    !String.Equals(Path.GetFileName(file),"msedge.exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) return 0;
            return FileVersionInfo.GetVersionInfo(file).FileMajorPart;
        } catch(Exception ex) { if(!Unreadable(ex)) throw; return 0; }
    }
    static int DetectEdge() {
        foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
            foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32}) {
                try {
                    using(var root=RegistryKey.OpenBaseKey(hive,view))
                    using(var key=root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe")) {
                        int version=key==null?0:EdgeMajor(key.GetValue(null) as string);
                        if(version>0) return version;
                    }
                } catch(Exception ex) { if(!Unreadable(ex)) throw; }
            }
        foreach(var folder in new[]{Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.ProgramFiles}) {
            int version=EdgeMajor(Path.Combine(Environment.GetFolderPath(folder),@"Microsoft\Edge\Application\msedge.exe"));
            if(version>0) return version;
        }
        return 0;
    }
    static bool HasSolidWorksExe(string path) {
        if(String.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path,@"^[A-Za-z]:\\")) return false;
        return File.Exists(Path.Combine(path,"SLDWORKS.exe")) || File.Exists(Path.Combine(path,@"SOLIDWORKS\SLDWORKS.exe"));
    }
    internal static void AddInstalledProduct(string name,string path,ISet<string> features) {
        var product=Regex.Match(name??"",@"^SOLIDWORKS\s+(?:(?:Premium|Professional|Standard|Connected)\s+)?(2020|2025)(?:\s+SP[\d.]+)?(?:\s+x64(?: Edition)?)?$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(product.Success && HasSolidWorksExe(path)) features.Add("SW"+product.Groups[1].Value);
    }
    static void ReadSolidWorks(ISet<string> features) {
        foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
            foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32}) {
                try {
                    using(var root=RegistryKey.OpenBaseKey(hive,view)) {
                        foreach(string year in new[]{"2020","2025"}) {
                            using(var setup=root.OpenSubKey(@"SOFTWARE\SolidWorks\SOLIDWORKS "+year+@"\Setup")) {
                                string path=setup==null?null:setup.GetValue("SolidWorks Folder") as string;
                                if(HasSolidWorksExe(path)) features.Add("SW"+year);
                            }
                        }
                        if(features.Contains("SW2020") && features.Contains("SW2025")) return;
                        using(var apps=root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")) {
                            if(apps==null) continue;
                            foreach(string id in apps.GetSubKeyNames()) {
                                try { using(var app=apps.OpenSubKey(id)) if(app!=null) AddInstalledProduct(app.GetValue("DisplayName") as string,app.GetValue("InstallLocation") as string,features); }
                                catch(Exception ex) { if(!Unreadable(ex)) throw; }
                            }
                        }
                    }
                } catch(Exception ex) { if(!Unreadable(ex)) throw; }
            }
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetPackagesByPackageFamily(string family,ref uint count,IntPtr names,ref uint length,IntPtr buffer);
    static bool HasPackage(string family) {
        uint count=0,length=0;
        int error=GetPackagesByPackageFamily(family,ref count,IntPtr.Zero,ref length,IntPtr.Zero);
        return (error==122 || error==0) && count>0;
    }
}
}
