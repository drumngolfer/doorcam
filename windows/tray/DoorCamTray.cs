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
using System.Reflection;
using System.Security.Cryptography;

[assembly: System.Reflection.AssemblyTitle("DoorCam")]
[assembly: System.Reflection.AssemblyProduct("DoorCam")]
[assembly: System.Reflection.AssemblyDescription("Local Ring doorbell recorder")]
[assembly: System.Reflection.AssemblyVersion("1.1.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.1.0")]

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
        readonly System.Windows.Forms.Timer updateTimer = new System.Windows.Forms.Timer();
        readonly ToolStripMenuItem autoUpdateItem = new ToolStripMenuItem("Install updates automatically");
        bool updating;
        string offeredVersion;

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
            menu.Items.Add(new ToolStripMenuItem("Change recordings folder…", null, delegate { ChangeClipsFolder(); }));
            menu.Items.Add(new ToolStripMenuItem("Open log file", null, delegate { OpenLog(); }));
            autostartItem.Checked = AutostartEnabled;
            autostartItem.Click += delegate { AutostartEnabled = !AutostartEnabled; autostartItem.Checked = AutostartEnabled; };
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Check for updates", null, delegate { CheckForUpdates(true); }));
            autoUpdateItem.Checked = AutoUpdate;
            autoUpdateItem.Click += delegate { AutoUpdate = !AutoUpdate; autoUpdateItem.Checked = AutoUpdate; };
            menu.Items.Add(autoUpdateItem);
            var ver = new ToolStripMenuItem("Version " + VersionText(CurrentVersion));
            ver.Enabled = false;
            menu.Items.Add(ver);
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

            // first update check 2 minutes after start, then every 6 hours
            updateTimer.Interval = 2 * 60 * 1000;
            updateTimer.Tick += delegate { updateTimer.Interval = 6 * 60 * 60 * 1000; CheckForUpdates(false); };
            updateTimer.Start();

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

        // ---------- recordings folder ----------
        void ChangeClipsFolder()
        {
            if (!IsRunning) { MessageBox.Show("Start the DoorCam server first.", "DoorCam"); return; }
            string chosen;
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose where DoorCam saves recordings";
                dlg.ShowNewFolderButton = true;
                try { dlg.SelectedPath = ClipsDir(); } catch { }
                if (dlg.ShowDialog() != DialogResult.OK) return;
                chosen = dlg.SelectedPath;
            }
            var ans = MessageBox.Show("Save new recordings to:\n" + chosen + "\n\nMove your existing recordings there too?",
                "DoorCam", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (ans == DialogResult.Cancel) return;
            bool move = ans == DialogResult.Yes;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                try
                {
                    var body = new Dictionary<string, object>();
                    body["clipsDir"] = chosen;
                    body["move"] = move;
                    HttpPostJson("/api/storage", new JavaScriptSerializer().Serialize(body));
                }
                catch (WebException we) { err = ReadError(we); }
                catch (Exception e) { err = e.Message; }
                ui.Post(delegate
                {
                    if (err != null) MessageBox.Show("Couldn't change the folder:\n" + err, "DoorCam", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else Balloon("Recordings folder changed", (move ? "Moving existing recordings in the background. " : "") + "New clips go to " + chosen, ToolTipIcon.Info, delegate { OpenFolder(chosen); });
                }, null);
            });
        }

        // ---------- updates from GitHub releases ----------
        // Forks: change this to your own owner/repo.
        const string UpdateRepo = "drumngolfer/doorcam";
        const string SettingsKey = @"Software\DoorCam";

        static Version CurrentVersion { get { return Assembly.GetExecutingAssembly().GetName().Version; } }
        static string VersionText(Version v) { return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build); }

        bool AutoUpdate
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                    return k == null || !"0".Equals(Convert.ToString(k.GetValue("AutoUpdate", "1")));
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
                    k.SetValue("AutoUpdate", value ? "1" : "0");
            }
        }

        static Version ParseVersion(string tag)
        {
            string t = (tag ?? "").Trim().TrimStart('v', 'V');
            int cut = t.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut > 0) t = t.Substring(0, cut);
            Version v;
            if (!Version.TryParse(t.Contains(".") ? t : t + ".0", out v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }

        void CheckForUpdates(bool manual)
        {
            if (updating) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> rel = null;
                string err = null;
                try
                {
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                    var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + UpdateRepo + "/releases/latest");
                    req.UserAgent = "DoorCam-Updater";
                    req.Accept = "application/vnd.github+json";
                    req.Timeout = 15000;
                    using (var r = req.GetResponse())
                    using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                    {
                        var js = new JavaScriptSerializer();
                        js.MaxJsonLength = 10 * 1024 * 1024;
                        rel = js.Deserialize<Dictionary<string, object>>(s.ReadToEnd());
                    }
                }
                catch (Exception e) { err = e.Message; }
                ui.Post(delegate { OnRelease(rel, err, manual); }, null);
            });
        }

        void OnRelease(Dictionary<string, object> rel, string err, bool manual)
        {
            if (rel == null)
            {
                if (manual) MessageBox.Show("Couldn't check for updates:\n" + err, "DoorCam", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Version latest = ParseVersion(rel.ContainsKey("tag_name") ? Convert.ToString(rel["tag_name"]) : null);
            Version mine = ParseVersion(VersionText(CurrentVersion));
            if (latest == null || latest <= mine)
            {
                if (manual) MessageBox.Show("DoorCam is up to date (version " + VersionText(mine) + ").", "DoorCam", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Dictionary<string, object> asset = null;
            var assets = rel.ContainsKey("assets") ? rel["assets"] as System.Collections.ArrayList : null;
            if (assets != null)
                foreach (var o in assets)
                {
                    var a = o as Dictionary<string, object>;
                    if (a != null && string.Equals(Convert.ToString(a["name"]), "DoorCam-Setup.exe", StringComparison.OrdinalIgnoreCase)) asset = a;
                }
            if (asset == null)
            {
                if (manual) MessageBox.Show("Version " + VersionText(latest) + " is out, but its release has no DoorCam-Setup.exe yet.", "DoorCam");
                return;
            }
            string v = VersionText(latest);
            if (AutoUpdate && !manual)
            {
                InstallUpdate(asset, v, false);
            }
            else if (manual)
            {
                if (MessageBox.Show("DoorCam " + v + " is available (you have " + VersionText(mine) + ").\n\nInstall it now? DoorCam restarts by itself; your settings and recordings are kept.",
                    "DoorCam update", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    InstallUpdate(asset, v, true);
            }
            else if (offeredVersion != v)
            {
                offeredVersion = v;
                Balloon("DoorCam " + v + " is available", "Click here to install it. DoorCam restarts by itself.", ToolTipIcon.Info, delegate { InstallUpdate(asset, v, true); });
            }
        }

        void InstallUpdate(Dictionary<string, object> asset, string version, bool userAsked)
        {
            if (updating) return;
            updating = true;
            string url = Convert.ToString(asset["browser_download_url"]);
            string digest = asset.ContainsKey("digest") && asset["digest"] != null ? Convert.ToString(asset["digest"]) : "";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                string file = Path.Combine(Path.GetTempPath(), "DoorCam-Setup-" + version + ".exe");
                try
                {
                    // never interrupt a recording or a live view: wait up to ~10 minutes for a quiet moment
                    for (int i = 0; i < 120 && Busy(); i++) Thread.Sleep(5000);

                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.UserAgent = "DoorCam-Updater";
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 120000;
                    using (var r = req.GetResponse())
                    using (var s = r.GetResponseStream())
                    using (var f = File.Create(file)) s.CopyTo(f);

                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        string want = digest.Substring(7).ToLowerInvariant();
                        string got;
                        using (var sha = SHA256.Create())
                        using (var f = File.OpenRead(file))
                            got = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                        if (got != want) throw new Exception("the download was corrupted (checksum mismatch)");
                    }
                    if (new FileInfo(file).Length < 1000000) throw new Exception("the download looks incomplete");
                    if (Busy()) Thread.Sleep(30000); // one last grace period
                }
                catch (Exception e) { err = e.Message; }

                ui.Post(delegate
                {
                    if (err != null)
                    {
                        updating = false;
                        try { File.Delete(file); } catch { }
                        if (userAsked) MessageBox.Show("Update failed: " + err, "DoorCam", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    try
                    {
                        // the installer stops us, updates the files and starts DoorCam again
                        Process.Start(file, "/silent /update /launch \"/dir=" + appDir + "\"");
                        Quit();
                    }
                    catch (Exception e)
                    {
                        updating = false;
                        if (userAsked) MessageBox.Show("Couldn't start the update: " + e.Message, "DoorCam");
                    }
                }, null);
            });
        }

        // recording or someone watching live?
        bool Busy()
        {
            try
            {
                var st = HttpGetJson("/api/status");
                var rec = st.ContainsKey("recording") ? st["recording"] as System.Collections.ArrayList : null;
                int live = st.ContainsKey("liveSessions") ? Convert.ToInt32(st["liveSessions"]) : 0;
                return (rec != null && rec.Count > 0) || live > 0;
            }
            catch { return false; }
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

        void HttpPostJson(string path, string json)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + Port() + path);
            req.Method = "POST";
            req.Timeout = 15000;
            req.ContentType = "application/json";
            req.Headers["x-api-key"] = ApiKey();
            byte[] b = Encoding.UTF8.GetBytes(json);
            req.ContentLength = b.Length;
            using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            using (req.GetResponse()) { }
        }

        static string ReadError(WebException we)
        {
            try
            {
                using (var s = new StreamReader(we.Response.GetResponseStream()))
                {
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s.ReadToEnd());
                    if (d != null && d.ContainsKey("error")) return Convert.ToString(d["error"]);
                }
            }
            catch { }
            return we.Message;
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
