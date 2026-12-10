// HW Monitor: иконка в трее + фоновый мониторинг (PowerShell-движок внутри exe).
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("HW Monitor")]
[assembly: AssemblyProduct("HW Monitor")]
[assembly: AssemblyDescription("Мониторинг температур, питания, видеокарты и критических событий Windows")]

static class Program
{
    public const string Root = @"C:\HWMonitor";
    public const string TaskName = "HWMonitor";
    public const string MutexName = @"Global\HWMonitorTrayApp";

    public static string ExePath { get { return Path.Combine(Root, "HWMonitor.exe"); } }

    public static string VersionText
    {
        get
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            return v.Major + "." + v.Minor + "." + v.Build;
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        // TLS 1.2 нужен и GitHub, и Telegram; по умолчанию .NET 4.5 его не включает.
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool updated = Array.IndexOf(args, "--updated") >= 0;

        if (!IsAdmin())
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    Arguments = string.Join(" ", args)
                });
            }
            catch { MessageBox.Show("HW Monitor нужны права администратора: без них не читаются журналы и датчики.", "HW Monitor"); }
            return;
        }

        // Живём в C:\HWMonitor, чтобы автозапуск и автообновление не зависели от папки "Загрузки".
        string self = Path.GetFullPath(Application.ExecutablePath);
        if (!string.Equals(self, ExePath, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateDirectory(Root);
                File.Copy(self, ExePath, true);
            }
            catch (IOException)
            {
                MessageBox.Show("HW Monitor уже запущен: иконка в трее, возле часов.\nЧтобы поставить эту версию вручную, сначала нажми на иконке «Выход».", "HW Monitor");
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось скопировать программу в " + Root + ":\n" + ex.Message, "HW Monitor");
                return;
            }
            Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true, WorkingDirectory = Root });
            return;
        }

        var mutex = new Mutex(false, MutexName);
        bool got;
        try { got = mutex.WaitOne(updated ? 30000 : 0); }
        catch (AbandonedMutexException) { got = true; }
        if (!got)
        {
            MessageBox.Show("HW Monitor уже запущен: иконка в трее, возле часов.", "HW Monitor");
            return;
        }
        try { Application.Run(new TrayApp(updated)); }
        finally { try { mutex.ReleaseMutex(); } catch { } }
    }

    static bool IsAdmin()
    {
        using (var id = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
