// Иконка в трее: сторож фонового движка, уведомления, автообновление, отправка отчётов (ZeroTier, Telegram).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

class TrayApp : ApplicationContext
{
    readonly string root = Program.Root;
    readonly string logDir, crashDir, scriptPath, autostartOffFlag, appLog;

    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer timer;
    readonly ToolStripMenuItem autostartItem;
    readonly Icon icGreen, icYellow, icRed, icGray;
    readonly SynchronizationContext ui;

    Process child;
    IntPtr job = IntPtr.Zero;
    DateTime nextRestart = DateTime.MinValue;
    int restarts;
    bool exiting;

    string evFile = "";
    long evPos;
    string evTail = "";
    DateTime lastCrit = DateTime.MinValue, lastWarn = DateTime.MinValue, lastWarnBalloon = DateTime.MinValue;
    readonly List<string> recent = new List<string>();
    Dictionary<string, string> status = new Dictionary<string, string>();
    bool oldMonitorWarned;

    // Отправка отчётов
    TgConfig tg;
    ZtConfig zt;
    List<Channel> channels = new List<Channel>();
    DateTime nextHeartbeat = DateTime.MinValue;
    int hbBusy;

    // Обновления
    DateTime nextUpdateCheck;
    int updBusy;
    DateTime nextAlive = DateTime.MinValue, lastEngineHang = DateTime.MinValue;

    public TrayApp(bool justUpdated)
    {
        logDir = Path.Combine(root, "logs");
        crashDir = Path.Combine(root, "crashes");
        scriptPath = Path.Combine(root, "monitor.ps1");
        autostartOffFlag = Path.Combine(root, "autostart.off");
        appLog = Path.Combine(logDir, "app.log");
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(crashDir);
        Updater.CleanupOld();

        icGreen = MakeIcon(Color.FromArgb(46, 170, 80));
        icYellow = MakeIcon(Color.FromArgb(230, 170, 20));
        icRed = MakeIcon(Color.FromArgb(215, 45, 45));
        icGray = MakeIcon(Color.FromArgb(130, 130, 130));

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("HW Monitor v" + Program.VersionText) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        var statusItem = new ToolStripMenuItem("Показать статус", null, (s, e) => ShowStatus());
        statusItem.Font = new Font(statusItem.Font, FontStyle.Bold);
        menu.Items.Add(statusItem);
        menu.Items.Add("События за сегодня", null, (s, e) => OpenFile(TodayEventsFile()));
        menu.Items.Add("Папка логов", null, (s, e) => OpenFolder(logDir));
        menu.Items.Add("Отчёты о сбоях", null, (s, e) => OpenFolder(crashDir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Отправить логи", null, (s, e) => SendLogsManual());
        menu.Items.Add("Настройки отправки...", null, (s, e) => ShowSettings());
        menu.Items.Add(new ToolStripSeparator());
        autostartItem = new ToolStripMenuItem("Запускать при входе в Windows", null, (s, e) => ToggleAutostart());
        menu.Items.Add(autostartItem);
        menu.Items.Add("Проверить обновления", null, (s, e) => CheckUpdates(true));
        menu.Items.Add("Перезапустить мониторинг", null, (s, e) => { StopChild(); restarts = 0; nextRestart = DateTime.MinValue; });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (s, e) => ExitApp(true));

        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        tray = new NotifyIcon { Icon = icGray, Text = "HW Monitor: запуск...", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (s, e) => ShowStatus();

        WriteScript();
        SetupJob();

        bool autostart = !File.Exists(autostartOffFlag);
        autostartItem.Checked = autostart;
        if (autostart) ThreadPool.QueueUserWorkItem(_ => RegisterTask());

        tg = TgConfig.Load();
        zt = ZtConfig.Load();
        BuildChannels();

        // Не показываем старые события, только новые.
        evFile = TodayEventsFile();
        evPos = File.Exists(evFile) ? new FileInfo(evFile).Length : 0;

        StartChild();
        if (justUpdated)
            Balloon("HW Monitor обновлён", "Версия " + Program.VersionText + " установлена и работает.", ToolTipIcon.Info, 5000);
        else
            Balloon("HW Monitor запущен", "Мониторинг идёт в фоне. Меню — правой кнопкой по иконке.", ToolTipIcon.Info, 4000);

        nextUpdateCheck = DateTime.Now.AddMinutes(1);
        timer = new System.Windows.Forms.Timer { Interval = 3000 };
        timer.Tick += (s, e) => Tick();
        timer.Start();
    }

    void Balloon(string title, string text, ToolTipIcon icon, int ms)
    {
        try { tray.ShowBalloonTip(ms, title, text, icon); } catch { }
    }

    void OnUi(Action a) { ui.Post(_ => { if (!exiting) a(); }, null); }

    void Log(string msg)
    {
        try { File.AppendAllText(appLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n", Encoding.UTF8); } catch { }
    }

    // ---------- Фоновый движок ----------
    void WriteScript()
    {
        using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream("monitor.ps1"))
        using (var fs = new FileStream(scriptPath, FileMode.Create, FileAccess.Write))
            rs.CopyTo(fs); // ресурс в UTF-8 с BOM, PowerShell 5.1 прочитает кириллицу правильно
    }

    void StartChild()
    {
        if (!oldMonitorWarned && child == null && MutexExists(@"Global\HWMonitorSingleInstance"))
        {
            oldMonitorWarned = true;
            Balloon("Работает старый монитор",
                "Открыто окно hwmonitor.bat. Закрой его — иначе этот монитор не сможет стартовать.", ToolTipIcon.Warning, 10000);
        }
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root
            };
            psi.EnvironmentVariables["MON_ROOT"] = root;
            psi.EnvironmentVariables["MON_INTERVAL"] = "5";
            psi.EnvironmentVariables["MON_HEADLESS"] = "1";
            child = Process.Start(psi);
            if (job != IntPtr.Zero && child != null) AssignProcessToJobObject(job, child.Handle);
        }
        catch (Exception ex)
        {
            child = null;
            Balloon("HW Monitor: ошибка запуска", ex.Message, ToolTipIcon.Error, 8000);
        }
    }

    void StopChild()
    {
        try { if (child != null && !child.HasExited) child.Kill(); } catch { }
        child = null;
    }

    static bool MutexExists(string name)
    {
        try { using (Mutex.OpenExisting(name)) return true; }
        catch { return false; }
    }

    // ---------- Таймер ----------
    void Tick()
    {
        if (child == null || child.HasExited)
        {
            if (nextRestart == DateTime.MinValue)
                nextRestart = DateTime.Now.AddSeconds(Math.Min(60, 5 * (1 << Math.Min(restarts, 4))));
            else if (DateTime.Now >= nextRestart)
            {
                restarts++;
                nextRestart = DateTime.MinValue;
                StartChild();
            }
        }
        else if (restarts > 0 && (DateTime.Now - child.StartTime).TotalMinutes > 5) restarts = 0;

        // Отметка «программа жива»: по ней движок после сбоя точнее определит время выключения.
        if (DateTime.Now >= nextAlive)
        {
            nextAlive = DateTime.Now.AddSeconds(10);
            try { File.WriteAllText(Path.Combine(root, "alive.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { }
        }

        ReadNewEvents();
        ReadStatus();
        EngineWatchdog();
        UpdateIcon();
        ChannelsTick();

        if (DateTime.Now >= nextUpdateCheck)
        {
            nextUpdateCheck = DateTime.Now.AddHours(6);
            CheckUpdates(false);
        }
    }

    // Сбор данных завис (чаще всего вместе с драйвером видеокарты): фиксируем и перезапускаем.
    void EngineWatchdog()
    {
        if (child == null || child.HasExited) return;
        int age;
        if (!status.ContainsKey("_age") || !int.TryParse(status["_age"], out age)) return;
        if (age < 90 || (DateTime.Now - child.StartTime).TotalSeconds < 120) return;
        if ((DateTime.Now - lastEngineHang).TotalMinutes < 5) return;
        lastEngineHang = DateTime.Now;
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
            " [CRIT] Сбор данных не отвечает " + age + " с — часто так бывает, когда завис драйвер видеокарты. Перезапускаю.";
        try { File.AppendAllText(TodayEventsFile(), line + "\r\n", new UTF8Encoding(false)); } catch { }
        Log("Движок завис (" + age + " с), перезапуск");
        StopChild();
        restarts = 0;
        nextRestart = DateTime.MinValue;
    }

    string TodayEventsFile()
    {
        return Path.Combine(logDir, "events_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
    }

    void ReadNewEvents()
    {
        string f = TodayEventsFile();
        if (f != evFile) { evFile = f; evPos = 0; evTail = ""; }
        if (!File.Exists(f)) return;
        try
        {
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length < evPos) evPos = 0;
                if (fs.Length == evPos) return;
                fs.Seek(evPos, SeekOrigin.Begin);
                var buf = new byte[fs.Length - evPos];
                int n = fs.Read(buf, 0, buf.Length);
                evPos += n;
                string text = evTail + Encoding.UTF8.GetString(buf, 0, n).Replace("﻿", "");
                int last = text.LastIndexOf('\n');
                if (last < 0) { evTail = text; return; }
                evTail = text.Substring(last + 1);
                foreach (var raw in text.Substring(0, last).Split(new[] { '\n' }))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length > 0) HandleEvent(line);
                }
            }
        }
        catch { }
    }

    void HandleEvent(string line)
    {
        recent.Add(line);
        if (recent.Count > 15) recent.RemoveAt(0);
        // Формат: "2026-12-10 15:04:05 [CRIT] текст"
        string msg = line.Length > 20 ? line.Substring(20) : line;
        if (line.Contains("[CRIT]"))
        {
            lastCrit = DateTime.Now;
            Balloon("HW Monitor: критическое событие", Trim(msg.Replace("[CRIT] ", ""), 250), ToolTipIcon.Error, 15000);
            foreach (var ch in channels)
                if (ch.N.Enabled && ch.N.WantsCrit)
                {
                    ch.Crit.Add(line.Length > 11 ? line.Substring(11) : line); // без даты, только время
                    if (ch.Crit.Count > 50) ch.Crit.RemoveAt(0);
                }
        }
        else if (line.Contains("[WARN]"))
        {
            lastWarn = DateTime.Now;
            if ((DateTime.Now - lastWarnBalloon).TotalSeconds > 60 && (DateTime.Now - lastCrit).TotalSeconds > 20)
            {
                lastWarnBalloon = DateTime.Now;
                Balloon("HW Monitor: предупреждение", Trim(msg.Replace("[WARN] ", ""), 250), ToolTipIcon.Warning, 8000);
            }
        }
    }

    void ReadStatus()
    {
        string f = Path.Combine(root, "status.txt");
        if (!File.Exists(f)) return;
        try
        {
            var d = new Dictionary<string, string>();
            string text;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            foreach (var l in text.Split(new[] { '\n' }))
            {
                int i = l.IndexOf('=');
                if (i > 0) d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
            }
            d["_age"] = ((int)(DateTime.Now - File.GetLastWriteTime(f)).TotalSeconds).ToString();
            status = d;
        }
        catch { }
    }

    string S(string k) { string v; return status.TryGetValue(k, out v) && v.Length > 0 ? v : "-"; }

    void UpdateIcon()
    {
        int age;
        bool stale = !status.ContainsKey("_age") || !int.TryParse(status["_age"], out age) || age > 30;
        string gpu = S("gpu");
        bool gpuBad = gpu != "OK" && gpu != "DISABLED" && gpu != "-";

        Icon ic;
        if ((DateTime.Now - lastCrit).TotalMinutes < 30 || gpuBad) ic = icRed;
        else if (stale) ic = icGray;
        else if ((DateTime.Now - lastWarn).TotalMinutes < 10) ic = icYellow;
        else ic = icGreen;
        if (tray.Icon != ic) tray.Icon = ic;

        string tip = stale
            ? "HW Monitor: нет данных от датчиков"
            : string.Format("CPU {0}% {1}C | GPU {2} {3}C | {4} {5}%",
                S("cpu"), S("cput"), gpu == "DISABLED" ? "выкл" : gpu, S("gput"), S("ac") == "1" ? "Сеть" : "Бат", S("batt"));
        tray.Text = Trim(tip, 63); // ограничение Windows для подсказки трея
    }

    // ---------- Каналы доставки: Telegram и приёмник по ZeroTier ----------
    class Channel
    {
        public INotifier N;
        public readonly List<string> Crit = new List<string>();
        public readonly HashSet<string> Sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string SentFile;
        public DateTime NextTry = DateTime.MinValue;
        public int Busy;
    }

    void BuildChannels()
    {
        var list = new List<Channel>();
        foreach (INotifier n in new INotifier[] { new ZtNotifier(zt), new TgNotifier(tg) })
        {
            var ch = new Channel { N = n, SentFile = Path.Combine(root, n.Name + "_sent.txt") };
            LoadSent(ch);
            list.Add(ch);
        }
        channels = list;
    }

    bool AnyChannel { get { foreach (var ch in channels) if (ch.N.Enabled) return true; return false; } }

    void LoadSent(Channel ch)
    {
        try
        {
            if (File.Exists(ch.SentFile))
            {
                foreach (string l in File.ReadAllLines(ch.SentFile))
                    if (l.Trim().Length > 0) ch.Sent.Add(l.Trim());
            }
            else
            {
                // Новый канал: старые отчёты не шлём, только новые.
                foreach (string f in Directory.GetFiles(crashDir, "*.txt")) ch.Sent.Add(Path.GetFileName(f));
                File.WriteAllLines(ch.SentFile, ch.Sent);
            }
        }
        catch { }
    }

    void MarkSent(Channel ch, string name)
    {
        ch.Sent.Add(name);
        try { File.AppendAllText(ch.SentFile, name + "\r\n"); } catch { }
    }

    void ChannelsTick()
    {
        foreach (var ch in channels) ChannelTick(ch);

        // Пульс раз в минуту: приёмник видит текущее состояние и замечает, если ноут пропал.
        if (zt.IsSet && DateTime.Now >= nextHeartbeat && Interlocked.CompareExchange(ref hbBusy, 1, 0) == 0)
        {
            nextHeartbeat = DateTime.Now.AddSeconds(60);
            string hb = HeartbeatText();
            var n = new ZtNotifier(zt);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { n.Heartbeat(hb); } catch { }
                hbBusy = 0;
            });
        }
    }

    string HeartbeatText()
    {
        ReadStatus();
        var sb = new StringBuilder();
        foreach (var kv in status) if (kv.Key != "_age") sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
        sb.Append("age=").Append(S("_age")).Append("\r\n");
        sb.Append("engine=").Append(child != null && !child.HasExited ? "ok" : "down").Append("\r\n");
        sb.Append("lastcrit=").Append(lastCrit == DateTime.MinValue ? "" : lastCrit.ToString("yyyy-MM-dd HH:mm:ss")).Append("\r\n");
        return sb.ToString();
    }

    void ChannelTick(Channel ch)
    {
        if (!ch.N.Enabled || DateTime.Now < ch.NextTry || Interlocked.CompareExchange(ref ch.Busy, 1, 0) != 0) return;

        string crash = null;
        if (ch.N.WantsCrash)
            try
            {
                foreach (string f in Directory.GetFiles(crashDir, "*.txt"))
                    if (!ch.Sent.Contains(Path.GetFileName(f))) { crash = f; break; }
            }
            catch { }

        string critText = null;
        List<string> critLines = null;
        if (ch.Crit.Count > 0)
        {
            critLines = new List<string>(ch.Crit);
            critText = "🔴 " + Environment.MachineName + ": критические события\n" + string.Join("\n", critLines.ToArray());
            ch.Crit.Clear();
        }
        if (crash == null && critText == null) { ch.Busy = 0; return; }

        INotifier n = ch.N;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            bool ok = true;
            try
            {
                if (crash != null)
                {
                    string zip = Telegram.BuildLogZip(2, crash);
                    try
                    {
                        string head = string.Join("\n", ReadHead(crash, 6));
                        n.SendFile(zip, "💥 " + Environment.MachineName + ": внезапное выключение\n" + head);
                    }
                    finally { try { File.Delete(zip); } catch { } }
                    string name = Path.GetFileName(crash);
                    OnUi(() => MarkSent(ch, name));
                }
                if (critText != null) n.SendText(critText);
            }
            catch (Exception ex)
            {
                ok = false;
                Log(n.Title + ": " + ex.Message);
                // Нет связи: вернём события в очередь и повторим позже.
                if (critLines != null) OnUi(() => ch.Crit.InsertRange(0, critLines));
            }
            OnUi(() =>
            {
                ch.NextTry = DateTime.Now.AddSeconds(ok ? n.MinIntervalSec : 60);
                if (ch.Crit.Count > 50) ch.Crit.RemoveRange(0, ch.Crit.Count - 50);
                ch.Busy = 0;
            });
        });
    }

    static IEnumerable<string> ReadHead(string path, int n)
    {
        var res = new List<string>();
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                string l;
                while (res.Count < n && (l = sr.ReadLine()) != null)
                    if (l.Trim().Length > 0 && !l.StartsWith("====")) res.Add(l.Trim());
            }
        }
        catch { }
        return res;
    }

    void SendLogsManual()
    {
        if (!AnyChannel) { ShowSettings(); if (!AnyChannel) return; }
        Balloon("HW Monitor", "Собираю и отправляю логи за 3 дня...", ToolTipIcon.Info, 3000);
        var targets = new List<INotifier>();
        foreach (var ch in channels) if (ch.N.Enabled) targets.Add(ch.N);
        string st = StatusText();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var done = new List<string>();
            var errs = new List<string>();
            string zip = null;
            try
            {
                zip = Telegram.BuildLogZip(3, null);
                foreach (INotifier n in targets)
                {
                    try { n.SendFile(zip, "📋 Логи с " + Environment.MachineName + " (HW Monitor v" + Program.VersionText + ")\n\n" + st); done.Add(n.Title); }
                    catch (Exception ex) { errs.Add(n.Title + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { errs.Add(ex.Message); }
            finally { if (zip != null) try { File.Delete(zip); } catch { } }
            OnUi(() =>
            {
                if (done.Count > 0) Balloon("HW Monitor", "Логи отправлены: " + string.Join(", ", done.ToArray()), ToolTipIcon.Info, 5000);
                if (errs.Count > 0) Balloon("HW Monitor: не всё отправлено", string.Join("\n", errs.ToArray()), ToolTipIcon.Error, 8000);
            });
        });
    }

    void ShowSettings()
    {
        using (var f = new SettingsForm(tg, zt))
        {
            if (f.ShowDialog() == DialogResult.OK && f.ResultTg != null)
            {
                tg = f.ResultTg;
                zt = f.ResultZt;
                try { tg.Save(); zt.Save(); }
                catch (Exception ex) { MessageBox.Show("Не удалось сохранить настройки: " + ex.Message, "HW Monitor"); }
                BuildChannels();
                nextHeartbeat = DateTime.MinValue;
            }
        }
    }

    // ---------- Обновления ----------
    void CheckUpdates(bool manual)
    {
        if (Interlocked.CompareExchange(ref updBusy, 1, 0) != 0) return;
        if (manual) Balloon("HW Monitor", "Проверяю обновления...", ToolTipIcon.Info, 2000);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Updater.Release rel = Updater.GetLatest();
                if (rel == null || rel.Version <= Updater.Current)
                {
                    if (manual) OnUi(() => Balloon("HW Monitor", "У тебя последняя версия: " + Program.VersionText, ToolTipIcon.Info, 4000));
                    updBusy = 0;
                    return;
                }
                Log("Найдено обновление " + rel.Tag + ", скачиваю");
                string newPath = Updater.Download(rel);
                OnUi(() => ApplyUpdate(newPath, rel.Tag));
            }
            catch (Exception ex)
            {
                Log("Обновление: " + ex.Message);
                if (manual) OnUi(() => Balloon("HW Monitor: обновление не удалось", ex.Message, ToolTipIcon.Warning, 6000));
                updBusy = 0;
            }
        });
    }

    void ApplyUpdate(string newPath, string tag)
    {
        try
        {
            Updater.Apply(newPath);
            Log("Обновлено до " + tag + ", перезапуск");
            Process.Start(new ProcessStartInfo(Program.ExePath, "--updated") { UseShellExecute = false, WorkingDirectory = root });
            ExitApp(false);
        }
        catch (Exception ex)
        {
            Log("Не удалось установить обновление: " + ex.Message);
            updBusy = 0;
        }
    }

    // ---------- Меню ----------
    string StatusText()
    {
        ReadStatus();
        var sb = new StringBuilder();
        string age = S("_age");
        sb.AppendLine("Последний замер: " + S("time") + (age != "-" ? "  (" + age + " с назад)" : ""));
        sb.AppendLine("Питание: " + (S("ac") == "1" ? "от сети" : S("ac") == "0" ? "от батареи" : "-") +
                      ", заряд " + S("batt") + "%, " + S("rate") + " мВт");
        sb.AppendLine("Процессор: загрузка " + S("cpu") + "%, " + S("mhz") + " МГц, " + S("cput") + " °C");
        sb.AppendLine("Самый горячий датчик: " + S("hot") + " °C " + S("hotname"));
        sb.AppendLine("Дискретная видеокарта: " + S("gpu") + ", питание шины " + S("pci") +
                      ", " + S("gput") + " °C, загрузка " + S("gpuu") + "%, " + S("gpup") + " Вт, " + S("pstate"));
        return sb.ToString();
    }

    void ShowStatus()
    {
        var sb = new StringBuilder();
        sb.AppendLine("HW Monitor v" + Program.VersionText);
        sb.AppendLine();
        sb.Append(StatusText());
        sb.AppendLine("Движок мониторинга: " + (child != null && !child.HasExited ? "работает" : "НЕ работает, перезапуск..."));
        sb.AppendLine("Приёмник ZeroTier: " + (zt.IsSet ? zt.Address : "не настроен") + ";  Telegram: " + (tg.IsSet ? "настроен" : "не настроен"));
        sb.AppendLine();
        sb.AppendLine("Последние события:");
        if (recent.Count == 0) sb.AppendLine("  (пока ничего с момента запуска)");
        foreach (var r in recent) sb.AppendLine("  " + Trim(r, 160));
        MessageBox.Show(sb.ToString(), "HW Monitor — статус", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void ToggleAutostart()
    {
        if (autostartItem.Checked)
        {
            try { File.WriteAllText(autostartOffFlag, "off"); } catch { }
            RunHidden("schtasks.exe", "/delete /tn " + Program.TaskName + " /f");
            autostartItem.Checked = false;
            Balloon("HW Monitor", "Автозапуск выключен.", ToolTipIcon.Info, 4000);
        }
        else
        {
            try { File.Delete(autostartOffFlag); } catch { }
            bool ok = RegisterTask();
            autostartItem.Checked = ok;
            Balloon("HW Monitor", ok ? "Автозапуск включён." : "Не удалось включить автозапуск.", ok ? ToolTipIcon.Info : ToolTipIcon.Error, 4000);
        }
    }

    bool RegisterTask()
    {
        string ps =
            "try { $a=New-ScheduledTaskAction -Execute '" + Program.ExePath + "'; $tr=New-ScheduledTaskTrigger -AtLogOn; $tr.Delay='PT20S'; " +
            "$s=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew; " +
            "$p=New-ScheduledTaskPrincipal -UserId $env:USERNAME -RunLevel Highest -LogonType Interactive; " +
            "Register-ScheduledTask -TaskName '" + Program.TaskName + "' -Action $a -Trigger $tr -Settings $s -Principal $p -Force -ErrorAction Stop | Out-Null } catch { exit 1 }";
        return RunHidden("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + ps + "\"") == 0;
    }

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

    static void OpenFile(string path)
    {
        if (!File.Exists(path)) { MessageBox.Show("За сегодня событий пока нет.", "HW Monitor"); return; }
        try { Process.Start("notepad.exe", "\"" + path + "\""); } catch { }
    }

    void ExitApp(bool ask)
    {
        if (ask && MessageBox.Show("Остановить мониторинг?\nДо следующего входа в Windows сбои не будут записываться.",
                "HW Monitor", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        exiting = true;
        timer.Stop();
        StopChild();
        tray.Visible = false;
        tray.Dispose();
        ExitThread();
    }

    static string Trim(string s, int max) { return s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

    // ---------- Иконка: цветной кружок с буквой M ----------
    static Icon MakeIcon(Color c)
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                using (var p = new Pen(Color.FromArgb(200, 0, 0, 0), 1.5f)) g.DrawEllipse(p, 1, 1, 30, 30);
                using (var f = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("M", f, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
            }
            return Icon.FromHandle(bmp.GetHicon()); // 4 иконки на всё время работы
        }
    }

    // ---------- Job object: движок умирает вместе с программой ----------
    void SetupJob()
    {
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr p = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, p, false);
                if (!SetInformationJobObject(job, 9, p, (uint)len)) job = IntPtr.Zero;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        catch { job = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint len);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
