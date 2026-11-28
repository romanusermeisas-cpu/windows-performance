using System;
using System.IO;
using System.Runtime.InteropServices;

namespace WindowsPerformance {
internal interface INvidiaProfile {
    RegData ReadNvidia(string name);
    void WriteNvidia(string name,RegData value);
}

// NVAPI DRS works on the base profile. Application-specific overrides take precedence.
internal sealed class NvidiaProfile : IDisposable {
    IntPtr session,profile;
    bool initialized;
    [DllImport("nvapi64.dll",EntryPoint="nvapi_QueryInterface",CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr Query(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Simple();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Create(out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SessionCall(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int BaseProfile(IntPtr session,out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Get(IntPtr session,IntPtr profile,uint id,ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Set(IntPtr session,IntPtr profile,ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Reset(IntPtr session,IntPtr profile,uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ListIds([Out]uint[] ids,ref uint count);

    // NVDRS_SETTING_V1 is packed on four-byte boundaries. Each union also holds a 4096-byte binary payload and its size.
    [StructLayout(LayoutKind.Explicit,Pack=4,Size=12320)]
    struct Setting {
        [FieldOffset(0)] internal uint Version;
        [FieldOffset(4100)] internal uint Id;
        [FieldOffset(4104)] internal uint Type;
        [FieldOffset(4108)] internal uint Location;
        [FieldOffset(4112)] internal uint Predefined;
        [FieldOffset(4116)] internal uint HasFactoryValue;
        [FieldOffset(8220)] internal uint Current;
    }
    static T Function<T>(uint id) where T:class {
        var address=Query(id);
        if(address==IntPtr.Zero) throw new NotSupportedException("Драйвер NVIDIA не поддерживает эту функцию.");
        return Marshal.GetDelegateForFunctionPointer(address,typeof(T)) as T;
    }
    static void Check(int result) {
        if(result!=0) throw new IOException("Драйвер NVIDIA вернул код NVAPI "+result+".");
    }
    internal NvidiaProfile() {
        Check(Function<Simple>(0x0150e828)());
        initialized=true;
        try {
            Check(Function<Create>(0x0694d52e)(out session));
            Check(Function<SessionCall>(0x375dbd6b)(session));
            Check(Function<BaseProfile>(0xda8466a0)(session,out profile));
        } catch { Dispose(); throw; }
    }
    public void Dispose() {
        try {
            if(session!=IntPtr.Zero) Function<SessionCall>(0xdad9cff8)(session);
        } finally {
            session=IntPtr.Zero;
            if(initialized) { initialized=false; Function<Simple>(0xd22bdd7e)(); }
        }
    }
    internal static RegData Access(string name,RegData write) {
        using(var driver=new NvidiaProfile()) return driver.AccessSetting(name,write);
    }
    internal RegData AccessSetting(string name,RegData write) {
        uint id;
        switch(name) {
            case "FRL_FPS": id=0x10835002;break;
            case "QUALITY_ENHANCEMENTS": id=0x00ce2691;break;
            default: throw new InvalidDataException("Неизвестный параметр профиля NVIDIA.");
        }
        var data=new Setting {Version=(uint)Marshal.SizeOf(typeof(Setting)) | (1u<<16)};
        int result=Function<Get>(0x73bf8338)(session,profile,id,ref data);
        var before=new RegData {Kind="DWord"};
        if(result==-160) {
            // No entry in the profile. Only offer the driver default if NVAPI recognizes this setting.
            var ids=new uint[16384];uint count=(uint)ids.Length;
            Check(Function<ListIds>(0xf020614a)(ids,ref count));
            if(Array.IndexOf(ids,id,0,checked((int)count))<0) throw new NotSupportedException("Параметр отсутствует в драйвере NVIDIA.");
        } else {
            Check(result);
            if(data.Type!=0 || data.Id!=id) throw new InvalidDataException("Неподдерживаемый формат параметра NVIDIA.");
            before.Exists=data.Predefined==0 && data.Location==0;
            before.Number=data.Current;
        }
        if(write!=null) {
            if(write.Exists) {
                var next=new Setting {Version=(uint)Marshal.SizeOf(typeof(Setting)) | (1u<<16),Id=id,Current=checked((uint)write.Number)};
                Check(Function<Set>(0x577dd202)(session,profile,ref next));
            } else if(before.Exists) {
                Check(Function<Reset>(data.HasFactoryValue!=0?0x53f0381eu:0xe4a26362u)(session,profile,id));
            } else return before;
            Check(Function<SessionCall>(0xfcbc7e14)(session));
        }
        return before;
    }
}
}
