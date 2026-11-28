using System.Runtime.InteropServices;

record DxgiOut(int Adapter, int Output, string Name, Rectangle Rect);

// DXGIのアダプター/出力番号を列挙(ffmpegのddagrabに渡すため)
static class Dxgi
{
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OUTDESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public RECT rc;
        public int Attached;
        public int Rotation;
        public IntPtr Monitor;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIFactory1
    {
        // IDXGIObject
        [PreserveSig] int O0(); [PreserveSig] int O1(); [PreserveSig] int O2(); [PreserveSig] int O3();
        // IDXGIFactory
        [PreserveSig] int F0(); [PreserveSig] int F1(); [PreserveSig] int F2(); [PreserveSig] int F3(); [PreserveSig] int F4();
        // IDXGIFactory1
        [PreserveSig] int EnumAdapters1(uint i, out IDXGIAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIAdapter1
    {
        [PreserveSig] int O0(); [PreserveSig] int O1(); [PreserveSig] int O2(); [PreserveSig] int O3();
        [PreserveSig] int EnumOutputs(uint i, out IDXGIOutput output);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIOutput
    {
        [PreserveSig] int O0(); [PreserveSig] int O1(); [PreserveSig] int O2(); [PreserveSig] int O3();
        [PreserveSig] int GetDesc(out OUTDESC desc);
    }

    public static List<DxgiOut> List()
    {
        var list = new List<DxgiOut>();
        var g = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref g, out var p) != 0) return list;
        var f = (IDXGIFactory1)Marshal.GetObjectForIUnknown(p);
        Marshal.Release(p);
        uint a = 0;
        while (f.EnumAdapters1(a, out var ad) == 0)
        {
            uint o = 0;
            while (ad.EnumOutputs(o, out var op) == 0)
            {
                if (op.GetDesc(out var d) == 0 && d.Attached != 0)
                    list.Add(new DxgiOut((int)a, (int)o, d.DeviceName,
                        new Rectangle(d.rc.l, d.rc.t, d.rc.r - d.rc.l, d.rc.b - d.rc.t)));
                o++;
            }
            a++;
        }
        return list;
    }
}
