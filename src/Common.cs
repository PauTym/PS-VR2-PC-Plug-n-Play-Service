// Shared code for PSVR2Watch (service) and PSVR2Agent (tray app).
// Deliberately C# 5 (no $"..." strings, no ?.) so that the compiler built into
// Windows (.NET Framework 4.x csc.exe) can build it without an SDK.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PSVR2Watch
{
    public static class Paths
    {
        public const string PipeName = "PSVR2Watch";

        public static string DataDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "PSVR2Watch");
            }
        }

        public static string ConfigFile { get { return Path.Combine(DataDir, "config.ini"); } }
        public static string StateFile  { get { return Path.Combine(DataDir, "state.ini"); } }
        public static string LogDir     { get { return Path.Combine(DataDir, "logs"); } }
    }

    /// <summary>Simple key=value configuration. Lines starting with # are comments.</summary>
    public class Config
    {
        /// <summary>Fixed USB ID of the PS VR2 headset (Sony 054C, product 0CDE).
        /// Sources: PSVR2Toolkit, MetalVR, LeGrandToto/PSVR2.</summary>
        public const string DefaultMatch = @"USB\VID_054C&PID_0CDE";

        public List<string> Match = new List<string>();
        public int PollSeconds = 3;
        public int OnDebounceSeconds = 3;
        public int OffDebounceSeconds = 5;
        public int StartDelaySeconds = 8;
        public int StartVerifySeconds = 60;
        public bool StopSteamVrOnOff = true;
        public int StopDelaySeconds = 30;
        public bool StartPsvr2App = false;

        public static Config Load(string path)
        {
            Config c = new Config();
            if (!File.Exists(path)) { c.Match.Add(DefaultMatch); return c; }
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "match": if (val.Length > 0) c.Match.Add(val); break;
                    case "pollseconds": c.PollSeconds = ParseInt(val, c.PollSeconds, 1, 60); break;
                    case "ondebounceseconds": c.OnDebounceSeconds = ParseInt(val, c.OnDebounceSeconds, 0, 120); break;
                    case "offdebounceseconds": c.OffDebounceSeconds = ParseInt(val, c.OffDebounceSeconds, 0, 120); break;
                    case "startdelayseconds": c.StartDelaySeconds = ParseInt(val, c.StartDelaySeconds, 0, 300); break;
                    case "startverifyseconds": c.StartVerifySeconds = ParseInt(val, c.StartVerifySeconds, 10, 600); break;
                    case "stopsteamvronoff": c.StopSteamVrOnOff = ParseBool(val, c.StopSteamVrOnOff); break;
                    case "stopdelayseconds": c.StopDelaySeconds = ParseInt(val, c.StopDelaySeconds, 0, 3600); break;
                    case "startpsvr2app": c.StartPsvr2App = ParseBool(val, c.StartPsvr2App); break;
                }
            }
            if (c.Match.Count == 0) c.Match.Add(DefaultMatch);
            return c;
        }

        static int ParseInt(string s, int fallback, int min, int max)
        {
            int v;
            if (!int.TryParse(s, out v)) return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        // "ja"/"nein" (German yes/no) are still accepted so that older config files keep working.
        static bool ParseBool(string s, bool fallback)
        {
            string t = s.ToLowerInvariant();
            if (t == "true" || t == "1" || t == "ja" || t == "yes") return true;
            if (t == "false" || t == "0" || t == "nein" || t == "no") return false;
            return fallback;
        }
    }

    /// <summary>Thread-safe daily log file. Write errors are swallowed.</summary>
    public class Logger
    {
        readonly string dir;
        readonly string prefix;
        readonly object gate = new object();
        public bool EchoToConsole;

        public Logger(string dir, string prefix)
        {
            this.dir = dir;
            this.prefix = prefix;
        }

        public void Info(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message;
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir, prefix + "-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
                    File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
                if (EchoToConsole) Console.WriteLine(line);
            }
        }
    }
}
