using System.Runtime.InteropServices;
using System.Text;

// Android Open Accessory(AOA)ホスト。libusbでタブレットをアクセサリーモードに切り替え、
// バルク転送で直接やり取りします(TCP/UDP/adbは使いません)。
class Aoa : IDisposable
{
    const string Lib = "libusb-1.0.dll";
    [DllImport(Lib)] static extern int libusb_init(IntPtr ctx);
    [DllImport(Lib)] static extern void libusb_exit(IntPtr ctx);
    [DllImport(Lib)] static extern IntPtr libusb_get_device_list(IntPtr ctx, out IntPtr list);
    [DllImport(Lib)] static extern void libusb_free_device_list(IntPtr list, int unref);
    [DllImport(Lib)] static extern int libusb_get_device_descriptor(IntPtr dev, byte[] desc);
    [DllImport(Lib)] static extern int libusb_open(IntPtr dev, out IntPtr h);
    [DllImport(Lib)] static extern void libusb_close(IntPtr h);
    [DllImport(Lib)] static extern int libusb_claim_interface(IntPtr h, int iface);
    [DllImport(Lib)] static extern int libusb_release_interface(IntPtr h, int iface);
    [DllImport(Lib)]
    static extern int libusb_control_transfer(IntPtr h, byte reqType, byte req, ushort value, ushort index, byte[] data, ushort len, uint timeout);
    [DllImport(Lib)]
    static extern int libusb_bulk_transfer(IntPtr h, byte ep, IntPtr data, int len, out int transferred, uint timeout);

    const int TIMEOUT = -7;
    IntPtr ctx = IntPtr.Zero, h = IntPtr.Zero;
    byte epIn, epOut;
    int iface = -1;

    public static string Manufacturer = "yuduki", Model = "VMonitor", Version = "1.0";

    static bool IsAccessory(ushort vid, ushort pid) => vid == 0x18D1 && pid >= 0x2D00 && pid <= 0x2D05;

    List<(IntPtr dev, ushort vid, ushort pid, byte cls)> Enum(out IntPtr list)
    {
        var res = new List<(IntPtr, ushort, ushort, byte)>();
        long n = (long)libusb_get_device_list(ctx, out list);
        for (int i = 0; i < n; i++)
        {
            var dev = Marshal.ReadIntPtr(list, i * IntPtr.Size);
            var d = new byte[18];
            if (libusb_get_device_descriptor(dev, d) != 0) continue;
            res.Add((dev, (ushort)(d[8] | d[9] << 8), (ushort)(d[10] | d[11] << 8), d[4]));
        }
        return res;
    }

    public static Aoa? Open(Action<string> status, Func<bool> alive)
    {
        var a = new Aoa();
        if (libusb_init(IntPtr.Zero) != 0) { status("libusbを初期化できませんでした"); return null; }
        a.ctx = IntPtr.Zero;
        bool present;
        if (a.TryOpenAccessory(out present)) return a;
        if (!present)
        {
            status("アクセサリーモードに切り替えています…");
            if (!a.SwitchAll())
            {
                status("切り替えできるタブレットが見つかりませんでした。タブレットのWinUSBドライバー設定をご確認ください");
                a.Dispose(); return null;
            }
            for (int i = 0; i < 30 && alive(); i++)
            {
                Thread.Sleep(500);
                if (a.TryOpenAccessory(out present)) return a;
                if (present) break;
            }
        }
        status(present
            ? "アクセサリーデバイスを開けませんでした。ZadigでAndroid Accessory Interface(18D1:2D00)にWinUSBを設定してください"
            : "タブレットが切り替わりませんでした。画面ロックを解除してもう一度お試しください");
        a.Dispose();
        return null;
    }

    bool TryOpenAccessory(out bool present)
    {
        present = false;
        var devs = Enum(out var list);
        try
        {
            foreach (var d in devs)
            {
                if (!IsAccessory(d.vid, d.pid)) continue;
                present = true;
                if (libusb_open(d.dev, out var hh) != 0) continue;
                if (Setup(hh)) { h = hh; return true; }
                libusb_close(hh);
            }
        }
        finally { libusb_free_device_list(list, 1); }
        return false;
    }

    // 設定ディスクリプタからバルクIN/OUTを探してインターフェースを確保
    bool Setup(IntPtr hh)
    {
        var buf = new byte[1024];
        int len = libusb_control_transfer(hh, 0x80, 6, 0x0200, 0, buf, (ushort)buf.Length, 2000);
        if (len < 9) return false;
        int pos = 0, cur = -1;
        var ins = new Dictionary<int, byte>(); var outs = new Dictionary<int, byte>();
        while (pos + 2 <= len)
        {
            int bl = buf[pos], bt = buf[pos + 1];
            if (bl < 2) break;
            if (bt == 4) cur = buf[pos + 2];
            else if (bt == 5 && cur >= 0 && (buf[pos + 3] & 3) == 2)
            {
                byte ep = buf[pos + 2];
                if ((ep & 0x80) != 0) ins.TryAdd(cur, ep); else outs.TryAdd(cur, ep);
            }
            pos += bl;
        }
        foreach (var kv in ins)
            if (outs.TryGetValue(kv.Key, out var o))
            {
                if (libusb_claim_interface(hh, kv.Key) != 0) return false;
                iface = kv.Key; epIn = kv.Value; epOut = o;
                return true;
            }
        return false;
    }

    // WinUSBで開ける全デバイスにAOAを問い合わせ、対応していればアクセサリーモードへ
    bool SwitchAll()
    {
        bool any = false;
        var devs = Enum(out var list);
        try
        {
            foreach (var d in devs)
            {
                if (IsAccessory(d.vid, d.pid) || d.cls == 9) continue; // アクセサリー済み/ハブは除外
                if (libusb_open(d.dev, out var hh) != 0) continue;
                try
                {
                    var p = new byte[2];
                    if (libusb_control_transfer(hh, 0xC0, 51, 0, 0, p, 2, 1000) != 2) continue;
                    if ((p[0] | p[1] << 8) < 1) continue;
                    string[] s = { Manufacturer, Model, "Virtual monitor", Version, "", "0001" };
                    for (ushort i = 0; i < s.Length; i++)
                    {
                        var b = Encoding.UTF8.GetBytes(s[i] + "\0");
                        libusb_control_transfer(hh, 0x40, 52, 0, i, b, (ushort)b.Length, 1000);
                    }
                    libusb_control_transfer(hh, 0x40, 53, 0, 0, Array.Empty<byte>(), 0, 1000);
                    any = true;
                }
                finally { libusb_close(hh); }
            }
        }
        finally { libusb_free_device_list(list, 1); }
        return any;
    }

    public bool Write(byte[] b, int n)
    {
        var gh = GCHandle.Alloc(b, GCHandleType.Pinned);
        try
        {
            int off = 0;
            while (off < n)
            {
                int len = Math.Min(65536, n - off);
                int rc = libusb_bulk_transfer(h, epOut, gh.AddrOfPinnedObject() + off, len, out int t, 5000);
                off += t;
                if (rc != 0 && !(rc == TIMEOUT && t > 0)) return false;
            }
            return true;
        }
        finally { gh.Free(); }
    }

    // 戻り値false=切断。got=0はタイムアウト(データなし)
    public bool Read(byte[] b, out int got)
    {
        var gh = GCHandle.Alloc(b, GCHandleType.Pinned);
        try
        {
            int rc = libusb_bulk_transfer(h, epIn, gh.AddrOfPinnedObject(), b.Length, out got, 200);
            return rc == 0 || rc == TIMEOUT;
        }
        finally { gh.Free(); }
    }

    public void Dispose()
    {
        if (h != IntPtr.Zero)
        {
            if (iface >= 0) libusb_release_interface(h, iface);
            libusb_close(h); h = IntPtr.Zero;
        }
        libusb_exit(ctx);
    }
}
