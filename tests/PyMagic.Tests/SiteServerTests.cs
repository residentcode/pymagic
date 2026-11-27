using System.Net;
using System.Text;
using PyMagic.Server;

namespace PyMagic.Tests;

/// <summary>The built-in web server of a project (SiteServer): what it shows, what it does not, and the reload of its pages.</summary>
public class SiteServerTests
{
    static string Project()
    {
        string root = Path.Combine(Path.GetTempPath(), "pm-site-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "css"));
        Directory.CreateDirectory(Path.Combine(root, "docs", "my page"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, "index.html"), "<!doctype html>\n<html><body><h1>Hi</h1>\n<script src=\"app.js\"></script>\n</body></html>\n");
        File.WriteAllText(Path.Combine(root, "app.js"), "console.log(1);\n");
        File.WriteAllText(Path.Combine(root, "css", "style.css"), "body { color: red }\n");
        File.WriteAllText(Path.Combine(root, "docs", "my page", "a b.html"), "<p>a</p>\n");
        File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]\n");
        File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1\n");
        File.WriteAllBytes(Path.Combine(root, "utf16.html"), [0xFF, 0xFE, (byte)'<', 0, (byte)'p', 0, (byte)'>', 0]);
        return root;
    }

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

    static (HttpStatusCode Code, string Type, string Body) Get(string url)
    {
        using var r = Http.GetAsync(url).GetAwaiter().GetResult();
        return (r.StatusCode, r.Content.Headers.ContentType?.ToString() ?? "", r.Content.ReadAsStringAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public void TheProjectsFilesAreShownWithTheirTypesAndPagesGetTheReloadScriptAtTheirEnd()
    {
        string root = Project();
        var site = SiteServer.For(root);
        try
        {
            Assert.True(site.Port > 0);
            Assert.Equal($"http://127.0.0.1:{site.Port}/docs/my%20page/a%20b.html", site.UrlFor("docs/my page/a b.html"));
            var page = Get(site.UrlFor("index.html"));
            Assert.Equal(HttpStatusCode.OK, page.Code);
            Assert.Equal("text/html; charset=utf-8", page.Type);
            // the file as it is, the script after its last line: its lines keep their numbers (the debugger's breakpoints)
            Assert.Equal(File.ReadAllText(Path.Combine(root, "index.html")) + "\n<script src=\"/__pymagic/reload.js\"></script>\n", page.Body);
            Assert.Equal(("text/css; charset=utf-8", "body { color: red }\n"), (Get(site.UrlFor("css/style.css")).Type, Get(site.UrlFor("css/style.css")).Body));
            Assert.Equal("text/javascript; charset=utf-8", Get(site.UrlFor("app.js")).Type);
            Assert.Equal("<p>a</p>\n\n<script src=\"/__pymagic/reload.js\"></script>\n", Get(site.UrlFor("docs/my page/a b.html")).Body);
            Assert.Contains("EventSource('/__pymagic/events')", Get($"http://127.0.0.1:{site.Port}/__pymagic/reload.js").Body);
            // the folder: its index.html; a folder without one lists its files; an address without the "/" is sent to the one with it
            Assert.Contains("<h1>Hi</h1>", Get($"http://127.0.0.1:{site.Port}/").Body);
            using (var r = Http.GetAsync($"http://127.0.0.1:{site.Port}/docs").GetAwaiter().GetResult())
            {
                Assert.Equal(HttpStatusCode.MovedPermanently, r.StatusCode);
                Assert.Equal("/docs/", r.Headers.Location?.OriginalString);
            }
            Assert.Contains("<a href=\"my%20page/\">my page/</a>", Get($"http://127.0.0.1:{site.Port}/docs/").Body);
            // a page in UTF-16 is left as it is
            Assert.Equal(8, Encoding.Latin1.GetByteCount(Get(site.UrlFor("utf16.html")).Body));
            // reload off: the pages as they are
            site.Reload = false;
            Assert.Equal(File.ReadAllText(Path.Combine(root, "index.html")), Get(site.UrlFor("index.html")).Body);
            site.Reload = true;
            // the same server for the same folder
            Assert.True(ReferenceEquals(site, SiteServer.For(root + Path.DirectorySeparatorChar)));
        }
        finally { site.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void NothingOutsideTheProjectNorItsGitFolderNorEnvFilesIsShownAndOnlyGetAndHeadAreAnswered()
    {
        string root = Project();
        string outside = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-secret.txt");
        File.WriteAllText(outside, "no\n");
        var site = SiteServer.For(root);
        try
        {
            A.Null(site.Resolve("../" + Path.GetFileName(outside)));
            A.Null(site.Resolve(@"..\" + Path.GetFileName(outside)));
            A.Null(site.Resolve(outside));
            A.Null(site.Resolve("C:/Windows/win.ini"));
            A.Null(site.Resolve(".git/config"));
            A.Null(site.Resolve("docs/../.git/config"));
            A.Null(site.Resolve(".env"));
            Assert.True(site.Resolve("docs/my page/a b.html") != null);
            // over the wire too, escaped as a browser would not send it
            foreach (var path in new[] { "/..%2F" + Path.GetFileName(outside), "/%2E%2E/" + Path.GetFileName(outside), "/.git/config", "/.env", "/..%5C" + Path.GetFileName(outside), "/nothing.html" })
            {
                var r = Get($"http://127.0.0.1:{site.Port}{path}");
                Assert.True(r.Code is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden, path + " gave " + r.Code);
                Assert.True(!r.Body.Contains("SECRET"));
                Assert.True(!r.Body.Contains("[core]"));
            }
            Assert.True(!Get($"http://127.0.0.1:{site.Port}/docs/../").Body.Replace("<h1>", "").Contains(".git"));
            using var post = Http.PostAsync(site.UrlFor("index.html"), new StringContent("x")).GetAwaiter().GetResult();
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
            using var head = Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, site.UrlFor("app.js"))).GetAwaiter().GetResult();
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(16, head.Content.Headers.ContentLength);
            // only this computer: the address is 127.0.0.1, and another name for the host is not answered
            using var other = new HttpRequestMessage(HttpMethod.Get, site.UrlFor("index.html"));
            other.Headers.Host = "evil.example";
            using var answer = Http.SendAsync(other).GetAwaiter().GetResult();
            Assert.True(answer.StatusCode != HttpStatusCode.OK, "answered " + answer.StatusCode);
        }
        finally { site.Dispose(); File.Delete(outside); try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void APageThatWaitsIsToldToReloadWhenAFileIsSavedButNotForGitsOwnFiles()
    {
        string root = Project();
        var site = SiteServer.For(root);
        try
        {
            using var stream = Http.GetStreamAsync($"http://127.0.0.1:{site.Port}/__pymagic/events").GetAwaiter().GetResult();
            using var reader = new StreamReader(stream);
            Assert.True(reader.ReadLine()?.StartsWith(":") == true, "the stream opens with a comment");
            Assert.Equal("", reader.ReadLine());   // (the blank line that ends it)
            for (int i = 0; i < 50 && site.Watching == 0; i++) Thread.Sleep(50);
            Assert.Equal(1, site.Watching);
            var next = reader.ReadLineAsync();
            // Git writing its own files is not a save of the site
            File.WriteAllText(Path.Combine(root, ".git", "index"), "x");
            A.False(next.Wait(1000), "no reload for .git");
            File.WriteAllText(Path.Combine(root, "css", "style.css"), "body { color: blue }\n");
            Assert.True(next.Wait(5000), "a reload after the save");
            Assert.Equal("data: reload", next.Result);
        }
        finally { site.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void TheBrowsersFoundAreProgramsOnThisComputerAndOnlyHttpOpens()
    {
        foreach (var b in WebBrowsers.Found()) Assert.True(File.Exists(b.Path) && b.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), b.Path);
        Assert.Throws<ServiceException>(() => WebBrowsers.Open("file:///C:/Windows/win.ini", "edge"));
        Assert.Throws<ServiceException>(() => WebBrowsers.Open("javascript:alert(1)", "edge"));
        Assert.Throws<ServiceException>(() => WebBrowsers.Open("http://127.0.0.1:1/", "no-such-browser"));
        Assert.Throws<ServiceException>(() => WebBrowsers.Open("http://127.0.0.1:1/", @"C:\Windows\System32\cmd"));
    }
}
