using System;
using System.IO;
using System.Linq;

namespace WindowsPerformance {
public static partial class Tests {
    static void TestCompatibility(string root,Option[] options) {
        Check(GraphicsCapabilities.IsIntelGraphicsRuntime("Intel(R) Corporation","Intel(R) OpenCL Graphics (integrated)","OpenCL 3.0 ") &&
            !GraphicsCapabilities.IsIntelGraphicsRuntime("Intel(R) Corporation","Intel(R) CPU Runtime","OpenCL 3.0 ") &&
            !GraphicsCapabilities.IsIntelGraphicsRuntime("Another vendor","GPU","NEO"),"Intel GPU compiler cache requires an Intel graphics runtime");
        var pc=new SystemCapabilities {Build=19045,Business=true,EdgeVersion=87};
        pc.Features.UnionWith(new[]{"Feeds","NVIDIA","CUDA"});
        var fake=new FakeSystem();
        var engine=new Engine(fake,Path.Combine(root,"Compatibility"),options,()=>pc);
        var targets=options.ToDictionary(o=>o.Id,o=>o.Default);
        var state=engine.ProbeAll(targets);
        Check(state["tailored"].Available,"Windows Pro supports the tailored experiences policy");
        Check(state["win10_feeds"].Available && state["win10_small_taskbar"].Available && !state["win11_widgets"].Available && !state["win11_taskbar_alignment"].Available &&
            !state["compact"].Available && !state["consumer"].Available,"Windows 10 Pro shows its own shell controls and omits Enterprise policies");
        Check(!state["sw2020"].Available && !state["sw2025"].Available && !state["edge_sleep"].Available && state["edge_gpu"].Available,
            "Application settings require the corresponding installed product and browser version");
        Check(state["nvidia_cuda_cache"].Available && !state["amd_hip_queues"].Available && !state["intel_gpu_power_ac"].Available &&
            !state["cpu_min_dc"].Available && !state["hags"].Available,"GPU runtime, driver capability and battery gates are independent");
        var old=engine.ProfileValues(new Profile {Values=new[]{Pick("sw2020","0")},Checked=new[]{"sw2020"}});
        Check(!engine.ProbeAll(old)["sw2020"].Available,"Profiles from another PC cannot make an absent application available");
        Throws(()=>engine.Prepare(new[]{Pick("amd_hip_queues","8")},true),"An unavailable hardware tweak is rejected before preview");
        pc=new SystemCapabilities {Build=26100,Enterprise=true,Business=true,Battery=true,EdgeVersion=130};
        pc.Features.UnionWith(new[]{"AMD","HIP","Intel","IntelNEO","Widgets","GameBar","HAGS"});
        string product=Directory.CreateDirectory(Path.Combine(root,"InstalledProduct")).FullName;
        File.WriteAllText(Path.Combine(product,"SLDWORKS.exe"),"fixture");
        SystemCapabilities.AddInstalledProduct("SOLIDWORKS 2025 SP3.0",product,pc.Features);
        SystemCapabilities.AddInstalledProduct("SOLIDWORKS 2020 Electrical",product,pc.Features);
        SystemCapabilities.AddInstalledProduct("SOLIDWORKS 2020 SP05",Path.Combine(root,"Uninstalled"),pc.Features);
        engine.CommonStartup=Directory.CreateDirectory(Path.Combine(root,"FixtureStartup")).FullName;
        File.WriteAllText(engine.Shortcut(engine.Get("sw2020")),"orphan");
        state=engine.ProbeAll(targets);
        Check(!state["sw2020"].Available && !state["sw2025"].Available,"An orphaned shortcut and an installation without a startup shortcut are both hidden");
        File.WriteAllText(engine.Shortcut(engine.Get("sw2025")),"shortcut");
        state=engine.ProbeAll(targets);
        Check(state["sw2025"].Available && !state["sw2020"].Available && state["edge_sleep"].Available &&
            state["win11_widgets"].Available && !state["win10_feeds"].Available && state["compact"].Available,"Refreshing detects the matching SOLIDWORKS version, browser and new shell");
        Check(state["amd_hip_queues"].Available && state["intel_neo_cache_size"].Available && state["intel_gpu_power_dc"].Available &&
            !state["nvidia_fps"].Available && state["hags"].Available,"Hybrid systems expose both supported GPU vendors");
        Check(engine.Get("amd_gpu_power_ac").Choices.Length==2 && engine.Get("amd_gpu_power_ac").ValueLabel("1")=="Производительность" &&
            engine.Get("intel_gpu_power_ac").Choices.Length==3,"PowerPlay and Intel expose their own power plan modes");
        pc.Battery=false;
        Check(!engine.ProbeAll(targets)["edge_efficiency_ac"].Available,"AC efficiency overrides in Edge require a battery");
        pc.Battery=true;
        var queue=new[]{Pick("amd_hip_queues","8")};var plan=engine.Prepare(queue,false);
        pc.Features.Remove("HIP");
        Throws(()=>engine.ApplyConfirmed(queue,false,plan.Digest),"Execution rechecks the runtime after preview");
        Check(fake.Writes==0,"Unsupported selections cause no system writes");
        string localShortcut=engine.Shortcut(engine.Get("sw2025"));
        string englishShortcut=Path.Combine(engine.CommonStartup,"SOLIDWORKS 2025 Fast Start.lnk");
        File.Move(localShortcut,englishShortcut);
        engine.Apply(new[]{Pick("sw2025","0")},false);
        Check(!File.Exists(englishShortcut),"The English Fast Start shortcut can also be selected");
        engine.Restore(engine.Latest());
        Check(File.Exists(englishShortcut) && !File.Exists(localShortcut),"Rollback restores the original localized shortcut name");
        pc.Features.Add("NVIDIA");
        engine.Apply(new[]{Pick("nvidia_fps","60")},false);
        string journal=engine.Latest();
        Check(fake.ReadReg("NVIDIA","FRL_FPS").Number==60,"The NVIDIA profile limit uses the reviewed target");
        pc.Features.Remove("NVIDIA");engine.ProbeAll(targets);
        engine.Restore(journal);
        Check(!fake.ReadReg("NVIDIA","FRL_FPS").Exists,"Recovery can restore the previous driver default independently of catalog visibility");
        pc.Build=0;
        Check(engine.ProbeAll(targets).Values.All(v=>!v.Available),"An unknown or non-client OS does not expose unverified settings");
    }
}
}
