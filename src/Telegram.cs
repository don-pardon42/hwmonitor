// Отправка сообщений и файлов через Telegram Bot API (без сторонних библиотек).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;

class TgConfig
{
    public string Token = "";
    public string ChatId = "";
    public bool SendCrit = true;
    public bool SendCrash = true;

    public static string FilePath { get { return Path.Combine(Program.Root, "telegram.ini"); } }

    public bool IsSet { get { return Token.Length > 0 && ChatId.Length > 0; } }

    public static TgConfig Load()
    {
        var c = new TgConfig();
        try
        {
            if (!File.Exists(FilePath)) return c;
            foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                string k = line.Substring(0, i).Trim().ToLowerInvariant();
                string v = line.Substring(i + 1).Trim();
                if (k == "token") c.Token = v;
                else if (k == "chat_id") c.ChatId = v;
                else if (k == "send_crit") c.SendCrit = v != "0";
                else if (k == "send_crash") c.SendCrash = v != "0";
            }
        }
        catch { }
        return c;
    }

    public void Save()
    {
        Directory.CreateDirectory(Program.Root);
        File.WriteAllLines(FilePath, new[]
        {
            "token=" + Token,
            "chat_id=" + ChatId,
            "send_crit=" + (SendCrit ? "1" : "0"),
            "send_crash=" + (SendCrash ? "1" : "0")
        }, new UTF8Encoding(false));
    }
}

static class Telegram
{
    static string Url(TgConfig c, string method) { return "https://api.telegram.org/bot" + c.Token + "/" + method; }

    static WebClient Client()
    {
        var wc = new WebClient();
        wc.Encoding = Encoding.UTF8;
        wc.Headers[HttpRequestHeader.UserAgent] = "HWMonitor/" + Program.VersionText;
        return wc;
    }

    public static void SendMessage(TgConfig c, string text)
    {
        if (text.Length > 4000) text = text.Substring(0, 3990) + "\n…";
        using (var wc = Client())
        {
            wc.Headers[HttpRequestHeader.ContentType] = "application/x-www-form-urlencoded";
            Call(() => wc.UploadString(Url(c, "sendMessage"),
                "chat_id=" + Uri.EscapeDataString(c.ChatId) + "&text=" + Uri.EscapeDataString(text)));
        }
    }

    public static void SendDocument(TgConfig c, string filePath, string caption)
    {
        if (caption.Length > 1000) caption = caption.Substring(0, 990) + "\n…";
        string boundary = "----hwmon" + Guid.NewGuid().ToString("N");
        var body = new MemoryStream();
        Action<string> w = s => { byte[] b = Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); };
        w("--" + boundary + "\r\nContent-Disposition: form-data; name=\"chat_id\"\r\n\r\n" + c.ChatId + "\r\n");
        w("--" + boundary + "\r\nContent-Disposition: form-data; name=\"caption\"\r\n\r\n" + caption + "\r\n");
        w("--" + boundary + "\r\nContent-Disposition: form-data; name=\"document\"; filename=\"" + Path.GetFileName(filePath) +
          "\"\r\nContent-Type: application/octet-stream\r\n\r\n");
        byte[] file = File.ReadAllBytes(filePath);
        body.Write(file, 0, file.Length);
        w("\r\n--" + boundary + "--\r\n");
        using (var wc = Client())
        {
            wc.Headers[HttpRequestHeader.ContentType] = "multipart/form-data; boundary=" + boundary;
            Call(() => wc.UploadData(Url(c, "sendDocument"), "POST", body.ToArray()));
        }
    }

    /// <summary>chat_id последнего, кто написал боту (нужно сначала отправить боту /start).</summary>
    public static string FindChatId(string token)
    {
        string json = null;
        var c = new TgConfig();
        c.Token = token;
        using (var wc = Client())
            Call(() => json = wc.DownloadString(Url(c, "getUpdates")));
        var ms = System.Text.RegularExpressions.Regex.Matches(json, "\"chat\"\\s*:\\s*\\{\\s*\"id\"\\s*:\\s*(-?\\d+)");
        return ms.Count > 0 ? ms[ms.Count - 1].Groups[1].Value : null;
    }

    /// <summary>Превращает ошибку Telegram (400/401/403) в понятный текст.</summary>
    static void Call(Action a)
    {
        try { a(); }
        catch (WebException ex)
        {
            string desc = null;
            try
            {
                if (ex.Response != null)
                    using (var sr = new StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8))
                    {
                        string json = sr.ReadToEnd();
                        var m = System.Text.RegularExpressions.Regex.Match(json, "\"description\"\\s*:\\s*\"([^\"]*)\"");
                        if (m.Success) desc = m.Groups[1].Value;
                    }
            }
            catch { }
            throw new Exception(desc != null ? "Telegram: " + desc : "нет связи с Telegram (" + ex.Message + ")");
        }
    }

    /// <summary>Собирает zip с логами за последние дни и отчётами о сбоях.</summary>
    public static string BuildLogZip(int days, string extraFile)
    {
        string zipPath = Path.Combine(Path.GetTempPath(),
            "HWMonitor_" + Environment.MachineName + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".zip");
        DateTime since = DateTime.Now.Date.AddDays(-(days - 1));
        var files = new List<KeyValuePair<string, string>>(); // путь -> имя в архиве
        string logs = Path.Combine(Program.Root, "logs");
        string crashes = Path.Combine(Program.Root, "crashes");
        if (Directory.Exists(logs))
            foreach (string f in Directory.GetFiles(logs))
                if (File.GetLastWriteTime(f) >= since) files.Add(new KeyValuePair<string, string>(f, "logs/" + Path.GetFileName(f)));
        if (Directory.Exists(crashes))
            foreach (string f in Directory.GetFiles(crashes, "*.txt"))
                if (File.GetLastWriteTime(f) >= DateTime.Now.AddDays(-14)) files.Add(new KeyValuePair<string, string>(f, "crashes/" + Path.GetFileName(f)));
        string status = Path.Combine(Program.Root, "status.txt");
        if (File.Exists(status)) files.Add(new KeyValuePair<string, string>(status, "status.txt"));
        if (extraFile != null && File.Exists(extraFile) && !files.Exists(p => p.Key == extraFile))
            files.Add(new KeyValuePair<string, string>(extraFile, Path.GetFileName(extraFile)));

        using (var fs = new FileStream(zipPath, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var p in files)
            {
                try
                {
                    // Файлы могут быть открыты монитором на запись, поэтому читаем с общим доступом.
                    using (var src = new FileStream(p.Key, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var dst = zip.CreateEntry(p.Value, CompressionLevel.Optimal).Open())
                        src.CopyTo(dst);
                }
                catch { }
            }
        }
        return zipPath;
    }
}
