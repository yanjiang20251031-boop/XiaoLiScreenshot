// QuickShot.cs — 小黎截图：常驻托盘的轻量截图工具（Alt+A）
// 功能：全局热键 Alt+A 截图 -> 拖拽选区 -> 画笔标注/撤销 -> 复制到剪贴板或保存
// 托盘常驻：开机自启（首次运行默认开启，可右键关闭）、退出
// 热键被占用时弹出提示窗，并每 15 秒自动重试
// 编译：用系统自带 .NET Framework csc.exe（见 build.ps1），无需安装 SDK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("小黎截图")]
[assembly: AssemblyDescription("小黎截图 — Alt+A 全局截图，画笔标注，复制/保存")]
[assembly: AssemblyProduct("XiaoLiScreenshot")]
[assembly: AssemblyVersion("1.2.6.0")]

namespace QuickShot
{
#if TESTHOTKEY
    internal static class BuildInfo
    {
        public const string HotkeyName = "Ctrl+Alt+Q";
    }
#else
    internal static class BuildInfo
    {
        public const string HotkeyName = "Alt+A";
    }
#endif

    internal static class UiPaint
    {
        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0) return p;
            if (radius <= 0) { p.AddRectangle(r); return p; }
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // 轻量诊断日志：%LOCALAPPDATA%\XiaoLiScreenshot\debug.log
    internal static class Log
    {
        private static readonly object Gate = new object();

        public static void Write(string message)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaoLiScreenshot");
                Directory.CreateDirectory(dir);
                // 脱敏：日志里不留带用户名的完整路径，方便用户把日志发给别人排查
                string safe = message;
                try
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (local.Length > 0) safe = safe.Replace(local, "%LOCALAPPDATA%");
                    if (profile.Length > 0) safe = safe.Replace(profile, "%USERPROFILE%");
                    // 异常文本可能带其它形式的路径/用户名，一并抹掉
                    safe = Regex.Replace(safe, @"(?i)[A-Z]:\\+Users\\+[^\\""']+", "%USERPROFILE%");
                    safe = Regex.Replace(safe, @"(?i)[A-Z]:/+Users/+[^/""']+", "%USERPROFILE%");
                    safe = Regex.Replace(safe, @"\\\\[^\\""']+\\[^\\""']+", @"\\<host>\<share>");
                    string user = Environment.UserName;
                    if (user.Length > 0) safe = safe.Replace(user, "<user>");
                }
                catch { }
                lock (Gate)
                {
                    string logPath = Path.Combine(dir, "debug.log");
                    try
                    {
                        // 日志轮转：超过 512KB 就只保留最近一份旧日志，避免无限增长
                        FileInfo fi = new FileInfo(logPath);
                        if (fi.Exists && fi.Length > 512 * 1024)
                        {
                            string oldPath = Path.Combine(dir, "debug.old.log");
                            if (File.Exists(oldPath)) File.Delete(oldPath);
                            File.Move(logPath, oldPath);
                        }
                    }
                    catch { }
                    File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + safe + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    // 守护相关标记（文件形式，运行时无需管理员权限）
    internal static class State
    {
        private static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaoLiScreenshot"); }
        }

        private static string FlagPath(string name) { return Path.Combine(Dir, name + ".flag"); }

        public static bool Get(string name)
        {
            try { return File.Exists(FlagPath(name)); }
            catch { return false; }
        }

        public static void Set(string name, bool on)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string p = FlagPath(name);
                if (on) { if (!File.Exists(p)) File.WriteAllText(p, DateTime.Now.ToString("s")); }
                else if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }

        // 用户在托盘点了“退出”：守护不再拉起，直到下次手动启动
        public static bool UserExited { get { return Get("user_exit"); } set { Set("user_exit", value); } }
        // 用户关闭了“自动重启守护”开关
        public static bool WatchdogOff { get { return Get("watchdog_off"); } set { Set("watchdog_off", value); } }
    }

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            // 留下确凿的退出/崩溃证据，便于日后定位“为什么没在运行”
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log.Write("FATAL unhandled: " + e.ExceptionObject);
            };
            AppDomain.CurrentDomain.ProcessExit += delegate { Log.Write("process exiting"); };
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                Log.Write("FATAL ui-thread: " + e.Exception);
            };

            // 由计划任务以 --watchdog 拉起时：用户主动退出或关闭守护，则保持安静
            bool watchdogLaunch = false;
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (string.Equals(a, "--watchdog", StringComparison.OrdinalIgnoreCase)) { watchdogLaunch = true; break; }
            }
            if (watchdogLaunch)
            {
                if (State.UserExited || State.WatchdogOff) return;
            }
            else
            {
                State.UserExited = false;   // 手动启动：清除“已退出”标记
            }

            bool createdNew;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, "Local\\XiaoLiScreenshot_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    Log.Write("another instance already running, exit");
                    return;
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try
                {
                    Application.Run(new TrayContext());
                    Log.Write("message loop ended");
                }
                catch (Exception ex)
                {
                    Log.Write("FATAL startup: " + ex);
                    MessageBox.Show("小黎截图启动失败：" + ex.Message, "小黎截图", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
    }

    // 托盘常驻 + 全局热键调度（含占用弹窗与自动重试）
    internal class TrayContext : ApplicationContext
    {
        private NotifyIcon tray;
        private HotkeyWindow hotkeyWindow;
        private CaptureOverlayForm overlay;
        private System.Windows.Forms.Timer retryTimer;
        private bool hotkeyOk;

        public TrayContext()
        {
            AutoStart.MigrateLegacy();
            AutoStart.EnsureDefaultOnFirstRun();

            HotkeyConflictForm.RetryAction = ReregisterHotkey;

            hotkeyWindow = new HotkeyWindow();
            hotkeyWindow.HotkeyPressed += OnHotkey;

            retryTimer = new System.Windows.Forms.Timer();
            retryTimer.Interval = 15000;
            retryTimer.Tick += delegate
            {
                if (!hotkeyOk && hotkeyWindow.Register())
                {
                    hotkeyOk = true;
                    HandleHotkeySuccess();
                }
            };
            retryTimer.Start();

            hotkeyOk = hotkeyWindow.Register();
            if (!hotkeyOk) HandleHotkeyFailure();

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("截图  (" + BuildInfo.HotkeyName + ")", null, (EventHandler)delegate { StartCapture(); });

            ToolStripMenuItem autoStartItem = new ToolStripMenuItem("开机自启");
            autoStartItem.CheckOnClick = true;
            autoStartItem.Checked = AutoStart.IsEnabled();
            autoStartItem.Click += delegate { AutoStart.Toggle(); autoStartItem.Checked = AutoStart.IsEnabled(); };
            menu.Items.Add(autoStartItem);

            menu.Items.Add("重新注册热键", null, (EventHandler)delegate { ReregisterHotkey(); });

            ToolStripMenuItem guardItem = new ToolStripMenuItem("自动重启守护");
            guardItem.CheckOnClick = true;
            guardItem.Checked = WatchdogTask.IsInstalled() && !State.WatchdogOff;
            guardItem.Click += delegate
            {
                if (guardItem.Checked)
                {
                    State.WatchdogOff = false;
                    if (WatchdogTask.Install())
                    {
                        Notify("已开启自动重启守护");
                    }
                    else
                    {
                        guardItem.Checked = false;
                        State.WatchdogOff = true;
                        Notify("自动重启守护开启失败，可运行 install_watchdog.ps1 手动安装");
                    }
                }
                else
                {
                    State.WatchdogOff = true;
                    if (WatchdogTask.Uninstall())
                        Notify("已关闭自动重启守护");
                    else
                        Notify("守护已停用，但计划任务删除失败，可能残留；可用 schtasks /delete /tn XiaoLiScreenshot-AutoRestart /f 手动删除");
                }
            };
            menu.Items.Add(guardItem);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("使用说明", null, (EventHandler)delegate { ShowHelp(); });
            menu.Items.Add("退出", null, (EventHandler)delegate { ExitApp(); });

            tray = new NotifyIcon();
            tray.Icon = AppIcon.Create();
            tray.Text = "小黎截图 — " + BuildInfo.HotkeyName + " 截图";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { StartCapture(); };
            if (hotkeyOk)
            {
                tray.ShowBalloonTip(2000, "小黎截图", "已在后台运行：按 " + BuildInfo.HotkeyName + " 截图，右键托盘图标可退出。", ToolTipIcon.Info);
            }
        }

        private void OnHotkey()
        {
            if (overlay != null) return;   // 已在截图中：忽略重复触发，避免界面闪烁重开
            StartCapture();
        }

        private void StartCapture()
        {
            if (overlay != null) return;
            CaptureOverlayForm form = null;
            try
            {
                form = new CaptureOverlayForm(Notify);
                overlay = form;
                form.FormClosed += delegate { if (overlay == form) overlay = null; };
                form.Show();
                form.Activate();
            }
            catch (Exception ex)
            {
                // 启动失败必须清掉状态，否则之后按热键会一直没反应
                if (overlay == form) overlay = null;
                if (form != null) { try { form.Dispose(); } catch { } }
                Log.Write("start capture failed: " + ex.Message);
                MessageBox.Show("启动截图失败：" + ex.Message, "小黎截图", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ReregisterHotkey()
        {
            hotkeyOk = hotkeyWindow.Reregister();
            if (hotkeyOk) HandleHotkeySuccess();
            else HandleHotkeyFailure();
        }

        private void HandleHotkeySuccess()
        {
            HotkeyConflictForm.CloseIfOpen();
            if (tray != null)
            {
                tray.ShowBalloonTip(1500, "小黎截图", BuildInfo.HotkeyName + " 热键已就绪", ToolTipIcon.Info);
            }
        }

        private void HandleHotkeyFailure()
        {
            HotkeyConflictForm.ShowOnce();
        }

        private void Notify(string message)
        {
            if (tray != null) tray.ShowBalloonTip(1500, "小黎截图", message, ToolTipIcon.Info);
        }

        private void ShowHelp()
        {
            MessageBox.Show(
                "小黎截图\n" +
                "────────────────────\n" +
                BuildInfo.HotkeyName + "　　开始截图（任何界面）\n" +
                "拖拽　　　 选择区域；点击选区外可重新框选\n" +
                "画笔　　　 在截图上画线标注（5 种颜色，Ctrl+Z 撤销）\n" +
                "完成 / 双击选区 / 回车　复制到剪贴板 → 任意软件 Ctrl+V 粘贴\n" +
                "保存（Ctrl+S）　存为 PNG / JPG，默认到“图片”目录\n" +
                "Esc / ✕　 取消本次截图\n\n" +
                "托盘图标：双击=截图；右键=开机自启开关 / 退出。\n" +
                "热键被占用时会弹窗提示并每 15 秒自动重试；\n" +
                "也可退出占用程序（如微信）后点弹窗里的“重试注册”。",
                "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ExitApp()
        {
            Log.Write("exit requested by user (tray menu)");
            State.UserExited = true;   // 主动退出后，守护不再拉起
            if (overlay != null) { try { overlay.Close(); } catch { } overlay = null; }
            retryTimer.Stop();
            retryTimer.Dispose();
            HotkeyConflictForm.CloseIfOpen();
            hotkeyWindow.Unregister();
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                tray = null;
            }
            Application.Exit();
        }
    }

    // 隐藏窗口：只负责接收 WM_HOTKEY
    internal class HotkeyWindow : NativeWindow
    {
        public event Action HotkeyPressed;

        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 0x0A0A;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_NOREPEAT = 0x4000;   // 按住热键不放时只触发一次
#if TESTHOTKEY
        private const uint MOD_CTRL = 0x0002;
        private const uint HotkeyModifiers = MOD_ALT | MOD_CTRL | MOD_NOREPEAT;
        private const uint HotkeyVK = 0x51; // Ctrl+Alt+Q：测试用，避开被占用的 Alt+A
#else
        private const uint HotkeyModifiers = MOD_ALT | MOD_NOREPEAT;
        private const uint HotkeyVK = 0x41; // A
#endif

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public HotkeyWindow()
        {
            CreateHandle(new CreateParams());
        }

        // 首次注册（不先注销，避免和已持有者竞争）
        public bool Register()
        {
            if (Handle == IntPtr.Zero) { Log.Write("Register skipped: no handle"); return false; }
            bool ok = RegisterHotKey(Handle, HOTKEY_ID, HotkeyModifiers, HotkeyVK);
            Log.Write("Register " + BuildInfo.HotkeyName + " -> " + (ok ? "OK" : ("FAIL err=" + Marshal.GetLastWin32Error())));
            return ok;
        }

        // 强制重注册：先释放再抢占
        public bool Reregister()
        {
            if (Handle == IntPtr.Zero) return false;
            UnregisterHotKey(Handle, HOTKEY_ID);
            bool ok = RegisterHotKey(Handle, HOTKEY_ID, HotkeyModifiers, HotkeyVK);
            Log.Write("Reregister " + BuildInfo.HotkeyName + " -> " + (ok ? "OK" : ("FAIL err=" + Marshal.GetLastWin32Error())));
            return ok;
        }

        public void Unregister()
        {
            if (Handle != IntPtr.Zero) UnregisterHotKey(Handle, HOTKEY_ID);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && (int)m.WParam == HOTKEY_ID)
            {
                Log.Write("WM_HOTKEY received");
                if (HotkeyPressed != null) HotkeyPressed();
                return;
            }
            base.WndProc(ref m);
        }
    }

    // 自动重启守护：Windows 计划任务每 10 分钟以 --watchdog 拉起一次
    internal static class WatchdogTask
    {
        private const string TaskName = "XiaoLiScreenshot-AutoRestart";

        private static bool RunSchtasks(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process proc = Process.Start(psi))
                {
                    proc.StandardOutput.ReadToEnd();
                    proc.StandardError.ReadToEnd();
                    proc.WaitForExit(10000);
                    return proc.HasExited && proc.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                Log.Write("schtasks failed: " + ex.Message);
                return false;
            }
        }

        public static bool IsInstalled()
        {
            // 不只看任务存在，还要确认它指向当前 exe（防旧路径残留误判）
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + TaskName + "\" /xml");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process proc = Process.Start(psi))
                {
                    string outText = proc.StandardOutput.ReadToEnd();
                    proc.StandardError.ReadToEnd();
                    proc.WaitForExit(10000);
                    if (!proc.HasExited || proc.ExitCode != 0) return false;
                    // XML 里 & < > 会被转义，先还原再比完整路径（带引号或标签边界，防前缀误报）
                    string xml = outText.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
                                        .Replace("&quot;", "\"").Replace("&apos;", "'");
                    string exe = Application.ExecutablePath;
                    return xml.IndexOf("\"" + exe + "\"", StringComparison.OrdinalIgnoreCase) >= 0
                        || xml.IndexOf(">" + exe + "<", StringComparison.OrdinalIgnoreCase) >= 0
                        || xml.IndexOf(">" + exe + " ", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        public static bool Install()
        {
            string tr = "\"\\\"" + Application.ExecutablePath + "\\\" --watchdog\"";
            bool ok = RunSchtasks("/create /tn \"" + TaskName + "\" /tr " + tr + " /sc minute /mo 10 /f");
            Log.Write("watchdog install -> " + (ok ? "OK" : "FAIL"));
            return ok;
        }

        public static bool Uninstall()
        {
            bool ok = RunSchtasks("/delete /tn \"" + TaskName + "\" /f");
            Log.Write("watchdog uninstall -> " + (ok ? "OK" : "FAIL"));
            return ok;
        }
    }

    // 开机自启：HKCU\...\CurrentVersion\Run
    internal static class AutoStart
    {
        private const string RunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const string AppKey = "Software\\XiaoLiScreenshot";
        private const string ValueName = "XiaoLiScreenshot";

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    if (key == null) return false;
                    string v = key.GetValue(ValueName) as string;
                    // 只认指向当前 exe 的自启项，旧路径残留不算已开启
                    return v != null && v.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        public static void Enable()
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
            }
        }

        public static void Disable()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key != null) key.DeleteValue(ValueName, false);
            }
        }

        public static void Toggle() { if (IsEnabled()) Disable(); else Enable(); }

        // 旧版（QuickShot）迁移：清理旧自启项，保留用户的自启状态
        public static void MigrateLegacy()
        {
            try
            {
                bool hadAutoStart = false;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key != null && key.GetValue("QuickShot") != null)
                    {
                        hadAutoStart = true;
                        key.DeleteValue("QuickShot", false);
                    }
                }
                bool firstRunDone = false;
                using (RegistryKey old = Registry.CurrentUser.OpenSubKey("Software\\QuickShot"))
                {
                    if (old != null && old.GetValue("FirstRunDone") != null) firstRunDone = true;
                }
                if (firstRunDone || hadAutoStart)
                {
                    using (RegistryKey nk = Registry.CurrentUser.CreateSubKey(AppKey))
                    {
                        if (nk.GetValue("FirstRunDone") == null) nk.SetValue("FirstRunDone", 1, RegistryValueKind.DWord);
                    }
                }
                if (hadAutoStart) Enable();
                Log.Write("legacy migration done (hadAutoStart=" + hadAutoStart + ", firstRunDone=" + firstRunDone + ")");
            }
            catch (Exception ex) { Log.Write("legacy migration failed: " + ex.Message); }
        }

        // 仅首次运行询问一次，之后完全由用户菜单控制
        public static void EnsureDefaultOnFirstRun()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppKey))
                {
                    if (key.GetValue("FirstRunDone") == null)
                    {
                        DialogResult r = MessageBox.Show(
                            "欢迎使用小黎截图。\n\n是否开启“开机自启”和“自动重启守护”？\n开启后每次开机它会静默驻留托盘，按 Alt+A 随时截图；被意外关闭后 10 分钟内自动恢复。\n之后随时可在托盘右键菜单里关掉。",
                            "小黎截图", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (r == DialogResult.Yes)
                        {
                            Enable();
                            State.WatchdogOff = false;
                            WatchdogTask.Install();
                        }
                        else
                        {
                            State.WatchdogOff = true;
                        }
                        key.SetValue("FirstRunDone", 1, RegistryValueKind.DWord);
                    }
                }
            }
            catch (Exception ex) { Log.Write("first run setup failed: " + ex.Message); }
        }
    }

    // 托盘图标：优先用 exe 内嵌图标，失败则现画一个
    internal static class AppIcon
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon Create()
        {
            try
            {
                Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch { }
            IntPtr hIcon;
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(36, 110, 240)))
                    {
                        g.FillRectangle(b, 1, 7, 30, 20);
                        g.FillRectangle(b, 9, 3, 14, 5);
                    }
                    using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, 10, 11, 12, 12);
                    using (Pen p = new Pen(Color.FromArgb(36, 110, 240), 3f)) g.DrawEllipse(p, 13, 14, 6, 6);
                }
                hIcon = bmp.GetHicon();
            }
            try
            {
                using (Icon tmp = Icon.FromHandle(hIcon)) return (Icon)tmp.Clone();
            }
            finally { DestroyIcon(hIcon); }
        }
    }

    // 热键被占用时的现代风格提示窗（非模态，可拖动，重试由宿主处理）
    internal class HotkeyConflictForm : Form
    {
        public static Action RetryAction;
        private static HotkeyConflictForm current;

        private readonly Rectangle btnRetry = new Rectangle(178, 158, 116, 36);
        private readonly Rectangle btnOk = new Rectangle(306, 158, 88, 36);
        private int hoverBtn = -1;
        private bool dragging;
        private Point dragPt;
        private readonly Font titleFont = new Font("SimHei", 11.5f, FontStyle.Bold);
        private readonly Font bodyFont = new Font("SimHei", 9f);
        private readonly Font btnFont = new Font("SimHei", 9.5f);

        public static void ShowOnce()
        {
            if (current != null) { current.Activate(); return; }
            current = new HotkeyConflictForm();
            current.Show();
        }

        public static void CloseIfOpen()
        {
            if (current != null)
            {
                try { current.Close(); } catch { }
                current = null;
            }
        }

        private HotkeyConflictForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Size = new Size(410, 210);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 24, wa.Bottom - Height - 24);
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 32, 38);
            FormClosed += delegate { if (current == this) current = null; if (Region != null) { Region.Dispose(); Region = null; } };
            using (GraphicsPath p = UiPaint.RoundedRect(new Rectangle(0, 0, Width, Height), 14))
            {
                Region = new Region(p);
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            Rectangle full = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = UiPaint.RoundedRect(full, 14))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(248, 30, 32, 38)))
            {
                g.FillPath(bg, p);
            }
            using (Pen bp = new Pen(Color.FromArgb(55, 255, 255, 255)))
            using (GraphicsPath bpPath = UiPaint.RoundedRect(full, 14))
            {
                g.DrawPath(bp, bpPath);
            }

            Rectangle badge = new Rectangle(24, 28, 44, 44);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(245, 166, 35)))
            {
                g.FillEllipse(b, badge);
            }
            SizeF es = g.MeasureString("!", titleFont);
            g.DrawString("!", titleFont, Brushes.White, badge.X + badge.Width / 2f - es.Width / 2f, badge.Y + badge.Height / 2f - es.Height / 2f);

            g.DrawString("热键 " + BuildInfo.HotkeyName + " 被其他程序占用", titleFont, Brushes.White, 82, 36);

            string body = "常见于微信、QQ 等聊天软件的截图快捷键（Windows 热键先到先得）。\n" +
                          "退出占用程序，或在它的设置里修改截图快捷键，然后点“重试注册”。\n" +
                          "关闭本窗口也没关系，我会每 15 秒自动重试一次。";
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(196, 205, 214)))
            {
                g.DrawString(body, bodyFont, bb, new RectangleF(26, 94, Width - 52, 60));
            }

            DrawPillButton(g, btnRetry, "重试注册", hoverBtn == 0 ? Color.FromArgb(26, 138, 232) : Color.FromArgb(0, 120, 212));
            DrawPillButton(g, btnOk, "知道了", hoverBtn == 1 ? Color.FromArgb(72, 77, 86) : Color.FromArgb(52, 56, 63));
        }

        private void DrawPillButton(Graphics g, Rectangle r, string text, Color color)
        {
            using (GraphicsPath p = UiPaint.RoundedRect(r, 18))
            using (SolidBrush b = new SolidBrush(color))
            {
                g.FillPath(b, p);
            }
            SizeF ts = g.MeasureString(text, btnFont);
            using (SolidBrush tb = new SolidBrush(Color.White))
            {
                g.DrawString(text, btnFont, tb, r.X + r.Width / 2f - ts.Width / 2f, r.Y + r.Height / 2f - ts.Height / 2f);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (btnRetry.Contains(e.Location)) { if (RetryAction != null) RetryAction(); return; }
            if (btnOk.Contains(e.Location)) { Close(); return; }
            dragging = true;
            dragPt = new Point(e.X, e.Y);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Location = new Point(Left + e.X - dragPt.X, Top + e.Y - dragPt.Y);
                return;
            }
            int h = btnRetry.Contains(e.Location) ? 0 : (btnOk.Contains(e.Location) ? 1 : -1);
            if (h != hoverBtn)
            {
                hoverBtn = h;
                Invalidate();
            }
            Cursor = (h >= 0) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            titleFont.Dispose();
            bodyFont.Dispose();
            btnFont.Dispose();
        }
    }

    // 全屏覆盖层：先截屏，再在其上选区/画笔；工具条由覆盖层自绘（现代深色圆角风格）
    internal class CaptureOverlayForm : Form
    {
        private enum Mode { Selecting, Dragging, Drawing }

        private Mode mode = Mode.Selecting;
        private readonly Bitmap screen;   // 整个虚拟屏幕画面
        private Bitmap crop;              // 选区内容（含画笔）
        private Rectangle sel;            // 选区（客户区坐标 = 屏幕物理像素）
        private Point downPt;
        private bool dragging;
        private bool stroking;
        private bool strokeMoved;
        private Point lastPt;
        private IntPtr prevWindow;
        private readonly List<Bitmap> undo = new List<Bitmap>();
        private readonly Action<string> notify;
        private Color penColor = Color.FromArgb(232, 48, 48);
        private bool penOn = true;
        private readonly Font labelFont = new Font("Segoe UI", 9f);

        // 智能识别：悬停高亮光标下的窗口/控件
        private Rectangle smartRect;
        private bool smartValid;
        private bool smartPending;
        private Rectangle smartPendingRect;
        private Point lastSmartPt;
        private int lastSmartTick = -100000;
        private int vsX, vsY;

        // 自绘工具条
        private class ToolItem
        {
            public int Kind;
            public Rectangle Rect;
            public Color Swatch;
        }

        private const int TPen = 0;
        private const int TColor = 1;
        private const int TUndo = 2;
        private const int TSave = 3;
        private const int TCancel = 4;
        private const int TDone = 5;
        private readonly List<ToolItem> tools = new List<ToolItem>();
        private Rectangle tbRect;
        private bool tbVisible;
        private int tbHover = -1;
        private bool tbPressed;
        private int dividerX;
        private readonly bool hasIconFont;
        private readonly Font iconFont;
        private readonly Font toolLabelFont;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public CaptureOverlayForm(Action<string> notifyCallback)
        {
            notify = notifyCallback;

            Rectangle vs = SystemInformation.VirtualScreen;
            vsX = vs.X;
            vsY = vs.Y;
            screen = new Bitmap(vs.Width, vs.Height);
            using (Graphics g = Graphics.FromImage(screen))
            {
                g.CopyFromScreen(vs.X, vs.Y, 0, 0, new Size(vs.Width, vs.Height));
            }
            prevWindow = GetForegroundWindow();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = vs.Location;
            Size = vs.Size;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            BackColor = Color.Black;
            DoubleBuffered = true;

            bool mdl2;
            try { using (FontFamily ff = new FontFamily("Segoe MDL2 Assets")) { mdl2 = true; } }
            catch (Exception) { mdl2 = false; }
            hasIconFont = mdl2;
            iconFont = hasIconFont ? new Font("Segoe MDL2 Assets", 11f) : new Font("Segoe UI", 10f, FontStyle.Bold);
            toolLabelFont = new Font("SimHei", 9f);
            Log.Write("overlay created (" + vs.Width + "x" + vs.Height + ", iconFont=" + hasIconFont + ")");
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不进 Alt+Tab
                return cp;
            }
        }

        // ---------- 工具条布局与自绘 ----------

        private void ShowToolbar()
        {
            tools.Clear();
            int h = 40;
            int x = 10;
            ToolItem pen = new ToolItem(); pen.Kind = TPen; pen.Rect = new Rectangle(x, 0, 62, h);
            tools.Add(pen); x += 62 + 6;

            Color[] colors = new Color[] {
                Color.FromArgb(232, 48, 48),    // 红
                Color.FromArgb(245, 150, 20),   // 橙
                Color.FromArgb(0, 122, 230),    // 蓝
                Color.FromArgb(0, 166, 80),     // 绿
                Color.FromArgb(240, 240, 242)   // 白（深色底上比黑更明显）
            };
            foreach (Color c in colors)
            {
                ToolItem it = new ToolItem(); it.Kind = TColor; it.Rect = new Rectangle(x, 0, 16, h); it.Swatch = c;
                tools.Add(it);
                x += 24;
            }
            x += 8;

            ToolItem undo = new ToolItem(); undo.Kind = TUndo; undo.Rect = new Rectangle(x, 0, 62, h);
            tools.Add(undo); x += 62 + 6;

            ToolItem save = new ToolItem(); save.Kind = TSave; save.Rect = new Rectangle(x, 0, 62, h);
            tools.Add(save); x += 62 + 8;

            dividerX = x; x += 1 + 8;

            ToolItem cancel = new ToolItem(); cancel.Kind = TCancel; cancel.Rect = new Rectangle(x, 0, 30, h);
            tools.Add(cancel); x += 30 + 6;

            ToolItem done = new ToolItem(); done.Kind = TDone; done.Rect = new Rectangle(x, 0, 76, h);
            tools.Add(done); x += 76 + 10;

            int w = x;
            int tx = sel.Right - w;
            if (tx + w > ClientSize.Width - 8) tx = ClientSize.Width - w - 8;
            if (tx < 8) tx = 8;
            int ty = sel.Bottom + 10;
            if (ty + h > ClientSize.Height - 8) ty = sel.Top - h - 10;
            if (ty < 8) ty = 8;

            tbRect = new Rectangle(tx, ty, w, h);
            // 按钮坐标原本是工具条内的相对坐标，这里整体平移到屏幕(客户区)坐标
            for (int i = 0; i < tools.Count; i++)
            {
                Rectangle r = tools[i].Rect;
                r.Offset(tbRect.X, tbRect.Y);
                tools[i].Rect = r;
            }
            dividerX += tbRect.X;
            tbVisible = true;
            tbHover = -1;
            Invalidate();
        }

        private int HitToolbar(Point p)
        {
            for (int i = 0; i < tools.Count; i++)
            {
                if (tools[i].Rect.Contains(p)) return i;
            }
            return -1;
        }

        private void ExecuteTool(int index)
        {
            ToolItem it = tools[index];
            switch (it.Kind)
            {
                case TPen: penOn = !penOn; Invalidate(tbRect); break;
                case TColor: penColor = it.Swatch; penOn = true; Invalidate(tbRect); break;
                case TUndo: UndoStroke(); break;
                case TSave: SaveCrop(); break;
                case TCancel: Close(); break;
                case TDone: Done(); break;
            }
        }

        private string GlyphOf(int kind)
        {
            switch (kind)
            {
                case TPen: return "\uE70F";
                case TUndo: return "\uE7A7";
                case TSave: return "\uE74E";
                case TCancel: return "\uE711";
                case TDone: return "\uE73E";
            }
            return "";
        }

        private string LabelOf(int kind)
        {
            switch (kind)
            {
                case TPen: return "画笔";
                case TUndo: return "撤销";
                case TSave: return "保存";
                case TDone: return "完成";
            }
            return null;
        }

        private void PaintToolbar(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            Rectangle rr = new Rectangle(tbRect.X, tbRect.Y, tbRect.Width - 1, tbRect.Height - 1);
            using (GraphicsPath p = UiPaint.RoundedRect(rr, 9))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(232, 22, 24, 30)))
            {
                g.FillPath(bg, p);
            }
            using (Pen border = new Pen(Color.FromArgb(70, 255, 255, 255)))
            using (GraphicsPath borderPath = UiPaint.RoundedRect(rr, 9))
            {
                g.DrawPath(border, borderPath);
            }
            using (Pen dp = new Pen(Color.FromArgb(40, 255, 255, 255)))
            {
                g.DrawLine(dp, dividerX, tbRect.Y + 10, dividerX, tbRect.Bottom - 10);
            }

            for (int i = 0; i < tools.Count; i++)
            {
                ToolItem it = tools[i];
                bool hover = (tbHover == i);

                if (it.Kind == TColor)
                {
                    Rectangle c = new Rectangle(it.Rect.X + it.Rect.Width / 2 - 8, tbRect.Y + tbRect.Height / 2 - 8, 16, 16);
                    using (SolidBrush b = new SolidBrush(it.Swatch))
                    {
                        g.FillEllipse(b, c);
                    }
                    bool chosen = penOn && (it.Swatch.ToArgb() == penColor.ToArgb());
                    using (Pen ring = new Pen(chosen ? Color.White : Color.FromArgb(90, 255, 255, 255), chosen ? 2f : 1f))
                    {
                        g.DrawEllipse(ring, Rectangle.Inflate(c, 2, 2));
                    }
                    continue;
                }

                if (it.Kind == TDone)
                {
                    Rectangle pill = new Rectangle(it.Rect.X + 2, tbRect.Y + 5, it.Rect.Width - 4, tbRect.Height - 10);
                    using (GraphicsPath bp = UiPaint.RoundedRect(pill, 9))
                    using (SolidBrush bb = new SolidBrush(hover ? Color.FromArgb(46, 196, 113) : Color.FromArgb(34, 164, 90)))
                    {
                        g.FillPath(bb, bp);
                    }
                    DrawInline(g, it, pill, Color.White);
                    continue;
                }

                if (it.Kind == TPen && penOn)
                {
                    // 画笔开启时保持淡蓝底，悬停加深
                    int alpha = hover ? 80 : 42;
                    using (GraphicsPath hp = UiPaint.RoundedRect(new Rectangle(it.Rect.X + 1, tbRect.Y + 5, it.Rect.Width - 2, tbRect.Height - 10), 8))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(alpha, 74, 158, 255)))
                    {
                        g.FillPath(hb, hp);
                    }
                }
                else if (hover)
                {
                    Color hbg = (it.Kind == TCancel) ? Color.FromArgb(60, 232, 78, 78) : Color.FromArgb(38, 255, 255, 255);
                    using (GraphicsPath hp = UiPaint.RoundedRect(new Rectangle(it.Rect.X + 1, tbRect.Y + 5, it.Rect.Width - 2, tbRect.Height - 10), 8))
                    using (SolidBrush hb = new SolidBrush(hbg))
                    {
                        g.FillPath(hb, hp);
                    }
                }

                Color fg = Color.FromArgb(235, 238, 242);
                if (it.Kind == TPen && penOn) fg = Color.FromArgb(120, 180, 255);
                DrawInline(g, it, it.Rect, fg);
            }
        }

        // 单排样式：图标与文字并排、垂直居中
        private void DrawInline(Graphics g, ToolItem it, Rectangle box, Color color)
        {
            float cy = box.Y + box.Height / 2f;
            using (SolidBrush b = new SolidBrush(color))
            {
                if (!hasIconFont)
                {
                    string text = LabelOf(it.Kind) != null ? LabelOf(it.Kind) : "✕";
                    SizeF ts = g.MeasureString(text, toolLabelFont);
                    g.DrawString(text, toolLabelFont, b, box.X + box.Width / 2f - ts.Width / 2f, cy - ts.Height / 2f);
                    return;
                }
                string glyph = GlyphOf(it.Kind);
                SizeF gs = g.MeasureString(glyph, iconFont);
                if (it.Kind == TCancel)
                {
                    g.DrawString(glyph, iconFont, b, box.X + box.Width / 2f - gs.Width / 2f, cy - gs.Height / 2f);
                    return;
                }
                g.DrawString(glyph, iconFont, b, box.X + 9, cy - gs.Height / 2f);
                string label = LabelOf(it.Kind);
                if (label != null)
                {
                    SizeF ls = g.MeasureString(label, toolLabelFont);
                    g.DrawString(label, toolLabelFont, b, box.X + 9 + 16, cy - ls.Height / 2f);
                }
            }
        }

        // ---------- 智能识别：悬停高亮窗口/控件（微信截图式） ----------

        private struct WinRect { public int Left, Top, Right, Bottom; }
        private struct WinPoint { public int X, Y; }
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        private static long GetWindowLongValue(IntPtr hWnd, int nIndex)
        {
            if (IntPtr.Size == 8) return GetWindowLongPtr64(hWnd, nIndex).ToInt64();
            return GetWindowLong32(hWnd, nIndex);
        }
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WinRect r);
        [DllImport("user32.dll")]
        private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, WinPoint pt, uint flags);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref WinPoint pt);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int maxCount);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attr, out WinRect r, int size);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int attr, out int val, int size);

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;

        // 光标下的目标：按 Z 序找最上层可见窗口（DWM 精确边界），再逐层深入子窗口（控件级）
        private Rectangle DetectSmartRect(Point ptScreen)
        {
            IntPtr root = IntPtr.Zero;
            Rectangle rootRect = Rectangle.Empty;
            uint myPid = GetCurrentProcessId();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid == myPid) return true;                          // 跳过自己的覆盖层
                if ((GetWindowLongValue(h, -20) & 0x80) != 0) return true;  // WS_EX_TOOLWINDOW
                int cloaked;
                if (DwmGetWindowAttributeInt(h, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) return true;
                WinRect wr;
                if (DwmGetWindowAttributeRect(h, DWMWA_EXTENDED_FRAME_BOUNDS, out wr, Marshal.SizeOf(typeof(WinRect))) != 0)
                    GetWindowRect(h, out wr);
                Rectangle rc = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                if (rc.Width < 24 || rc.Height < 24) return true;
                if (!rc.Contains(ptScreen)) return true;
                StringBuilder sb = new StringBuilder(64);
                GetClassName(h, sb, 64);
                string cls = sb.ToString();
                if (cls == "Progman" || cls == "WorkerW") return true;   // 桌面交给“整块屏幕”回退
                root = h;
                rootRect = rc;
                return false;                                            // Z 序第一个命中即最上层
            }, IntPtr.Zero);

            if (root == IntPtr.Zero) return Rectangle.Empty;

            IntPtr cur = root;
            for (int depth = 0; depth < 12; depth++)
            {
                WinPoint local;
                local.X = ptScreen.X;
                local.Y = ptScreen.Y;
                ScreenToClient(cur, ref local);
                IntPtr child = ChildWindowFromPointEx(cur, local, 7);    // 1不可见|2禁用|4透明 都跳过
                if (child == IntPtr.Zero || child == cur) break;
                if (!IsWindowVisible(child)) break;
                cur = child;
            }

            Rectangle result;
            if (cur == root)
            {
                result = rootRect;
            }
            else
            {
                WinRect wr;
                GetWindowRect(cur, out wr);
                result = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
                result.Intersect(rootRect);
            }
            if (result.Width < 4 || result.Height < 4) result = rootRect;
            return result;
        }

        private Rectangle MonitorRectAt(Point ptScreen)
        {
            foreach (Screen s in Screen.AllScreens)
            {
                if (s.Bounds.Contains(ptScreen)) return s.Bounds;
            }
            return Rectangle.Empty;
        }

        private void UpdateSmartHover(Point p, bool force)
        {
            if (!force && p == lastSmartPt && smartValid) return;
            int now = Environment.TickCount;
            if (!force && now - lastSmartTick < 30) return;
            lastSmartPt = p;
            lastSmartTick = now;

            Point spt = new Point(p.X + vsX, p.Y + vsY);
            Rectangle r = DetectSmartRect(spt);
            if (r.IsEmpty) r = MonitorRectAt(spt);   // 悬停在桌面上：高亮整块屏幕
            if (!r.IsEmpty)
            {
                r.Offset(-vsX, -vsY);
                r.Intersect(ClientRectangle);        // 窗口超出屏幕的部分不参与高亮，避免黑边
            }
            bool valid = !r.IsEmpty;
            Rectangle old = smartValid ? smartRect : Rectangle.Empty;
            smartRect = r;
            smartValid = valid;
            Rectangle dirty = valid ? Rectangle.Union(old, r) : old;
            if (!dirty.IsEmpty) Invalidate(Rectangle.Inflate(dirty, 45, 45)); // 盖住尺寸标签的移动范围
        }

        private void EnterDrawMode(Rectangle rect)
        {
            rect.Intersect(new Rectangle(0, 0, screen.Width, screen.Height));
            if (rect.Width <= 0 || rect.Height <= 0) return;
            sel = rect;
            mode = Mode.Drawing;
            if (crop != null) crop.Dispose();
            crop = screen.Clone(sel, screen.PixelFormat);
            smartValid = false;
            smartPending = false;
            ShowToolbar();
            Invalidate();
        }

        // ---------- 鼠标交互 ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                if (dragging)
                {
                    dragging = false;
                    sel = Rectangle.Empty;
                    mode = Mode.Selecting;
                    Invalidate();
                }
                else if (mode == Mode.Drawing && undo.Count > 0) UndoStroke();
                else if (mode == Mode.Drawing) BackToSelect();
                else Close();
                return;
            }
            if (e.Button != MouseButtons.Left || dragging) return;

            if (tbVisible && tbRect.Contains(e.Location))
            {
                tbPressed = true;
                int idx = HitToolbar(e.Location);
                if (idx >= 0) ExecuteTool(idx);
                return;
            }
            tbPressed = false;

            if (mode == Mode.Drawing && sel.Contains(e.Location))
            {
                if (penOn)
                {
                    PushUndo();
                    stroking = true;
                    strokeMoved = false;
                    lastPt = e.Location;
                }
                return;
            }

            // 点击=选住高亮区域；拖动=手动框选（移动超过阈值时切换）
            if (mode == Mode.Drawing) BackToSelect();
            downPt = e.Location;
            UpdateSmartHover(e.Location, true);
            smartPending = smartValid;
            smartPendingRect = smartRect;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Rectangle newSel = RectFrom(downPt, e.Location);
                Rectangle dirty = Rectangle.Union(sel, newSel);
                sel = newSel;
                Invalidate(Rectangle.Inflate(dirty, 40, 40)); // 盖住边框和尺寸标签
                return;
            }
            if (stroking)
            {
                if (strokeMoved)
                {
                    DrawStroke(e.Location);
                }
                else if (Math.Abs(e.X - lastPt.X) + Math.Abs(e.Y - lastPt.Y) >= 3)
                {
                    strokeMoved = true;
                    DrawStroke(e.Location);
                }
                return;
            }
            if (mode == Mode.Selecting)
            {
                if (e.Button == MouseButtons.Left)
                {
                    // 按下后拖动超过阈值 → 转为手动框选
                    if (Math.Abs(e.X - downPt.X) + Math.Abs(e.Y - downPt.Y) > 6)
                    {
                        smartPending = false;
                        smartValid = false;
                        mode = Mode.Dragging;
                        dragging = true;
                        sel = RectFrom(downPt, e.Location);
                        Invalidate();
                    }
                    return;
                }
                UpdateSmartHover(e.Location, false);
                return;
            }
            if (tbVisible)
            {
                int hov = tbRect.Contains(e.Location) ? HitToolbar(e.Location) : -1;
                if (hov != tbHover)
                {
                    tbHover = hov;
                    Invalidate(tbRect);
                }
                Cursor = (hov >= 0) ? Cursors.Hand : Cursors.Cross;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;

            if (tbPressed)
            {
                tbPressed = false;
                return;
            }
            if (stroking)
            {
                stroking = false;
                if (!strokeMoved) DrawDot(e.Location);
                return;
            }
            if (mode == Mode.Selecting)
            {
                // 未拖动：把当前高亮区域直接选为截图
                if (smartPending && smartPendingRect.Width >= 5 && smartPendingRect.Height >= 5)
                {
                    EnterDrawMode(smartPendingRect);
                }
                smartPending = false;
                return;
            }
            if (!dragging) return;

            dragging = false;
            if (sel.Width >= 5 && sel.Height >= 5)
            {
                EnterDrawMode(sel);
            }
            else
            {
                sel = Rectangle.Empty;
                mode = Mode.Selecting;
                Invalidate();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (tbVisible && tbRect.Contains(e.Location)) return;
            if (e.Button == MouseButtons.Left && mode == Mode.Drawing && sel.Contains(e.Location))
            {
                stroking = false;
                if (penOn) { UndoStroke(); UndoStroke(); } // 撤掉双击落下的两个点
                Done();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (tbHover != -1)
            {
                tbHover = -1;
                Invalidate(tbRect);
            }
        }

        private static Rectangle RectFrom(Point a, Point b)
        {
            return new Rectangle(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        // ---------- 画笔 ----------

        private void DrawStroke(Point p)
        {
            if (crop == null) return;
            using (Graphics g = Graphics.FromImage(crop))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (Pen pen = new Pen(penColor, 3f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    g.DrawLine(pen, new Point(lastPt.X - sel.X, lastPt.Y - sel.Y), new Point(p.X - sel.X, p.Y - sel.Y));
                }
            }
            lastPt = p;
            Invalidate(Rectangle.Inflate(sel, 2, 2));
        }

        private void DrawDot(Point p)
        {
            if (crop == null) return;
            using (Graphics g = Graphics.FromImage(crop))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush b = new SolidBrush(penColor))
                {
                    g.FillEllipse(b, p.X - sel.X - 1.5f, p.Y - sel.Y - 1.5f, 3f, 3f);
                }
            }
            Invalidate(Rectangle.Inflate(sel, 2, 2));
        }

        private void PushUndo()
        {
            if (crop == null) return;
            undo.Add((Bitmap)crop.Clone());
            while (undo.Count > 5)
            {
                undo[0].Dispose();
                undo.RemoveAt(0);
            }
        }

        private void UndoStroke()
        {
            if (mode != Mode.Drawing || undo.Count == 0) return;
            Bitmap prev = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            if (crop != null) crop.Dispose();
            crop = prev;
            Invalidate(Rectangle.Inflate(sel, 2, 2));
        }

        private void ClearUndo()
        {
            foreach (Bitmap b in undo) b.Dispose();
            undo.Clear();
        }

        private void BackToSelect()
        {
            tbVisible = false;
            ClearUndo();
            if (crop != null) { crop.Dispose(); crop = null; }
            sel = Rectangle.Empty;
            smartValid = false;
            smartPending = false;
            smartRect = Rectangle.Empty;
            mode = Mode.Selecting;
            Invalidate();
        }

        // ---------- 完成 / 保存 ----------

        private void Done()
        {
            if (crop == null) return;
            try
            {
                using (Bitmap outImg = (Bitmap)crop.Clone())
                {
                    DataObject data = new DataObject();
                    data.SetImage(outImg);                 // CF_BITMAP / DIB：绝大多数软件可用
                    using (MemoryStream png = new MemoryStream())
                    {
                        outImg.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                        png.Position = 0;
                        data.SetData("PNG", false, png);   // 额外提供 PNG 格式
                        // 必须在 png 流释放前完成剪贴板拷贝（copy=true 会立即渲染各格式）
                        Clipboard.SetDataObject(data, true, 5, 120);
                    }
                }
                Log.Write("copied to clipboard");
                Finish("截图已复制：到任意软件按 Ctrl+V 粘贴");
            }
            catch (Exception ex)
            {
                MessageBox.Show("复制到剪贴板失败：" + ex.Message, "小黎截图");
            }
        }

        private void SaveCrop()
        {
            if (crop == null) return;
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = "保存截图";
                dlg.Filter = "PNG 图片|*.png|JPEG 图片|*.jpg";
                dlg.AddExtension = true;
                dlg.DefaultExt = "png";
                dlg.FileName = "小黎截图_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
                string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                dlg.InitialDirectory = Directory.Exists(pics) ? pics : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    // 按所选格式定最终扩展名；改名后的文件若已存在，必须再确认一次，
                    // 不能借对话框对原文件名的覆盖确认悄悄盖掉另一个文件
                    bool jpeg = (dlg.FilterIndex == 2);
                    string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                    string finalPath = dlg.FileName;
                    if (jpeg && ext != ".jpg" && ext != ".jpeg")
                        finalPath = Path.ChangeExtension(dlg.FileName, ".jpg");
                    else if (!jpeg && ext != ".png")
                        finalPath = Path.ChangeExtension(dlg.FileName, ".png");
                    if (!string.Equals(finalPath, dlg.FileName, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(finalPath))
                    {
                        DialogResult r = MessageBox.Show(
                            "文件已存在：\n" + Path.GetFileName(finalPath) + "\n\n要覆盖它吗？",
                            "小黎截图", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                        if (r != DialogResult.Yes) return;
                    }
                    if (jpeg)
                        crop.Save(finalPath, System.Drawing.Imaging.ImageFormat.Jpeg);
                    else
                        crop.Save(finalPath, System.Drawing.Imaging.ImageFormat.Png);
                    Finish("已保存：" + Path.GetFileName(finalPath));
                }
                catch (Exception ex)
                {
                    MessageBox.Show("保存失败：" + ex.Message, "小黎截图");
                }
            }
        }

        private void Finish(string message)
        {
            try { if (prevWindow != IntPtr.Zero) SetForegroundWindow(prevWindow); } catch { }
            Close();
            if (notify != null) notify(message);
        }

        // ---------- 键盘 ----------

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            if (keyData == Keys.Enter)
            {
                if (mode == Mode.Drawing) Done();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Z)) { UndoStroke(); return true; }
            if (keyData == (Keys.Control | Keys.S)) { if (mode == Mode.Drawing) SaveCrop(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---------- 绘制 ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.DrawImage(screen, 0, 0);
            using (SolidBrush dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
            {
                g.FillRectangle(dim, ClientRectangle);
            }

            if (mode == Mode.Drawing && crop != null)
            {
                g.DrawImage(crop, sel.Location);
            }
            else if (!sel.IsEmpty)
            {
                g.DrawImage(screen, sel, sel, GraphicsUnit.Pixel); // 选区内保持原亮度
            }
            else if (mode == Mode.Selecting && smartValid && !smartRect.IsEmpty)
            {
                // 智能识别高亮：该区域保持原亮度
                g.DrawImage(screen, smartRect, smartRect, GraphicsUnit.Pixel);
            }

            if (mode == Mode.Selecting && smartValid && !smartRect.IsEmpty)
            {
                using (Pen sp = new Pen(Color.FromArgb(0, 122, 230), 2f))
                {
                    g.DrawRectangle(sp, smartRect.X + 1, smartRect.Y + 1, smartRect.Width - 3, smartRect.Height - 3);
                }
                DrawSizeLabel(g, smartRect);
            }
            else if (!sel.IsEmpty)
            {
                using (Pen outline = new Pen(Color.FromArgb(130, 0, 0, 0)))
                {
                    g.DrawRectangle(outline, sel.X - 1, sel.Y - 1, sel.Width + 1, sel.Height + 1);
                }
                using (Pen border = new Pen(Color.White))
                {
                    g.DrawRectangle(border, sel.X, sel.Y, sel.Width - 1, sel.Height - 1);
                }
                if (mode != Mode.Drawing) DrawSizeLabel(g, sel);
            }

            if (tbVisible && mode == Mode.Drawing)
            {
                PaintToolbar(g);
            }
        }

        private void DrawSizeLabel(Graphics g, Rectangle rect)
        {
            string label = rect.Width + " × " + rect.Height;
            SizeF ts = g.MeasureString(label, labelFont);
            float lx = rect.X;
            float ly = rect.Top - ts.Height - 10;
            if (ly < 4) ly = rect.Bottom + 10;
            if (lx + ts.Width + 16 > ClientSize.Width) lx = ClientSize.Width - ts.Width - 16;
            using (GraphicsPath lp = UiPaint.RoundedRect(new Rectangle((int)lx, (int)ly, (int)ts.Width + 12, (int)ts.Height + 4), 6))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(215, 18, 20, 24)))
            {
                g.FillPath(bg, lp);
            }
            g.DrawString(label, labelFont, Brushes.White, lx + 6, ly + 2);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            ClearUndo();
            if (crop != null) { crop.Dispose(); crop = null; }
            screen.Dispose();
            labelFont.Dispose();
            iconFont.Dispose();
            toolLabelFont.Dispose();
        }
    }
}
