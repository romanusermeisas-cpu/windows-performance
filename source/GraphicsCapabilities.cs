using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPerformance {
internal static class GraphicsCapabilities {
    // Layouts and query numbers from d3dkmthk.h. LUID consists of two 32-bit fields.
    [StructLayout(LayoutKind.Sequential)]
    struct Adapter { internal uint Handle,LuidLow,LuidHigh,Sources,PresentRegions; }
    [StructLayout(LayoutKind.Sequential)]
    struct AdapterList {
        internal uint Count;
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=16)] internal Adapter[] Adapters;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Query { internal uint Handle,Type; internal IntPtr Data; internal uint Size; }
    [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters(ref AdapterList adapters);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref Query query);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint adapter);

    static bool Read(uint adapter,uint type,IntPtr data,int size) {
        for(int offset=0;offset<size;offset+=4) Marshal.WriteInt32(data,offset,0);
        var query=new Query {Handle=adapter,Type=type,Data=data,Size=(uint)size};
        return D3DKMTQueryAdapterInfo(ref query)==0;
    }
    internal static void Detect(ISet<string> features) {
        var list=new AdapterList {Adapters=new Adapter[16]};
        if(D3DKMTEnumAdapters(ref list)!=0) return;
        IntPtr data=Marshal.AllocHGlobal(28);
        try {
            for(int i=0;i<list.Count;i++) {
                uint adapter=list.Adapters[i].Handle;
                if(!Read(adapter,15,data,4) || (Marshal.ReadInt32(data)&5)!=1) continue; // Hardware render adapter.
                if(Read(adapter,70,data,4) && (Marshal.ReadInt32(data)&1)!=0) features.Add("HAGS");
                if(!Read(adapter,31,data,28)) continue;
                switch(Marshal.ReadInt32(data,4)) {
                    case 0x10de: features.Add("NVIDIA");break;
                    case 0x1002: features.Add("AMD");break;
                    case 0x8086: features.Add("Intel");break;
                }
            }
        } finally {
            Marshal.FreeHGlobal(data);
            for(int i=0;i<list.Count;i++) {
                uint handle=list.Adapters[i].Handle;
                D3DKMTCloseAdapter(ref handle);
            }
        }
        if(features.Contains("NVIDIA") && HasComputeDevice("nvcuda.dll","cuDeviceGetCount",true)) features.Add("CUDA");
        if(features.Contains("AMD")) {
            foreach(string file in new[]{"amdhip64_7.dll","amdhip64_6.dll","amdhip64.dll"})
                if(HasComputeDevice(file,"hipGetDeviceCount",false)) { features.Add("HIP"); break; }
        }
        if(features.Contains("Intel") && HasIntelCompute()) features.Add("IntelNEO");
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr LoadLibraryEx(string file,IntPtr reserved,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr module,string name);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int Init(uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate int DeviceCount(out int count);
    static bool HasComputeDevice(string file,string function,bool initialize) {
        IntPtr module=LoadLibraryEx(Path.Combine(Environment.SystemDirectory,file),IntPtr.Zero,0x800);
        if(module==IntPtr.Zero) return false;
        try {
            if(initialize) {
                IntPtr proc=GetProcAddress(module,"cuInit");
                if(proc==IntPtr.Zero || ((Init)Marshal.GetDelegateForFunctionPointer(proc,typeof(Init)))(0)!=0) return false;
            }
            IntPtr devices=GetProcAddress(module,function);
            int count;
            return devices!=IntPtr.Zero && ((DeviceCount)Marshal.GetDelegateForFunctionPointer(devices,typeof(DeviceCount)))(out count)==0 && count>0;
        } finally { FreeLibrary(module); }
    }

    [DllImport("OpenCL.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int clGetPlatformIDs(uint capacity,[Out]IntPtr[] platforms,out uint count);
    [DllImport("OpenCL.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int clGetPlatformInfo(IntPtr platform,uint key,UIntPtr capacity,[Out]byte[] value,out UIntPtr actual);
    [DllImport("OpenCL.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int clGetDeviceIDs(IntPtr platform,ulong type,uint capacity,IntPtr devices,out uint count);
    static string PlatformText(IntPtr platform,uint key) {
        var value=new byte[512]; UIntPtr length;
        return clGetPlatformInfo(platform,key,(UIntPtr)value.Length,value,out length)==0
            ? Encoding.ASCII.GetString(value).TrimEnd('\0') : "";
    }
    internal static bool IsIntelGraphicsRuntime(string vendor,string name,string version) {
        return vendor.StartsWith("Intel",StringComparison.OrdinalIgnoreCase) &&
            (version.IndexOf("NEO",StringComparison.OrdinalIgnoreCase)>=0 ||
             name.StartsWith("Intel(R) OpenCL Graphics",StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("Intel(R) OpenCL HD Graphics",StringComparison.OrdinalIgnoreCase));
    }
    static bool HasIntelCompute() {
        try {
            uint count;
            if(clGetPlatformIDs(0,null,out count)!=0 || count==0 || count>256) return false;
            var platforms=new IntPtr[count];
            if(clGetPlatformIDs(count,platforms,out count)!=0) return false;
            foreach(IntPtr platform in platforms) {
                if(IsIntelGraphicsRuntime(PlatformText(platform,0x903),PlatformText(platform,0x902),PlatformText(platform,0x901)) &&
                    clGetDeviceIDs(platform,4,0,IntPtr.Zero,out count)==0 && count>0) return true;
            }
        } catch(DllNotFoundException) { }
          catch(EntryPointNotFoundException) { }
        return false;
    }
}
}
