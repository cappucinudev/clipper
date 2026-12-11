// Clipper: trim, compress and GIF videos with ffmpeg.
// C# 5 / .NET Framework 4. Built by build.ps1 with the csc.exe that ships with Windows.
// The exe runs a small HTTP server on localhost and shows ui/index.html in an Edge app window.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class App
{
    static string DataDir, SettingsFile, PortFile, TempDir, Ffmpeg, Ffprobe, Token, ExeDir, YtDlp, Node;
    static int Port;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    static readonly object Gate = new object();
    static readonly Queue<string> Pending = new Queue<string>();
    static Process Edge;
    static DateTime LastPing = DateTime.Now;

    // Current ffmpeg job.
    static Process Job;
    static bool JobCancel;
    static string JobState = "idle", JobError = "", JobOut = "";
    static double JobDone, JobTotal, JobPassOffset;

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);

    [STAThread]
    static void Main(string[] args)
    {
        ExeDir = AppDomain.CurrentDomain.BaseDirectory;
        DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clipper");
        Directory.CreateDirectory(DataDir);
        SettingsFile = Path.Combine(DataDir, "settings.json");
        PortFile = Path.Combine(DataDir, "port.txt");
        TempDir = Path.Combine(Path.GetTempPath(), "Clipper");
        Directory.CreateDirectory(TempDir);
        string arg = args.Length > 0 ? args[0] : null;

        bool first;
        var mutex = new Mutex(true, "Local\\Clipper-single-instance", out first);
        if (!first)
        {
            // Already running: hand the file to that window.
            try
            {
                var lines = File.ReadAllLines(PortFile);
                using (var wc = new WebClient())
                {
                    wc.Encoding = Encoding.UTF8;
                    wc.Headers["X-Token"] = lines[1];
                    wc.UploadString("http://localhost:" + lines[0] + "/api/push", arg ?? "");
                }
            }
            catch { }
            return;
        }

        if (arg != null) Pending.Enqueue(Path.GetFullPath(arg));
        FindFfmpeg();
        Token = Guid.NewGuid().ToString("N");

        var listener = StartListener();
        File.WriteAllLines(PortFile, new[] { Port.ToString(), Token });
        new Thread(() =>
        {
            while (true)
            {
                try { var c = listener.GetContext(); new Thread(() => Handle(c)) { IsBackground = true }.Start(); }
                catch { break; }
            }
        }) { IsBackground = true }.Start();

        string url = "http://localhost:" + Port + "/?t=" + Token;
        string edge = FindEdge();
        if (edge != null)
        {
            string profile = Path.Combine(DataDir, "window");
            Edge = Process.Start(new ProcessStartInfo(edge,
                "--app=\"" + url + "\" --user-data-dir=\"" + profile + "\" --window-size=1240,800 " +
                "--no-first-run --no-default-browser-check --disable-extensions --disable-sync " +
                "--disable-background-networking --disable-component-update --disable-default-apps " +
                "--renderer-process-limit=1 --disable-features=Translate,msEdgeSidebarV2,msShoppingExp,msEdgeCollections,EdgeCollections,AutofillServerCommunication"));
            Edge.WaitForExit();
            // Edge may hand the window to an Edge process that was already running with this profile,
            // so the one we started exits at once. Stay up while any Edge process uses Clipper's profile.
            Thread.Sleep(3000);
            while (WindowPids().Count > 0 || (DateTime.Now - LastPing).TotalSeconds < 20) Thread.Sleep(4000);
        }
        else
        {
            // No Edge: the default browser shows the page. Background tabs ping as slowly as once a minute.
            Process.Start(url);
            while ((DateTime.Now - LastPing).TotalSeconds < 150) Thread.Sleep(5000);
        }

        KillJob();
        try { File.Delete(PortFile); } catch { }
        GC.KeepAlive(mutex);
    }

    static HttpListener StartListener()
    {
        for (int p = 47950; p < 48050; p++)
        {
            var l = new HttpListener();
            l.Prefixes.Add("http://localhost:" + p + "/");
            try
            {
                l.IgnoreWriteExceptions = true;
                l.Start();
                try
                {
                    l.TimeoutManager.IdleConnection = TimeSpan.FromSeconds(20);
                    l.TimeoutManager.MinSendBytesPerSecond = 4096;
                }
                catch { }
                Port = p;
                return l;
            }
            catch { l.Close(); }
        }
        throw new Exception("No free port");
    }

    static string FindEdge()
    {
        foreach (var env in new[] { "ProgramFiles(x86)", "ProgramFiles", "LOCALAPPDATA" })
        {
            var b = Environment.GetEnvironmentVariable(env);
            if (b == null) continue;
            var p = Path.Combine(b, @"Microsoft\Edge\Application\msedge.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    static void FindFfmpeg()
    {
        var dirs = new List<string> { ExeDir, Path.Combine(ExeDir, "ffmpeg") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links"));
        try
        {
            var pk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
            foreach (var d in Directory.GetDirectories(pk, "*FFmpeg*"))
                foreach (var f in Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories)) dirs.Add(Path.GetDirectoryName(f));
        }
        catch { }
        try
        {
            var pk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
            foreach (var d in Directory.GetDirectories(pk, "yt-dlp*")) dirs.Add(d);
        }
        catch { }
        foreach (var d in dirs)
        {
            try
            {
                if (d.Trim() == "") continue;
                var f = Path.Combine(d.Trim(), "ffmpeg.exe");
                var p = Path.Combine(d.Trim(), "ffprobe.exe");
                if (Ffmpeg == null && File.Exists(f) && File.Exists(p)) { Ffmpeg = f; Ffprobe = p; }
                var y = Path.Combine(d.Trim(), "yt-dlp.exe");
                if (YtDlp == null && File.Exists(y)) YtDlp = y;
                var n = Path.Combine(d.Trim(), "node.exe");
                if (Node == null && File.Exists(n)) Node = n;
            }
            catch { }
        }
    }

    // ---------- HTTP ----------

    static void Handle(HttpListenerContext c)
    {
        var req = c.Request;
        var res = c.Response;
        string path = req.Url.AbsolutePath;
        try
        {
            if (path == "/" || path == "/index.html") { SendBytes(res, "text/html; charset=utf-8", Page()); return; }
            if (path == "/icon.png") { SendBytes(res, "image/png", Resource("icon.png")); return; }
            if (req.QueryString["t"] != Token && req.Headers["X-Token"] != Token) { res.StatusCode = 403; res.Close(); return; }
            var q = req.QueryString;
            switch (path)
            {
                case "/media": Media(req, res, q["path"]); return;
                case "/api/ping": LastPing = DateTime.Now; SendJson(res, new { ok = true }); return;
                case "/api/init":
                    SendJson(res, new
                    {
                        ffmpeg = Ffmpeg != null,
                        ytdlp = YtDlp != null,
                        videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                        downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                        temp = TempDir,
                        settings = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile) : "{}"
                    });
                    return;
                case "/api/push":
                    {
                        var p = Body(req).Trim();
                        lock (Gate) if (p != "") Pending.Enqueue(p);
                        FocusWindow();
                        SendJson(res, new { ok = true });
                        return;
                    }
                case "/api/pending":
                    {
                        string p = null;
                        lock (Gate) if (Pending.Count > 0) p = Pending.Dequeue();
                        SendJson(res, new { path = p });
                        return;
                    }
                case "/api/settings":
                    if (req.HttpMethod == "POST") File.WriteAllText(SettingsFile, Body(req));
                    SendJson(res, new { ok = true });
                    return;
                case "/api/open":
                    {
                        string picked = null;
                        OnSta(() =>
                        {
                            using (var owner = Owner())
                            using (var d = new OpenFileDialog())
                            {
                                d.Title = "Open a video";
                                d.Filter = "Videos|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.m4v;*.wmv;*.flv;*.gif;*.mpg;*.mpeg;*.ts;*.3gp|All files|*.*";
                                if (q["dir"] != null && Directory.Exists(q["dir"])) d.InitialDirectory = q["dir"];
                                if (d.ShowDialog(owner) == DialogResult.OK) picked = d.FileName;
                            }
                        });
                        SendJson(res, new { path = picked });
                        return;
                    }
                case "/api/saveas":
                    {
                        string picked = null;
                        OnSta(() =>
                        {
                            using (var owner = Owner())
                            using (var d = new SaveFileDialog())
                            {
                                d.Title = "Choose where to save";
                                string ext = Path.GetExtension(q["name"] ?? ".mp4");
                                d.Filter = (ext == ".gif" ? "GIF|*.gif" : "MP4 video|*.mp4") + "|All files|*.*";
                                d.FileName = q["name"];
                                if (q["dir"] != null && Directory.Exists(q["dir"])) d.InitialDirectory = q["dir"];
                                if (d.ShowDialog(owner) == DialogResult.OK) picked = d.FileName;
                            }
                        });
                        SendJson(res, new { path = picked });
                        return;
                    }
                case "/api/probe":
                    {
                        var r = RunCapture(Ffprobe, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", q["path"] });
                        var f = new FileInfo(q["path"]);
                        SendJson(res, new { probe = r, size = f.Exists ? f.Length : 0 });
                        return;
                    }
                case "/api/locate": SendJson(res, new { path = Locate(q["name"], long.Parse(q["size"] ?? "0")) }); return;
                case "/api/upload":
                    {
                        var dest = Path.Combine(TempDir, Path.GetFileName(q["name"]));
                        using (var o = File.Create(dest)) req.InputStream.CopyTo(o);
                        SendJson(res, new { path = dest });
                        return;
                    }
                case "/api/unique": SendJson(res, new { path = Unique(q["path"]) }); return;
                case "/api/run": Run(Body(req)); SendJson(res, new { ok = true }); return;
                case "/api/progress":
                    lock (Gate)
                    {
                        long size = 0;
                        try { if (JobOut != "" && File.Exists(JobOut)) size = new FileInfo(JobOut).Length; } catch { }
                        SendJson(res, new { state = JobState, done = JobDone, total = JobTotal, error = JobError, output = JobOut, size = size });
                    }
                    return;
                case "/api/cancel": JobCancel = true; KillJob(); SendJson(res, new { ok = true }); return;
                case "/api/reveal":
                    Process.Start("explorer.exe", "/select,\"" + q["path"] + "\"");
                    SendJson(res, new { ok = true });
                    return;
                case "/api/launch": Process.Start(q["path"]); SendJson(res, new { ok = true }); return;
                case "/api/x":
                    {
                        // Public tweet data from X's embed endpoint. No login, no API key.
                        long id;
                        if (!long.TryParse(q["id"], out id)) throw new Exception("Not a tweet link");
                        var u = "https://cdn.syndication.twimg.com/tweet-result?id=" + id + "&lang=en&token=" + Uri.EscapeDataString(q["token"] ?? "a");
                        string body;
                        try { using (var wc = Web()) body = wc.DownloadString(u); }
                        catch (WebException) { throw new Exception("Couldn't load that post. It may be private, deleted, or age-restricted."); }
                        SendBytes(res, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body));
                        return;
                    }
                case "/api/fetch": Fetch(Body(req)); SendJson(res, new { ok = true }); return;
                case "/api/linkinfo":
                    {
                        if (YtDlp == null) throw new Exception("yt-dlp not found. Install it with: winget install yt-dlp.yt-dlp");
                        var a = YtArgs();
                        a.AddRange(new[] { "--skip-download", "--print", "%(.{title,duration,uploader,thumbnail,extractor_key,id,width,height})j", "--", q["url"] });
                        var outp = RunCapture(YtDlp, a.ToArray()).Trim();
                        if (!outp.StartsWith("{")) throw new Exception("Couldn't read that link. It may be private, removed, or not a video.");
                        SendBytes(res, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(outp));
                        return;
                    }
                case "/api/ytdl": YtDownload(Body(req)); SendJson(res, new { ok = true }); return;
            }
            res.StatusCode = 404; res.Close();
        }
        catch (Exception e)
        {
            try { res.StatusCode = 500; SendBytes(res, "text/plain", Encoding.UTF8.GetBytes(e.Message)); } catch { }
        }
    }

    static byte[] Page()
    {
        // Dev: a ui/index.html next to the exe wins, so the page can change without a rebuild.
        foreach (var p in new[] { Path.Combine(ExeDir, "ui\\index.html"), Path.Combine(ExeDir, "..\\ui\\index.html") })
            if (File.Exists(p)) return File.ReadAllBytes(p);
        return Resource("index.html");
    }

    static byte[] Resource(string name)
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
    }

    static string Body(HttpListenerRequest r)
    {
        using (var s = new StreamReader(r.InputStream, Encoding.UTF8)) return s.ReadToEnd();
    }

    static void SendJson(HttpListenerResponse res, object o)
    {
        SendBytes(res, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Json.Serialize(o)));
    }

    static void SendBytes(HttpListenerResponse res, string type, byte[] b)
    {
        res.ContentType = type;
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = b.Length;
        res.OutputStream.Write(b, 0, b.Length);
        res.Close();
    }

    // Streams a local file with Range support so the <video> preview can seek.
    static void Media(HttpListenerRequest req, HttpListenerResponse res, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var types = new Dictionary<string, string> {
            { ".mp4", "video/mp4" }, { ".m4v", "video/mp4" }, { ".mov", "video/mp4" }, { ".webm", "video/webm" },
            { ".mkv", "video/webm" }, { ".gif", "image/gif" }, { ".ogg", "video/ogg" } };
        string type;
        if (!types.TryGetValue(ext, out type)) type = "application/octet-stream";
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long len = fs.Length, start = 0, end = len - 1;
            var range = req.Headers["Range"];
            res.ContentType = type;
            res.Headers["Accept-Ranges"] = "bytes";
            if (range != null && range.StartsWith("bytes="))
            {
                var parts = range.Substring(6).Split('-');
                if (parts[0] != "") start = long.Parse(parts[0]);
                if (parts.Length > 1 && parts[1] != "") end = Math.Min(long.Parse(parts[1]), len - 1);
                end = Math.Min(end, start + (4L << 20) - 1);
                if (start >= len) { res.StatusCode = 416; res.Headers["Content-Range"] = "bytes */" + len; res.Close(); return; }
                res.StatusCode = 206;
                res.Headers["Content-Range"] = "bytes " + start + "-" + end + "/" + len;
            }
            res.ContentLength64 = end - start + 1;
            fs.Position = start;
            var buf = new byte[1 << 16];
            long left = end - start + 1;
            try
            {
                while (left > 0)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n <= 0) break;
                    res.OutputStream.Write(buf, 0, n);
                    left -= n;
                }
            }
            catch { }
            try { res.Close(); } catch { }
        }
    }

    // A file dropped into the window has no path. Look for it by name and size in the usual places.
    static string Locate(string name, long size)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> {
            Path.Combine(home, "Downloads"), Path.Combine(home, "Desktop"), Path.Combine(home, "Videos"),
            Path.Combine(home, "Documents"), Path.Combine(home, "Pictures"), Path.Combine(home, "OneDrive"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in roots)
        {
            var hit = Search(r, name, size, 4, seen);
            if (hit != null) return hit;
        }
        return null;
    }

    static string Search(string dir, string name, long size, int depth, HashSet<string> seen)
    {
        if (depth < 0 || !Directory.Exists(dir) || !seen.Add(dir)) return null;
        try
        {
            var f = Path.Combine(dir, name);
            if (File.Exists(f) && new FileInfo(f).Length == size) return f;
            foreach (var d in Directory.GetDirectories(dir))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith(".") || n == "node_modules" || n == "AppData") continue;
                var hit = Search(d, name, size, depth - 1, seen);
                if (hit != null) return hit;
            }
        }
        catch { }
        return null;
    }

    static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var p = Path.Combine(dir, stem + " (" + i + ")" + ext);
            if (!File.Exists(p)) return p;
        }
    }

    // ---------- Dialogs ----------

    static void OnSta(Action a)
    {
        var t = new Thread(() => { try { a(); } catch { } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    // A hidden topmost form so dialogs open in front of the app window.
    static Form Owner()
    {
        var f = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen, Width = 1, Height = 1 };
        f.Show();
        f.Activate();
        return f;
    }

    // Ids of the Edge processes running Clipper's own window profile.
    static List<int> WindowPids()
    {
        var ids = new List<int>();
        try
        {
            using (var s = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId FROM Win32_Process WHERE Name='msedge.exe' AND CommandLine LIKE '%Clipper\\\\window%'"))
                foreach (System.Management.ManagementObject o in s.Get())
                    using (o) ids.Add(Convert.ToInt32(o["ProcessId"]));
        }
        catch { ids.Add(-1); } // If WMI fails, assume the window is still open.
        return ids;
    }

    static void FocusWindow()
    {
        try
        {
            foreach (var id in WindowPids())
            {
                if (id <= 0) continue;
                IntPtr h;
                using (var p = Process.GetProcessById(id)) h = p.MainWindowHandle;
                if (h == IntPtr.Zero) continue;
                if (IsIconic(h)) ShowWindow(h, 9);
                SetForegroundWindow(h);
                return;
            }
        }
        catch { }
    }

    // ---------- ffmpeg ----------

    static string Quote(string a)
    {
        if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
        var sb = new StringBuilder("\"");
        int bs = 0;
        foreach (char ch in a)
        {
            if (ch == '\\') { bs++; continue; }
            if (ch == '"') { sb.Append('\\', bs * 2 + 1); sb.Append('"'); bs = 0; continue; }
            sb.Append('\\', bs); bs = 0; sb.Append(ch);
        }
        sb.Append('\\', bs * 2).Append('"');
        return sb.ToString();
    }

    static string Join(IEnumerable<string> args) { return string.Join(" ", args.Select(Quote)); }

    static string RunCapture(string exe, string[] args)
    {
        if (exe == null) throw new Exception("ffmpeg not found");
        using (var p = Process.Start(new ProcessStartInfo(exe, Join(args))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        }))
        {
            p.ErrorDataReceived += (s, e) => { };
            p.BeginErrorReadLine();
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } throw new Exception("Timed out"); }
            p.WaitForExit();
            return read.Result;
        }
    }

    // Body: { passes: [[args...], ...], output: "path", total: seconds-per-pass }
    static void Run(string body)
    {
        var spec = Json.Deserialize<Dictionary<string, object>>(body);
        var passes = ((System.Collections.ArrayList)spec["passes"]).Cast<System.Collections.ArrayList>()
            .Select(a => a.Cast<object>().Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToList();
        string output = (string)spec["output"];
        double total = Convert.ToDouble(spec["total"], System.Globalization.CultureInfo.InvariantCulture);
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Already exporting");
            if (JobState == "running") throw new Exception("Already exporting");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Already exporting");
            JobState = "running"; JobError = ""; JobOut = output; JobDone = 0; JobTotal = total * passes.Count; JobCancel = false;
        }
        new Thread(() =>
        {
            var tail = new Queue<string>();
            try
            {
                for (int i = 0; i < passes.Count; i++)
                {
                    JobPassOffset = total * i;
                    var args = new List<string> { "-hide_banner", "-y", "-nostats", "-progress", "pipe:1" };
                    args.AddRange(passes[i]);
                    var p = new Process
                    {
                        StartInfo = new ProcessStartInfo(Ffmpeg, Join(args))
                        {
                            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                            RedirectStandardError = true, WorkingDirectory = TempDir
                        }
                    };
                    p.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data == null) return;
                        lock (tail) { tail.Enqueue(e.Data); if (tail.Count > 12) tail.Dequeue(); }
                    };
                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null || !e.Data.StartsWith("out_time_us=")) return;
                        long us;
                        if (long.TryParse(e.Data.Substring(12), out us)) JobDone = JobPassOffset + us / 1e6;
                    };
                    lock (Gate) Job = p;
                    p.Start();
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();
                    p.WaitForExit();
                    int code = p.ExitCode;
                    p.Dispose();
                    lock (Gate) Job = null;
                    if (JobCancel) throw new OperationCanceledException();
                    if (code != 0)
                    {
                        lock (tail) throw new Exception(string.Join("\n", tail.Where(l => !l.StartsWith("  ")).ToArray()));
                    }
                }
                lock (Gate) { JobDone = JobTotal; JobState = "done"; Job = null; }
            }
            catch (OperationCanceledException)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) { JobState = "cancelled"; Job = null; }
            }
            catch (Exception e)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) { JobState = "error"; JobError = e.Message; Job = null; }
            }
        }) { IsBackground = true }.Start();
    }

    static WebClient Web()
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        var wc = new WebClient { Encoding = Encoding.UTF8 };
        wc.Headers["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
        return wc;
    }

    // Body: { url: "https://video.twimg.com/...", output: "path" }. Progress uses the job fields, in bytes.
    static void Fetch(string body)
    {
        var spec = Json.Deserialize<Dictionary<string, object>>(body);
        var url = new Uri((string)spec["url"]);
        if (url.Scheme != "https" || !(url.Host == "video.twimg.com" || url.Host == "pbs.twimg.com"))
            throw new Exception("Only X media links can be downloaded");
        string output = (string)spec["output"];
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Busy");
            if (JobState == "running") throw new Exception("Busy");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Busy");
            JobState = "running"; JobError = ""; JobOut = output; JobDone = 0; JobTotal = 0; JobCancel = false;
        }
        new Thread(() =>
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                var rq = (HttpWebRequest)WebRequest.Create(url);
                rq.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                using (var rs = rq.GetResponse())
                using (var s = rs.GetResponseStream())
                using (var o = File.Create(output))
                {
                    JobTotal = rs.ContentLength > 0 ? rs.ContentLength : 0;
                    var buf = new byte[1 << 16];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (JobCancel) throw new OperationCanceledException();
                        o.Write(buf, 0, n);
                        JobDone += n;
                    }
                }
                lock (Gate) { JobTotal = JobDone; JobState = "done"; }
            }
            catch (OperationCanceledException)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) JobState = "cancelled";
            }
            catch (Exception e)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) { JobState = "error"; JobError = "Download failed: " + e.Message; }
            }
        }) { IsBackground = true }.Start();
    }

    static List<string> YtArgs()
    {
        var a = new List<string> { "--no-playlist", "--no-warnings", "--newline", "--no-colors" };
        // YouTube needs a JavaScript runtime for its player checks; node works if installed.
        if (Node != null) { a.Add("--js-runtimes"); a.Add("node:" + Node); }
        if (Ffmpeg != null) { a.Add("--ffmpeg-location"); a.Add(Path.GetDirectoryName(Ffmpeg)); }
        return a;
    }

    // Body: { url, output }. Downloads with yt-dlp (YouTube, TikTok, ...): H.264 up to 1080p so it previews and edits everywhere.
    static void YtDownload(string body)
    {
        if (YtDlp == null) throw new Exception("yt-dlp not found. Install it with: winget install yt-dlp.yt-dlp");
        var spec = Json.Deserialize<Dictionary<string, object>>(body);
        string url = (string)spec["url"], output = (string)spec["output"];
        if (!Regex.IsMatch(url, "^https?://", RegexOptions.IgnoreCase)) throw new Exception("Not a link");
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Busy");
            if (JobState == "running") throw new Exception("Busy");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        lock (Gate)
        {
            if (JobState == "running") throw new Exception("Busy");
            JobState = "running"; JobError = ""; JobOut = output; JobDone = 0; JobTotal = 0; JobCancel = false;
        }
        var a = YtArgs();
        a.AddRange(new[] {
            "-f", "bv*[vcodec^=avc1][height<=1080]+ba[ext=m4a]/b[ext=mp4][vcodec^=avc1]/bv*[height<=1080]+ba/b",
            "--merge-output-format", "mp4", "--remux-video", "mp4",
            "--progress-template", "download:P %(progress.downloaded_bytes)s %(progress.total_bytes,progress.total_bytes_estimate)s",
            "-o", output.Replace("%", "%%"), "--", url });
        new Thread(() =>
        {
            var tail = new Queue<string>();
            try
            {
                var p = new Process
                {
                    StartInfo = new ProcessStartInfo(YtDlp, Join(a))
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        RedirectStandardError = true, WorkingDirectory = TempDir
                    }
                };
                double baseBytes = 0, lastDone = 0, lastTotal = 0;
                DataReceivedEventHandler onLine = (s, e) =>
                {
                    if (e.Data == null) return;
                    if (e.Data.StartsWith("P "))
                    {
                        var parts = e.Data.Split(' ');
                        double d, t;
                        if (parts.Length < 3 || !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return;
                        double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out t);
                        // Video and audio download one after the other: keep a running total.
                        if (d < lastDone) baseBytes += lastTotal;
                        lastDone = d; lastTotal = Math.Max(t, d);
                        JobDone = baseBytes + d; JobTotal = baseBytes + lastTotal;
                        return;
                    }
                    lock (tail) { tail.Enqueue(e.Data); if (tail.Count > 8) tail.Dequeue(); }
                };
                p.OutputDataReceived += onLine;
                p.ErrorDataReceived += onLine;
                lock (Gate) Job = p;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                int code = p.ExitCode;
                p.Dispose();
                lock (Gate) Job = null;
                if (JobCancel) throw new OperationCanceledException();
                if (code != 0 || !File.Exists(output))
                    lock (tail) throw new Exception(string.Join("\n", tail.Where(l => l.Contains("ERROR")).DefaultIfEmpty(tail.LastOrDefault() ?? "unknown error").ToArray()));
                lock (Gate) { JobTotal = JobDone; JobState = "done"; Job = null; }
            }
            catch (OperationCanceledException)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) { JobState = "cancelled"; Job = null; }
            }
            catch (Exception e)
            {
                try { File.Delete(output); } catch { }
                lock (Gate) { JobState = "error"; JobError = "Download failed: " + e.Message; Job = null; }
            }
        }) { IsBackground = true }.Start();
    }

    static void KillJob()
    {
        lock (Gate)
        {
            try { if (Job != null && !Job.HasExited) Job.Kill(); } catch { }
        }
    }
}
