using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PortPilot
{
    /// <summary>
    /// Window that hosts the PortPilot page in WebView2 and implements the small desktop API
    /// (files, processes, tray, notifications, hotkeys, window) the page expects.
    /// </summary>
    public class MainForm : Form
    {
        const string Host = "portpilot.local";

        readonly WebView2 web = new WebView2();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly Dictionary<int, Process> procs = new Dictionary<int, Process>();
        readonly Dictionary<int, string> hotkeyById = new Dictionary<int, string>();
        readonly EventWaitHandle showEvent;
        readonly string dataDir;
        readonly string version;
        List<object> trayItems = new List<object>();
        int hotSeq;
        bool quitting, closeHintShown;

        public MainForm(EventWaitHandle showEvent)
        {
            this.showEvent = showEvent;
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortPilot");
            Directory.CreateDirectory(dataDir);
            var info = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                .OfType<AssemblyInformationalVersionAttribute>().FirstOrDefault();
            version = (info != null ? info.InformationalVersion : "0.0.0").Split('+')[0];

            Text = "PortPilot";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            BackColor = Color.FromArgb(17, 20, 24);
            MinimumSize = new Size(340, 260);
            LoadBounds();

            web.Dock = DockStyle.Fill;
            web.DefaultBackgroundColor = BackColor;
            Controls.Add(web);

            tray.Icon = Icon;
            tray.Text = "PortPilot";
            tray.Visible = true;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleShow(); };
            BuildTrayMenu();

            Load += async (s, e) => await InitWeb();
            var t = new Thread(() =>
            {
                while (true)
                {
                    try { showEvent.WaitOne(); } catch { return; }
                    if (IsHandleCreated) BeginInvoke(new Action(ShowMe));
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        // ------------------------------------------------------------------ WebView2 setup
        async Task InitWeb()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "WebView2"));
                await web.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Microsoft Edge WebView2 Runtime mangler eller kunne ikke starte:\n" + ex.Message +
                    "\n\nHent den gratis fra https://go.microsoft.com/fwlink/p/?LinkId=2124703", "PortPilot", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Quit();
                return;
            }
            var cw = web.CoreWebView2;
            var ui = Path.Combine(dataDir, "ui");
            Directory.CreateDirectory(ui);
            File.WriteAllText(Path.Combine(ui, "index.html"), ReadResource("ui.index.html"), new UTF8Encoding(false));
            cw.SetVirtualHostNameToFolderMapping(Host, ui, CoreWebView2HostResourceAccessKind.Deny);
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.IsZoomControlEnabled = true;
            try { cw.Settings.IsNonClientRegionSupportEnabled = true; } catch { } // lets "app-region: drag" move the frameless widget
            var boot = new Dictionary<string, object> { { "exe", Application.ExecutablePath }, { "version", version }, { "dataDir", dataDir } };
            await cw.AddScriptToExecuteOnDocumentCreatedAsync("window.__PORTPILOT__=" + json.Serialize(boot) + ";\n" + ReadResource("shim.js"));
            cw.WebMessageReceived += OnMessage;
            cw.NewWindowRequested += (s, e) => { e.Handled = true; OpenExternal(e.Uri); };
            cw.NavigationStarting += (s, e) =>
            {
                if (!e.Uri.StartsWith("https://" + Host + "/", StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; OpenExternal(e.Uri); }
            };
            cw.PermissionRequested += (s, e) =>
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead || e.PermissionKind == CoreWebView2PermissionKind.Notifications)
                    e.State = CoreWebView2PermissionState.Allow;
            };
            cw.Navigate("https://" + Host + "/index.html");
        }

        static string ReadResource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        static void OpenExternal(string uri)
        {
            if (uri != null && (uri.StartsWith("https://") || uri.StartsWith("http://")))
                try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }

        // ------------------------------------------------------------------ message bridge
        void Post(Dictionary<string, object> msg)
        {
            var text = json.Serialize(msg);
            if (InvokeRequired) { try { BeginInvoke(new Action(() => PostNow(text))); } catch { } }
            else PostNow(text);
        }

        void PostNow(string text)
        {
            try { if (web.CoreWebView2 != null) web.CoreWebView2.PostWebMessageAsString(text); } catch { }
        }

        void Event(string ev, Dictionary<string, object> data)
        {
            data["ev"] = ev;
            Post(data);
        }

        async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw;
            try { raw = e.TryGetWebMessageAsString(); } catch { return; }
            var m = json.DeserializeObject(raw) as Dictionary<string, object>;
            if (m == null || !m.ContainsKey("id")) return;
            int id = Convert.ToInt32(m["id"]);
            string op = Str(m, "op");
            object[] args = Arr(m.ContainsKey("args") ? m["args"] : null);
            var reply = new Dictionary<string, object> { { "id", id } };
            try
            {
                reply["result"] = await Dispatch(op, args);
                reply["ok"] = true;
            }
            catch (Exception ex)
            {
                reply["ok"] = false;
                reply["error"] = ErrorCode(ex) + ": " + ex.Message;
            }
            Post(reply);
        }

        static string ErrorCode(Exception ex)
        {
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return "ENOENT";
            if (ex is UnauthorizedAccessException) return "EPERM";
            if (ex is ArgumentException) return "EINVAL";
            if (ex is NotSupportedException) return "ENOSYS";
            return "EIO";
        }

        static object[] Arr(object o)
        {
            var a = o as object[];
            if (a != null) return a;
            var l = o as ArrayList;
            return l != null ? l.ToArray() : new object[0];
        }

        static Dictionary<string, object> Obj(object o)
        {
            return o as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null;
        }

        static string Arg(object[] a, int i) { return i < a.Length && a[i] != null ? Convert.ToString(a[i]) : null; }

        static string P(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("empty path");
            path = path.Replace('/', '\\');
            if (path == "~" || path.StartsWith("~\\"))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path.Substring(1);
            else if (!Path.IsPathRooted(path))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path);
            return path;
        }

        async Task<object> Dispatch(string op, object[] a)
        {
            switch (op)
            {
                // files
                case "fs.exists": { var p = P(Arg(a, 0)); return File.Exists(p) || Directory.Exists(p); }
                case "fs.mkdir": Directory.CreateDirectory(P(Arg(a, 0))); return null;
                case "fs.readFile":
                    {
                        var p = P(Arg(a, 0));
                        return Arg(a, 1) == "utf8" ? File.ReadAllText(p, Encoding.UTF8) : Convert.ToBase64String(File.ReadAllBytes(p));
                    }
                case "fs.writeFile":
                case "fs.appendFile":
                    {
                        var p = P(Arg(a, 0));
                        var bytes = Arg(a, 2) == "b64" ? Convert.FromBase64String(Arg(a, 1) ?? "") : new UTF8Encoding(false).GetBytes(Arg(a, 1) ?? "");
                        using (var f = new FileStream(p, op == "fs.appendFile" ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read))
                            await f.WriteAsync(bytes, 0, bytes.Length);
                        return null;
                    }
                case "fs.readdir":
                    return new DirectoryInfo(P(Arg(a, 0))).GetFileSystemInfos().Select(fi => (object)new Dictionary<string, object> {
                        { "name", fi.Name }, { "isFile", fi is FileInfo }, { "isDirectory", fi is DirectoryInfo },
                        { "isSymbolicLink", (fi.Attributes & FileAttributes.ReparsePoint) != 0 } }).ToArray();
                case "fs.stat":
                    {
                        var p = P(Arg(a, 0));
                        FileSystemInfo fi = Directory.Exists(p) ? (FileSystemInfo)new DirectoryInfo(p) : new FileInfo(p);
                        if (!fi.Exists) throw new FileNotFoundException(p);
                        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                        return new Dictionary<string, object> {
                            { "size", fi is FileInfo ? ((FileInfo)fi).Length : 0 }, { "mode", 0 },
                            { "mtimeMs", (fi.LastWriteTimeUtc - epoch).TotalMilliseconds }, { "ctimeMs", (fi.CreationTimeUtc - epoch).TotalMilliseconds },
                            { "birthtimeMs", (fi.CreationTimeUtc - epoch).TotalMilliseconds },
                            { "isFile", fi is FileInfo }, { "isDirectory", fi is DirectoryInfo }, { "isSymbolicLink", (fi.Attributes & FileAttributes.ReparsePoint) != 0 } };
                    }
                case "fs.rm":
                    {
                        var p = P(Arg(a, 0));
                        bool rec = Obj(a.Length > 1 ? a[1] : null).ContainsKey("recursive");
                        if (Directory.Exists(p)) Directory.Delete(p, rec);
                        else if (File.Exists(p)) File.Delete(p);
                        else if (!Obj(a.Length > 1 ? a[1] : null).ContainsKey("force")) throw new FileNotFoundException(p);
                        return null;
                    }
                case "fs.rename": File.Move(P(Arg(a, 0)), P(Arg(a, 1))); return null;
                case "fs.copyFile": File.Copy(P(Arg(a, 0)), P(Arg(a, 1)), true); return null;

                // system
                case "os.homedir": return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                case "os.info":
                    return new Dictionary<string, object> {
                        { "platform", "win32" }, { "arch", Environment.Is64BitOperatingSystem ? "x64" : "ia32" }, { "release", Environment.OSVersion.Version.ToString() },
                        { "hostname", Environment.MachineName }, { "homedir", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) },
                        { "tmpdir", Path.GetTempPath() }, { "username", Environment.UserName }, { "cpus", Environment.ProcessorCount }, { "totalmem", 0 }, { "uptime", Environment.TickCount / 1000 } };
                case "shell.openPath": Process.Start(new ProcessStartInfo(P(Arg(a, 0))) { UseShellExecute = true }); return null;
                case "shell.showItemInFolder": Process.Start("explorer.exe", "/select,\"" + P(Arg(a, 0)) + "\""); return null;
                case "shell.trashItem":
                    {
                        var p = P(Arg(a, 0));
                        if (Directory.Exists(p)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(p, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(p, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        return null;
                    }

                // processes
                case "cp.exec": return await Exec(Arg(a, 0), Obj(a.Length > 1 ? a[1] : null));
                case "cp.spawn": return Spawn(Convert.ToInt32(a[0]), Arg(a, 1), Arr(a.Length > 2 ? a[2] : null).Select(x => Convert.ToString(x)).ToArray(), Obj(a.Length > 3 ? a[3] : null));
                case "cp.write":
                    {
                        Process p;
                        if (!procs.TryGetValue(Convert.ToInt32(a[0]), out p)) throw new InvalidOperationException("ESRCH");
                        await p.StandardInput.WriteAsync(Arg(a, 1) ?? "");
                        await p.StandardInput.FlushAsync();
                        return null;
                    }
                case "cp.end":
                    {
                        Process p;
                        if (procs.TryGetValue(Convert.ToInt32(a[0]), out p)) try { p.StandardInput.Close(); } catch { }
                        return null;
                    }
                case "cp.kill":
                    {
                        Process p;
                        if (procs.TryGetValue(Convert.ToInt32(a[0]), out p)) KillTree(p);
                        return null;
                    }

                // window
                case "win.setOptions": return SetOptions(Obj(a.Length > 0 ? a[0] : null));
                case "win.getBounds": return new Dictionary<string, object> { { "x", Left }, { "y", Top }, { "width", Width }, { "height", Height } };
                case "win.setBounds":
                case "win.place":
                    {
                        var o = Obj(a.Length > 0 ? a[0] : null);
                        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
                        var area = Screen.FromControl(this).WorkingArea;
                        int w = o.ContainsKey("width") ? Convert.ToInt32(o["width"]) : Width;
                        int h = o.ContainsKey("height") ? Convert.ToInt32(o["height"]) : Height;
                        w = Math.Min(w, area.Width); h = Math.Min(h, area.Height);
                        int x = o.ContainsKey("x") ? Convert.ToInt32(o["x"]) : Math.Max(area.Left, Math.Min(Left, area.Right - w));
                        int y = o.ContainsKey("y") ? Convert.ToInt32(o["y"]) : Math.Max(area.Top, Math.Min(Top, area.Bottom - h));
                        SetBounds(x, y, w, h);
                        return new Dictionary<string, object> { { "width", Width }, { "height", Height } };
                    }
                case "win.show": ShowMe(); return null;
                case "win.hide": HideToTray(); return null;

                // tray, menus, notifications, hotkeys
                case "notify":
                    tray.ShowBalloonTip(5000, "PortPilot", Arg(a, 0) ?? "", ToolTipIcon.Info);
                    return null;
                case "tray.set":
                    {
                        var o = Obj(a.Length > 0 ? a[0] : null);
                        var tip = Str(o, "toolTip") ?? "PortPilot";
                        tip = "PortPilot" + (tip.Length > 0 && tip != "PortPilot" ? " — " + tip : "");
                        tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "…" : tip;
                        trayItems = Arr(o.ContainsKey("menu") ? o["menu"] : null).ToList();
                        BuildTrayMenu();
                        return true;
                    }
                case "menu.popup":
                    {
                        var menu = new ContextMenuStrip();
                        AddItems(menu.Items, Arr(a.Length > 0 ? a[0] : null));
                        menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));
                        menu.Show(Cursor.Position);
                        return null;
                    }
                case "hotkey.register": return RegisterHotkey(Arg(a, 0));
                case "hotkey.unregister":
                    {
                        var acc = Arg(a, 0);
                        foreach (var kv in hotkeyById.Where(kv => kv.Value == acc).ToList()) { UnregisterHotKey(Handle, kv.Key); hotkeyById.Remove(kv.Key); }
                        return null;
                    }
            }
            throw new NotSupportedException("unknown operation " + op);
        }

        // ------------------------------------------------------------------ processes
        static string QuoteArg(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in a)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1); sb.Append('"'); bs = 0; continue; }
                sb.Append('\\', bs); bs = 0; sb.Append(c);
            }
            sb.Append('\\', bs * 2);
            return sb.Append('"').ToString();
        }

        static void Utf8Env(ProcessStartInfo psi)
        {
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
        }

        static Task<object> Exec(string command, Dictionary<string, object> opts)
        {
            return Task.Run(() =>
            {
                int timeout = opts.ContainsKey("timeout") ? Convert.ToInt32(opts["timeout"]) : 0;
                var psi = new ProcessStartInfo("cmd.exe", "/d /s /c \"chcp 65001 >nul & " + command + "\"")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                    CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                if (opts.ContainsKey("cwd")) psi.WorkingDirectory = P(Convert.ToString(opts["cwd"]));
                Utf8Env(psi);
                using (var p = Process.Start(psi))
                {
                    var so = p.StandardOutput.ReadToEndAsync();
                    var se = p.StandardError.ReadToEndAsync();
                    try
                    {
                        if (opts.ContainsKey("input")) p.StandardInput.Write(Convert.ToString(opts["input"]));
                        p.StandardInput.Close();
                    }
                    catch { }
                    bool done = p.WaitForExit(timeout > 0 ? timeout : 600000);
                    if (!done) KillTree(p);
                    p.WaitForExit(3000);
                    Task.WaitAll(new Task[] { so, se }, 3000);
                    return (object)new Dictionary<string, object> {
                        { "stdout", so.IsCompleted ? so.Result : "" }, { "stderr", se.IsCompleted ? se.Result : "" },
                        { "code", done ? (object)p.ExitCode : null }, { "signal", done ? null : "SIGTERM" }, { "truncated", false } };
                }
            });
        }

        object Spawn(int id, string cmd, string[] args, Dictionary<string, object> opts)
        {
            var psi = new ProcessStartInfo(cmd, string.Join(" ", args.Select(QuoteArg)))
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            if (opts.ContainsKey("cwd")) psi.WorkingDirectory = P(Convert.ToString(opts["cwd"]));
            Utf8Env(psi);
            var p = new Process { StartInfo = psi };
            p.Start(); // throws -> the page gets an "error" event via the rejected promise
            procs[id] = p;
            var t1 = Pump(p.StandardOutput, id, "stdout");
            var t2 = Pump(p.StandardError, id, "stderr");
            Task.Run(async () =>
            {
                try { await Task.WhenAll(t1, t2); } catch { }
                p.WaitForExit();
                int code = -1;
                try { code = p.ExitCode; } catch { }
                Event("proc", new Dictionary<string, object> { { "pid", id }, { "type", "exit" }, { "data", code } });
                BeginInvoke(new Action(() => { procs.Remove(id); p.Dispose(); }));
            });
            return p.Id;
        }

        Task Pump(StreamReader reader, int id, string type)
        {
            return Task.Run(async () =>
            {
                var buf = new char[8192];
                int n;
                while ((n = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
                    Event("proc", new Dictionary<string, object> { { "pid", id }, { "type", type }, { "data", new string(buf, 0, n) } });
            });
        }

        static void KillTree(Process p)
        {
            try
            {
                if (p.HasExited) return;
                var k = Process.Start(new ProcessStartInfo("taskkill.exe", "/T /F /PID " + p.Id) { CreateNoWindow = true, UseShellExecute = false });
                if (k != null) k.WaitForExit(3000);
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        // ------------------------------------------------------------------ window
        object SetOptions(Dictionary<string, object> o)
        {
            bool frameless = o.ContainsKey("frame") && !Convert.ToBoolean(o["frame"]);
            FormBorderStyle = frameless ? FormBorderStyle.None : FormBorderStyle.Sizable;
            Padding = frameless ? new Padding(4) : new Padding(0); // a thin edge to resize the frameless widget
            BackColor = frameless ? Color.FromArgb(43, 49, 58) : Color.FromArgb(17, 20, 24);
            TopMost = o.ContainsKey("alwaysOnTop") && Convert.ToBoolean(o["alwaysOnTop"]);
            int mw = o.ContainsKey("minWidth") ? Convert.ToInt32(o["minWidth"]) : 300;
            int mh = o.ContainsKey("minHeight") ? Convert.ToInt32(o["minHeight"]) : 200;
            MinimumSize = new Size(mw, mh);
            return new Dictionary<string, object> { { "applied", "now" }, { "reloading", false }, { "options", o } };
        }

        void ShowMe()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void HideToTray() { Hide(); }

        void ToggleShow()
        {
            if (Visible && WindowState != FormWindowState.Minimized && ContainsFocus) HideToTray();
            else ShowMe();
        }

        void LoadBounds()
        {
            StartPosition = FormStartPosition.Manual;
            var area = Screen.PrimaryScreen.WorkingArea;
            var r = new Rectangle(area.Left + (area.Width - 460) / 2, area.Top + (area.Height - 720) / 2, 460, Math.Min(720, area.Height));
            try
            {
                var parts = File.ReadAllText(Path.Combine(dataDir, "window.txt")).Split(',').Select(int.Parse).ToArray();
                var saved = new Rectangle(parts[0], parts[1], parts[2], parts[3]);
                if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(saved)) && saved.Width >= 300 && saved.Height >= 200) r = saved;
            }
            catch { }
            Bounds = r;
        }

        void SaveBounds()
        {
            try
            {
                var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBoundsRect();
                File.WriteAllText(Path.Combine(dataDir, "window.txt"), string.Join(",", b.X, b.Y, b.Width, b.Height));
            }
            catch { }
        }

        Rectangle RestoreBoundsRect() { return base.RestoreBounds; }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; // the close button sends PortPilot to the tray
                SaveBounds();
                HideToTray();
                if (!closeHintShown)
                {
                    closeHintShown = true;
                    tray.ShowBalloonTip(4000, "PortPilot", "PortPilot kører videre i systembakken. Højreklik på ikonet for at afslutte.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        void Quit()
        {
            quitting = true;
            SaveBounds();
            foreach (var p in procs.Values.ToList()) KillTree(p);
            tray.Visible = false;
            tray.Dispose();
            Application.Exit();
        }

        // ------------------------------------------------------------------ tray & menus
        void BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();
            AddItems(menu.Items, trayItems.ToArray());
            if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Vis PortPilot", null, (s, e) => ShowMe());
            menu.Items.Add("Afslut", null, (s, e) => Quit());
            var old = tray.ContextMenuStrip;
            tray.ContextMenuStrip = menu;
            if (old != null) old.Dispose();
        }

        void AddItems(ToolStripItemCollection target, object[] items)
        {
            foreach (var raw in items)
            {
                var it = Obj(raw);
                if (Str(it, "type") == "separator") { target.Add(new ToolStripSeparator()); continue; }
                var mi = new ToolStripMenuItem(Str(it, "label") ?? "");
                mi.Enabled = !it.ContainsKey("enabled") || Convert.ToBoolean(it["enabled"]);
                mi.Checked = it.ContainsKey("checked") && Convert.ToBoolean(it["checked"]) && (Str(it, "type") == "checkbox" || Str(it, "type") == "radio");
                if (it.ContainsKey("submenu")) AddItems(mi.DropDownItems, Arr(it["submenu"]));
                var href = Str(it, "href");
                object cid;
                it.TryGetValue("cid", out cid);
                mi.Click += (s, e) =>
                {
                    if (href != null) OpenExternal(href);
                    if (cid != null) Event("click", new Dictionary<string, object> { { "cid", Convert.ToInt32(cid) } });
                };
                target.Add(mi);
            }
        }

        // ------------------------------------------------------------------ global hotkeys
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        object RegisterHotkey(string acc)
        {
            if (string.IsNullOrWhiteSpace(acc)) return false;
            uint mods = 0x4000; // MOD_NOREPEAT
            Keys key = Keys.None;
            foreach (var part in acc.Split('+').Select(x => x.Trim()))
            {
                switch (part.ToLowerInvariant())
                {
                    case "alt": case "option": mods |= 1; break;
                    case "ctrl": case "control": case "cmdorctrl": case "commandorcontrol": mods |= 2; break;
                    case "shift": mods |= 4; break;
                    case "super": case "win": case "meta": mods |= 8; break;
                    default:
                        Keys k;
                        if (part.Length == 1 && char.IsDigit(part[0])) key = Keys.D0 + (part[0] - '0');
                        else if (Enum.TryParse(part, true, out k)) key = k;
                        break;
                }
            }
            if (key == Keys.None || (mods & 0xF) == 0) return false;
            int id = ++hotSeq;
            if (!RegisterHotKey(Handle, id, mods, (uint)key)) return false;
            hotkeyById[id] = acc;
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_HOTKEY = 0x0312, WM_NCHITTEST = 0x84;
            if (m.Msg == WM_HOTKEY)
            {
                string acc;
                if (hotkeyById.TryGetValue(m.WParam.ToInt32(), out acc))
                    Event("hotkey", new Dictionary<string, object> { { "acc", acc } });
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_NCHITTEST && FormBorderStyle == FormBorderStyle.None && (int)m.Result == 1)
            {
                // resize the frameless widget from its 4 px edge
                var pt = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
                const int g = 6;
                bool l = pt.X < g, r = pt.X >= ClientSize.Width - g, t = pt.Y < g, b = pt.Y >= ClientSize.Height - g;
                if (t && l) m.Result = (IntPtr)13; else if (t && r) m.Result = (IntPtr)14;
                else if (b && l) m.Result = (IntPtr)16; else if (b && r) m.Result = (IntPtr)17;
                else if (l) m.Result = (IntPtr)10; else if (r) m.Result = (IntPtr)11;
                else if (t) m.Result = (IntPtr)12; else if (b) m.Result = (IntPtr)15;
            }
        }
    }
}
