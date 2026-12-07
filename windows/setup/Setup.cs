// DoorCam-Setup.exe: per-user installer / uninstaller (no admin needed, except the
// optional firewall rule, which asks for permission separately).
// The app files are embedded as the resource "payload.zip" by windows/build.ps1.
// C# 5 (the compiler that ships with .NET Framework 4.x).
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DoorCam Setup")]
[assembly: AssemblyProduct("DoorCam")]
[assembly: AssemblyDescription("Installs DoorCam, a local Ring doorbell recorder")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace DoorCamSetup
{
    static class Program
    {
        public const string AppName = "DoorCam";
        public const string Version = "1.1.0";
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DoorCam";
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string FirewallRule = "DoorCam recorder";

        public static string LocalAppData { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        public static string DefaultDir { get { return Path.Combine(LocalAppData, @"Programs\DoorCam"); } }
        public static string DataHome { get { return Path.Combine(LocalAppData, "DoorCam"); } }
        public static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DoorCam.lnk"); } }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (Array.IndexOf(args, "/uninstall") >= 0) { Uninstaller.Run(Array.IndexOf(args, "/quiet") >= 0); return; }
            if (Array.IndexOf(args, "/silent") >= 0)
            {
                // /silent [/dir=PATH] [/autostart] [/update] [/launch] : no questions, no firewall rule, no ffmpeg.
                // /update keeps the current "start with Windows" choice; /launch starts DoorCam afterwards.
                string dir = null;
                foreach (var a in args) if (a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase)) dir = a.Substring(5).Trim('"');
                var f = new SetupForm(true, dir, Array.IndexOf(args, "/autostart") >= 0);
                f.KeepAutostart = Array.IndexOf(args, "/update") >= 0;
                f.LaunchAfter = Array.IndexOf(args, "/launch") >= 0;
                bool ok = f.Install();
                Environment.ExitCode = ok ? 0 : 1;
                return;
            }
            Application.Run(new SetupForm(false, null, true));
        }

        public static string InstalledDir()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(UninstallKey))
                return k == null ? null : k.GetValue("InstallLocation") as string;
        }

        /// Ask a running tray app to stop the server and exit, then wait for it.
        public static void StopRunningApp(string dir)
        {
            string tray = Path.Combine(dir ?? DefaultDir, "DoorCam.exe");
            if (File.Exists(tray))
            {
                try { var p = Process.Start(tray, "--exit"); p.WaitForExit(5000); } catch { }
            }
            for (int i = 0; i < 40; i++)
            {
                if (Process.GetProcessesByName("DoorCam").Length == 0) break;
                Thread.Sleep(250);
            }
            foreach (var p in Process.GetProcessesByName("DoorCam")) { try { p.Kill(); } catch { } }
            // any node started from the install folder
            foreach (var p in Process.GetProcessesByName("node"))
            {
                try { if (dir != null && p.MainModule.FileName.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) p.Kill(); } catch { }
            }
        }

        /// Runs netsh elevated (one UAC prompt). Returns false if the user said no.
        public static bool Firewall(bool add, string nodeExe)
        {
            string cmd = "netsh advfirewall firewall delete rule name=\"" + FirewallRule + "\" >nul 2>&1";
            if (add)
                cmd += " & netsh advfirewall firewall add rule name=\"" + FirewallRule + "\" dir=in action=allow enable=yes profile=any protocol=tcp " +
                       "program=\"" + nodeExe + "\" remoteip=LocalSubnet,100.64.0.0/10";
            var psi = new ProcessStartInfo("cmd.exe", "/c " + cmd);
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            try { var p = Process.Start(psi); p.WaitForExit(30000); return true; }
            catch { return false; }
        }

        public static bool HaveFfmpeg()
        {
            string path = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) + ";" +
                          Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) + ";" +
                          Path.Combine(LocalAppData, @"Microsoft\WinGet\Links");
            foreach (var d in Environment.ExpandEnvironmentVariables(path).Split(';'))
            {
                try { if (d.Trim().Length > 0 && File.Exists(Path.Combine(d.Trim(), "ffmpeg.exe"))) return true; } catch { }
            }
            return false;
        }

        public static void CreateShortcut(string lnk, string target, string args, string description)
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            Type t = sc.GetType();
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            t.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args });
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
            t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }
    }

    class SetupForm : Form
    {
        readonly TextBox dirBox = new TextBox();
        readonly CheckBox autostart = new CheckBox();
        readonly CheckBox firewall = new CheckBox();
        readonly CheckBox ffmpeg = new CheckBox();
        readonly Button installBtn = new Button();
        readonly Button browseBtn = new Button();
        readonly Label status = new Label();
        readonly ProgressBar bar = new ProgressBar();

        readonly bool silent;
        public bool KeepAutostart;
        public bool LaunchAfter;

        public SetupForm(bool silent, string dirOverride, bool autostartDefault)
        {
            this.silent = silent;
            Text = "Install DoorCam " + Program.Version;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, 360);
            Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = "DoorCam", Font = new Font("Segoe UI Semibold", 16f), AutoSize = true, Location = new Point(20, 16) };
            var intro = new Label
            {
                Text = "Records your Ring doorbell on this computer when someone rings or there's motion — no Ring subscription needed. " +
                       "It runs in the system tray, and the DoorCam Android app can watch clips at home or away (with Tailscale).",
                Location = new Point(20, 56), Size = new Size(480, 54)
            };
            var dirLabel = new Label { Text = "Install folder:", AutoSize = true, Location = new Point(20, 118) };
            dirBox.Location = new Point(20, 138);
            dirBox.Size = new Size(390, 26);
            dirBox.Text = Program.InstalledDir() ?? Program.DefaultDir;
            browseBtn.Text = "Browse…";
            browseBtn.Location = new Point(418, 136);
            browseBtn.Size = new Size(82, 28);
            browseBtn.Click += delegate
            {
                using (var f = new FolderBrowserDialog())
                    if (f.ShowDialog(this) == DialogResult.OK) dirBox.Text = Path.Combine(f.SelectedPath, "DoorCam");
            };

            autostart.Text = "Start DoorCam when I sign in to Windows";
            autostart.Checked = autostartDefault;
            autostart.Location = new Point(20, 176); autostart.AutoSize = true;
            firewall.Text = "Let my phone connect (adds a firewall rule for home network + Tailscale; asks for admin)";
            firewall.Checked = true;
            firewall.Location = new Point(20, 202); firewall.Size = new Size(490, 22);
            bool have = Program.HaveFfmpeg();
            ffmpeg.Text = have ? "ffmpeg is already installed" : "Install ffmpeg (free video tool DoorCam needs) using winget";
            ffmpeg.Checked = !have;
            ffmpeg.Enabled = !have;
            ffmpeg.Location = new Point(20, 228); ffmpeg.Size = new Size(490, 22);

            bar.Location = new Point(20, 268); bar.Size = new Size(480, 14); bar.Visible = false;
            status.Location = new Point(20, 288); status.Size = new Size(480, 22);
            status.Text = "Your settings and recordings are kept in " + Program.DataHome;
            status.ForeColor = SystemColors.GrayText;

            installBtn.Text = Program.InstalledDir() != null ? "Update" : "Install";
            installBtn.Location = new Point(400, 318);
            installBtn.Size = new Size(100, 30);
            installBtn.Click += delegate { Install(); };
            if (dirOverride != null) dirBox.Text = dirOverride;
            if (silent) { firewall.Checked = false; ffmpeg.Checked = false; }
            AcceptButton = installBtn;
            var cancel = new Button { Text = "Cancel", Location = new Point(292, 318), Size = new Size(100, 30) };
            cancel.Click += delegate { Close(); };

            Controls.AddRange(new Control[] { title, intro, dirLabel, dirBox, browseBtn, autostart, firewall, ffmpeg, bar, status, installBtn, cancel });
        }

        void Step(string text, int pct)
        {
            status.ForeColor = SystemColors.ControlText;
            status.Text = text;
            bar.Value = Math.Max(0, Math.Min(100, pct));
            Application.DoEvents();
        }

        public bool Install()
        {
            string dir = dirBox.Text.Trim();
            if (dir.Length == 0) return false;
            foreach (Control c in Controls) if (c is Button || c is CheckBox || c is TextBox) c.Enabled = false;
            bar.Visible = true;
            try
            {
                Step("Stopping DoorCam if it's running…", 5);
                Program.StopRunningApp(Program.InstalledDir() ?? dir);

                Step("Copying files…", 15);
                foreach (var sub in new[] { "server", "node" })
                {
                    string p = Path.Combine(dir, sub);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                }
                Directory.CreateDirectory(dir);
                using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
                using (var zip = new ZipArchive(res, ZipArchiveMode.Read))
                {
                    int i = 0, n = zip.Entries.Count;
                    foreach (var e in zip.Entries)
                    {
                        string name = e.FullName.Replace('\\', '/');
                        string target = Path.GetFullPath(Path.Combine(dir, name.Replace('/', '\\')));
                        if (!target.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.EndsWith("/") || e.Name.Length == 0) { Directory.CreateDirectory(target); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        e.ExtractToFile(target, true);
                        if (++i % 50 == 0) Step("Copying files… " + i + " / " + n, 15 + 55 * i / n);
                    }
                }
                string self = Application.ExecutablePath;
                string uninstaller = Path.Combine(dir, "uninstall.exe");
                if (!string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(self, uninstaller, true);
                string trayExe = Path.Combine(dir, "DoorCam.exe");
                string nodeExe = Path.Combine(dir, @"node\node.exe");

                Step("Creating shortcuts…", 75);
                try { Program.CreateShortcut(Program.StartMenuLink, trayExe, "", "DoorCam doorbell recorder"); } catch { }
                using (var k = Registry.CurrentUser.CreateSubKey(Program.RunKey))
                {
                    if (KeepAutostart) { if (k.GetValue("DoorCam") != null) k.SetValue("DoorCam", "\"" + trayExe + "\" --startup"); }
                    else if (autostart.Checked) k.SetValue("DoorCam", "\"" + trayExe + "\" --startup");
                    else k.DeleteValue("DoorCam", false);
                }
                using (var k = Registry.CurrentUser.CreateSubKey(Program.UninstallKey))
                {
                    k.SetValue("DisplayName", "DoorCam");
                    k.SetValue("DisplayVersion", Program.Version);
                    k.SetValue("Publisher", "DoorCam (open source)");
                    k.SetValue("DisplayIcon", trayExe);
                    k.SetValue("InstallLocation", dir);
                    k.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
                    k.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /uninstall /quiet");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", 120000, RegistryValueKind.DWord);
                }

                if (firewall.Checked)
                {
                    Step("Adding firewall rule (Windows will ask for permission)…", 82);
                    if (!Program.Firewall(true, nodeExe))
                        MessageBox.Show(this, "The firewall rule was skipped. If Windows asks whether Node.js may use the network when DoorCam starts, allow it on private networks so your phone can connect.", "DoorCam");
                }

                if (ffmpeg.Checked && ffmpeg.Enabled)
                {
                    Step("Installing ffmpeg with winget (a console window will open)…", 88);
                    try
                    {
                        var p = Process.Start("cmd.exe", "/c \"winget install --id Gyan.FFmpeg -e --accept-package-agreements --accept-source-agreements & timeout /t 3\"");
                        p.WaitForExit();
                    }
                    catch
                    {
                        MessageBox.Show(this, "winget isn't available. Install ffmpeg yourself (https://ffmpeg.org) — the DoorCam tray icon will remind you.", "DoorCam");
                    }
                }

                Step("Done!", 100);
                if (silent)
                {
                    if (LaunchAfter) { try { Process.Start(trayExe); } catch { } }
                    return true;
                }
                if (MessageBox.Show(this, "DoorCam is installed.\n\nStart it now? Look for the doorbell icon in the system tray, then use \"Log in to Ring…\" from its menu.",
                    "DoorCam", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    Process.Start(trayExe);
                }
                Close();
                return true;
            }
            catch (Exception ex)
            {
                if (silent)
                {
                    try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "DoorCam-setup-error.log"), ex.ToString()); } catch { }
                    return false;
                }
                status.ForeColor = Color.Firebrick;
                status.Text = "Install failed: " + ex.Message;
                MessageBox.Show(this, "Install failed:\n\n" + ex, "DoorCam", MessageBoxButtons.OK, MessageBoxIcon.Error);
                foreach (Control c in Controls) c.Enabled = true;
                return false;
            }
        }
    }

    static class Uninstaller
    {
        public static void Run(bool quiet)
        {
            string dir = Program.InstalledDir() ?? Path.GetDirectoryName(Application.ExecutablePath);
            if (!quiet && MessageBox.Show("Uninstall DoorCam?", "DoorCam", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            Program.StopRunningApp(dir);
            using (var k = Registry.CurrentUser.OpenSubKey(Program.RunKey, true)) { if (k != null) k.DeleteValue("DoorCam", false); }
            try { File.Delete(Program.StartMenuLink); } catch { }
            Registry.CurrentUser.DeleteSubKeyTree(Program.UninstallKey, false);
            if (!quiet) Program.Firewall(false, null);

            bool wipeData = !quiet && Directory.Exists(Program.DataHome) && MessageBox.Show(
                "Also delete your DoorCam settings, Ring login and recordings?\n\n" + Program.DataHome +
                "\n\n(Recordings saved to a custom folder are not touched.)",
                "DoorCam", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (wipeData) { try { Directory.Delete(Program.DataHome, true); } catch { } }

            // Only ever remove a folder that is really a DoorCam install.
            if (!File.Exists(Path.Combine(dir, "DoorCam.exe")) || !Directory.Exists(Path.Combine(dir, "server")))
            {
                if (!quiet) MessageBox.Show("DoorCam was removed from Windows, but its folder was left alone:\n" + dir, "DoorCam");
                return;
            }
            // This exe lives in the folder being removed: let cmd delete it after we exit.
            var psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + dir + "\"");
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            try { Process.Start(psi); } catch { }
            if (!quiet) MessageBox.Show("DoorCam has been removed.", "DoorCam");
        }
    }
}
