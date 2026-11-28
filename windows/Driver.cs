using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

// Virtual Display Driver(MttVDD, 署名済みUMDF)のインストール。管理者権限で実行されます。
static class DriverInstaller
{
    static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid cls, IntPtr hwnd);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid cls, string? desc, IntPtr hwnd, int flags, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA d, int prop, byte[] buf, int size);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiCallClassInstaller(int fn, IntPtr set, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(ref Guid cls, string? enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInfo(IntPtr set, int idx, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA d, int prop, out int type, byte[] buf, int size, out int req);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hwid, string inf, int flags, out bool reboot);

    static bool Exists()
    {
        var cls = DisplayClass;
        var h = SetupDiGetClassDevsW(ref cls, null, IntPtr.Zero, 2 /*DIGCF_PRESENT*/);
        var d = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
        try
        {
            for (int i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
            {
                var buf = new byte[2048];
                if (SetupDiGetDeviceRegistryPropertyW(h, ref d, 1 /*HARDWAREID*/, out _, buf, buf.Length, out _)
                    && Encoding.Unicode.GetString(buf).Contains("MttVDD", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(h); }
        return false;
    }

    public static (bool ok, string msg) Install()
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "VirtualDisplayDriver");
            var inf = Path.Combine(dir, "MttVDD.inf");
            if (!File.Exists(inf)) return (false, "ドライバーファイルが見つかりませんでした");

            // 設定ファイル(タブレット向けの16:10解像度を追加)
            Directory.CreateDirectory(@"C:\VirtualDisplayDriver");
            var xmlPath = @"C:\VirtualDisplayDriver\vdd_settings.xml";
            if (!File.Exists(xmlPath))
            {
                var doc = XDocument.Load(Path.Combine(dir, "vdd_settings.xml"));
                var res = doc.Root!.Element("resolutions")!;
                foreach (var (w, h) in new[] { (1280, 800), (1920, 1200), (2560, 1600) })
                    res.Add(new XElement("resolution", new XElement("width", w), new XElement("height", h), new XElement("refresh_rate", 60)));
                doc.Save(xmlPath);
            }

            // ドライバーパッケージを登録
            var psi = new ProcessStartInfo("pnputil.exe", $"/add-driver \"{inf}\" /install")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi)!) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); }

            if (!Exists())
            {
                // devconと同じ手順でルートデバイスを作成
                var cls = DisplayClass;
                var set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
                var d = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiCreateDeviceInfoW(set, "Display", ref cls, null, IntPtr.Zero, 1 /*DICD_GENERATE_ID*/, ref d))
                    return (false, "デバイスの作成に失敗しました (" + Marshal.GetLastWin32Error() + ")");
                var hw = Encoding.Unicode.GetBytes("Root\\MttVDD\0\0");
                if (!SetupDiSetDeviceRegistryPropertyW(set, ref d, 1, hw, hw.Length))
                    return (false, "ハードウェアIDの設定に失敗しました (" + Marshal.GetLastWin32Error() + ")");
                if (!SetupDiCallClassInstaller(0x19 /*DIF_REGISTERDEVICE*/, set, ref d))
                    return (false, "デバイスの登録に失敗しました (" + Marshal.GetLastWin32Error() + ")");
                SetupDiDestroyDeviceInfoList(set);
                if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, "Root\\MttVDD", inf, 1 /*INSTALLFLAG_FORCE*/, out _))
                    return (false, "ドライバーの適用に失敗しました (" + Marshal.GetLastWin32Error() + ")");
            }
            return (true, "インストールしました。数秒後にモニター一覧を更新してください。");
        }
        catch (Exception ex) { return (false, "失敗しました: " + ex.Message); }
    }
}
