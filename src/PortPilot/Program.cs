using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

namespace PortPilot
{
    static class Program
    {
        // PortPilot.exe also runs its own background helpers (started by the UI with these arguments).
        static readonly string[] HelperModes = { "watch", "serial", "tcp", "mdns", "ota", "version" };

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && Array.IndexOf(HelperModes, args[0]) >= 0)
                return CpbHelper.Run(args); // helper processes never load WinForms/WebView2
            return RunGui();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int RunGui()
        {
            bool created;
            using (var mutex = new Mutex(true, "PortPilot.SingleInstance", out created))
            using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "PortPilot.Show"))
            {
                if (!created)
                {
                    showEvent.Set(); // bring the running instance to the front
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(showEvent));
                GC.KeepAlive(mutex);
                return 0;
            }
        }
    }
}
