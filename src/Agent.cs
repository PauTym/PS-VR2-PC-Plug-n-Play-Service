// PSVR2Agent.exe - invisible tray app running in the user's session.
// Listens to the PSVR2Watch service over a named pipe and
//   * starts SteamVR when the headset is switched on
//   * closes SteamVR after a delay when the headset stays switched off
// Runs as a normal user (not as admin) so that Steam/SteamVR start normally.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PSVR2Watch
{
    static class AgentProgram
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex m = new Mutex(true, @"Local\PSVR2Agent", out created))
            {
                if (!created) return; // already running
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new AgentContext());
                GC.KeepAlive(m);
            }
        }
    }

    class AgentContext : ApplicationContext
    {
        const string SteamVrUri = "steam://rungameid/250820";
        const string Psvr2AppUri = "steam://rungameid/2580190";
        static readonly string[] SteamVrProcesses =
            { "vrmonitor", "vrserver", "vrcompositor", "vrdashboard", "vrwebhelper", "vrstartup" };

        readonly NotifyIcon icon;
        readonly ToolStripMenuItem statusItem;
        readonly Control invoker;
        readonly Logger log;
        Config cfg;

        readonly System.Windows.Forms.Timer startTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer verifyTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer stopTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer killTimer = new System.Windows.Forms.Timer();

        volatile bool exiting;
        bool connected;
        bool headsetOn;
        int startAttempts;

        public AgentContext()
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"PSVR2Watch\logs");
            log = new Logger(logDir, "agent");
            cfg = Config.Load(Paths.ConfigFile);

            invoker = new Control();
            invoker.CreateControl();
            IntPtr forceHandle = invoker.Handle; // create the handle right away so BeginInvoke works

            statusItem = new ToolStripMenuItem("Status: connecting to service ...");
            statusItem.Enabled = false;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Start SteamVR now", null, delegate { startAttempts = 0; StartSteamVr(); });
            menu.Items.Add("Close SteamVR", null, delegate { StopSteamVr(); });
            menu.Items.Add("Reload configuration", null, delegate { ReloadConfig(); });
            menu.Items.Add("Open log folder", null, delegate { OpenFolder(Paths.LogDir); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit agent", null, delegate { ExitAgent(); });

            icon = new NotifyIcon();
            icon.Icon = SystemIcons.Application;
            icon.Text = "PS VR2 Watch";
            icon.ContextMenuStrip = menu;
            icon.Visible = true;

            startTimer.Tick += OnStartTimer;
            verifyTimer.Tick += OnVerifyTimer;
            stopTimer.Tick += OnStopTimer;
            killTimer.Tick += OnKillTimer;

            log.Info("Agent started (user " + Environment.UserName + ", handle " + forceHandle + ")");

            Thread t = new Thread(PipeLoop);
            t.IsBackground = true;
            t.Name = "PipeClient";
            t.Start();
        }

        // ------------------------------------------------------------------ Pipe

        void PipeLoop()
        {
            while (!exiting)
            {
                try
                {
                    using (NamedPipeClientStream c = new NamedPipeClientStream(".", Paths.PipeName, PipeDirection.In))
                    {
                        c.Connect(5000);
                        Post(delegate { SetConnected(true); });
                        using (StreamReader r = new StreamReader(c, Encoding.UTF8))
                        {
                            string line;
                            while (!exiting && (line = r.ReadLine()) != null)
                            {
                                string msg = line.Trim();
                                Post(delegate { OnMessage(msg); });
                            }
                        }
                    }
                }
                catch (TimeoutException) { }
                catch (Exception ex)
                {
                    log.Info("Pipe: " + ex.Message);
                }
                if (exiting) break;
                Post(delegate { SetConnected(false); });
                Thread.Sleep(3000);
            }
        }

        void Post(MethodInvoker action)
        {
            try { if (!exiting) invoker.BeginInvoke(action); } catch { }
        }

        void SetConnected(bool value)
        {
            if (connected == value) return;
            connected = value;
            log.Info(value ? "Connected to service" : "No connection to service");
            UpdateStatus();
        }

        void UpdateStatus()
        {
            string s;
            if (!connected) s = "service not reachable";
            else s = headsetOn ? "headset on" : "headset off";
            statusItem.Text = "Status: " + s;
            icon.Text = "PS VR2 Watch: " + s;
        }

        // ------------------------------------------------------------------ Flow

        void OnMessage(string msg)
        {
            if (msg == "ON")
            {
                if (headsetOn) return;
                headsetOn = true;
                ReloadConfig();
                stopTimer.Stop();
                killTimer.Stop();
                UpdateStatus();
                log.Info("Headset on");
                if (IsSteamVrRunning())
                {
                    log.Info("SteamVR is already running");
                    return;
                }
                startAttempts = 0;
                startTimer.Interval = Math.Max(1, cfg.StartDelaySeconds) * 1000;
                startTimer.Start();
            }
            else if (msg == "OFF")
            {
                bool wasOn = headsetOn;
                headsetOn = false;
                startTimer.Stop();
                verifyTimer.Stop();
                UpdateStatus();
                if (!wasOn) return;
                log.Info("Headset off");
                if (cfg.StopSteamVrOnOff && IsSteamVrRunning())
                {
                    stopTimer.Interval = Math.Max(1, cfg.StopDelaySeconds) * 1000;
                    stopTimer.Start();
                    log.Info("SteamVR will be closed in " + cfg.StopDelaySeconds + " s if the headset stays off");
                }
            }
        }

        void OnStartTimer(object sender, EventArgs e)
        {
            startTimer.Stop();
            if (!headsetOn) return;
            StartSteamVr();
        }

        void StartSteamVr()
        {
            if (IsSteamVrRunning()) { log.Info("SteamVR is already running"); return; }
            startAttempts++;
            log.Info("Starting SteamVR (attempt " + startAttempts + ")");
            OpenUri(SteamVrUri);
            if (cfg.StartPsvr2App && startAttempts == 1) OpenUri(Psvr2AppUri);
            verifyTimer.Interval = Math.Max(10, cfg.StartVerifySeconds) * 1000;
            verifyTimer.Start();
        }

        void OnVerifyTimer(object sender, EventArgs e)
        {
            verifyTimer.Stop();
            if (IsSteamVrRunning()) { log.Info("SteamVR is running"); return; }
            if (!headsetOn) return;
            if (startAttempts < 2) { StartSteamVr(); return; }
            log.Info("SteamVR does not start - giving up");
            icon.ShowBalloonTip(8000, "PS VR2 Watch",
                "SteamVR did not start after two attempts. Please check Steam.", ToolTipIcon.Warning);
        }

        void OnStopTimer(object sender, EventArgs e)
        {
            stopTimer.Stop();
            if (headsetOn) return;
            StopSteamVr();
        }

        void StopSteamVr()
        {
            if (!IsSteamVrRunning()) return;
            // Process.CloseMainWindow hits vrmonitor's invisible helper window
            // "vrmonitor" (Qt5QWindowToolSaveBits), which ignores it. The "SteamVR Status"
            // window (Qt5QWindowIcon), on the other hand, reacts to WM_CLOSE with the same
            // clean shutdown as its X button (vrmonitor.txt: "Quit gracefully").
            int sent = 0;
            foreach (Process p in Process.GetProcessesByName("vrmonitor"))
            {
                try { sent += SteamVrWindows.CloseStatusWindows(p.Id); } catch { }
                p.Dispose();
            }
            log.Info("Closing SteamVR gracefully (WM_CLOSE sent to " + sent + " SteamVR window(s))");
            // only if the graceful shutdown hangs: kill the processes after 20 s
            killTimer.Interval = 20000;
            killTimer.Start();
        }

        void OnKillTimer(object sender, EventArgs e)
        {
            killTimer.Stop();
            if (headsetOn) return;
            if (!IsSteamVrRunning()) { log.Info("SteamVR closed gracefully"); return; }
            log.Info("SteamVR hangs while closing - killing processes");
            foreach (string name in SteamVrProcesses)
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); log.Info("Killed: " + name); } catch (Exception ex) { log.Info("Could not kill " + name + ": " + ex.Message); }
                    p.Dispose();
                }
            }
        }

        // ------------------------------------------------------------------ Helpers

        static bool IsSteamVrRunning()
        {
            Process[] a = Process.GetProcessesByName("vrserver");
            Process[] b = Process.GetProcessesByName("vrmonitor");
            bool running = a.Length > 0 || b.Length > 0;
            foreach (Process p in a) p.Dispose();
            foreach (Process p in b) p.Dispose();
            return running;
        }

        void OpenUri(string uri)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(uri);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                log.Info("Could not open " + uri + ": " + ex.Message);
            }
        }

        void ReloadConfig()
        {
            cfg = Config.Load(Paths.ConfigFile);
        }

        static void OpenFolder(string path)
        {
            try { Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
        }

        void ExitAgent()
        {
            exiting = true;
            log.Info("Agent exited");
            icon.Visible = false;
            icon.Dispose();
            ExitThread();
        }
    }

    /// <summary>Finds the visible main windows of vrmonitor and sends them WM_CLOSE.</summary>
    static class SteamVrWindows
    {
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        const uint WM_CLOSE = 0x0010;

        /// <summary>Returns the number of windows WM_CLOSE was sent to.</summary>
        public static int CloseStatusWindows(int pid)
        {
            List<IntPtr> icon = new List<IntPtr>();
            List<IntPtr> other = new List<IntPtr>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint p;
                GetWindowThreadProcessId(h, out p);
                if (p != (uint)pid || !IsWindowVisible(h)) return true;
                StringBuilder cls = new StringBuilder(256);
                GetClassName(h, cls, cls.Capacity);
                // "Qt5QWindowIcon" = "SteamVR Status" window; skip helper windows (ToolSaveBits)
                if (cls.ToString().IndexOf("QWindowIcon", StringComparison.OrdinalIgnoreCase) >= 0) icon.Add(h);
                else other.Add(h);
                return true;
            }, IntPtr.Zero);
            List<IntPtr> targets = icon.Count > 0 ? icon : other;
            foreach (IntPtr h in targets) PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return targets.Count;
        }
    }
}
