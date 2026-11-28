using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

ApplicationConfiguration.Initialize();
if (args.Length > 0 && args[0] == "--install-driver")
{
    var (ok, m) = DriverInstaller.Install();
    MessageBox.Show(m, "VMonitor");
    return ok ? 0 : 1;
}
Application.Run(new MainForm());
return 0;

class Enc
{
    public Process P = null!;
    public Stream Out = null!;
    public byte[] First = null!;
    public int N;
    public string Name = "";
}

// ffmpegが出すAnnex-B H.264を、AUD(アクセスユニット区切り)でフレーム単位に分ける
class AuSplitter
{
    byte[] acc = new byte[1 << 21];
    int len, auStart = -1, scan;
    readonly Action<byte[], int, int> emit;
    public AuSplitter(Action<byte[], int, int> e) { emit = e; }

    public void Feed(byte[] src, int n)
    {
        if (len + n > acc.Length) Array.Resize(ref acc, Math.Max(acc.Length * 2, len + n));
        Buffer.BlockCopy(src, 0, acc, len, n);
        len += n;
        for (int i = scan; i + 3 < len; i++)
        {
            if (acc[i] == 0 && acc[i + 1] == 0 && acc[i + 2] == 1 && (acc[i + 3] & 0x1f) == 9)
            {
                int b = (i > 0 && acc[i - 1] == 0 && i - 1 > auStart) ? i - 1 : i;
                if (auStart >= 0) emit(acc, auStart, b - auStart);
                auStart = b;
            }
        }
        int keep = auStart >= 0 ? auStart : Math.Max(0, len - 3);
        if (keep > 0)
        {
            Buffer.BlockCopy(acc, keep, acc, 0, len - keep);
            len -= keep;
            if (auStart >= 0) auStart = 0;
        }
        scan = Math.Max(auStart >= 0 ? auStart + 1 : 0, len - 3);
    }
}

class MainForm : Form
{
    readonly ComboBox cmb = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 340 };
    readonly NumericUpDown fps = new() { Minimum = 15, Maximum = 120, Value = 60 };
    readonly NumericUpDown mbps = new() { Minimum = 2, Maximum = 100, Value = 20 };
    readonly Button btn = new() { Text = "開始", Width = 120 };
    readonly Button refresh = new() { Text = "モニター一覧を更新", Width = 240 };
    readonly Button inst = new() { Text = "Androidアプリをインストール", Width = 240 };
    readonly Button drv = new() { Text = "仮想ディスプレイドライバーをインストール", Width = 300 };
    readonly Button zad = new() { Text = "Zadigを起動 (WinUSB設定)", Width = 300 };
    readonly Label status = new() { AutoSize = true, MaximumSize = new Size(340, 0), Text = "待機中です" };
    volatile bool running;
    Process? proc;
    List<DxgiOut> outs = new();
    byte[] msgBuf = new byte[1 << 20];

    public MainForm()
    {
        Text = "VMonitor";
        ClientSize = new Size(380, 560);
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), WrapContents = false, AutoScroll = true };
        p.Controls.Add(new Label { Text = "送信するモニター", AutoSize = true });
        p.Controls.Add(cmb);
        p.Controls.Add(refresh);
        p.Controls.Add(new Label { Text = "フレームレート (fps)", AutoSize = true });
        p.Controls.Add(fps);
        p.Controls.Add(new Label { Text = "ビットレート (Mbps)", AutoSize = true });
        p.Controls.Add(mbps);
        p.Controls.Add(btn);
        p.Controls.Add(inst);
        p.Controls.Add(drv);
        p.Controls.Add(zad);
        p.Controls.Add(status);
        Controls.Add(p);
        RefreshList();

        refresh.Click += (_, _) => RefreshList();
        btn.Click += (_, _) =>
        {
            if (running) { running = false; try { proc?.Kill(true); } catch { } return; }
            if (cmb.SelectedIndex < 0 || cmb.SelectedIndex >= outs.Count) { status.Text = "モニターが見つかりませんでした"; return; }
            var o = outs[cmb.SelectedIndex]; int f = (int)fps.Value, m = (int)mbps.Value;
            btn.Text = "停止";
            Task.Run(() => Run(o, f, m));
        };
        inst.Click += (_, _) =>
        {
            var apk = Path.Combine(AppContext.BaseDirectory, "vmonitor.apk");
            status.Text = "インストール中です…";
            Task.Run(() => { var r = Adb($"install -r \"{apk}\""); SetStatus(r.Contains("Success") ? "インストールしました" : "失敗しました: " + r.Trim()); });
        };
        drv.Click += (_, _) =>
        {
            status.Text = "管理者権限でインストールします…";
            Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo(Environment.ProcessPath!, "--install-driver") { UseShellExecute = true, Verb = "runas" };
                    Process.Start(psi)?.WaitForExit();
                    Thread.Sleep(3000);
                    if (IsHandleCreated) BeginInvoke(() => { RefreshList(); status.Text = "完了しました。仮想モニターが一覧に出ているかご確認ください"; });
                }
                catch { SetStatus("キャンセルされました"); }
            });
        };
        zad.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(AppFile("zadig.exe"), "") { UseShellExecute = true, Verb = "runas" });
                status.Text = "Zadig: Options > List All Devices で、タブレット(または Android Accessory Interface 18D1:2D00)を選び、WinUSBを入れてください";
            }
            catch { status.Text = "Zadigを起動できませんでした"; }
        };
        FormClosing += (_, _) => { running = false; try { proc?.Kill(true); } catch { } };
    }

    void RefreshList()
    {
        try { outs = Dxgi.List(); } catch (Exception ex) { outs = new(); status.Text = "モニター一覧を取得できませんでした: " + ex.Message; }
        cmb.Items.Clear();
        for (int i = 0; i < outs.Count; i++)
            cmb.Items.Add($"{i + 1}: {outs[i].Name.TrimStart('\\', '.')}  {outs[i].Rect.Width}x{outs[i].Rect.Height}  (GPU{outs[i].Adapter}/出力{outs[i].Output})");
        int sel = outs.FindIndex(o => o.Rect.X != 0 || o.Rect.Y != 0);
        if (cmb.Items.Count > 0) cmb.SelectedIndex = sel >= 0 ? sel : 0;
    }

    void SetStatus(string s) { if (IsHandleCreated) BeginInvoke(() => status.Text = s); }

    static string AppFile(string name, string sub = "")
    {
        var p = Path.Combine(AppContext.BaseDirectory, sub, name);
        return File.Exists(p) ? p : name;
    }

    static string Adb(string args)
    {
        var psi = new ProcessStartInfo(AppFile("adb.exe", "platform-tools"), args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return o;
    }

    static string BuildArgs(string enc, DxgiOut o, int fps, int mbps)
    {
        string vf = $"ddagrab=output_idx={o.Output}:framerate={fps},hwdownload,format=bgra,scale=trunc(iw/2)*2:trunc(ih/2)*2";
        string codec = enc switch
        {
            "h264_nvenc" => "-c:v h264_nvenc -preset p1 -tune ll -rc cbr",
            "h264_amf" => "-c:v h264_amf -usage ultralowlatency -quality speed -rc cbr",
            "h264_qsv" => "-c:v h264_qsv -preset veryfast -look_ahead 0",
            _ => "-c:v libx264 -preset ultrafast -tune zerolatency",
        };
        return $"-hide_banner -loglevel error -nostdin -init_hw_device d3d11va=hw:{o.Adapter} -filter_hw_device hw " +
               $"-filter_complex \"{vf}\" {codec} -b:v {mbps}M -maxrate {mbps}M -bufsize {Math.Max(1, mbps / 4)}M -bf 0 -g {fps * 2} " +
               "-bsf:v h264_metadata=aud=insert -flush_packets 1 -f h264 pipe:1";
    }

    // GPUエンコーダーを順に試し、最初にデータが出たものを使う(最後はCPUのx264)
    Enc? StartEncoder(DxgiOut o, int fps, int mbps, out string errs)
    {
        var all = new StringBuilder();
        foreach (var name in new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" })
        {
            var psi = new ProcessStartInfo(AppFile("ffmpeg.exe"), BuildArgs(name, o, fps, mbps))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            Process p;
            try { p = Process.Start(psi)!; }
            catch (Exception ex) { all.AppendLine($"[{name}] {ex.Message}"); continue; }
            var err = new StringBuilder();
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
            p.BeginErrorReadLine();
            var first = new byte[1 << 16];
            var t = p.StandardOutput.BaseStream.ReadAsync(first, 0, first.Length);
            bool ok = false;
            try { ok = t.Wait(5000) && t.Result > 0; } catch { }
            if (ok)
            {
                proc = p; errs = "";
                return new Enc { P = p, Out = p.StandardOutput.BaseStream, First = first, N = t.Result, Name = name };
            }
            try { p.Kill(true); } catch { }
            lock (err) all.AppendLine($"[{name}] {err}");
        }
        errs = all.ToString();
        return null;
    }

    void Send(Aoa usb, byte type, byte[] data, int off, int n)
    {
        if (msgBuf.Length < n + 5) msgBuf = new byte[Math.Max(msgBuf.Length * 2, n + 5)];
        BinaryPrimitives.WriteInt32BigEndian(msgBuf, n + 1);
        msgBuf[4] = type;
        Buffer.BlockCopy(data, off, msgBuf, 5, n);
        if (!usb.Write(msgBuf, n + 5)) throw new IOException("USBが切断されました");
    }

    void Run(DxgiOut o, int fpsV, int mbpsV)
    {
        running = true;
        Aoa? usb = null;
        try
        {
            SetStatus("USBのタブレットを探しています…");
            usb = Aoa.Open(SetStatus, () => running);
            if (usb == null) return;
            var u = usb;
            var rect = o.Rect;
            new Thread(() => ReadEvents(u, rect)) { IsBackground = true }.Start();

            SetStatus("エンコーダーを起動しています…");
            var enc = StartEncoder(o, fpsV, mbpsV, out var errs);
            if (enc == null)
            {
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vmonitor.log"), errs); } catch { }
                SetStatus("ffmpegを起動できませんでした (vmonitor.logをご確認ください)");
                return;
            }
            var init = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(init, rect.Width & ~1);
            BinaryPrimitives.WriteInt32BigEndian(init.AsSpan(4), rect.Height & ~1);
            Send(u, 1, init, 0, 8);
            SetStatus($"配信中です ({enc.Name})");

            var sp = new AuSplitter((b, off, n) => Send(u, 0, b, off, n));
            sp.Feed(enc.First, enc.N);
            var chunk = new byte[1 << 16];
            int r;
            while (running && (r = enc.Out.Read(chunk, 0, chunk.Length)) > 0) sp.Feed(chunk, r);
            SetStatus("停止しました");
        }
        catch (Exception ex) { SetStatus("切断されました: " + ex.Message); }
        finally
        {
            running = false;
            try { proc?.Kill(true); } catch { }
            Thread.Sleep(300);
            usb?.Dispose();
            if (IsHandleCreated) BeginInvoke(() => btn.Text = "開始");
        }
    }

    // タブレットからのタッチ/ペンイベント(15バイト固定)を受け取ってWindowsに注入
    void ReadEvents(Aoa usb, Rectangle rect)
    {
        var rb = new byte[4096];
        var acc = new byte[8192];
        int len = 0;
        try
        {
            while (running && usb.Read(rb, out int got))
            {
                if (got <= 0) continue;
                if (len + got > acc.Length) len = 0;
                Buffer.BlockCopy(rb, 0, acc, len, got);
                len += got;
                int p = 0;
                while (len - p >= 15)
                {
                    Inj.Send(acc[p], acc[p + 1], acc[p + 2],
                        BinaryPrimitives.ReadSingleBigEndian(acc.AsSpan(p + 3)),
                        BinaryPrimitives.ReadSingleBigEndian(acc.AsSpan(p + 7)),
                        BinaryPrimitives.ReadSingleBigEndian(acc.AsSpan(p + 11)), rect);
                    p += 15;
                }
                if (p > 0) { Buffer.BlockCopy(acc, p, acc, 0, len - p); len -= p; }
            }
        }
        catch { }
    }
}

// Windows標準のタッチ/ペン注入(筆圧つき)
static class Inj
{
    const uint NEW = 0x1, INRANGE = 0x2, INCONTACT = 0x4, FIRST = 0x10, DOWN = 0x10000, UPDATE = 0x20000, UP = 0x40000;
    static IntPtr touchDev, penDev;

    [StructLayout(LayoutKind.Sequential)] struct PT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct RC { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)]
    struct PINFO
    {
        public uint type, id, frame, flags;
        public IntPtr src, hwnd;
        public PT pt, ptHm, ptRaw, ptHmRaw;
        public uint time, history;
        public int inputData;
        public uint keyStates;
        public ulong perf;
        public int btnChange;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct TOUCH { public PINFO pi; public uint touchFlags, touchMask; public RC rc, rcRaw; public uint orientation, pressure; }
    [StructLayout(LayoutKind.Sequential)]
    struct PEN { public PINFO pi; public uint penFlags, penMask, pressure, rotation; public int tiltX, tiltY; }
    [StructLayout(LayoutKind.Explicit)]
    struct PTI
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public TOUCH touch;
        [FieldOffset(8)] public PEN pen;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr CreateSyntheticPointerDevice(uint type, uint max, uint mode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectSyntheticPointerInput(IntPtr dev, [In] PTI[] inputs, uint count);

    public static void Send(byte act, byte id, byte tool, float x, float y, float p, Rectangle b)
    {
        if (touchDev == IntPtr.Zero) touchDev = CreateSyntheticPointerDevice(2, 10, 1);
        if (penDev == IntPtr.Zero) penDev = CreateSyntheticPointerDevice(3, 1, 1);
        int px = b.X + (int)(x * (b.Width - 1)), py = b.Y + (int)(y * (b.Height - 1));
        uint pr = (uint)Math.Clamp((int)(p * 1024), 1, 1024);
        uint flags = act == 0 ? NEW | INRANGE | INCONTACT | FIRST | DOWN
                   : act == 1 ? INRANGE | INCONTACT | FIRST | UPDATE : UP;
        bool pen = tool == 1;
        var pi = new PINFO { type = pen ? 3u : 2u, id = pen ? 0u : id, flags = flags, pt = new PT { x = px, y = py } };
        var arr = new PTI[1];
        arr[0].type = pi.type;
        if (pen)
            arr[0].pen = new PEN { pi = pi, penMask = 1, pressure = pr };
        else
        {
            var rc = new RC { l = px - 2, t = py - 2, r = px + 2, b = py + 2 };
            arr[0].touch = new TOUCH { pi = pi, touchMask = 1 | 4, rc = rc, rcRaw = rc, pressure = pr };
        }
        var dev = pen ? penDev : touchDev;
        if (dev != IntPtr.Zero) InjectSyntheticPointerInput(dev, arr, 1);
    }
}
