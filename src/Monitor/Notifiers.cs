// Каналы доставки: Telegram и приёмник HWReceiver по ZeroTier (или любой другой сети).
using System;
using System.IO;
using System.Net;
using System.Text;

interface INotifier
{
    string Name { get; }        // для имени файла учёта отправленных отчётов
    string Title { get; }       // для людей
    bool Enabled { get; }
    bool WantsCrit { get; }
    bool WantsCrash { get; }
    int MinIntervalSec { get; } // не чаще, чем раз в столько секунд слать критические события
    void SendText(string text);
    void SendFile(string path, string caption);
    void Heartbeat(string status);
}

class TgNotifier : INotifier
{
    readonly TgConfig c;
    public TgNotifier(TgConfig c) { this.c = c; }
    public string Name { get { return "telegram"; } }
    public string Title { get { return "Telegram"; } }
    public bool Enabled { get { return c.IsSet; } }
    public bool WantsCrit { get { return c.SendCrit; } }
    public bool WantsCrash { get { return c.SendCrash; } }
    public int MinIntervalSec { get { return 120; } }
    public void SendText(string text) { Telegram.SendMessage(c, text); }
    public void SendFile(string path, string caption) { Telegram.SendDocument(c, path, caption); }
    public void Heartbeat(string status) { }
}

class ZtConfig
{
    public string Address = "";  // 10.147.17.5:8765
    public string Key = "";

    public static string FilePath { get { return Path.Combine(Program.Root, "zerotier.ini"); } }

    public bool IsSet { get { return Address.Length > 0 && Key.Length > 0; } }

    public string BaseUrl
    {
        get
        {
            string a = Address.Trim();
            if (a.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) a = a.Substring(7);
            a = a.TrimEnd('/');
            if (a.IndexOf(':') < 0) a += ":" + ZtProtocol.DefaultPort;
            return "http://" + a + "/hw/";
        }
    }

    public static ZtConfig Load()
    {
        var c = new ZtConfig();
        try
        {
            if (!File.Exists(FilePath)) return c;
            foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                string k = line.Substring(0, i).Trim().ToLowerInvariant();
                string v = line.Substring(i + 1).Trim();
                if (k == "address") c.Address = v;
                else if (k == "key") c.Key = v;
            }
        }
        catch { }
        return c;
    }

    public void Save()
    {
        Directory.CreateDirectory(Program.Root);
        File.WriteAllLines(FilePath, new[] { "address=" + Address, "key=" + Key }, new UTF8Encoding(false));
    }
}

static class ZtProtocol
{
    public const int DefaultPort = 8765;
}

class ZtNotifier : INotifier
{
    readonly ZtConfig c;
    public ZtNotifier(ZtConfig c) { this.c = c; }
    public string Name { get { return "zerotier"; } }
    public string Title { get { return "приёмник ZeroTier"; } }
    public bool Enabled { get { return c.IsSet; } }
    public bool WantsCrit { get { return true; } }
    public bool WantsCrash { get { return true; } }
    public int MinIntervalSec { get { return 10; } }

    public void SendText(string text) { Post("event", null, Encoding.UTF8.GetBytes(text), 15000); }

    public void SendFile(string path, string caption)
    {
        // Подпись идёт в заголовке в base64: кириллица в адресе запроса декодируется по-разному.
        var h = new System.Collections.Generic.Dictionary<string, string>();
        h["X-HW-Name"] = Path.GetFileName(path);
        h["X-HW-Caption"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Trim(caption, 1500)));
        Post("upload", h, File.ReadAllBytes(path), 120000);
    }

    public void Heartbeat(string status) { Post("heartbeat", null, Encoding.UTF8.GetBytes(status), 10000); }

    /// <summary>Проверка связи: вернёт версию приёмника.</summary>
    public string Ping()
    {
        return Post("ping", null, new byte[0], 8000);
    }

    string Post(string path, System.Collections.Generic.Dictionary<string, string> extra, byte[] body, int timeoutMs)
    {
        var req = (HttpWebRequest)WebRequest.Create(c.BaseUrl + path);
        req.Method = "POST";
        req.Proxy = null; // ZeroTier — прямой адрес, системный прокси тут только мешает
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.ContentType = "application/octet-stream";
        if (extra != null) foreach (var kv in extra) req.Headers[kv.Key] = kv.Value;
        req.UserAgent = "HWMonitor/" + Program.VersionText;
        req.Headers["X-HW-Key"] = c.Key;
        req.Headers["X-HW-Machine"] = Environment.MachineName;
        req.Headers["X-HW-Version"] = Program.VersionText;
        req.ContentLength = body.Length;
        try
        {
            using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }
        catch (WebException ex)
        {
            var r = ex.Response as HttpWebResponse;
            if (r != null && r.StatusCode == HttpStatusCode.Forbidden) throw new Exception("приёмник отклонил ключ доступа");
            if (r != null) throw new Exception("приёмник ответил ошибкой " + (int)r.StatusCode);
            throw new Exception("нет связи с приёмником " + c.Address + " (" + ex.Status + ")");
        }
    }

    static string Trim(string s, int max) { return s.Length <= max ? s : s.Substring(0, max); }
}
