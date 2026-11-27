using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PyMagic.Server;

/// <summary>
/// Runs a Python script, optionally under the bundled debugger (pm_debug.py), and relays everything as JSON messages:
/// <c>started</c>, <c>output</c> (stdout/stderr text as it arrives), <c>exited</c>, and for debug sessions the helper's
/// <c>stopped</c>/<c>running</c>/<c>scopes</c>/<c>variables</c>/<c>evaluated</c> messages.
/// </summary>
public sealed partial class RunSession : IDisposable
{
    static readonly HashSet<string> DebugCommands = new()
    {
        "setBreakpoints", "setExceptionBreak", "setFunctionBreaks", "setDataBreak", "clearDataBreak", "mute", "pause", "continue", "next", "stepIn", "stepInto", "stepOut", "runTo", "jump", "scopes", "variables",
        "values", "table", "evaluate", "setVariable", "setName", "reprOf", "typeSource", "setLoadPolicy",
        "consoleExec", "consoleRunFile", "consoleVars", "consoleComplete", "consoleAttach", "consoleDetach",
    };

    readonly Action<JsonNode> _emit;
    readonly object _gate = new();
    Process? _process;
    TcpListener? _listener;
    Stream? _channel;                       // the debugger socket once it connected
    readonly List<string> _pending = new(); // debugger messages sent before it connected
    bool _disposed;
    string? _root;
    string? _runId;     // names the program on a machine where killing the local process is not enough

    /// <summary>Interpreter to run, as its target names it; falls back to the PYMAGIC_PYTHON environment variable, then "python".</summary>
    public string? Python { get; set; }

    /// <summary>Where the interpreter runs (this computer, WSL or Docker).</summary>
    public ExecutionTarget Target { get; set; } = ExecutionTarget.Local;

    /// <summary>Environment variables of the run configuration, added to the program's environment.</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; set; }

    /// <summary>The folder the program starts in when it is not the project's own (a run configuration's choice; a run on this computer only: another system has its own folders).</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>The folders put on PYTHONPATH (a configuration's content and sources roots); null for the project folder, as before.</summary>
    public IReadOnlyList<string>? PythonPath { get; set; }

    /// <summary>Run through `uv run` (this program, uv) instead of the interpreter itself: uv picks the project's environment and syncs it first.</summary>
    public string? UvProgram { get; set; }

    /// <summary>Debug the libraries' code too (a configuration's "Debug only my code" off): the helper steps and stops anywhere.</summary>
    public bool AllCode { get; set; }
    public bool IsDebug { get; private set; }

    public RunSession(Action<JsonNode> emit) { _emit = emit; }

    // ------------------------------------------------------------ start

    /// <param name="root">Working directory and project root (also put on PYTHONPATH).</param>
    /// <param name="script">The script path, absolute or relative to <paramref name="root"/>.</param>
    /// <param name="breakpoints">Initial breakpoints: absolute or root-relative file to line numbers (debug only).</param>
    public void Start(string root, string script, bool debug, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, List<int>>? breakpoints = null) =>
        StartWithBreakpoints(root, script, debug, args,
            breakpoints?.ToDictionary(kv => kv.Key, kv => new JsonArray(kv.Value.Select(l => (JsonNode)l).ToArray())));

    /// <summary>The Python console: an interpreter that keeps its names, sent code by the page (pm_console.py), with a starting script when given.</summary>
    public void StartConsole(string root, string? startupScript = null, bool django = false, bool ipython = false)
    {
        _root = root;
        var leading = new List<string>();
        if (django) leading.Add("--django");
        if (ipython) leading.Add("--ipython");   // IPython's shell when the interpreter has IPython, the plain console (and a note) when not
        if (startupScript != null && File.Exists(Path.Combine(root, startupScript)))
        {
            leading.Add("--startup");
            leading.Add(Path.GetFullPath(Path.Combine(root, startupScript)));
        }
        Launch(root, true, leading, Array.Empty<string>(), null, "pm_console.py");
    }

    /// <summary>Runs or debugs `python -m module args` (a configuration of uvicorn, flask, pytest or any module).</summary>
    public void StartModule(string root, string module, bool debug, IReadOnlyList<string> args, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        _root = root;
        if (!RunConfigurations.IsModuleName(module)) { Error($"'{module}' is not a module name"); return; }
        IsDebug = debug;
        if (debug) Launch(root, true, AllCode ? new[] { "--all-code", "--module", module, "--" } : new[] { "--module", module, "--" }, args, breakpoints);
        else if (IntoDebugServer(root, new[] { "--module", module, "--" }) is { } into) Launch(root, false, into, args, null);
        else Launch(root, false, new[] { "-m", module }, args, null);
    }

    /// <param name="breakpoints">Per file, an array of line numbers or of objects {line, condition, hitCondition, logMessage}.</param>
    public void StartWithBreakpoints(string root, string script, bool debug, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        _root = root;
        string scriptPath = Path.GetFullPath(Path.Combine(root, script));
        if (!File.Exists(scriptPath)) { Error($"script not found: {script}"); return; }
        IsDebug = debug;

        if (debug) Launch(root, true, AllCode ? new[] { "--all-code", "--script", scriptPath, "--" } : new[] { "--script", scriptPath, "--" }, args, breakpoints);
        else if (IntoDebugServer(root, new[] { "--script", scriptPath, "--" }) is { } into) Launch(root, false, into, args, null);
        else Launch(root, false, new[] { scriptPath }, args, null);
    }

    /// <summary>
    /// The Run panel's debug server (Listen) that this run's program connects to under the debugger, as one of the programs it holds: the members of a
    /// compound debugged together. Its port and token on this computer, and the name its stops are told by. Null: the program runs as it is.
    /// </summary>
    public (int Port, string Token, string Name)? DebugServer { get; set; }

    // the leading arguments that start the program in pm_debug.py connected to DebugServer; null when there is none (or the program is
    // elsewhere than this computer, which cannot reach the server: it runs without the debugger, and says so)
    string[]? IntoDebugServer(string root, string[] start)
    {
        if (DebugServer is not { } server) return null;
        if (!Target.IsLocal)
        {
            _emit(new JsonObject { ["type"] = "output", ["stream"] = "stderr", ["text"] = $"{server.Name}: its interpreter is not on this computer, so it runs without the debugger.\n" });
            return null;
        }
        var env = new Dictionary<string, string>(ExtraEnvironment ?? new Dictionary<string, string>()) { ["PYMAGIC_DEBUG_NAME"] = server.Name };
        ExtraEnvironment = env;
        var lead = new List<string> { ExtractHelper("pm_debug.py"), "--port", server.Port.ToString(), "--token", server.Token, "--root", root };
        if (AllCode) lead.Add("--all-code");
        lead.AddRange(start);
        return lead.ToArray();
    }

    /// <summary>
    /// Runs the tests with ids like <c>tests/test_a.py::TestX::test_y</c> (a whole file or class is a prefix of those;
    /// no ids means everything). Results arrive as <c>testStarted</c> / <c>testResult</c> / <c>collectError</c> messages.
    /// </summary>
    /// <summary>Where a coverage run leaves the lines that ran.</summary>
    public static string CoveragePath(string root) => Path.Combine(root, ".pymagic", "coverage.json");

    public void StartTests(string root, IReadOnlyList<string> ids, string framework = "auto", bool coverage = false, string? djangoSettings = null, bool failfast = false, bool djangoRunner = true)
    {
        var helperArgs = new List<string> { "--framework", framework };
        if (framework == "django" && !djangoRunner) helperArgs.Add("--no-django-runner");
        if (djangoSettings != null && RunConfigurations.IsModuleName(djangoSettings)) { helperArgs.Add("--django-settings"); helperArgs.Add(djangoSettings); }
        if (failfast) helperArgs.Add("--failfast");
        if (coverage)
        {
            helperArgs.Add("--coverage"); helperArgs.Add(CoveragePath(root));
            string label = CoverageSuites.LabelOf(ids);
            var started = DateTime.UtcNow.AddSeconds(-2);
            _afterExit = () =>
            {
                if (!Target.IsLocal) Target.Fetch(Target.ToTarget(CoveragePath(root)), CoveragePath(root));
                // a run stopped before it wrote its result leaves the previous one, which is a suite already
                if (File.Exists(CoveragePath(root)) && File.GetLastWriteTimeUtc(CoveragePath(root)) >= started) CoverageSuites.Keep(root, label);
            };
        }
        helperArgs.Add("--");
        Launch(root, true, helperArgs, ids, null, helper: "pm_tests.py");
    }

    /// <summary>
    /// Debug of tests: the test runner (pm_tests.py) runs inside the debugger, so the tests' breakpoints stop, and its
    /// results come as the same <c>collected</c> / <c>testStarted</c> / <c>testResult</c> messages as a test run's.
    /// </summary>
    public void StartDebugTests(string root, IReadOnlyList<string> ids, string framework, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        IsDebug = true;
        string tests = ExtractHelper("pm_tests.py");
        var leading = new List<string>();
        if (AllCode) leading.Add("--all-code");
        leading.AddRange(new[] { "--tests", tests, "--" });
        Launch(root, true, leading, new[] { "--framework", framework, "--" }.Concat(ids).ToList(), breakpoints);
    }

    /// <summary>Where a profiler run leaves what it measured.</summary>
    public static string ProfilePath(string root) => Path.Combine(root, ".pymagic", "profile.json");

    /// <summary>The raw pstats of the last profiler run, beside <see cref="ProfilePath"/>.</summary>
    public static string ProfileStatsPath(string root) => Path.Combine(root, ".pymagic", "profile.pstats");

    /// <summary>
    /// Runs a program under the profiler (pm_profile.py: yappi when installed, else cProfile): the script, or with
    /// <paramref name="module"/> a module as `python -m` does, or with <paramref name="tests"/> (pytest, unittest or auto)
    /// the tests whose ids are <paramref name="args"/>. Its output streams like a normal run, the timings land in
    /// <see cref="ProfilePath"/> and the raw pstats in <see cref="ProfileStatsPath"/>, and the run is kept as a snapshot.
    /// </summary>
    public void StartProfile(string root, string? script, IReadOnlyList<string> args, string? module = null, string? tests = null)
    {
        var what = new List<string>();
        string label;
        if (tests != null) { what.AddRange(new[] { "--tests", tests }); label = "tests"; }
        else if (module != null) { what.AddRange(new[] { "--module", module }); label = module; }
        else
        {
            string scriptPath = Path.GetFullPath(Path.Combine(root, script ?? ""));
            if (!File.Exists(scriptPath)) { Error($"script not found: {script}"); return; }
            what.AddRange(new[] { "--script", scriptPath });
            label = Path.GetFileNameWithoutExtension(scriptPath);
        }
        try { File.Delete(ProfilePath(root)); } catch (IOException) { }
        _afterExit = () =>
        {
            // a profile made in WSL or Docker names its files as that system does: the panel needs them as paths of this machine
            if (!Target.IsLocal)
            {
                Target.Fetch(Target.ToTarget(ProfilePath(root)), ProfilePath(root));    // only a machine that does not share the folder has anything to bring
                Target.Fetch(Target.ToTarget(ProfileStatsPath(root)), ProfileStatsPath(root));
                MapProfilePaths(ProfilePath(root));
            }
            ProfileSnapshots.Keep(root, label);
        };
        var leading = new List<string> { ExtractHelper("pm_profile.py"), "--out", ProfilePath(root), "--pstats", ProfileStatsPath(root) };
        leading.AddRange(what);
        leading.Add("--");
        Launch(root, false, leading, args, null);
    }

    Action? _afterExit;

    void MapProfilePaths(string file)
    {
        try
        {
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject data) return;
            void Fix(JsonNode? n)
            {
                if (n is JsonObject o && o["builtin"]?.GetValue<bool>() != true && o["file"]?.GetValue<string>() is { } f && f.StartsWith('/')) o["file"] = Target.ToHost(f);
            }
            Fix(data);
            if (data["script"]?.GetValue<string>() is { } script) data["script"] = Target.ToHost(script);
            foreach (var fn in data["functions"]?.AsArray() ?? new JsonArray())
            {
                Fix(fn);
                foreach (var c in fn?["callers"]?.AsArray() ?? new JsonArray()) Fix(c);
                foreach (var c in fn?["callees"]?.AsArray() ?? new JsonArray()) Fix(c);
            }
            File.WriteAllText(file, data.ToJsonString());
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException) { /* the profile keeps the paths it has */ }
    }

    bool _attached;

    /// <summary>
    /// Attach to Process: puts the debugger into a Python program that is already running, with Python 3.14's
    /// <c>sys.remote_exec</c> (PEP 768). The interpreter that sends it must be 3.14 or later, and so must the program.
    /// The program's own output is not seen here; Stop detaches and leaves it running.
    /// </summary>
    public void Attach(string root, int pid, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        _root = root;
        IsDebug = true;
        _attached = true;
        string python = Python ?? Environment.GetEnvironmentVariable("PYMAGIC_PYTHON") ?? "python";
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        string helperPath = ExtractHelper("pm_debug.py");
        string bootstrap = Path.Combine(Path.GetDirectoryName(helperPath)!, $"pm_attach_{token[..8]}.py");
        File.WriteAllText(bootstrap,
            "import sys\n" +
            $"sys.path.insert(0, {PyString(Path.GetDirectoryName(helperPath)!)})\n" +
            "import pm_debug\n" +
            $"pm_debug.attach('127.0.0.1', {port}, '{token}', {PyString(root)})\n");
        var channelTask = Task.Run(() => AcceptDebugger(token, root, breakpoints));
        try
        {
            var psi = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"import sys\nif not hasattr(sys, 'remote_exec'): sys.exit('Attaching needs Python 3.14 or later; the interpreter is ' + sys.version.split()[0])\nsys.remote_exec({pid}, {PyString(bootstrap)})");
            using var sender = Process.Start(psi) ?? throw new InvalidOperationException("cannot start " + python);
            string err = sender.StandardError.ReadToEnd();
            sender.WaitForExit();
            if (sender.ExitCode != 0)
            {
                Error(string.IsNullOrWhiteSpace(err) ? $"cannot attach to process {pid}" : err.Trim().Split('\n')[^1]);
                Cleanup();
                return;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Error($"cannot start '{python}': {e.Message}");
            Cleanup();
            return;
        }
        _emit(new JsonObject { ["type"] = "started", ["pid"] = pid, ["debug"] = true, ["attached"] = true });
        Task.Run(() =>
        {
            // the debugger connects when the program next runs Python code; a program that never does is not attached
            if (!channelTask.Wait(TimeSpan.FromHours(12))) return;
            _emit(new JsonObject { ["type"] = "exited", ["code"] = 0, ["detached"] = true });
            Cleanup();
        });
    }

    /// <summary>A Python string literal of a path or text.</summary>
    static string PyString(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    /// <summary>Lists the Python programs running on this computer that Attach can be offered for.</summary>
    public static List<JsonObject> PythonProcesses()
    {
        var list = new List<JsonObject>();
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self || !p.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)) continue;
                string? path = null, started = null;
                try { path = p.MainModule?.FileName; started = p.StartTime.ToString("HH:mm:ss"); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                list.Add(new JsonObject { ["pid"] = p.Id, ["name"] = p.ProcessName, ["path"] = path, ["started"] = started, ["title"] = p.MainWindowTitle });
            }
            catch (InvalidOperationException) { }
            finally { p.Dispose(); }
        }
        return list.OrderByDescending(o => o["pid"]!.GetValue<int>()).ToList();
    }

    /// <summary>Runs <c>python -m module args</c> (pip, ensurepip, venv...) and streams its output like a script run.</summary>
    public void StartModule(string root, string module, IReadOnlyList<string> args) =>
        Launch(root, false, new[] { "-m", module }, args, null);

    /// <summary>Runs a program of this computer (uv, poetry...) in the project folder and streams its output like a script run.</summary>
    public void StartProgram(string root, string program, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env)
    {
        _root = root;
        var psi = ExecutionTarget.Local.Start(program, root, args, env);
        psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
        try { _process = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) { Error($"cannot start '{psi.FileName}': {e.Message}"); return; }
        if (_process == null) { Error($"cannot start '{psi.FileName}'"); return; }
        _job?.Dispose();
        _job = ProcessJob.For(_process);   // what it starts is stopped with it (a reloader's server, a venv's interpreter)
        _process.StandardInput.Close();
        _emit(new JsonObject { ["type"] = "started", ["pid"] = _process.Id, ["debug"] = false });
        var readers = new[] { Pump(_process.StandardOutput, "stdout"), Pump(_process.StandardError, "stderr") };
        Task.Run(() =>
        {
            _process.WaitForExit();
            Task.WaitAll(readers, TimeSpan.FromSeconds(2));
            _emit(new JsonObject { ["type"] = "exited", ["code"] = _process.ExitCode });
        });
    }

    /// <param name="channel">Start the helper script and accept its socket (debugger and test runner); otherwise run the script directly.</param>
    void Launch(string root, bool channel, IReadOnlyList<string> leading, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, JsonArray>? breakpoints, string helper = "pm_debug.py")
    {
        _root = root;
        string python = Python ?? Environment.GetEnvironmentVariable("PYMAGIC_PYTHON") ?? "python";

        string? token = null;
        var args2 = new List<string> { "-u" };
        var helperDirs = new List<string>();
        if (channel)
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            // a helper in WSL or Docker reaches this program at another address than 127.0.0.1
            var (listen, connect) = Target.HelperAddress();
            _listener = new TcpListener(listen, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            string helperPath = ExtractHelper(helper);
            helperDirs.Add(Path.GetDirectoryName(helperPath)!);
            args2.Add(helperPath);
            args2.Add("--port"); args2.Add(port.ToString());
            if (connect != "127.0.0.1") { args2.Add("--host"); args2.Add(connect); }
            args2.Add("--token"); args2.Add(token);
            args2.Add("--root"); args2.Add(root);
        }
        else if (OperatingSystem.IsWindows() && Target.IsLocal && leading.SequenceEqual(new[] { "-m", "uvicorn" }) && args.Contains("--reload"))
        {
            // uvicorn's reloader ends its server by a Ctrl+C that a run here never gets: the helper (without the debugger) lets it end it
            string helperPath = ExtractHelper(helper);
            helperDirs.Add(Path.GetDirectoryName(helperPath)!);
            args2.Add(helperPath);
            args2.Add("--plain");
        }
        foreach (var a in leading) { args2.Add(a); if (a.EndsWith(".py", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(a) is { Length: > 0 } d && d.StartsWith(Path.Combine(Path.GetTempPath(), "pymagic"), StringComparison.OrdinalIgnoreCase)
                && !IsInside(d, root)) helperDirs.Add(d); }   // a project that lives in a folder named pymagic* of the temp folder is the project, not a helper
        args2.AddRange(args);

        var env = new Dictionary<string, string> { ["PYTHONIOENCODING"] = "utf-8", ["PYTHONUNBUFFERED"] = "1" };
        foreach (var (key, value) in ExtraEnvironment ?? new Dictionary<string, string>()) env[key] = value;
        string? existing = Environment.GetEnvironmentVariable("PYTHONPATH");
        string own = PythonPath == null ? root : string.Join(Path.PathSeparator, PythonPath);
        env["PYTHONPATH"] = Target.IsLocal && !string.IsNullOrEmpty(existing) ? (own.Length > 0 ? own + Path.PathSeparator : "") + existing : own;
        // uv run: uv starts the interpreter of the project's environment, after making it match pyproject.toml
        if (UvProgram != null && Target.IsLocal)
        {
            args2.InsertRange(0, new[] { "run", "python" });
            python = UvProgram;
        }

        // a target that does not share the project's files gets them first (the changed ones only)
        try { Target.Prepare(root, helperDirs.Distinct().ToList(), text => _emit(new JsonObject { ["type"] = "output", ["stream"] = "stdout", ["text"] = text })); }
        catch (ServiceException e) { _listener?.Stop(); Error(e.Message); return; }

        var psi = Target.Start(python, root, args2, env, helperDirs.Distinct().ToList());
        _runId = psi.Environment.TryGetValue("PYMAGIC_RUN_ID", out var runId) ? runId : null;
        if (Target.IsLocal && WorkingDirectory != null) psi.WorkingDirectory = WorkingDirectory;
        StartProcess(psi, root, channel ? token : null, breakpoints);
    }

    /// <summary>
    /// Starts a run's process (a Python program, or Node's helper for JavaScript): its output to the page, its debugger's connection accepted
    /// when <paramref name="token"/> is given, and its end told after the last of both.
    /// </summary>
    void StartProcess(ProcessStartInfo psi, string root, string? token, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        try { _process = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) { Error($"cannot start '{psi.FileName}': {e.Message}"); return; }
        if (_process == null) { Error($"cannot start '{psi.FileName}'"); return; }
        _job?.Dispose();
        _job = ProcessJob.For(_process);   // what it starts is stopped with it (a reloader's server, a venv's interpreter)

        // where the project is as the interpreter sees it: its tracebacks name those paths, and the page links them back to the project
        _emit(new JsonObject { ["type"] = "started", ["pid"] = _process.Id, ["debug"] = IsDebug, ["remoteRoot"] = Target.IsLocal ? null : Target.ToTarget(root) });

        var readers = new[]
        {
            Pump(_process.StandardOutput, "stdout"),
            Pump(_process.StandardError, "stderr"),
        };
        Task? channelTask = token != null ? Task.Run(() => AcceptDebugger(token, root, breakpoints)) : null;

        Task.Run(() =>
        {
            _process.WaitForExit();
            Task.WaitAll(readers.Select(r => r).ToArray(), TimeSpan.FromSeconds(2));
            // messages the helper sent just before exiting must reach the UI before the exit does
            try { channelTask?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
            try { _afterExit?.Invoke(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
            _emit(new JsonObject { ["type"] = "exited", ["code"] = _process.ExitCode });
            Cleanup();
        });
    }

    /// <summary>A run of PHP's tests: its output's TeamCity messages, read as the Tests panel's (PhpTests.cs).</summary>
    TeamCityReader? _teamCity;

    Task Pump(StreamReader reader, string stream) => Task.Run(() =>
    {
        var buf = new char[4096];
        int n;
        var tests = stream == "stdout" ? _teamCity : null;
        try
        {
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
            {
                if (tests != null) foreach (var e in tests.Feed(new string(buf, 0, n))) _emit(e);
                else _emit(new JsonObject { ["type"] = "output", ["stream"] = stream, ["text"] = new string(buf, 0, n) });
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        if (tests != null) foreach (var e in tests.Flush()) _emit(e);
    });

    /// <summary>Tells the page a run could not be started (the run it asked for), as any error of a start.</summary>
    public void Reject(string message) => Error(message);

    public void Error(string message) => _emit(new JsonObject { ["type"] = "error", ["message"] = message });

    static bool IsInside(string folder, string root)
    {
        string f = Path.GetFullPath(folder).TrimEnd('\\', '/'), r = Path.GetFullPath(root).TrimEnd('\\', '/');
        return string.Equals(f, r, StringComparison.OrdinalIgnoreCase) || f.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ExtractHelper(string name)
    {
        using var s = typeof(RunSession).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("debug helper missing from the assembly");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var bytes = ms.ToArray();
        string dir = Path.Combine(Path.GetTempPath(), "pymagic", Convert.ToHexString(SHA256.HashData(bytes))[..12]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length) File.WriteAllBytes(path, bytes);
        return path;
    }

    // ------------------------------------------------------------ the debugger channel

    void AcceptDebugger(string token, string root, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        try
        {
            var accept = _listener!.AcceptTcpClientAsync();
            if (!accept.Wait(TimeSpan.FromSeconds(15))) { Error("the debugger did not connect"); return; }
            var client = accept.Result;
            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));

            string? hello = reader.ReadLine();
            if (hello == null || JsonNode.Parse(hello)?["token"]?.GetValue<string>() != token)
            {
                client.Dispose();
                Error("debugger handshake failed");
                return;
            }

            lock (_gate)
            {
                _channel = stream;
                _channels.Add(stream);
                SendBreakpointsLocked(root, breakpoints);
                foreach (var line in _pending) WriteRawLocked(line);
                _pending.Clear();
                WriteLocked(new JsonObject { ["type"] = "go" });
            }
            _ = Task.Run(() => AcceptChildren(token, root, breakpoints));

            ReadDebugger(stream, reader);
            // the helper hung up: close our end now (a tunnel through ssh keeps the session alive until both ends are closed)
            EndConsoleRelay();
            client.Dispose();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    readonly List<Stream> _channels = new();   // the debugger's connections: the program's, then those of the Python programs it started

    /// <summary>
    /// The Python programs the debugged program starts (Django's and Flask's reloaders start it again as a child that serves the requests) run
    /// under pm_debug.py too and connect here with the same token: each is given the breakpoints and settings in force, and the commands
    /// go to the one that stopped last (else to the newest), until it hangs up.
    /// </summary>
    void AcceptChildren(string token, string root, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        while (true)
        {
            TcpClient client;
            try { client = _listener!.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException or NullReferenceException) { return; }
            _ = Task.Run(() =>
            {
                try
                {
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, new UTF8Encoding(false));
                    string? hello = reader.ReadLine();
                    if (hello == null || JsonNode.Parse(hello)?["token"]?.GetValue<string>() != token) { client.Dispose(); return; }
                    lock (_gate)
                    {
                        _channels.Add(stream);
                        _channel = stream;
                        SendBreakpointsLocked(root, breakpoints);
                        foreach (var json in _sticky.Values) WriteRawLocked(json);   // what the page changed since the start
                        WriteLocked(new JsonObject { ["type"] = "go" });
                    }
                    ReadDebugger(stream, reader);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or System.Text.Json.JsonException) { }
                finally { client.Dispose(); }
            });
        }
    }

    void SendBreakpointsLocked(string root, IReadOnlyDictionary<string, JsonArray>? breakpoints)
    {
        if (breakpoints != null)
            foreach (var (file, lines) in breakpoints)
                WriteLocked(new JsonObject { ["type"] = "setBreakpoints", ["file"] = Path.GetFullPath(Path.Combine(root, file)), ["lines"] = JsonNode.Parse(lines.ToJsonString()) });
    }

    /// <summary>Tells the page what one of the debugger's connections says, until it hangs up.</summary>
    void ReadDebugger(Stream stream, StreamReader reader)
    {
        try
        {
            string? text;
            while ((text = reader.ReadLine()) != null)
            {
                var msg = JsonNode.Parse(text);
                if (msg == null) continue;
                if (TakeConsoleDebugMessage(msg)) continue;   // the debugger of a console elsewhere, on its way to the debug server
                // the program that stops is the one the page's commands are for (stepping, variables) while it is stopped
                if (msg["type"]?.GetValue<string>() == "stopped") lock (_gate) { if (_channels.Contains(stream)) _channel = stream; }
                // the debugger names files as its target does (/mnt/c/proj/a.py in WSL): the editor knows them as paths of this machine
                if (!Target.IsLocal)
                {
                    var all = new List<JsonNode?>();
                    if (msg["frames"] is JsonArray frames) all.AddRange(frames);
                    if (msg["threads"] is JsonArray threads)
                        foreach (var t in threads) if (t?["frames"] is JsonArray tf) all.AddRange(tf);
                    foreach (var f in all) if (f is JsonObject fo && fo["file"]?.GetValue<string>() is { } file) fo["file"] = Target.ToHost(file);
                }
                _emit(msg);
            }
        }
        finally
        {
            lock (_gate)
            {
                _channels.Remove(stream);
                if (_channel == stream) _channel = _channels.LastOrDefault();
                try { stream.Dispose(); } catch (IOException) { }
            }
        }
    }

    void WriteLocked(JsonNode msg)
    {
        if ((_map != null || !Target.IsLocal) && msg["type"]?.GetValue<string>() == "setBreakpoints" && msg["file"]?.GetValue<string>() is { } file)
            msg["file"] = ToRemote(file);
        WriteRawLocked(msg.ToJsonString());
    }

    void WriteRawLocked(string json)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            _channel!.Write(bytes);
            _channel.Flush();
        }
        catch (IOException) { }
    }

    // ------------------------------------------------------------ messages from the UI

    /// <summary>Handles <c>stdin</c>, <c>stop</c> and (for debug sessions) the debugger commands.</summary>
    public void Handle(JsonNode msg)
    {
        string? type = msg["type"]?.GetValue<string>();
        switch (type)
        {
            case "stdin":
                try
                {
                    _process?.StandardInput.Write(msg["text"]?.GetValue<string>() ?? "");
                    _process?.StandardInput.Flush();
                }
                catch (IOException) { }
                break;
            case "closeStdin":
                try { _process?.StandardInput.Close(); } catch (IOException) { }
                break;
            case "stop":
                Kill();
                break;
            default:
                if (type != null && DebugCommands.Contains(type))
                {
                    lock (_gate)
                    {
                        // a program of the debug server has a folder of its own: a path relative to the project would be taken from there
                        if ((_map != null || !Target.IsLocal || _serving) && type == "setBreakpoints" && msg["file"]?.GetValue<string>() is { } bpFile)
                            msg["file"] = ToRemote(Path.GetFullPath(Path.Combine(_root ?? "", bpFile)));
                        // Run to Cursor names the file as the page does, relative to the project
                        if (type == "runTo" && msg["file"]?.GetValue<string>() is { } toFile)
                            msg["file"] = ToRemote(Path.GetFullPath(Path.Combine(_root ?? "", toFile)));
                        // Attach Debugger of the console: pm_debug.py is a file of its own beside the other helpers, imported from where it was put
                        if (type == "consoleAttach") msg["helper"] = Path.GetDirectoryName(ExtractHelper("pm_debug.py"));
                        // a console elsewhere than this computer: the debugger goes over the console's own connection (RunSession.ConsoleDebug.cs)
                        if (type == "consoleAttach") PrepareConsoleAttachLocked(msg);
                        string json = msg.ToJsonString();
                        if (_serving) { RememberLocked(type!, msg, json); SendToProgramsLocked(type!, json); }
                        else
                        {
                            RememberLocked(type!, msg, json);   // a Python program the program starts later is told it too (AcceptChildren)
                            if (_channel == null) _pending.Add(json); else WriteRawLocked(json);
                        }
                    }
                }
                break;
        }
    }

    /// <summary>The job the program is in: stopping the run ends everything it started.</summary>
    ProcessJob? _job;

    void Kill()
    {
        if (_serving) { StopServing(); return; }
        if (_attached)
        {
            // a program the debugger was put into goes on running: the debugger takes itself out
            lock (_gate) { if (_channel != null) WriteRawLocked("{\"type\":\"detach\"}"); }
            return;
        }
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        _job?.Kill();
        // the program on another machine keeps running when only the local end of the connection is gone
        if (_runId is { } id) { var target = Target; Task.Run(() => target.Stop(id)); }
    }

    void Cleanup()
    {
        EndConsoleRelay();
        _teamCity = null;
        _attached = false;
        lock (_gate)
        {
            try { _listener?.Stop(); } catch (SocketException) { }
            foreach (var c in _channels.ToList()) { try { c.Dispose(); } catch (IOException) { } }
            _channels.Clear();
            try { _channel?.Dispose(); } catch (IOException) { }
            _channel = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Kill();
        Cleanup();
        _job?.Dispose();
    }
}
