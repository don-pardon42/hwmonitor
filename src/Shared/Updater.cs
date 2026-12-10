// Автообновление через GitHub Releases с проверкой SHA256. Общее для HWMonitor и HWReceiver.
using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

static class Updater
{
    public const string Repo = "don-pardon42/hwmonitor";

    /// <summary>Имя exe в релизе (HWMonitor.exe или HWReceiver.exe).</summary>
    public static string AssetName;
    /// <summary>Куда установлена программа; этот файл и подменяется.</summary>
    public static string TargetPath;

    public class Release
    {
        public Version Version;
        public string Tag;
    }

    public static Version Current { get { return Assembly.GetExecutingAssembly().GetName().Version; } }

    public static string VersionText
    {
        get { Version v = Current; return v.Major + "." + v.Minor + "." + v.Build; }
    }

    static WebClient Client()
    {
        var wc = new WebClient();
        wc.Encoding = Encoding.UTF8;
        wc.Headers[HttpRequestHeader.UserAgent] = Path.GetFileNameWithoutExtension(AssetName) + "/" + VersionText;
        return wc;
    }

    /// <summary>Последний релиз на GitHub или null, если релизов нет.</summary>
    public static Release GetLatest()
    {
        string json;
        using (var wc = Client())
        {
            wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
            try { json = wc.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest"); }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r != null && r.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }
        }
        Match m = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?(\\d+)\\.(\\d+)\\.(\\d+)\"");
        if (!m.Success) return null;
        var rel = new Release();
        rel.Version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0);
        rel.Tag = "v" + m.Groups[1].Value + "." + m.Groups[2].Value + "." + m.Groups[3].Value;
        return rel;
    }

    /// <summary>Скачивает exe релиза рядом с текущим и сверяет SHA256 с опубликованным.</summary>
    public static string Download(Release rel)
    {
        string baseUrl = "https://github.com/" + Repo + "/releases/download/" + rel.Tag + "/";
        string newPath = TargetPath + ".new";
        string expected;
        using (var wc = Client())
        {
            expected = wc.DownloadString(baseUrl + AssetName + ".sha256").Trim().Split(' ', '\t')[0].ToLowerInvariant();
            if (!Regex.IsMatch(expected, "^[0-9a-f]{64}$")) throw new Exception("в релизе нет корректной контрольной суммы");
            wc.DownloadFile(baseUrl + AssetName, newPath);
        }
        string actual = Sha256(newPath);
        if (actual != expected)
        {
            try { File.Delete(newPath); } catch { }
            throw new Exception("контрольная сумма скачанного файла не совпала");
        }
        return newPath;
    }

    /// <summary>Подменяет запущенный exe новым (переименовать запущенный файл Windows разрешает).</summary>
    public static void Apply(string newPath)
    {
        string old = TargetPath + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(TargetPath, old);
        try { File.Move(newPath, TargetPath); }
        catch { File.Move(old, TargetPath); throw; }
    }

    public static void CleanupOld()
    {
        try { File.Delete(TargetPath + ".old"); } catch { }
        try { File.Delete(TargetPath + ".new"); } catch { }
    }

    static string Sha256(string path)
    {
        using (var s = File.OpenRead(path))
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
    }
}
