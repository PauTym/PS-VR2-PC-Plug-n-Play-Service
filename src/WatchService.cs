// PSVR2Watch.exe - Windows service (session 0, LocalSystem).
// Responsibilities:
//   * detects via WMI whether the PS VR2 headset is switched on (device IDs from config.ini)
//   * debounces the state and sends "ON"/"OFF" to the agent over a named pipe
//   * logs every session with the days since last use and the versions of
//     SteamVR and the PS VR2 App (to analyse "room setup lost after a long break")
// Usage:
//   PSVR2Watch.exe             -> as a service (only via the Service Control Manager)
//   PSVR2Watch.exe --console   -> test run in a console window, press Enter to quit
//   PSVR2Watch.exe --list      -> lists all currently present device IDs with Sony's VID (054C)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Management;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace PSVR2Watch
{
    static class Program
    {
        static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (mode == "--list")
            {
                foreach (string id in DeviceQuery.QueryByLike(new List<string>()))
                    Console.WriteLine(id);
                return 0;
            }

            if (mode == "--console")
            {
                Logger log = new Logger(Paths.LogDir, "watch");
                log.EchoToConsole = true;
                Watcher w = new Watcher(log);
                w.Start();
                Console.WriteLine("Test run. Switch the headset on and off. Press Enter to quit.");
                Console.ReadLine();
                w.Stop();
                return 0;
            }

            ServiceBase.Run(new WatchService());
            return 0;
        }
    }

    class WatchService : ServiceBase
    {
        Watcher watcher;

        public WatchService()
        {
            ServiceName = "PSVR2Watch";
            CanStop = true;
            CanShutdown = true;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            watcher = new Watcher(new Logger(Paths.LogDir, "watch"));
            watcher.Start();
        }

        protected override void OnStop()
        {
            if (watcher != null) watcher.Stop();
        }

        protected override void OnShutdown()
        {
            OnStop();
        }
    }

    /// <summary>WMI query of the present devices.</summary>
    static class DeviceQuery
    {
        /// <summary>Returns DeviceIDs containing one of the substrings (empty list = all with 054C).</summary>
        public static List<string> QueryByLike(List<string> patterns)
        {
            List<string> result = new List<string>();
            string where;
            if (patterns.Count == 0)
            {
                where = "DeviceID LIKE '%054C%'";
            }
            else
            {
                List<string> parts = new List<string>();
                foreach (string p in patterns) parts.Add("DeviceID LIKE '%" + WqlLikeEscape(p) + "%'");
                where = string.Join(" OR ", parts.ToArray());
            }
            // ConfigManagerErrorCode 45 = device is known but currently NOT connected
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                "SELECT DeviceID FROM Win32_PnPEntity WHERE (" + where + ") AND ConfigManagerErrorCode <> 45"))
            using (ManagementObjectCollection col = s.Get())
            {
                foreach (ManagementBaseObject mo in col)
                {
                    using (mo)
                    {
                        object v = mo["DeviceID"];
                        if (v != null) result.Add(v.ToString());
                    }
                }
            }
            return result;
        }

        /// <summary>Fallback without WHERE: fetch all devices and filter locally.</summary>
        public static List<string> QueryAllFiltered(List<string> patterns)
        {
            List<string> result = new List<string>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                "SELECT DeviceID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 45"))
            using (ManagementObjectCollection col = s.Get())
            {
                foreach (ManagementBaseObject mo in col)
                {
                    using (mo)
                    {
                        object v = mo["DeviceID"];
                        if (v == null) continue;
                        string id = v.ToString();
                        if (Matches(id, patterns)) result.Add(id);
                    }
                }
            }
            return result;
        }

        public static bool Matches(string id, List<string> patterns)
        {
            if (patterns.Count == 0) return id.IndexOf("054C", StringComparison.OrdinalIgnoreCase) >= 0;
            foreach (string p in patterns)
                if (id.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // WQL: escape backslash and single quote in the string; [ _ % are LIKE wildcards.
        static string WqlLikeEscape(string s)
        {
            string t = s.Replace("\\", "\\\\").Replace("'", "\\'");
            t = t.Replace("[", "[[]").Replace("_", "[_]").Replace("%", "[%]");
            return t;
        }
    }

    /// <summary>Named pipe server: broadcasts "ON"/"OFF" to all connected agents.</summary>
    class PipeHub
    {
        readonly Logger log;
        readonly List<StreamWriter> clients = new List<StreamWriter>();
        readonly object gate = new object();
        volatile bool stopping;
        Thread acceptThread;
        NamedPipeServerStream pending;
        string currentState = "OFF";

        public PipeHub(Logger log) { this.log = log; }

        public void Start()
        {
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Name = "PipeAccept";
            acceptThread.Start();
        }

        public void Stop()
        {
            stopping = true;
            lock (gate)
            {
                if (pending != null) { try { pending.Dispose(); } catch { } }
                foreach (StreamWriter w in clients) { try { w.Dispose(); } catch { } }
                clients.Clear();
            }
        }

        static PipeSecurity BuildSecurity()
        {
            PipeSecurity sec = new PipeSecurity();
            sec.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            // signed-in users may connect (ReadWrite so the .NET client can open the pipe
            // reliably), but may not create their own pipe instance under this name.
            sec.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            return sec;
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(Paths.PipeName, PipeDirection.Out,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.None, 0, 4096, BuildSecurity());
                    lock (gate) { pending = server; }
                    server.WaitForConnection();
                    StreamWriter w = new StreamWriter(server, new UTF8Encoding(false));
                    w.AutoFlush = true;
                    int count;
                    lock (gate)
                    {
                        pending = null;
                        clients.Add(w);
                        TryWrite(w, currentState);
                        count = clients.Count;
                    }
                    log.Info("Agent connected (" + count + " active)");
                }
                catch (Exception ex)
                {
                    if (server != null) { try { server.Dispose(); } catch { } }
                    if (stopping) break;
                    log.Info("Pipe error: " + ex.Message);
                    Thread.Sleep(2000);
                }
            }
        }

        public void Broadcast(string state)
        {
            lock (gate)
            {
                currentState = state;
                List<StreamWriter> dead = new List<StreamWriter>();
                foreach (StreamWriter w in clients)
                    if (!TryWrite(w, state)) dead.Add(w);
                foreach (StreamWriter w in dead)
                {
                    clients.Remove(w);
                    try { w.Dispose(); } catch { }
                }
            }
        }

        static bool TryWrite(StreamWriter w, string line)
        {
            try { w.WriteLine(line); return true; }
            catch { return false; }
        }
    }

    /// <summary>Reads build number and update time from Steam app manifests.</summary>
    static class SteamInfo
    {
        public static string FindSteamPath()
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
                using (RegistryKey k = hklm.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("InstallPath");
                        if (v != null && Directory.Exists(v.ToString())) return v.ToString();
                    }
                }
            }
            catch { }
            string def = @"C:\Program Files (x86)\Steam";
            return Directory.Exists(def) ? def : null;
        }

        public static List<string> Libraries(string steam)
        {
            List<string> libs = new List<string>();
            libs.Add(Path.Combine(steam, "steamapps"));
            string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                {
                    string p = Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps");
                    if (!libs.Exists(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) libs.Add(p);
                }
            }
            return libs;
        }

        /// <summary>Returns "buildid|LastUpdated(local time)" or null.</summary>
        public static string AppVersion(string appId)
        {
            try
            {
                string steam = FindSteamPath();
                if (steam == null) return null;
                foreach (string lib in Libraries(steam))
                {
                    string acf = Path.Combine(lib, "appmanifest_" + appId + ".acf");
                    if (!File.Exists(acf)) continue;
                    string raw = File.ReadAllText(acf);
                    string build = Regex.Match(raw, "\"buildid\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    string upd = Regex.Match(raw, "\"LastUpdated\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    string updText = "";
                    long secs;
                    if (long.TryParse(upd, out secs))
                        updText = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs)
                                  .ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    return build + "|" + updText;
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>Small key=value store for the last time of use and the last seen versions.</summary>
    static class StateStore
    {
        public static Dictionary<string, string> Load()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            try
            {
                if (!File.Exists(Paths.StateFile)) return d;
                foreach (string line in File.ReadAllLines(Paths.StateFile, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq)] = line.Substring(eq + 1);
                }
            }
            catch { }
            return d;
        }

        public static void Save(Dictionary<string, string> d)
        {
            try
            {
                Directory.CreateDirectory(Paths.DataDir);
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in d) lines.Add(kv.Key + "=" + kv.Value);
                File.WriteAllLines(Paths.StateFile, lines.ToArray(), Encoding.UTF8);
            }
            catch { }
        }
    }

    /// <summary>Detection loop with debouncing.</summary>
    class Watcher
    {
        const string SteamVrAppId = "250820";
        const string Psvr2AppId = "2580190";

        readonly Logger log;
        readonly PipeHub hub;
        Config cfg;
        Thread thread;
        readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        // set by Windows on every device event (the same changes Device Manager shows)
        readonly AutoResetEvent deviceEvent = new AutoResetEvent(false);
        ManagementEventWatcher deviceWatcher;
        const int SafetyCheckSeconds = 60;  // safety check in case an event gets lost
        bool state;                 // debounced state: true = headset on
        bool lastRaw;
        DateTime rawSince = DateTime.MinValue;
        DateTime onSince;
        bool useFallbackQuery;
        string lastError;

        public Watcher(Logger log)
        {
            this.log = log;
            hub = new PipeHub(log);
        }

        public void Start()
        {
            cfg = Config.Load(Paths.ConfigFile);
            log.Info("Service started. Patterns: " + string.Join(" ; ", cfg.Match.ToArray()));
            hub.Start();
            StartDeviceEvents();
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "Watcher";
            thread.Start();
        }

        public void Stop()
        {
            stopEvent.Set();
            if (deviceWatcher != null)
            {
                try { deviceWatcher.Stop(); deviceWatcher.Dispose(); } catch { }
                deviceWatcher = null;
            }
            if (thread != null) thread.Join(5000);
            hub.Stop();
            log.Info("Service stopped.");
        }

        /// <summary>
        /// Subscribes to Win32_DeviceChangeEvent: Windows reports every connect and disconnect
        /// (the same source Device Manager uses). No continuous polling needed.
        /// If that fails, the service falls back to polling every pollSeconds.
        /// </summary>
        void StartDeviceEvents()
        {
            try
            {
                deviceWatcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_DeviceChangeEvent"));
                deviceWatcher.EventArrived += delegate(object sender, EventArrivedEventArgs e)
                {
                    try { e.NewEvent.Dispose(); } catch { }
                    deviceEvent.Set();
                };
                deviceWatcher.Start();
                log.Info("Subscribed to device events (check on every change + every " + SafetyCheckSeconds + " s)");
            }
            catch (Exception ex)
            {
                if (deviceWatcher != null) { try { deviceWatcher.Dispose(); } catch { } }
                deviceWatcher = null;
                log.Info("Device events not available (" + ex.Message + "), polling every " + cfg.PollSeconds + " s");
            }
        }

        void Loop()
        {
            WaitHandle[] handles = { stopEvent, deviceEvent };
            while (true)
            {
                Tick(); // first round = check at startup

                int waitSeconds;
                if (lastRaw != state) waitSeconds = 1;               // change in progress, wait for debounce
                else if (deviceWatcher != null) waitSeconds = SafetyCheckSeconds;
                else waitSeconds = cfg.PollSeconds;                   // fallback without events

                int which = WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(waitSeconds));
                if (which == 0) break; // stopEvent
            }
        }

        void Tick()
        {
            List<string> ids;
            try
            {
                ids = useFallbackQuery ? DeviceQuery.QueryAllFiltered(cfg.Match) : DeviceQuery.QueryByLike(cfg.Match);
                lastError = null;
            }
            catch (Exception ex)
            {
                if (!useFallbackQuery)
                {
                    log.Info("Filtered WMI query failed (" + ex.Message + "), switching to unfiltered query.");
                    useFallbackQuery = true;
                }
                else if (lastError != ex.Message)
                {
                    log.Info("WMI query failed: " + ex.Message);
                    lastError = ex.Message;
                }
                return;
            }

            bool raw = ids.Count > 0;
            DateTime now = DateTime.Now;

            if (raw != lastRaw) { lastRaw = raw; rawSince = now; }
            if (raw == state) return;

            int needed = raw ? cfg.OnDebounceSeconds : cfg.OffDebounceSeconds;
            if ((now - rawSince).TotalSeconds < needed) return;

            state = raw;
            if (state) OnHeadsetOn(ids); else OnHeadsetOff();
        }

        void OnHeadsetOn(List<string> ids)
        {
            onSince = DateTime.Now;
            Dictionary<string, string> st = StateStore.Load();

            string daysText = "first use since installation";
            string lastOff;
            if (st.TryGetValue("lastOff", out lastOff))
            {
                DateTime t;
                if (DateTime.TryParse(lastOff, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t))
                    daysText = ((DateTime.Now - t).TotalDays).ToString("0.0", CultureInfo.InvariantCulture) + " days since last use";
            }

            string vr = SteamInfo.AppVersion(SteamVrAppId) ?? "?";
            string app = SteamInfo.AppVersion(Psvr2AppId) ?? "?";
            string prevVr, prevApp;
            st.TryGetValue("steamvr", out prevVr);
            st.TryGetValue("psvr2app", out prevApp);
            bool vrChanged = prevVr != null && prevVr != vr;
            bool appChanged = prevApp != null && prevApp != app;

            log.Info("HEADSET ON | " + daysText +
                     " | SteamVR " + vr + (vrChanged ? " (UPDATED since last use, previously " + prevVr + ")" : "") +
                     " | PS VR2 App " + app + (appChanged ? " (UPDATED since last use, previously " + prevApp + ")" : ""));
            log.Info("   detected devices: " + string.Join(" ; ", ids.ToArray()));

            st["lastOn"] = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            st["steamvr"] = vr;
            st["psvr2app"] = app;
            StateStore.Save(st);

            hub.Broadcast("ON");
        }

        void OnHeadsetOff()
        {
            double minutes = (DateTime.Now - onSince).TotalMinutes;
            log.Info("HEADSET OFF | session " + minutes.ToString("0", CultureInfo.InvariantCulture) + " min");
            Dictionary<string, string> st = StateStore.Load();
            st["lastOff"] = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            StateStore.Save(st);
            hub.Broadcast("OFF");
        }
    }
}
