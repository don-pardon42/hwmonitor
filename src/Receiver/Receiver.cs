// HWReceiver: приёмник отчётов HW Monitor по сети (ZeroTier). Живёт в трее на компьютере того, кто следит.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("HW Receiver")]
[assembly: AssemblyProduct("HW Monitor")]
[assembly: AssemblyDescription("Приёмник отчётов HW Monitor по ZeroTier")]

static class Program
{
    public const string Root = @"C:\HWReceiver";
    public const string TaskName = "HWReceiver";
    public const string MutexName = @"Global\HWReceiverTrayApp";
    public static string ExePath { get { return Path.Combine(Root, "HWReceiver.exe"); } }

    [STAThread]
    static void Main(string[] args)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Updater.AssetName = "HWReceiver.exe";
        Updater.TargetPath = ExePath;
        bool updated = Array.IndexOf(args, "--updated") >= 0;

        if (!IsAdmin())
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath)
                { Verb = "runas", UseShellExecute = true, Arguments = string.Join(" ", args) });
            }
            catch { MessageBox.Show("HW Receiver нужны права администратора: чтобы слушать порт и открыть его в брандмауэре.", "HW Receiver"); }
            return;
        }

        string self = Path.GetFullPath(Application.ExecutablePath);
        if (!string.Equals(self, ExePath, StringComparison.OrdinalIgnoreCase))
        {
            try { Directory.CreateDirectory(Root); File.Copy(self, ExePath, true); }
            catch (IOException)
            {
                MessageBox.Show("HW Receiver уже запущен: иконка в трее.\nЧтобы поставить эту версию вручную, сначала нажми на иконке «Выход».", "HW Receiver");
                return;
            }
            catch (Exception ex) { MessageBox.Show("Не удалось скопировать программу в " + Root + ":\n" + ex.Message, "HW Receiver"); return; }
            Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true, WorkingDirectory = Root });
            return;
        }

        var mutex = new Mutex(false, MutexName);
        bool got;
        try { got = mutex.WaitOne(updated ? 30000 : 0); }
        catch (AbandonedMutexException) { got = true; }
        if (!got) { MessageBox.Show("HW Receiver уже запущен: иконка в трее.", "HW Receiver"); return; }
        try { Application.Run(new ReceiverApp(updated)); }
        finally { try { mutex.ReleaseMutex(); } catch { } }
    }

    static bool IsAdmin()
    {
        using (var id = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

class Machine
{
    public string Name;
    public DateTime LastSeen = DateTime.MinValue;
    public string Version = "";
    public Dictionary<string, string> Status = new Dictionary<string, string>();
    public DateTime LastCrit = DateTime.MinValue;
    public bool LostAlerted;
    public bool EngineAlerted;
    public bool EngineStale { get { int a; return int.TryParse(S("age"), out a) && a > 90; } }
    public string S(string k) { string v; return Status.TryGetValue(k, out v) && v.Length > 0 ? v : "-"; }
}

class ReceiverApp : ApplicationContext
{
    const int LostAfterSec = 180;
    const long MaxUpload = 200L * 1024 * 1024;

    readonly string root = Program.Root;
    readonly string inbox, iniPath, appLog;
    int port = 8765;
    string key = "";

    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer timer;
    readonly ToolStripMenuItem autostartItem;
    readonly Icon icGreen, icYellow, icRed, icGray;
    readonly SynchronizationContext ui;

    HttpListener listener;
    string listenError;
    readonly Dictionary<string, Machine> machines = new Dictionary<string, Machine>(StringComparer.OrdinalIgnoreCase);
    string lastUploadDir;
    DateTime nextUpdateCheck;
    int updBusy;
    bool exiting;

    public ReceiverApp(bool justUpdated)
    {
        inbox = Path.Combine(root, "inbox");
        iniPath = Path.Combine(root, "receiver.ini");
        appLog = Path.Combine(root, "receiver.log");
        Directory.CreateDirectory(inbox);
        Updater.CleanupOld();
        LoadConfig();

        icGreen = MakeIcon(Color.FromArgb(40, 120, 210));
        icYellow = MakeIcon(Color.FromArgb(230, 170, 20));
        icRed = MakeIcon(Color.FromArgb(215, 45, 45));
        icGray = MakeIcon(Color.FromArgb(130, 130, 130));

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("HW Receiver v" + Updater.VersionText) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        var st = new ToolStripMenuItem("Состояние компьютеров", null, (s, e) => ShowMachines());
        st.Font = new Font(st.Font, FontStyle.Bold);
        menu.Items.Add(st);
        menu.Items.Add("Входящие логи", null, (s, e) => OpenFolder(lastUploadDir ?? inbox));
        menu.Items.Add("Адрес и ключ для монитора...", null, (s, e) => ShowAddress());
        menu.Items.Add(new ToolStripSeparator());
        autostartItem = new ToolStripMenuItem("Запускать при входе в Windows", null, (s, e) => ToggleAutostart());
        menu.Items.Add(autostartItem);
        menu.Items.Add("Проверить обновления", null, (s, e) => CheckUpdates(true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (s, e) => ExitApp(true));
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        tray = new NotifyIcon { Icon = icGray, Text = "HW Receiver: запуск...", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (s, e) => ShowMachines();
        tray.BalloonTipClicked += (s, e) => { if (lastUploadDir != null) OpenFolder(lastUploadDir); };

        bool autostart = !File.Exists(Path.Combine(root, "autostart.off"));
        autostartItem.Checked = autostart;
        if (autostart) ThreadPool.QueueUserWorkItem(_ => RegisterTask());

        LoadKnownMachines();
        OpenFirewall();
        StartListener();

        if (listener != null)
        {
            if (justUpdated) Balloon("HW Receiver обновлён", "Версия " + Updater.VersionText + " работает.", ToolTipIcon.Info, 5000);
            else Balloon("HW Receiver слушает порт " + port, "Адрес и ключ для монитора — в меню иконки.", ToolTipIcon.Info, 5000);
        }

        nextUpdateCheck = DateTime.Now.AddMinutes(1);
        timer = new System.Windows.Forms.Timer { Interval = 5000 };
        timer.Tick += (s, e) => Tick();
        timer.Start();
        Tick();
    }

    // ---------- Настройки ----------
    void LoadConfig()
    {
        try
        {
            if (File.Exists(iniPath))
                foreach (string line in File.ReadAllLines(iniPath, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim().ToLowerInvariant(), v = line.Substring(i + 1).Trim();
                    int p;
                    if (k == "port" && int.TryParse(v, out p) && p > 0 && p < 65536) port = p;
                    else if (k == "key") key = v;
                }
        }
        catch { }
        if (key.Length < 16)
        {
            // Случайный ключ: без него приёмник не примет ни одного отчёта.
            var b = new byte[18];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            key = Convert.ToBase64String(b).Replace('+', 'x').Replace('/', 'y').TrimEnd('=');
        }
        try { File.WriteAllLines(iniPath, new[] { "port=" + port, "key=" + key }, new UTF8Encoding(false)); } catch { }
    }

    void LoadKnownMachines()
    {
        try
        {
            foreach (string dir in Directory.GetDirectories(inbox))
            {
                string stFile = Path.Combine(dir, "status.txt");
                if (!File.Exists(stFile)) continue;
                var m = new Machine { Name = Path.GetFileName(dir), LastSeen = File.GetLastWriteTime(stFile), LostAlerted = true };
                m.Status = ParseKv(File.ReadAllText(stFile, Encoding.UTF8));
                m.Version = m.S("version");
                machines[m.Name] = m;
            }
        }
        catch { }
    }

    // ---------- Сеть ----------
    void OpenFirewall()
    {
        RunHidden("netsh.exe", "advfirewall firewall delete rule name=\"HWReceiver\"");
        RunHidden("netsh.exe", "advfirewall firewall add rule name=\"HWReceiver\" dir=in action=allow protocol=TCP localport=" + port +
                               " profile=any description=\"HW Monitor reports\"");
    }

    void StartListener()
    {
        try
        {
            listener = new HttpListener();
            listener.Prefixes.Add("http://+:" + port + "/hw/");
            listener.Start();
            listener.BeginGetContext(OnContext, null);
            listenError = null;
        }
        catch (Exception ex)
        {
            listener = null;
            listenError = ex.Message;
            Log("Не удалось открыть порт " + port + ": " + ex.Message);
            Balloon("HW Receiver: порт " + port + " не открыт", ex.Message, ToolTipIcon.Error, 10000);
        }
    }

    void OnContext(IAsyncResult ar)
    {
        HttpListenerContext ctx = null;
        try { ctx = listener.EndGetContext(ar); }
        catch { }
        try { if (!exiting && listener != null && listener.IsListening) listener.BeginGetContext(OnContext, null); }
        catch { }
        if (ctx == null) return;
        try { Handle(ctx); }
        catch (Exception ex)
        {
            Log("Ошибка запроса: " + ex.Message);
            try { Reply(ctx, 500, "error"); } catch { }
        }
    }

    void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        if (req.HttpMethod != "POST") { Reply(ctx, 405, "POST only"); return; }
        string got = req.Headers["X-HW-Key"] ?? "";
        if (!SameKey(got, key)) { Log("Неверный ключ от " + req.RemoteEndPoint); Reply(ctx, 403, "bad key"); return; }

        string machineName = Safe(req.Headers["X-HW-Machine"] ?? "unknown");
        string ver = Safe(req.Headers["X-HW-Version"] ?? "");
        string action = req.Url.AbsolutePath.Substring("/hw/".Length).Trim('/').ToLowerInvariant();
        string dir = Path.Combine(inbox, machineName);
        Directory.CreateDirectory(dir);

        if (action == "ping") { Reply(ctx, 200, "HWReceiver v" + Updater.VersionText); return; }

        if (action == "upload")
        {
            if (req.ContentLength64 > MaxUpload) { Reply(ctx, 413, "too large"); return; }
            string name = Safe(req.Headers["X-HW-Name"] ?? "logs.zip");
            string caption = "";
            try { caption = Encoding.UTF8.GetString(Convert.FromBase64String(req.Headers["X-HW-Caption"] ?? "")); } catch { }
            string path = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + name);
            long total = 0;
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                var buf = new byte[65536];
                int n;
                while ((n = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > MaxUpload) break;
                    fs.Write(buf, 0, n);
                }
            }
            if (total > MaxUpload) { try { File.Delete(path); } catch { } Reply(ctx, 413, "too large"); return; }
            Reply(ctx, 200, "ok");
            AppendEvents(dir, "[ФАЙЛ] " + Path.GetFileName(path) + " " + caption.Replace("\n", " | "));
            bool crash = caption.IndexOf("внезапное", StringComparison.OrdinalIgnoreCase) >= 0;
            OnUi(() =>
            {
                Touch(machineName, ver);
                lastUploadDir = dir;
                if (crash) machines[machineName].LastCrit = DateTime.Now;
                Balloon((crash ? "💥 Сбой на " : "📋 Логи с ") + machineName, Trim(FirstLines(caption, 4), 240) + "\nНажми, чтобы открыть папку.",
                        crash ? ToolTipIcon.Error : ToolTipIcon.Info, 15000);
            });
            return;
        }

        string body;
        using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = ReadLimited(sr, 64 * 1024);

        if (action == "heartbeat")
        {
            Reply(ctx, 200, "ok");
            File.WriteAllText(Path.Combine(dir, "status.txt"), body + "\r\nversion=" + ver + "\r\n", new UTF8Encoding(false));
            var kv = ParseKv(body);
            OnUi(() =>
            {
                Machine m = Touch(machineName, ver);
                m.Status = kv;
                if (m.EngineStale && !m.EngineAlerted)
                {
                    m.EngineAlerted = true;
                    Balloon(machineName + ": сбор данных не отвечает",
                        "Монитор на связи, но замеры не обновлялись " + m.S("age") + " с. Часто это зависший драйвер видеокарты.", ToolTipIcon.Warning, 15000);
                }
                else if (!m.EngineStale) m.EngineAlerted = false;
            });
            return;
        }

        if (action == "event")
        {
            Reply(ctx, 200, "ok");
            AppendEvents(dir, body);
            bool test = body.StartsWith("✅");
            OnUi(() =>
            {
                Machine m = Touch(machineName, ver);
                if (!test) m.LastCrit = DateTime.Now;
                Balloon(test ? "HW Monitor на " + machineName + " подключён" : "🔴 " + machineName + ": критическое событие",
                        Trim(test ? body : StripHeader(body), 250), test ? ToolTipIcon.Info : ToolTipIcon.Error, 15000);
            });
            return;
        }

        Reply(ctx, 404, "unknown");
    }

    Machine Touch(string name, string ver)
    {
        Machine m;
        if (!machines.TryGetValue(name, out m)) { m = new Machine { Name = name }; machines[name] = m; }
        if (m.LostAlerted && m.LastSeen != DateTime.MinValue)
        {
            int min = (int)(DateTime.Now - m.LastSeen).TotalMinutes;
            if (min >= LostAfterSec / 60)
                Balloon(name + " снова на связи", "Пульса не было ~" + min + " мин. Если это был сбой, отчёт придёт отдельно.", ToolTipIcon.Info, 8000);
        }
        m.LastSeen = DateTime.Now;
        m.LostAlerted = false;
        if (ver.Length > 0) m.Version = ver;
        return m;
    }

    static void Reply(HttpListenerContext ctx, int code, string text)
    {
        byte[] b = Encoding.UTF8.GetBytes(text);
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.ContentLength64 = b.Length;
        ctx.Response.OutputStream.Write(b, 0, b.Length);
        ctx.Response.Close();
    }

    static bool SameKey(string a, string b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    static string Safe(string s)
    {
        s = Regex.Replace(s, "[^A-Za-z0-9._-]", "_");
        if (s.Length > 80) s = s.Substring(0, 80);
        return s.Trim('.').Length == 0 ? "unknown" : s;
    }

    static string ReadLimited(StreamReader sr, int max)
    {
        var buf = new char[max];
        int n = sr.ReadBlock(buf, 0, max);
        return new string(buf, 0, n);
    }

    static Dictionary<string, string> ParseKv(string text)
    {
        var d = new Dictionary<string, string>();
        foreach (var l in text.Split(new[] { '\n' }))
        {
            int i = l.IndexOf('=');
            if (i > 0) d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
        }
        return d;
    }

    void AppendEvents(string dir, string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(dir, "events_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text.Replace("\r", "").Replace("\n", "\r\n    ") + "\r\n", Encoding.UTF8);
        }
        catch { }
    }

    // ---------- Таймер ----------
    void Tick()
    {
        foreach (var m in machines.Values)
        {
            if (m.LostAlerted || m.LastSeen == DateTime.MinValue) continue;
            if ((DateTime.Now - m.LastSeen).TotalSeconds > LostAfterSec)
            {
                m.LostAlerted = true;
                Balloon("Нет связи с " + m.Name,
                    "Пульса нет больше 3 минут: компьютер выключен, завис, спит или пропала сеть. " +
                    "Если это был сбой, отчёт придёт после перезагрузки.", ToolTipIcon.Warning, 15000);
            }
        }
        UpdateIcon();
        if (DateTime.Now >= nextUpdateCheck)
        {
            nextUpdateCheck = DateTime.Now.AddHours(6);
            CheckUpdates(false);
        }
    }

    void UpdateIcon()
    {
        bool lost = false, crit = false;
        Machine newest = null;
        foreach (var m in machines.Values)
        {
            if (m.LostAlerted) lost = true;
            if ((DateTime.Now - m.LastCrit).TotalMinutes < 30) crit = true;
            string g = m.S("gpu");
            if (!m.LostAlerted && g != "OK" && g != "DISABLED" && g != "-") crit = true;
            if (!m.LostAlerted && m.EngineStale) lost = true;
            if (newest == null || m.LastSeen > newest.LastSeen) newest = m;
        }
        Icon ic = listener == null ? icGray : crit ? icRed : lost ? icYellow : icGreen;
        if (tray.Icon != ic) tray.Icon = ic;

        string tip;
        if (listener == null) tip = "HW Receiver: порт " + port + " не открыт";
        else if (newest == null) tip = "HW Receiver: ждёт отчётов на порту " + port;
        else
        {
            string g = newest.S("gpu");
            tip = newest.Name + ": " + Ago(newest.LastSeen) + " | GPU " + (g == "DISABLED" ? "выкл" : g) + " | CPU " + newest.S("cpu") + "%";
        }
        tray.Text = Trim(tip, 63);
    }

    static string Ago(DateTime t)
    {
        if (t == DateTime.MinValue) return "нет данных";
        var d = DateTime.Now - t;
        if (d.TotalSeconds < 90) return (int)d.TotalSeconds + " с назад";
        if (d.TotalMinutes < 90) return (int)d.TotalMinutes + " мин назад";
        if (d.TotalHours < 48) return (int)d.TotalHours + " ч назад";
        return t.ToString("dd.MM HH:mm");
    }

    // ---------- Меню ----------
    void ShowMachines()
    {
        var sb = new StringBuilder();
        sb.AppendLine("HW Receiver v" + Updater.VersionText + ", порт " + port + (listener == null ? " — НЕ ОТКРЫТ: " + listenError : ""));
        sb.AppendLine();
        if (machines.Count == 0) sb.AppendLine("Пока ни один монитор не присылал данных.");
        foreach (var m in machines.Values)
        {
            sb.AppendLine("■ " + m.Name + "  (HW Monitor v" + m.Version + ")" + (m.LostAlerted ? "  — НЕТ СВЯЗИ" : ""));
            sb.AppendLine("   Последний пульс: " + Ago(m.LastSeen) + (m.LastSeen != DateTime.MinValue ? " (" + m.LastSeen.ToString("dd.MM HH:mm:ss") + ")" : ""));
            sb.AppendLine("   Питание: " + (m.S("ac") == "1" ? "от сети" : m.S("ac") == "0" ? "от батареи" : "-") + ", заряд " + m.S("batt") + "%, " + m.S("rate") + " мВт");
            sb.AppendLine("   CPU: " + m.S("cpu") + "%, " + m.S("mhz") + " МГц, " + m.S("cput") + " °C");
            sb.AppendLine("   Видеокарта: " + m.S("gpu") + ", шина " + m.S("pci") + ", " + m.S("gput") + " °C, " + m.S("gpuu") + "%, " + m.S("gpup") + " Вт");
            sb.AppendLine("   Движок мониторинга: " + (m.EngineStale ? "НЕ ОТВЕЧАЕТ " + m.S("age") + " с" : m.S("engine") == "ok" ? "работает" : m.S("engine")) +
                          (m.S("lastcrit") != "-" ? ";  последнее критическое: " + m.S("lastcrit") : ""));
            sb.AppendLine();
        }
        MessageBox.Show(sb.ToString(), "HW Receiver — состояние", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void ShowAddress()
    {
        var zt = new List<string>();
        var other = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            bool isZt = (ni.Description + " " + ni.Name).IndexOf("ZeroTier", StringComparison.OrdinalIgnoreCase) >= 0;
            foreach (var a in ni.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address)) continue;
                (isZt ? zt : other).Add(a.Address + ":" + port);
            }
        }
        var sb = new StringBuilder();
        if (zt.Count > 0)
        {
            sb.AppendLine("Адрес приёмника (ZeroTier):");
            foreach (var a in zt) sb.AppendLine("    " + a);
        }
        else
        {
            sb.AppendLine("ZeroTier-адаптер не найден или не подключён к сети! Другие адреса:");
            foreach (var a in other) sb.AppendLine("    " + a);
        }
        sb.AppendLine();
        sb.AppendLine("Ключ доступа:");
        sb.AppendLine("    " + key);
        sb.AppendLine();
        sb.AppendLine("Впиши их в HW Monitor: меню иконки → «Настройки отправки...» → вкладка «Приёмник (ZeroTier)».");
        sb.AppendLine();
        sb.AppendLine("Скопировать адрес и ключ в буфер обмена?");
        string first = zt.Count > 0 ? zt[0] : other.Count > 0 ? other[0] : "";
        if (MessageBox.Show(sb.ToString(), "HW Receiver — адрес и ключ", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
        {
            try { Clipboard.SetText("Адрес: " + first + "\r\nКлюч: " + key); } catch { }
        }
    }

    void ToggleAutostart()
    {
        string flag = Path.Combine(root, "autostart.off");
        if (autostartItem.Checked)
        {
            try { File.WriteAllText(flag, "off"); } catch { }
            RunHidden("schtasks.exe", "/delete /tn " + Program.TaskName + " /f");
            autostartItem.Checked = false;
        }
        else
        {
            try { File.Delete(flag); } catch { }
            autostartItem.Checked = RegisterTask();
        }
    }

    bool RegisterTask()
    {
        string ps =
            "try { $a=New-ScheduledTaskAction -Execute '" + Program.ExePath + "'; $tr=New-ScheduledTaskTrigger -AtLogOn; $tr.Delay='PT15S'; " +
            "$s=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew; " +
            "$p=New-ScheduledTaskPrincipal -UserId $env:USERNAME -RunLevel Highest -LogonType Interactive; " +
            "Register-ScheduledTask -TaskName '" + Program.TaskName + "' -Action $a -Trigger $tr -Settings $s -Principal $p -Force -ErrorAction Stop | Out-Null } catch { exit 1 }";
        return RunHidden("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + ps + "\"") == 0;
    }

    // ---------- Обновления ----------
    void CheckUpdates(bool manual)
    {
        if (Interlocked.CompareExchange(ref updBusy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Updater.Release rel = Updater.GetLatest();
                if (rel == null || rel.Version <= Updater.Current)
                {
                    if (manual) OnUi(() => Balloon("HW Receiver", "У тебя последняя версия: " + Updater.VersionText, ToolTipIcon.Info, 4000));
                    updBusy = 0;
                    return;
                }
                string newPath = Updater.Download(rel);
                OnUi(() =>
                {
                    try
                    {
                        Updater.Apply(newPath);
                        Log("Обновлено до " + rel.Tag);
                        Process.Start(new ProcessStartInfo(Program.ExePath, "--updated") { UseShellExecute = false, WorkingDirectory = root });
                        ExitApp(false);
                    }
                    catch (Exception ex) { Log("Обновление: " + ex.Message); updBusy = 0; }
                });
            }
            catch (Exception ex)
            {
                Log("Обновление: " + ex.Message);
                if (manual) OnUi(() => Balloon("HW Receiver: обновление не удалось", ex.Message, ToolTipIcon.Warning, 6000));
                updBusy = 0;
            }
        });
    }

    // ---------- Разное ----------
    void ExitApp(bool ask)
    {
        if (ask && MessageBox.Show("Остановить приёмник?\nОтчёты не будут приниматься, мониторы будут копить их до следующего запуска.",
                "HW Receiver", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        exiting = true;
        timer.Stop();
        try { if (listener != null) listener.Close(); } catch { }
        tray.Visible = false;
        tray.Dispose();
        ExitThread();
    }

    void Balloon(string title, string text, ToolTipIcon icon, int ms) { try { tray.ShowBalloonTip(ms, title, text, icon); } catch { } }
    void OnUi(Action a) { ui.Post(_ => { if (!exiting) a(); }, null); }
    void Log(string msg)
    {
        try { File.AppendAllText(appLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n", Encoding.UTF8); } catch { }
    }

    static string StripHeader(string s) { int i = s.IndexOf('\n'); return i >= 0 && s.StartsWith("🔴") ? s.Substring(i + 1) : s; }
    static string FirstLines(string s, int n)
    {
        var parts = s.Replace("\r", "").Split('\n');
        return string.Join("\n", parts, 0, Math.Min(n, parts.Length));
    }
    static string Trim(string s, int max) { return s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

    static int RunHidden(string exe, string args)
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } return -1; }
                return p.ExitCode;
            }
        }
        catch { return -1; }
    }

    static void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
    }

    static Icon MakeIcon(Color c)
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(c)) g.FillRectangle(b, 2, 2, 28, 28);
                using (var p = new Pen(Color.FromArgb(200, 0, 0, 0), 1.5f)) g.DrawRectangle(p, 2, 2, 28, 28);
                using (var f = new Font("Segoe UI", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("R", f, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
