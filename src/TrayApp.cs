// Иконка в трее: сторож фонового движка, уведомления, автообновление, отправка в Telegram.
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
    readonly string logDir, crashDir, scriptPath, autostartOffFlag, sentFile, appLog;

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

    // Telegram
    TgConfig tg;
    readonly List<string> critQueue = new List<string>();
    readonly HashSet<string> sentCrashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    DateTime nextTgTry = DateTime.MinValue;
    int tgBusy;

    // Обновления
    DateTime nextUpdateCheck;
    int updBusy;

    public TrayApp(bool justUpdated)
    {
        logDir = Path.Combine(root, "logs");
        crashDir = Path.Combine(root, "crashes");
        scriptPath = Path.Combine(root, "monitor.ps1");
        autostartOffFlag = Path.Combine(root, "autostart.off");
        sentFile = Path.Combine(root, "telegram_sent.txt");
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
        menu.Items.Add("Отправить логи в Telegram", null, (s, e) => SendLogsManual());
        menu.Items.Add("Настройки Telegram...", null, (s, e) => ShowSettings());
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
        LoadSentCrashes();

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

        ReadNewEvents();
        ReadStatus();
        UpdateIcon();
        TelegramTick();

        if (DateTime.Now >= nextUpdateCheck)
        {
            nextUpdateCheck = DateTime.Now.AddHours(6);
            CheckUpdates(false);
        }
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
            if (tg.IsSet && tg.SendCrit)
            {
                critQueue.Add(line.Length > 11 ? line.Substring(11) : line); // без даты, только время
                if (critQueue.Count > 30) critQueue.RemoveAt(0);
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

    // ---------- Telegram ----------
    void LoadSentCrashes()
    {
        try
        {
            if (File.Exists(sentFile))
            {
                foreach (string l in File.ReadAllLines(sentFile))
                    if (l.Trim().Length > 0) sentCrashes.Add(l.Trim());
            }
            else
            {
                // Первый запуск: старые отчёты не шлём, только новые.
                foreach (string f in Directory.GetFiles(crashDir, "*.txt")) sentCrashes.Add(Path.GetFileName(f));
                File.WriteAllLines(sentFile, sentCrashes);
            }
        }
        catch { }
    }

    void MarkSent(string name)
    {
        sentCrashes.Add(name);
        try { File.AppendAllText(sentFile, name + "\r\n"); } catch { }
    }

    void TelegramTick()
    {
        if (!tg.IsSet || DateTime.Now < nextTgTry || Interlocked.CompareExchange(ref tgBusy, 1, 0) != 0) return;

        string crash = null;
        if (tg.SendCrash)
            try
            {
                foreach (string f in Directory.GetFiles(crashDir, "*.txt"))
                    if (!sentCrashes.Contains(Path.GetFileName(f))) { crash = f; break; }
            }
            catch { }

        string critText = null;
        if (critQueue.Count > 0)
        {
            critText = "🔴 " + Environment.MachineName + ": критические события\n" + string.Join("\n", critQueue.ToArray());
            critQueue.Clear();
        }
        if (crash == null && critText == null) { tgBusy = 0; return; }

        TgConfig c = tg;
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
                        Telegram.SendDocument(c, zip, "💥 " + Environment.MachineName + ": внезапное выключение\n" + head);
                    }
                    finally { try { File.Delete(zip); } catch { } }
                    string name = Path.GetFileName(crash);
                    OnUi(() => MarkSent(name));
                }
                if (critText != null) Telegram.SendMessage(c, critText);
            }
            catch (Exception ex)
            {
                ok = false;
                Log("Telegram: " + ex.Message);
                // Нет сети: вернём сообщение в очередь и повторим позже.
                if (critText != null) OnUi(() => critQueue.Insert(0, critText.Substring(critText.IndexOf('\n') + 1)));
            }
            OnUi(() =>
            {
                // Критические события шлём не чаще раза в 2 минуты, чтобы не спамить при цикле сбоев.
                nextTgTry = DateTime.Now.AddSeconds(ok ? 120 : 60);
                tgBusy = 0;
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
        if (!tg.IsSet) { ShowSettings(); if (!tg.IsSet) return; }
        Balloon("HW Monitor", "Собираю и отправляю логи за 3 дня...", ToolTipIcon.Info, 3000);
        TgConfig c = tg;
        string st = StatusText();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string err = null;
            try
            {
                string zip = Telegram.BuildLogZip(3, null);
                try { Telegram.SendDocument(c, zip, "📋 Логи с " + Environment.MachineName + " (HW Monitor v" + Program.VersionText + ")\n\n" + st); }
                finally { try { File.Delete(zip); } catch { } }
            }
            catch (Exception ex) { err = ex.Message; }
            OnUi(() =>
            {
                if (err == null) Balloon("HW Monitor", "Логи отправлены в Telegram.", ToolTipIcon.Info, 4000);
                else Balloon("HW Monitor: не отправлено", err, ToolTipIcon.Error, 8000);
            });
        });
    }

    void ShowSettings()
    {
        using (var f = new SettingsForm(tg))
        {
            if (f.ShowDialog() == DialogResult.OK && f.Result != null)
            {
                tg = f.Result;
                try { tg.Save(); }
                catch (Exception ex) { MessageBox.Show("Не удалось сохранить настройки: " + ex.Message, "HW Monitor"); }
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
        sb.AppendLine("Telegram: " + (tg.IsSet ? "настроен" : "не настроен"));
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
