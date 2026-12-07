// DoorCam tray app: runs the recorder (node) in the background and gives it a tray icon.
// Built with the C# 5 compiler that ships with .NET Framework 4.x (see windows/build.ps1),
// so: no string interpolation, no ?. operator, no expression-bodied members.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("DoorCam")]
[assembly: System.Reflection.AssemblyProduct("DoorCam")]
[assembly: System.Reflection.AssemblyDescription("Local Ring doorbell recorder")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace DoorCam
{
    static class Program
    {
        public const string ExitEventName = "DoorCamTray_Exit_7f3c";
        public const string ShowEventName = "DoorCamTray_Show_7f3c";

        [STAThread]
        static void Main(string[] args)
        {
            bool exitRequest = Array.IndexOf(args, "--exit") >= 0;
            bool created;
            using (var mutex = new Mutex(true, "DoorCamTray_Single_7f3c", out created))
            {
                if (!created)
                {
                    // Already running: forward the request to the running copy.
                    try
                    {
                        var ev = EventWaitHandle.OpenExisting(exitRequest ? ExitEventName : ShowEventName);
                        ev.Set();
                    }
                    catch { }
                    return;
                }
                if (exitRequest) return; // nothing running, nothing to stop
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(Array.IndexOf(args, "--startup") >= 0));
            }
        }
    }

    class TrayApp : ApplicationContext
    {
        // ---------- paths ----------
        readonly string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        readonly string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoorCam");
        string ServerDir { get { return Path.Combine(appDir, "server"); } }
        string DataDir { get { return Path.Combine(home, "data"); } }
        string ConfigFile { get { return Path.Combine(home, "config.json"); } }
        string NodeExe
        {
            get
            {
                string bundled = Path.Combine(appDir, "node", "node.exe");
                return File.Exists(bundled) ? bundled : "node";
            }
        }

        // ---------- state ----------
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem statusItem = new ToolStripMenuItem("Starting…");
        readonly ToolStripMenuItem startStopItem = new ToolStripMenuItem("Stop server");
        readonly ToolStripMenuItem autostartItem = new ToolStripMenuItem("Start DoorCam with Windows");
        readonly System.Windows.Forms.Timer pollTimer = new System.Windows.Forms.Timer();
        readonly SynchronizationContext ui;
        readonly Icon iconOk, iconWarn, iconOff, iconErr;
        readonly StringBuilder recentOutput = new StringBuilder();
        readonly EventWaitHandle exitEvent, showEvent;

        Process server;
        bool userStopped;
        bool quitting;
        DateTime serverStarted;
        int quickCrashes;
        Action balloonAction;
        string lastRingState = "";
        bool warnedLogin, warnedFfmpeg;

        public TrayApp(bool fromStartup)
        {
            ui = new WindowsFormsSynchronizationContext();
            Directory.CreateDirectory(DataDir);

            iconOk = MakeIcon(Color.FromArgb(79, 209, 139));
            iconWarn = MakeIcon(Color.FromArgb(255, 179, 71));
            iconErr = MakeIcon(Color.FromArgb(255, 107, 107));
            iconOff = MakeIcon(Color.FromArgb(140, 150, 165));

            var menu = new ContextMenuStrip();
            statusItem.Enabled = false;
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            var open = new ToolStripMenuItem("Open DoorCam", null, delegate { OpenBrowser("/"); });
            open.Font = new Font(open.Font, FontStyle.Bold);
            menu.Items.Add(open);
            menu.Items.Add(new ToolStripMenuItem("Settings && phone pairing", null, delegate { OpenBrowser("/#settings"); }));
            menu.Items.Add(new ToolStripMenuItem("Log in to Ring…", null, delegate { RingLogin(); }));
            menu.Items.Add(new ToolStripSeparator());
            startStopItem.Click += delegate { if (IsRunning) StopServer(true); else { userStopped = false; StartServer(); } };
            menu.Items.Add(startStopItem);
            menu.Items.Add(new ToolStripMenuItem("Restart server", null, delegate { RestartServer(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Open recordings folder", null, delegate { OpenFolder(ClipsDir()); }));
            menu.Items.Add(new ToolStripMenuItem("Open log file", null, delegate { OpenLog(); }));
            autostartItem.Checked = AutostartEnabled;
            autostartItem.Click += delegate { AutostartEnabled = !AutostartEnabled; autostartItem.Checked = AutostartEnabled; };
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit DoorCam (stops recording)", null, delegate { Quit(); }));
            menu.Opening += delegate { startStopItem.Text = IsRunning ? "Stop server" : "Start server"; };

            tray.ContextMenuStrip = menu;
            tray.Icon = iconOff;
            tray.Text = "DoorCam";
            tray.Visible = true;
            tray.DoubleClick += delegate { OpenBrowser("/"); };
            tray.BalloonTipClicked += delegate { var a = balloonAction; balloonAction = null; if (a != null) a(); };

            // Let a second copy (or the installer) ask us to show / exit.
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName);
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            var watcher = new Thread(WatchEvents);
            watcher.IsBackground = true;
            watcher.Start();

            pollTimer.Interval = 10000;
            pollTimer.Tick += delegate { Poll(); };
            pollTimer.Start();

            StartServer();
            if (!fromStartup)
                Balloon("DoorCam is running", "It lives here in the tray. Double-click to open it.", ToolTipIcon.Info, null);
        }

        void WatchEvents()
        {
            var handles = new WaitHandle[] { exitEvent, showEvent };
            while (true)
            {
                int i = WaitHandle.WaitAny(handles);
                if (i == 0) { ui.Post(delegate { Quit(); }, null); return; }
                ui.Post(delegate { OpenBrowser("/"); }, null);
            }
        }

        // ---------- server process ----------
        bool IsRunning { get { try { return server != null && !server.HasExited; } catch { return false; } } }

        void StartServer()
        {
            if (IsRunning) return;
            if (!File.Exists(Path.Combine(ServerDir, "index.mjs")))
            {
                SetStatus("Server files missing — reinstall DoorCam", iconErr);
                return;
            }
            var psi = new ProcessStartInfo(NodeExe, "index.mjs");
            psi.WorkingDirectory = ServerDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.EnvironmentVariables["DOORCAM_HOME"] = home;
            psi.EnvironmentVariables["PATH"] = FreshPath();
            try
            {
                var p = new Process();
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                p.OutputDataReceived += OnOutput;
                p.ErrorDataReceived += OnOutput;
                p.Exited += delegate { ui.Post(delegate { OnServerExited(p); }, null); };
                lock (recentOutput) recentOutput.Clear();
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                server = p;
                serverStarted = DateTime.Now;
                SetStatus("Starting…", iconWarn);
            }
            catch (Exception e)
            {
                SetStatus("Could not start: " + e.Message, iconErr);
            }
        }

        void OnOutput(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (recentOutput)
            {
                recentOutput.AppendLine(e.Data);
                if (recentOutput.Length > 20000) recentOutput.Remove(0, recentOutput.Length - 10000);
            }
        }

        void OnServerExited(Process p)
        {
            if (p != server) return;
            string output;
            lock (recentOutput) output = recentOutput.ToString();
            try { File.AppendAllText(Path.Combine(DataDir, "server-console.log"), "---- exit " + DateTime.Now + " code " + p.ExitCode + "\r\n" + Tail(output, 4000) + "\r\n"); } catch { }
            if (quitting || userStopped) { SetStatus("Server stopped", iconOff); return; }

            if (output.Contains("ffmpeg not found"))
            {
                SetStatus("ffmpeg is missing", iconErr);
                if (!warnedFfmpeg)
                {
                    warnedFfmpeg = true;
                    Balloon("DoorCam needs ffmpeg", "Click here to install it (free), then DoorCam starts automatically.", ToolTipIcon.Warning, InstallFfmpeg);
                }
                return;
            }
            if (output.Contains("already in use"))
            {
                SetStatus("Port in use — is DoorCam running elsewhere?", iconErr);
                return;
            }
            // Crashed: restart with a growing delay.
            quickCrashes = (DateTime.Now - serverStarted).TotalSeconds < 30 ? quickCrashes + 1 : 0;
            int delay = Math.Min(60, 3 * (1 << Math.Min(quickCrashes, 5)));
            SetStatus("Server stopped unexpectedly — restarting in " + delay + "s", iconErr);
            var t = new System.Windows.Forms.Timer();
            t.Interval = delay * 1000;
            t.Tick += delegate { t.Stop(); t.Dispose(); if (!userStopped && !quitting) StartServer(); };
            t.Start();
        }

        void StopServer(bool byUser)
        {
            userStopped = byUser;
            var p = server;
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    // ask nicely so the clip list is saved, then make sure
                    try { HttpPost("/api/shutdown"); } catch { }
                    if (!p.WaitForExit(5000)) p.Kill();
                    p.WaitForExit(3000);
                }
            }
            catch { }
            SetStatus("Server stopped", iconOff);
        }

        void RestartServer()
        {
            StopServer(false);
            userStopped = false;
            server = null;
            StartServer();
        }

        void Quit()
        {
            if (quitting) return;
            quitting = true;
            pollTimer.Stop();
            StopServer(true);
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }

        // ---------- status polling ----------
        void Poll()
        {
            if (!IsRunning) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> st = null;
                try { st = HttpGetJson("/api/status"); } catch { }
                ui.Post(delegate { ShowStatus(st); }, null);
            });
        }

        void ShowStatus(Dictionary<string, object> st)
        {
            if (quitting || !IsRunning) return;
            if (st == null) { SetStatus("Starting…", iconWarn); return; }
            var ring = st.ContainsKey("ring") ? st["ring"] as Dictionary<string, object> : null;
            string state = ring != null && ring.ContainsKey("state") ? Convert.ToString(ring["state"]) : "?";
            var cams = st.ContainsKey("cameras") ? st["cameras"] as System.Collections.ArrayList : null;
            var rec = st.ContainsKey("recording") ? st["recording"] as System.Collections.ArrayList : null;

            if (state == "connected")
            {
                string camText = "";
                if (cams != null && cams.Count > 0)
                {
                    var c = cams[0] as Dictionary<string, object>;
                    camText = Convert.ToString(c["name"]);
                    if (c.ContainsKey("battery") && c["battery"] != null) camText += " · " + c["battery"] + "% battery";
                    if (cams.Count > 1) camText += " (+" + (cams.Count - 1) + ")";
                }
                else camText = "no doorbell found on this Ring account";
                bool recording = rec != null && rec.Count > 0;
                SetStatus((recording ? "● Recording · " : "Watching · ") + camText, iconOk);
            }
            else if (state == "needs-login")
            {
                SetStatus("Not logged in to Ring — click \"Log in to Ring\"", iconWarn);
                if (!warnedLogin)
                {
                    warnedLogin = true;
                    Balloon("Log in to Ring", "DoorCam needs your Ring login once before it can record. Click here.", ToolTipIcon.Warning, RingLogin);
                }
            }
            else if (state == "error")
            {
                string err = ring != null && ring.ContainsKey("lastError") ? Convert.ToString(ring["lastError"]) : "";
                SetStatus("Ring error: " + err, iconErr);
            }
            else SetStatus("Connecting to Ring…", iconWarn);
            if (state == "connected" && lastRingState == "needs-login")
                Balloon("Connected to Ring", "DoorCam is now recording rings and motion.", ToolTipIcon.Info, null);
            lastRingState = state;
        }

        void SetStatus(string text, Icon icon)
        {
            statusItem.Text = text.Length > 90 ? text.Substring(0, 87) + "…" : text;
            string tip = "DoorCam — " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
            tray.Icon = icon;
        }

        void Balloon(string title, string text, ToolTipIcon kind, Action onClick)
        {
            balloonAction = onClick;
            tray.ShowBalloonTip(8000, title, text, kind);
        }

        // ---------- actions ----------
        void OpenBrowser(string next)
        {
            if (!IsRunning) { userStopped = false; StartServer(); }
            ThreadPool.QueueUserWorkItem(delegate
            {
                string token = null;
                for (int i = 0; i < 40 && token == null; i++)
                {
                    try
                    {
                        string f = Path.Combine(DataDir, "local-login.token");
                        if (File.Exists(f) && Ping()) token = File.ReadAllText(f).Trim();
                    }
                    catch { }
                    if (token == null) Thread.Sleep(500);
                }
                string url = token == null
                    ? BaseUrl() + "/"
                    : BaseUrl() + "/local-login?t=" + Uri.EscapeDataString(token) + "&next=" + Uri.EscapeDataString(next);
                try { Process.Start(url); } catch { }
            });
        }

        void RingLogin()
        {
            // console window so you can type email/password/2FA; closes on keypress
            var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + NodeExe + "\" login.mjs & echo. & pause\"");
            psi.WorkingDirectory = ServerDir;
            psi.UseShellExecute = false;
            psi.EnvironmentVariables["DOORCAM_HOME"] = home;
            psi.EnvironmentVariables["PATH"] = FreshPath();
            try
            {
                var p = Process.Start(psi);
                p.EnableRaisingEvents = true;
                p.Exited += delegate { ui.Post(delegate { warnedLogin = false; Poll(); }, null); };
            }
            catch (Exception e) { MessageBox.Show("Could not start the Ring login: " + e.Message, "DoorCam"); }
        }

        void InstallFfmpeg()
        {
            var psi = new ProcessStartInfo("cmd.exe",
                "/c \"echo Installing ffmpeg with winget... & winget install --id Gyan.FFmpeg -e --accept-package-agreements --accept-source-agreements & echo. & echo Done. DoorCam will restart. & timeout /t 5\"");
            psi.UseShellExecute = false;
            try
            {
                var p = Process.Start(psi);
                p.EnableRaisingEvents = true;
                p.Exited += delegate { ui.Post(delegate { warnedFfmpeg = false; RestartServer(); }, null); };
            }
            catch (Exception e) { MessageBox.Show("Could not start winget: " + e.Message + "\n\nInstall ffmpeg yourself from https://ffmpeg.org and restart DoorCam.", "DoorCam"); }
        }

        string ClipsDir()
        {
            var cfg = ReadConfig();
            if (cfg != null && cfg.ContainsKey("clipsDir") && !string.IsNullOrEmpty(Convert.ToString(cfg["clipsDir"])))
                return Convert.ToString(cfg["clipsDir"]);
            return Path.Combine(DataDir, "clips");
        }

        void OpenFolder(string dir)
        {
            try { Directory.CreateDirectory(dir); Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        void OpenLog()
        {
            string log = Path.Combine(DataDir, "recorder.log");
            if (!File.Exists(log)) { OpenFolder(DataDir); return; }
            try { Process.Start("notepad.exe", "\"" + log + "\""); } catch { }
        }

        // ---------- autostart (per user, no admin) ----------
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        bool AutostartEnabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("DoorCam") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("DoorCam", "\"" + Application.ExecutablePath + "\" --startup");
                    else k.DeleteValue("DoorCam", false);
                }
            }
        }

        // ---------- helpers ----------
        Dictionary<string, object> ReadConfig()
        {
            try { return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(ConfigFile)); }
            catch { return null; }
        }

        int Port()
        {
            var cfg = ReadConfig();
            try { if (cfg != null && cfg.ContainsKey("port")) return Convert.ToInt32(cfg["port"]); } catch { }
            return 8787;
        }

        string ApiKey()
        {
            var cfg = ReadConfig();
            return cfg != null && cfg.ContainsKey("apiKey") ? Convert.ToString(cfg["apiKey"]) : "";
        }

        string BaseUrl() { return "http://localhost:" + Port(); }

        bool Ping()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + Port() + "/api/ping");
                req.Timeout = 1500;
                using (var r = (HttpWebResponse)req.GetResponse()) return r.StatusCode == HttpStatusCode.OK;
            }
            catch { return false; }
        }

        Dictionary<string, object> HttpGetJson(string path)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + Port() + path);
            req.Timeout = 4000;
            req.Headers["x-api-key"] = ApiKey();
            using (var r = req.GetResponse())
            using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
            {
                var js = new JavaScriptSerializer();
                js.MaxJsonLength = 10 * 1024 * 1024;
                return js.Deserialize<Dictionary<string, object>>(s.ReadToEnd());
            }
        }

        void HttpPost(string path)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + Port() + path);
            req.Method = "POST";
            req.Timeout = 3000;
            req.ContentLength = 0;
            req.Headers["x-api-key"] = ApiKey();
            using (req.GetResponse()) { }
        }

        // PATH as it is now in the registry, so tools installed after DoorCam started (ffmpeg) are found.
        static string FreshPath()
        {
            string m = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "";
            string u = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            string links = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links");
            return Environment.ExpandEnvironmentVariables(m + ";" + u + ";" + links);
        }

        static string Tail(string s, int n) { return s.Length <= n ? s : s.Substring(s.Length - n); }

        // Doorbell-shaped icon with a coloured status dot, drawn at runtime.
        static Icon MakeIcon(Color dot)
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var body = RoundRect(new RectangleF(8, 1, 15, 30), 7.5f))
                using (var fill = new SolidBrush(Color.FromArgb(42, 49, 61)))
                using (var edge = new Pen(Color.FromArgb(200, 210, 225), 1.5f))
                {
                    g.FillPath(fill, body);
                    g.DrawPath(edge, body);
                }
                using (var lens = new Pen(Color.FromArgb(78, 161, 255), 2.2f))
                    g.DrawEllipse(lens, 11.5f, 5.5f, 8, 8);
                using (var btn = new SolidBrush(Color.FromArgb(78, 161, 255)))
                    g.FillEllipse(btn, 12.5f, 18.5f, 6, 6);
                using (var d = new SolidBrush(dot))
                using (var ring = new Pen(Color.FromArgb(14, 17, 22), 2f))
                {
                    g.FillEllipse(d, 19, 19, 12, 12);
                    g.DrawEllipse(ring, 19, 19, 12, 12);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
