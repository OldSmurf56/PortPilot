// PortPilot helper: port watcher, serial/TCP bridges and mDNS discovery.
// Runs inside PortPilot.exe (PortPilot.exe watch | serial COM5 115200 | tcp host port | mdns),
// or stand-alone when compiled with /define:STANDALONE_HELPER (the Claude artifact build).
// Keep it C# 5 compatible: the artifact build uses the csc.exe that ships with Windows.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PortPilot
{
static class CpbHelper
{
    static readonly object OutLock = new object();
    static void Emit(string line)
    {
        lock (OutLock) { Console.Out.WriteLine(line); Console.Out.Flush(); }
    }

    static string J(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u" + ((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

#if STANDALONE_HELPER
    static int Main(string[] args) { return Run(args); }
#endif

    public static int Run(string[] args)
    {
        // Built as /target:winexe (no console window); stdin/stdout are the pipes from the app.
        var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        w.AutoFlush = true;
        Console.SetOut(w);
        Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)));
        try
        {
            if (args.Length >= 1 && args[0] == "watch") return Watch();
            if (args.Length >= 3 && args[0] == "serial") return Serial(args[1], int.Parse(args[2]));
            if (args.Length >= 3 && args[0] == "tcp") return Tcp(args[1], int.Parse(args[2]));
            if (args.Length >= 1 && args[0] == "mdns") { MdnsScan(); return 0; }
            if (args.Length >= 4 && args[0] == "ota") return Ota(args[1], int.Parse(args[2]), args[3]);
            if (args.Length >= 1 && args[0] == "version") { Console.WriteLine("portpilot-helper 4"); return 0; }
            Console.Error.WriteLine("usage: PortPilot watch | serial COMx baud | tcp host port | mdns | ota host port file.bin");
            return 2;
        }
        catch (Exception ex)
        {
            Emit("{\"t\":\"fatal\",\"msg\":" + J(ex.ToString()) + "}");
            return 1;
        }
    }

    // ------------------------------------------------------------------ native
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, int property, out int regType, byte[] buffer, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key, out uint propType, byte[] buffer, int size, out int required, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, int scope, int profile, int keyType, int access);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out int parent, int devInst, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_ID(int devInst, StringBuilder buffer, int len, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    static readonly IntPtr INVALID = new IntPtr(-1);
    static Guid GUID_PORTS = new Guid("4D36E978-E325-11CE-BFC1-08002BE10318");
    static Guid GUID_MODEM = new Guid("4D36E96D-E325-11CE-BFC1-08002BE10318");
    static DEVPROPKEY BUS_DESC = new DEVPROPKEY { fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), pid = 4 };

    static string RegProp(IntPtr set, ref SP_DEVINFO_DATA d, int prop)
    {
        int type, req;
        var buf = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref d, prop, out type, buf, buf.Length, out req)) return null;
        return Encoding.Unicode.GetString(buf, 0, Math.Max(0, req)).TrimEnd('\0').Split('\0')[0];
    }

    static string BusDesc(IntPtr set, ref SP_DEVINFO_DATA d)
    {
        uint type; int req;
        var buf = new byte[1024];
        try
        {
            if (!SetupDiGetDeviceProperty(set, ref d, ref BUS_DESC, out type, buf, buf.Length, out req, 0)) return null;
            return Encoding.Unicode.GetString(buf, 0, Math.Max(0, req)).TrimEnd('\0');
        }
        catch { return null; }
    }

    class PortInfo
    {
        public string Port, Friendly, Desc, Mfg, Instance, Parent, Bus, Location;
    }

    static List<PortInfo> Enumerate()
    {
        var list = new List<PortInfo>();
        foreach (var g in new[] { GUID_PORTS, GUID_MODEM })
        {
            Guid guid = g;
            IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x2 /*DIGCF_PRESENT*/);
            if (set == INVALID) continue;
            try
            {
                for (int i = 0; ; i++)
                {
                    var d = new SP_DEVINFO_DATA();
                    d.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                    string portName = null;
                    IntPtr hk = SetupDiOpenDevRegKey(set, ref d, 1, 0, 1, 0x20019);
                    if (hk != INVALID && hk != IntPtr.Zero)
                    {
                        using (var key = RegistryKey.FromHandle(new SafeRegistryHandle(hk, true)))
                            portName = key.GetValue("PortName") as string;
                    }
                    if (portName == null || !portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)) continue;
                    var p = new PortInfo();
                    p.Port = portName.ToUpperInvariant();
                    var sb = new StringBuilder(512); int req;
                    if (SetupDiGetDeviceInstanceId(set, ref d, sb, sb.Capacity, out req)) p.Instance = sb.ToString();
                    p.Friendly = RegProp(set, ref d, 0x0C);
                    p.Desc = RegProp(set, ref d, 0x00);
                    p.Mfg = RegProp(set, ref d, 0x0B);
                    p.Location = RegProp(set, ref d, 0x0D);
                    p.Bus = BusDesc(set, ref d);
                    int parent;
                    if (CM_Get_Parent(out parent, d.DevInst, 0) == 0)
                    {
                        var pb = new StringBuilder(512);
                        if (CM_Get_Device_ID(parent, pb, pb.Capacity, 0) == 0) p.Parent = pb.ToString();
                    }
                    if (!list.Any(x => x.Port == p.Port)) list.Add(p);
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        // ports that only exist in SERIALCOMM (virtual drivers etc.)
        foreach (var name in SerialComm())
            if (!list.Any(x => x.Port == name)) list.Add(new PortInfo { Port = name, Friendly = name, Desc = "Serial port" });
        return list;
    }

    static List<string> SerialComm()
    {
        var res = new List<string>();
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            {
                if (k != null)
                    foreach (var v in k.GetValueNames())
                    {
                        var s = k.GetValue(v) as string;
                        if (s != null) res.Add(s.Trim().ToUpperInvariant());
                    }
            }
        }
        catch { }
        res.Sort(StringComparer.Ordinal);
        return res;
    }

    // ------------------------------------------------------------------ watch
    static readonly object StateLock = new object();
    static HashSet<string> skip = new HashSet<string>();
    static HashSet<string> btPorts = new HashSet<string>();
    static List<string> currentPorts = new List<string>();
    static int busyInterval = 4000;
    static volatile bool forceRefresh = true;
    static volatile bool forceBusy = true;
    static volatile bool mdnsRunning = false;

    static int Watch()
    {
        var stdin = new Thread(() =>
        {
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.StartsWith("skip"))
                {
                    var parts = line.Length > 4 ? line.Substring(4).Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries) : new string[0];
                    lock (StateLock) skip = new HashSet<string>(parts.Select(x => x.ToUpperInvariant()));
                }
                else if (line.StartsWith("busy "))
                {
                    int v; if (int.TryParse(line.Substring(5), out v)) busyInterval = v;
                    forceBusy = true;
                }
                else if (line == "refresh") { forceRefresh = true; forceBusy = true; }
                else if (line == "mdns" && !mdnsRunning)
                {
                    mdnsRunning = true;
                    var mt = new Thread(() => { try { MdnsScan(); } catch (Exception ex) { Emit("{\"t\":\"error\",\"msg\":" + J("mdns: " + ex.Message) + "}"); } finally { mdnsRunning = false; } });
                    mt.IsBackground = true; mt.Start();
                }
            }
            Environment.Exit(0); // parent went away
        });
        stdin.IsBackground = true; stdin.Start();

        var busyThread = new Thread(BusyLoop); busyThread.IsBackground = true; busyThread.Start();
        var upThread = new Thread(UploaderLoop); upThread.IsBackground = true; upThread.Start();

        string last = null;
        while (true)
        {
            var names = SerialComm();
            string sig = string.Join(",", names);
            if (forceRefresh || sig != last)
            {
                forceRefresh = false;
                last = sig;
                List<PortInfo> ports;
                try { ports = Enumerate(); } catch (Exception ex) { Emit("{\"t\":\"error\",\"msg\":" + J(ex.Message) + "}"); ports = new List<PortInfo>(); }
                var sb = new StringBuilder("{\"t\":\"ports\",\"ports\":[");
                bool first = true;
                var bt = new HashSet<string>();
                foreach (var p in ports)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"port\":").Append(J(p.Port))
                      .Append(",\"friendly\":").Append(J(p.Friendly))
                      .Append(",\"desc\":").Append(J(p.Desc))
                      .Append(",\"mfg\":").Append(J(p.Mfg))
                      .Append(",\"instance\":").Append(J(p.Instance))
                      .Append(",\"parent\":").Append(J(p.Parent))
                      .Append(",\"bus\":").Append(J(p.Bus))
                      .Append(",\"location\":").Append(J(p.Location)).Append('}');
                    if ((p.Instance ?? "").StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase)) bt.Add(p.Port);
                }
                sb.Append("]}");
                lock (StateLock) { currentPorts = ports.Select(x => x.Port).ToList(); btPorts = bt; }
                Emit(sb.ToString());
                forceBusy = true;
            }
            Thread.Sleep(400);
        }
    }

    // READY / BUSY without touching DTR/RTS: open exclusively and close at once.
    static string Probe(string port)
    {
        string result = "unknown";
        var t = new Thread(() =>
        {
            IntPtr h = CreateFile(@"\\.\" + port, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == INVALID)
            {
                int err = Marshal.GetLastWin32Error();
                result = err == 5 ? "busy" : (err == 2 ? "missing" : "error" + err);
            }
            else { CloseHandle(h); result = "ready"; }
        });
        t.IsBackground = true; t.Start();
        if (!t.Join(1500)) return "timeout";
        return result;
    }

    static void BusyLoop()
    {
        var hung = new HashSet<string>();
        string last = null;
        DateTime next = DateTime.MinValue;
        while (true)
        {
            if (busyInterval > 0 && (forceBusy || DateTime.UtcNow >= next))
            {
                forceBusy = false;
                next = DateTime.UtcNow.AddMilliseconds(Math.Max(1000, busyInterval));
                List<string> ports; HashSet<string> sk, bt;
                lock (StateLock) { ports = currentPorts.ToList(); sk = new HashSet<string>(skip); bt = new HashSet<string>(btPorts); }
                var sb = new StringBuilder("{\"t\":\"busy\",\"state\":{");
                bool first = true;
                foreach (var p in ports)
                {
                    string st;
                    if (sk.Contains(p)) st = "monitor";
                    else if (bt.Contains(p)) st = "skipped"; // never poke Bluetooth RFCOMM links
                    else if (hung.Contains(p)) st = "timeout";
                    else { st = Probe(p); if (st == "timeout") hung.Add(p); }
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(J(p)).Append(':').Append(J(st));
                }
                sb.Append("}}");
                string s = sb.ToString();
                if (s != last) { last = s; Emit(s); }
            }
            Thread.Sleep(250);
        }
    }

    static readonly string[] UploaderNames = { "esptool", "avrdude", "bossac", "openocd", "picotool", "dfu-util", "stm32flash", "esphome", "arduino-cli", "teensy_post_compile", "uf2conv" };

    static void UploaderLoop()
    {
        string last = null;
        while (true)
        {
            try
            {
                var sb = new StringBuilder("{\"t\":\"uploaders\",\"list\":[");
                bool first = true;
                using (var s = new ManagementObjectSearcher("SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE Name LIKE 'python%' OR Name LIKE 'esptool%' OR Name LIKE 'avrdude%' OR Name LIKE 'bossac%' OR Name LIKE 'openocd%' OR Name LIKE 'picotool%' OR Name LIKE 'dfu-util%' OR Name LIKE 'stm32flash%' OR Name LIKE 'esphome%' OR Name LIKE 'arduino-cli%'"))
                {
                    foreach (ManagementObject mo in s.Get())
                    {
                        string name = (mo["Name"] as string) ?? "";
                        string cmd = (mo["CommandLine"] as string) ?? "";
                        string lname = name.ToLowerInvariant(), lcmd = cmd.ToLowerInvariant();
                        string tool = null;
                        foreach (var u in UploaderNames)
                            if (lname.StartsWith(u) || lcmd.Contains(u)) { tool = u; break; }
                        if (tool == null) continue;
                        // esphome / arduino-cli only count when uploading or reading logs
                        if ((tool == "esphome" || tool == "arduino-cli") && !(lcmd.Contains(" upload") || lcmd.Contains(" run") || lcmd.Contains(" logs") || lcmd.Contains(" monitor"))) continue;
                        if (tool == "arduino-cli" && lcmd.Contains("daemon")) continue;
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append("{\"pid\":").Append(Convert.ToString(mo["ProcessId"]))
                          .Append(",\"tool\":").Append(J(tool))
                          .Append(",\"cmd\":").Append(J(cmd.Length > 400 ? cmd.Substring(0, 400) : cmd)).Append('}');
                    }
                }
                sb.Append("]}");
                string str = sb.ToString();
                if (str != last) { last = str; Emit(str); }
            }
            catch (Exception ex) { Emit("{\"t\":\"error\",\"msg\":" + J("uploader scan: " + ex.Message) + "}"); Thread.Sleep(10000); }
            Thread.Sleep(1200);
        }
    }

    // ------------------------------------------------------------------ serial bridge
    static SerialPort sp;
    static readonly object SpLock = new object();
    static volatile bool wantOpen = true;
    static string portName;
    static int baudRate;
    static bool dtr, rts;
    static string lastErr;

    static void Status(string s) { Emit("S " + s); }

    static void TryOpen()
    {
        lock (SpLock)
        {
            if (sp != null && sp.IsOpen) return;
            try
            {
                var p = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One);
                p.Handshake = Handshake.None;
                p.DtrEnable = dtr;     // set before Open: no DTR/RTS pulse on connect
                p.RtsEnable = rts;
                p.ReadTimeout = 100;
                p.WriteTimeout = 1500;
                p.ReadBufferSize = 1 << 16;
                p.Open();
                sp = p;
                lastErr = null;
                Status("open");
            }
            catch (Exception ex)
            {
                string m = ex.Message;
                if (m != lastErr) { lastErr = m; Emit("E " + m.Replace('\r', ' ').Replace('\n', ' ')); Status("waiting"); }
            }
        }
    }

    static void ClosePort(string why)
    {
        lock (SpLock)
        {
            if (sp != null)
            {
                try { sp.Close(); } catch { }
                try { sp.Dispose(); } catch { }
                sp = null;
                Status(why);
            }
        }
    }

    static int Serial(string port, int baud)
    {
        portName = port.ToUpperInvariant(); baudRate = baud;
        var reader = new Thread(() =>
        {
            var buf = new byte[8192];
            while (true)
            {
                SerialPort p;
                lock (SpLock) p = sp;
                if (p == null)
                {
                    if (wantOpen) TryOpen();
                    Thread.Sleep(wantOpen ? 400 : 100);
                    continue;
                }
                try
                {
                    int n = p.BaseStream.Read(buf, 0, buf.Length);
                    if (n > 0) Emit("D " + Convert.ToBase64String(buf, 0, n));
                }
                catch (TimeoutException) { }
                catch (Exception)
                {
                    if (wantOpen) { ClosePort("lost"); Thread.Sleep(300); }
                    else Thread.Sleep(50);
                }
            }
        });
        reader.IsBackground = true; reader.Start();

        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            try
            {
                if (line.StartsWith("W "))
                {
                    var bytes = Convert.FromBase64String(line.Substring(2));
                    lock (SpLock) { if (sp != null && sp.IsOpen) sp.Write(bytes, 0, bytes.Length); else Emit("E port not open, nothing sent"); }
                }
                else if (line == "OPEN") { wantOpen = true; TryOpen(); }
                else if (line == "CLOSE") { wantOpen = false; ClosePort("yielded"); }
                else if (line.StartsWith("BAUD "))
                {
                    baudRate = int.Parse(line.Substring(5));
                    lock (SpLock) { if (sp != null && sp.IsOpen) sp.BaudRate = baudRate; }
                    Status("baud " + baudRate);
                }
                else if (line.StartsWith("DTR ")) { dtr = line.EndsWith("1"); lock (SpLock) { if (sp != null && sp.IsOpen) sp.DtrEnable = dtr; } }
                else if (line.StartsWith("RTS ")) { rts = line.EndsWith("1"); lock (SpLock) { if (sp != null && sp.IsOpen) sp.RtsEnable = rts; } }
                else if (line.StartsWith("RESET")) Reset(line.Length > 6 ? line.Substring(6).Trim() : "en");
                else if (line == "QUIT") break;
            }
            catch (Exception ex) { Emit("E " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')); }
        }
        wantOpen = false;
        ClosePort("closed");
        return 0;
    }

    static void Lines(bool d, bool r, int ms)
    {
        lock (SpLock) { if (sp == null || !sp.IsOpen) return; sp.DtrEnable = d; sp.RtsEnable = r; }
        if (ms > 0) Thread.Sleep(ms);
    }

    static void Reset(string mode)
    {
        lock (SpLock) { if (sp == null || !sp.IsOpen) { Emit("E port not open"); return; } }
        if (mode == "dtr")            // Arduino AVR style: DTR pulse through the auto-reset capacitor
        {
            Lines(false, false, 50); Lines(true, false, 120); Lines(false, false, 0);
        }
        else if (mode == "boot")      // ESP32 classic download mode (esptool sequence)
        {
            Lines(false, true, 100); Lines(true, false, 50); Lines(false, false, 0);
        }
        else if (mode == "usbjtag")   // ESP32-S3/C3 native USB-Serial-JTAG hard reset
        {
            Lines(false, false, 50); Lines(false, true, 100); Lines(false, false, 0);
        }
        else                          // ESP / most dev boards: RTS -> EN low
        {
            Lines(false, true, 120); Lines(false, false, 0);
        }
        lock (SpLock) { if (sp != null && sp.IsOpen) { sp.DtrEnable = dtr; sp.RtsEnable = rts; } }
        Status("reset " + mode);
    }

    // ------------------------------------------------------------------ mDNS discovery (_esphomelib._tcp)
    const string SERVICE = "_esphomelib._tcp.local";

    class MdnsData
    {
        public HashSet<string> Instances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> SrvTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> SrvPort = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, string>> Txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> A = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> From = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    static byte[] DnsQuery(string name, ushort type)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 12);
        foreach (var label in name.Split('.'))
        {
            var lb = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)lb.Length); ms.Write(lb, 0, lb.Length);
        }
        ms.WriteByte(0);
        ms.WriteByte((byte)(type >> 8)); ms.WriteByte((byte)type);
        ms.WriteByte(0x80); ms.WriteByte(0x01); // class IN + "unicast response" bit
        return ms.ToArray();
    }

    static string ReadName(byte[] b, ref int off)
    {
        var parts = new List<string>();
        int pos = off, jumps = 0; bool jumped = false;
        while (pos < b.Length)
        {
            int len = b[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= b.Length) break;
                int ptr = ((len & 0x3F) << 8) | b[pos + 1];
                if (!jumped) off = pos + 2;
                jumped = true; pos = ptr;
                if (++jumps > 30) break;
                continue;
            }
            if (pos + 1 + len > b.Length) break;
            parts.Add(Encoding.UTF8.GetString(b, pos + 1, len));
            pos += len + 1;
        }
        if (!jumped) off = pos;
        return string.Join(".", parts);
    }

    static void ParseDns(byte[] b, string from, MdnsData d)
    {
        if (b.Length < 12) return;
        int qd = (b[4] << 8) | b[5], an = (b[6] << 8) | b[7], ns = (b[8] << 8) | b[9], ar = (b[10] << 8) | b[11];
        int off = 12;
        for (int i = 0; i < qd && off < b.Length; i++) { ReadName(b, ref off); off += 4; }
        int total = an + ns + ar;
        for (int i = 0; i < total && off + 10 <= b.Length; i++)
        {
            string name = ReadName(b, ref off);
            if (off + 10 > b.Length) break;
            int type = (b[off] << 8) | b[off + 1];
            int rdlen = (b[off + 8] << 8) | b[off + 9];
            int rd = off + 10;
            off = rd + rdlen;
            if (off > b.Length) break;
            if (type == 12 && name.Equals(SERVICE, StringComparison.OrdinalIgnoreCase))
            {
                int p = rd; var inst = ReadName(b, ref p);
                d.Instances.Add(inst); d.From[inst] = from;
            }
            else if (type == 33 && rdlen >= 7)
            {
                int p = rd + 6; var target = ReadName(b, ref p);
                d.SrvTarget[name] = target; d.SrvPort[name] = (b[rd + 4] << 8) | b[rd + 5];
                if (name.EndsWith("." + SERVICE, StringComparison.OrdinalIgnoreCase)) { d.Instances.Add(name); d.From[name] = from; }
            }
            else if (type == 16)
            {
                var dict = new Dictionary<string, string>();
                int p = rd;
                while (p < rd + rdlen)
                {
                    int l = b[p++];
                    if (l == 0 || p + l > rd + rdlen) { p += l; continue; }
                    var kv = Encoding.UTF8.GetString(b, p, l); p += l;
                    int eq = kv.IndexOf('=');
                    if (eq > 0) dict[kv.Substring(0, eq)] = kv.Substring(eq + 1); else dict[kv] = "";
                }
                d.Txt[name] = dict;
            }
            else if (type == 1 && rdlen == 4)
            {
                d.A[name] = string.Format("{0}.{1}.{2}.{3}", b[rd], b[rd + 1], b[rd + 2], b[rd + 3]);
            }
        }
    }

    static void MdnsScan()
    {
        var d = new MdnsData();
        var socks = new List<UdpClient>();
        var group = IPAddress.Parse("224.0.0.251");
        var dest = new IPEndPoint(group, 5353);
        var locals = new List<IPAddress>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || !ni.SupportsMulticast) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    locals.Add(ua.Address);
                    try
                    {
                        var u = new UdpClient(new IPEndPoint(ua.Address, 0));
                        u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ua.Address.GetAddressBytes());
                        u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                        socks.Add(u);
                    }
                    catch { }
                }
            }
            catch { }
        }
        UdpClient mc = null; // also listen on 5353 for responders that answer by multicast
        try
        {
            mc = new UdpClient();
            mc.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            mc.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            foreach (var ip in locals) { try { mc.JoinMulticastGroup(group, ip); } catch { } }
        }
        catch { if (mc != null) { try { mc.Close(); } catch { } } mc = null; }
        var all = new List<UdpClient>(socks); if (mc != null) all.Add(mc);

        Action<byte[]> send = (q) => { foreach (var u in socks) { try { u.Send(q, q.Length, dest); } catch { } } };
        Action<int> collect = (ms) =>
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until)
            {
                bool any = false;
                foreach (var u in all)
                {
                    try
                    {
                        while (u.Available > 0)
                        {
                            var ep = new IPEndPoint(IPAddress.Any, 0);
                            var data = u.Receive(ref ep);
                            ParseDns(data, ep.Address.ToString(), d);
                            any = true;
                        }
                    }
                    catch { }
                }
                if (!any) Thread.Sleep(40);
            }
        };

        var q1 = DnsQuery(SERVICE, 12);
        send(q1); collect(700); send(q1); collect(1800);
        // second round: ask for what is still missing
        foreach (var inst in d.Instances.ToList())
        {
            if (!d.SrvTarget.ContainsKey(inst)) send(DnsQuery(inst, 255));
            string t;
            if (d.SrvTarget.TryGetValue(inst, out t) && !d.A.ContainsKey(t)) send(DnsQuery(t, 1));
        }
        collect(1200);
        foreach (var u in all) { try { u.Close(); } catch { } }

        var sb = new StringBuilder("{\"t\":\"mdns\",\"list\":[");
        bool first = true;
        foreach (var inst in d.Instances)
        {
            string label = inst.Split('.')[0];
            string target, ip = null; int port = 6053;
            d.SrvTarget.TryGetValue(inst, out target);
            if (d.SrvPort.ContainsKey(inst)) port = d.SrvPort[inst];
            if (target != null) d.A.TryGetValue(target, out ip);
            if (ip == null && target != null)
            {
                try
                {
                    var ar = Dns.BeginGetHostAddresses(target, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(1500))
                        foreach (var a in Dns.EndGetHostAddresses(ar)) if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a.ToString(); break; }
                }
                catch { }
            }
            if (ip == null) d.From.TryGetValue(inst, out ip);
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"name\":").Append(J(label)).Append(",\"host\":").Append(J(target)).Append(",\"ip\":").Append(J(ip)).Append(",\"port\":").Append(port).Append(",\"txt\":{");
            Dictionary<string, string> txt;
            if (d.Txt.TryGetValue(inst, out txt))
            {
                bool f2 = true;
                foreach (var kv in txt) { if (!f2) sb.Append(','); f2 = false; sb.Append(J(kv.Key)).Append(':').Append(J(kv.Value)); }
            }
            sb.Append("}}");
        }
        sb.Append("]}");
        Emit(sb.ToString());
    }

    // ------------------------------------------------------------------ raw TCP bridge (ser2net, ESP-Link, ESPHome stream_server ...)
    static TcpClient tcp;
    static NetworkStream tcpStream;

    static void TcpClose(string why)
    {
        lock (SpLock)
        {
            if (tcp != null)
            {
                try { tcp.Close(); } catch { }
                tcp = null; tcpStream = null;
                Status(why);
            }
        }
    }

    static int Tcp(string host, int port)
    {
        var reader = new Thread(() =>
        {
            var buf = new byte[8192];
            while (true)
            {
                TcpClient c; NetworkStream s;
                lock (SpLock) { c = tcp; s = tcpStream; }
                if (c == null)
                {
                    if (!wantOpen) { Thread.Sleep(100); continue; }
                    try
                    {
                        var n = new TcpClient();
                        n.NoDelay = true;
                        var ar = n.BeginConnect(host, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(4000)) { try { n.Close(); } catch { } throw new TimeoutException("Ingen forbindelse til " + host + ":" + port + " (timeout)"); }
                        n.EndConnect(ar);
                        lock (SpLock) { tcp = n; tcpStream = n.GetStream(); }
                        lastErr = null;
                        Status("open");
                    }
                    catch (Exception ex)
                    {
                        string m = ex.Message;
                        if (m != lastErr) { lastErr = m; Emit("E " + m.Replace('\r', ' ').Replace('\n', ' ')); Status("waiting"); }
                        Thread.Sleep(2000);
                    }
                    continue;
                }
                try
                {
                    if (c.Client.Poll(300000, SelectMode.SelectRead))
                    {
                        int n = s.Read(buf, 0, buf.Length);
                        if (n <= 0) throw new IOException("closed");
                        Emit("D " + Convert.ToBase64String(buf, 0, n));
                    }
                }
                catch (Exception)
                {
                    if (wantOpen) { TcpClose("lost"); Thread.Sleep(1500); }
                    else Thread.Sleep(50);
                }
            }
        });
        reader.IsBackground = true; reader.Start();

        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            try
            {
                if (line.StartsWith("W "))
                {
                    var bytes = Convert.FromBase64String(line.Substring(2));
                    lock (SpLock) { if (tcpStream != null) tcpStream.Write(bytes, 0, bytes.Length); else Emit("E ikke forbundet, intet sendt"); }
                }
                else if (line == "OPEN") wantOpen = true;
                else if (line == "CLOSE") { wantOpen = false; TcpClose("yielded"); }
                else if (line == "QUIT") break;
                else Emit("E ikke understøttet over TCP: " + line.Split(' ')[0]);
            }
            catch (Exception ex) { Emit("E " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')); }
        }
        wantOpen = false;
        TcpClose("closed");
        return 0;
    }

    // ------------------------------------------------------------------ ESPHome OTA upload (same protocol as esphome/espota2.py)
    // Password (may be empty) is read from the first stdin line. Output: "P <percent>", "M <info>", "E <error>", "S done".
    static readonly byte[] OtaMagic = { 0x6C, 0x26, 0xF7, 0x5C, 0x45 };

    static string OtaError(byte code)
    {
        switch (code)
        {
            case 0x80: return "enheden afviste forbindelsen (forkert magic) — er det den rigtige OTA-port?";
            case 0x81: return "enheden kunne ikke forberede opdateringen";
            case 0x82: return "forkert OTA-kodeord";
            case 0x83: return "fejl under skrivning til flash";
            case 0x84: return "fejl ved afslutning af opdateringen";
            case 0x85: return "ESP8266: genstart enheden manuelt én gang efter seriel flash, og prøv igen";
            case 0x86: return "enhedens nuværende flash-konfiguration passer ikke";
            case 0x87: return "den nye firmware passer ikke til enhedens flash-konfiguration";
            case 0x88: case 0x89: return "der er ikke plads til firmwaren på enheden";
            case 0x8A: return "enheden har ingen OTA-partition";
            case 0x8B: return "kontrolsummen (MD5) passede ikke — filen blev beskadiget undervejs";
            case 0x8C: return "der er ikke plads til firmwaren på enheden (RP2040)";
            case 0x8D: return "enheden kræver signeret firmware, og signaturen passede ikke";
            case 0x8E: return "enheden understøtter ikke denne type opdatering";
            case 0x93: return "enheden har downgrade-beskyttelse og nægter en ældre firmware end den, den kører nu";
            case 0x94: return "enheden kræver krypteret OTA (ota: encryption: i YAML'en) — det understøtter PortPilot ikke endnu; gendan via USB eller via ESPHome i HA";
            case 0x95: return "enheden er i gang med en anden opdatering — vent og prøv igen";
            default: return "ukendt fejl fra enheden (0x" + code.ToString("X2") + ")";
        }
    }

    static byte[] OtaRead(NetworkStream s, int n, string what, int expect)
    {
        var buf = new byte[n];
        int got = 0;
        while (got < n)
        {
            int r = s.Read(buf, got, n - got);
            if (r <= 0) throw new IOException("forbindelsen blev lukket af enheden (ved " + what + ")");
            got += r;
        }
        // error codes are checked on every answer (as esphome's check_error does), except raw nonce bytes
        if (expect != -2 && buf[0] >= 0x80) throw new Exception(OtaError(buf[0]));
        if (expect >= 0 && buf[0] != expect) throw new Exception("uventet svar ved " + what + ": 0x" + buf[0].ToString("X2"));
        return buf;
    }

    static void OtaSend(NetworkStream s, byte[] b) { s.Write(b, 0, b.Length); s.Flush(); }

    static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 2);
        foreach (var x in b) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }

    static int Ota(string host, int port, string file)
    {
        string password = "";
        try { password = Console.In.ReadLine() ?? ""; } catch { }
        try
        {
            var data = File.ReadAllBytes(file);
            Emit("M Forbinder til " + host + ":" + port + " …");
            using (var c = new TcpClient())
            {
                c.NoDelay = true;
                var ar = c.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(8000)) throw new Exception("ingen forbindelse til " + host + ":" + port + " (timeout) — er enheden tændt, og er OTA-porten rigtig?");
                c.EndConnect(ar);
                var s = c.GetStream();
                s.ReadTimeout = 20000; s.WriteTimeout = 30000;

                OtaSend(s, OtaMagic);
                int version = OtaRead(s, 2, "version", 0x00)[1];
                if (version != 1 && version != 2) throw new Exception("ukendt OTA-protokolversion " + version);

                OtaSend(s, new byte[] { 0x03 }); // we support: compression | SHA-256 auth
                bool gzip = OtaRead(s, 1, "features", -1)[0] == 0x46;
                byte[] upload = data;
                if (gzip)
                {
                    using (var ms = new MemoryStream())
                    {
                        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Compress, true))
                            gz.Write(data, 0, data.Length);
                        upload = ms.ToArray();
                    }
                }
                Emit("M ESPHome OTA v" + version + (gzip ? ", komprimeret upload" : ""));

                byte auth = OtaRead(s, 1, "auth", -1)[0];
                if (auth == 0x01 || auth == 0x02)
                {
                    if (password.Length == 0) throw new Exception("enheden kræver et OTA-kodeord (ota: password: i YAML'en)");
                    bool sha = auth == 0x02;
                    var nonce = Encoding.ASCII.GetString(OtaRead(s, sha ? 64 : 32, "nonce", -2));
                    Func<byte[], byte[]> hash = (b) =>
                    {
                        if (sha) using (var h = System.Security.Cryptography.SHA256.Create()) return h.ComputeHash(b);
                        using (var h = System.Security.Cryptography.MD5.Create()) return h.ComputeHash(b);
                    };
                    string cnonce = Hex(hash(Encoding.ASCII.GetBytes(Guid.NewGuid().ToString())));
                    OtaSend(s, Encoding.ASCII.GetBytes(cnonce));
                    string result = Hex(hash(Encoding.UTF8.GetBytes(password + nonce + cnonce)));
                    OtaSend(s, Encoding.ASCII.GetBytes(result));
                    OtaRead(s, 1, "kodeord", 0x41);
                    Emit("M Kodeord godkendt (" + (sha ? "SHA-256" : "MD5") + ")");
                }
                else if (auth != 0x41) throw new Exception("uventet svar ved login: 0x" + auth.ToString("X2"));

                int n = upload.Length;
                OtaSend(s, new byte[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n });
                OtaRead(s, 1, "størrelse", 0x42);
                using (var md5 = System.Security.Cryptography.MD5.Create())
                    OtaSend(s, Encoding.ASCII.GetBytes(Hex(md5.ComputeHash(upload))));
                OtaRead(s, 1, "kontrolsum", 0x43);

                c.NoDelay = false;
                c.SendBufferSize = 8192;
                int last = -1;
                for (int off = 0; off < n; off += 8192)
                {
                    int len = Math.Min(8192, n - off);
                    s.Write(upload, off, len);
                    if (version >= 2) OtaRead(s, 1, "blok", 0x47);
                    int pct = (int)((long)(off + len) * 100 / n);
                    if (pct != last) { last = pct; Emit("P " + pct); }
                }
                s.Flush();
                c.NoDelay = true;
                Emit("M Venter på at enheden skriver firmwaren …");
                OtaRead(s, 1, "modtaget", 0x44);
                OtaRead(s, 1, "afslutning", 0x45);
                OtaSend(s, new byte[] { 0x00 });
                Emit("S done");
                return 0;
            }
        }
        catch (Exception ex)
        {
            Emit("E " + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
            return 1;
        }
    }
}
}
