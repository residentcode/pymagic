using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PyMagic.Server;

/// <summary>
/// The built-in web server of a project, as PyCharm's (localhost:63342): the project's files served as they are, at
/// http://127.0.0.1:PORT/&lt;path in the project&gt;, so a page's links, stylesheets, scripts and fetch() calls work as on a real server (a file://
/// page has no origin of its own). Started the first time a page is opened (Run or Open in browser of an .html file).
/// It listens on 127.0.0.1 only, on a port of its own: a page's scripts never reach the engine's /api (another origin), and the server only reads
/// files (GET and HEAD). A path outside the project, .git and the like, and .env files are not served.
/// With reload on, each HTML page is given a small script at its end (its lines keep their numbers) that reloads it when a file of the project
/// is saved (Reload page in browser: On save).
/// </summary>
public sealed class SiteServer : IDisposable
{
    static readonly ConcurrentDictionary<string, SiteServer> Servers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The server of a project folder, started if it is not running.</summary>
    public static SiteServer For(string root) => Servers.GetOrAdd(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), r => new SiteServer(r));

    /// <summary>Stops the servers (the engine is closing).</summary>
    public static void StopAll()
    {
        foreach (var s in Servers.Values) s.Dispose();
        Servers.Clear();
    }

    /// <summary>The address the page script and the events are at: a name no project of a person would have at its top.</summary>
    public const string Own = "/__pymagic/";
    const string ReloadScript = "(function () { if (!window.EventSource) return; var s = new EventSource('" + Own + "events');"
        + " s.onmessage = function (e) { if (e.data === 'reload') location.reload(); }; })();\n";

    /// <summary>Folders of the project that are not served: the version control's and the tools' own.</summary>
    static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase) { ".git", ".hg", ".svn", ".idea", ".vs", ".vscode", ".pymagic" };

    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".htm"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8", [".mjs"] = "text/javascript; charset=utf-8", [".cjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8", [".map"] = "application/json; charset=utf-8", [".webmanifest"] = "application/manifest+json",
        [".txt"] = "text/plain; charset=utf-8", [".md"] = "text/plain; charset=utf-8", [".xml"] = "application/xml", [".csv"] = "text/csv; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".avif"] = "image/avif", [".ico"] = "image/x-icon", [".bmp"] = "image/bmp",
        [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".otf"] = "font/otf", [".eot"] = "application/vnd.ms-fontobject",
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".ogg"] = "audio/ogg", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav",
        [".pdf"] = "application/pdf", [".wasm"] = "application/wasm", [".zip"] = "application/zip",
    };

    readonly string _root;
    readonly HttpListener _http = new();
    readonly List<HttpListenerResponse> _listeners = new();
    readonly FileSystemWatcher? _watcher;
    readonly Timer _debounce;
    bool _disposed;

    /// <summary>The project folder it serves.</summary>
    public string Root => _root;
    /// <summary>The port it listens on (127.0.0.1).</summary>
    public int Port { get; }
    /// <summary>Whether HTML pages reload when a file of the project is saved (Settings > Web browsers).</summary>
    public bool Reload { get; set; } = true;
    /// <summary>How many pages wait for a reload now (for tests and the status).</summary>
    public int Watching { get { lock (_listeners) return _listeners.Count; } }

    SiteServer(string root)
    {
        _root = root;
        Exception? last = null;
        // a free port, taken by the listener (another program may take one between the two: tried again)
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
            try
            {
                _http.Prefixes.Clear();
                _http.Prefixes.Add($"http://127.0.0.1:{port}/");
                _http.Prefixes.Add($"http://localhost:{port}/");
                _http.Start();
                Port = port;
                last = null;
                break;
            }
            catch (HttpListenerException e) { last = e; }
        }
        if (last != null) throw new ServiceException("The built-in web server could not start: " + last.Message);
        _debounce = new Timer(_ => Broadcast("reload"), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
            _watcher.Changed += Changed;
            _watcher.Created += Changed;
            _watcher.Deleted += Changed;
            _watcher.Renamed += Changed;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is ArgumentException or IOException or PlatformNotSupportedException) { _watcher = null; }
        var loop = new Thread(Serve) { IsBackground = true, Name = "PyMagic site server" };
        loop.Start();
    }

    /// <summary>The address of a file (or folder) of the project: its path's parts escaped, "/" between them.</summary>
    public string UrlFor(string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString);
        return $"http://127.0.0.1:{Port}/" + string.Join('/', parts);
    }

    void Changed(object sender, FileSystemEventArgs e)
    {
        // what the tools write (Git's index, PyMagic's own folder) and the packages' folders do not reload the page
        string rel = Path.GetRelativePath(_root, e.FullPath);
        var first = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        if (Hidden.Contains(first) || first.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || first.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) return;
        if (!Reload || Watching == 0) return;
        // a save is often several writes (a temporary file renamed): one reload, a moment after the last
        _debounce.Change(250, Timeout.Infinite);
    }

    /// <summary>Tells every page that waits for it to reload (or another message).</summary>
    public void Broadcast(string message)
    {
        byte[] data = Encoding.UTF8.GetBytes($"data: {message}\n\n");
        List<HttpListenerResponse> now;
        lock (_listeners) now = _listeners.ToList();
        foreach (var r in now)
        {
            try { r.OutputStream.Write(data); r.OutputStream.Flush(); }
            catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { Drop(r); }
        }
    }

    void Drop(HttpListenerResponse r)
    {
        lock (_listeners) _listeners.Remove(r);
        try { r.Abort(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
    }

    void Serve()
    {
        while (!_disposed)
        {
            HttpListenerContext c;
            try { c = _http.GetContext(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() =>
            {
                try { Answer(c); }
                catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { try { c.Response.Abort(); } catch (Exception) { } }
            });
        }
    }

    void Answer(HttpListenerContext c)
    {
        var req = c.Request;
        var res = c.Response;
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Cache-Control"] = "no-store";
        // only the names of this computer: a site whose own name is made to lead to 127.0.0.1 (DNS rebinding) is not answered with the files
        string host = req.Headers["Host"] ?? "";
        if (!host.Equals($"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase) && !host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase))
        { Status(res, 421, "This server answers only http://127.0.0.1:" + Port + "/."); return; }
        if (req.HttpMethod is not ("GET" or "HEAD")) { Status(res, 405, "Only GET and HEAD: the built-in server shows the project's files."); return; }
        string path = req.Url?.AbsolutePath ?? "/";
        if (path.StartsWith(Own, StringComparison.Ordinal))
        {
            OwnRequest(path[Own.Length..], res);
            return;
        }
        string relative;
        try { relative = Uri.UnescapeDataString(path).TrimStart('/'); }
        catch (UriFormatException) { Status(res, 400, "Not an address."); return; }
        if (Resolve(relative) is not { } full) { Status(res, 404, "Not found."); return; }
        if (Directory.Exists(full))
        {
            // a folder: its index.html, its address ending with "/" so that the page's relative links are the folder's
            if (!path.EndsWith('/')) { res.StatusCode = 301; res.RedirectLocation = path + "/" + req.Url?.Query; res.Close(); return; }
            string index = Path.Combine(full, "index.html");
            if (File.Exists(index)) { SendFile(index, req, res); return; }
            Listing(full, path, res);
            return;
        }
        if (!File.Exists(full)) { Status(res, 404, "Not found: " + relative); return; }
        SendFile(full, req, res);
    }

    /// <summary>The file or folder of the project a path names, or null when it is outside it or not served (.git, .env).</summary>
    public string? Resolve(string relative)
    {
        if (relative.Contains('\0') || relative.Contains(':')) return null;
        string full;
        try { full = Path.GetFullPath(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar))); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        string root = _root.TrimEnd(Path.DirectorySeparatorChar);
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var parts = Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar);
        if (parts.Any(p => Hidden.Contains(p))) return null;
        if (Path.GetFileName(full).StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return null;
        return full;
    }

    void SendFile(string full, HttpListenerRequest req, HttpListenerResponse res)
    {
        string ext = Path.GetExtension(full);
        res.ContentType = Types.TryGetValue(ext, out var t) ? t : "application/octet-stream";
        // anything but a page is streamed as it is (a video of the site is not read into memory)
        if (ext is not (".html" or ".htm"))
        {
            try
            {
                using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                res.ContentLength64 = file.Length;
                if (req.HttpMethod == "GET") file.CopyTo(res.OutputStream);
                res.Close();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { Status(res, 404, "Not readable: " + Path.GetFileName(full)); }
            return;
        }
        byte[] body;
        try { body = File.ReadAllBytes(full); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status(res, 404, "Not readable: " + Path.GetFileName(full)); return; }
        if (Reload && ext is ".html" or ".htm" && !IsUtf16(body))
            body = [.. body, .. Encoding.UTF8.GetBytes($"\n<script src=\"{Own}reload.js\"></script>\n")];
        res.ContentLength64 = body.Length;
        if (req.HttpMethod == "GET") res.OutputStream.Write(body);
        res.Close();
    }

    /// <summary>A page written in UTF-16 (a byte order mark of its own): the script is not added to it (its bytes would be read wrong).</summary>
    static bool IsUtf16(byte[] b) => b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF));

    void OwnRequest(string what, HttpListenerResponse res)
    {
        if (what == "reload.js")
        {
            byte[] js = Encoding.UTF8.GetBytes(ReloadScript);
            res.ContentType = "text/javascript; charset=utf-8";
            res.ContentLength64 = js.Length;
            res.OutputStream.Write(js);
            res.Close();
            return;
        }
        if (what == "events")
        {
            // the page's reload: an event stream kept open until the page goes
            res.ContentType = "text/event-stream";
            res.SendChunked = true;
            res.OutputStream.Write(Encoding.UTF8.GetBytes(": PyMagic reloads this page when a file of the project is saved\n\n"));
            res.OutputStream.Flush();
            lock (_listeners) _listeners.Add(res);
            return;
        }
        Status(res, 404, "Not found.");
    }

    /// <summary>A folder with no index.html: its files and folders, as links.</summary>
    void Listing(string full, string path, HttpListenerResponse res)
    {
        var sb = new StringBuilder("<!doctype html>\n<meta charset=\"utf-8\">\n<title>").Append(WebUtility.HtmlEncode(path)).Append("</title>\n<h1>")
            .Append(WebUtility.HtmlEncode(path)).Append("</h1>\n<ul>\n");
        if (path != "/") sb.Append("<li><a href=\"../\">../</a></li>\n");
        try
        {
            foreach (var d in Directory.GetDirectories(full).Select(Path.GetFileName).Where(n => n != null && !Hidden.Contains(n)).Order(StringComparer.OrdinalIgnoreCase))
                sb.Append("<li><a href=\"").Append(Uri.EscapeDataString(d!)).Append("/\">").Append(WebUtility.HtmlEncode(d)).Append("/</a></li>\n");
            foreach (var f in Directory.GetFiles(full).Select(Path.GetFileName).Where(n => n != null && !n.StartsWith(".env", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
                sb.Append("<li><a href=\"").Append(Uri.EscapeDataString(f!)).Append("\">").Append(WebUtility.HtmlEncode(f)).Append("</a></li>\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        sb.Append("</ul>\n");
        byte[] body = Encoding.UTF8.GetBytes(sb.ToString());
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = body.Length;
        res.OutputStream.Write(body);
        res.Close();
    }

    static void Status(HttpListenerResponse res, int code, string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text + "\n");
        res.StatusCode = code;
        res.ContentType = "text/plain; charset=utf-8";
        res.ContentLength64 = body.Length;
        res.OutputStream.Write(body);
        res.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher?.Dispose();
        _debounce.Dispose();
        List<HttpListenerResponse> now;
        lock (_listeners) { now = _listeners.ToList(); _listeners.Clear(); }
        foreach (var r in now) try { r.Abort(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        try { _http.Stop(); _http.Close(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        Servers.TryRemove(_root, out _);
    }
}

/// <summary>The web browsers of this computer that Open in browser offers, by where their installers put them.</summary>
public static class WebBrowsers
{
    public sealed record Browser(string Id, string Name, string Path);

    public static List<Browser> Found()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var known = new (string Id, string Name, string[] Paths)[]
        {
            ("edge", "Microsoft Edge", new[] { System.IO.Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"), System.IO.Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe") }),
            ("chrome", "Google Chrome", new[] { System.IO.Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"), System.IO.Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"), System.IO.Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe") }),
            ("firefox", "Firefox", new[] { System.IO.Path.Combine(pf, "Mozilla Firefox", "firefox.exe"), System.IO.Path.Combine(pf86, "Mozilla Firefox", "firefox.exe") }),
            ("brave", "Brave", new[] { System.IO.Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"), System.IO.Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe") }),
            ("opera", "Opera", new[] { System.IO.Path.Combine(local, "Programs", "Opera", "opera.exe") }),
        };
        var list = new List<Browser>();
        foreach (var (id, name, paths) in known)
            if (paths.FirstOrDefault(p => p.Length > 0 && File.Exists(p)) is { } found) list.Add(new Browser(id, name, found));
        return list;
    }

    /// <summary>Opens an address of the built-in server (or any http(s) one) in a browser found on this computer (by its id) or the one at a path.</summary>
    public static void Open(string url, string browser)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ServiceException("Only an http(s) address opens in a browser.");
        string? exe = Found().FirstOrDefault(b => b.Id == browser)?.Path
            ?? (browser.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(browser) ? browser : null);
        if (exe == null) throw new ServiceException("That browser was not found on this computer.");
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add(u.ToString());
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }
}
