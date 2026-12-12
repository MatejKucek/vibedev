using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vibedev.Core;
using Vibedev.Views;

namespace Vibedev.Services;

/// <summary>C# support for one panel's editors. The csharp-ls process behind it is shared by every panel of the same project.</summary>
internal sealed class CSharpLanguageService : IDisposable
{
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vibedev", "LanguageServer");
    private readonly ProjectView view;
    private readonly Action<string> log;
    private readonly CSharpServerSession session;
    private readonly Dictionary<EditorTab, EditorLanguageFeatures> editors = [];
    private bool disposed;
    internal EditorLanguageFeatures? Features(EditorTab editor) => editors.GetValueOrDefault(editor);
    public CSharpLanguageService(ProjectView view, Action<string> log)
    {
        (this.view, this.log) = (view, log);
        session = CSharpServerSession.Acquire(view.Project.Entry.Path, this);
    }
    private static string? FindServer()
    {
        var candidates = new[] { Path.Combine(InstallDirectory, "csharp-ls.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", "csharp-ls.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(p => Path.Combine(p.Trim('"'), "csharp-ls.exe")));
        return candidates.FirstOrDefault(File.Exists);
    }
    public async Task EnableAsync()
    {
        if (disposed) return;
        if (FindServer() is null)
        {
            foreach (var editor in view.Editors) editor.SetLanguageStatus("Installing C# server…");
            Directory.CreateDirectory(InstallDirectory);
            var result = await ProcessRunner.RunAsync(new("dotnet", ["tool", "install", "csharp-ls", "--version", "0.26.0", "--tool-path", InstallDirectory], view.Project.Entry.Path), log);
            if (!result.Success) { log("C# server installation failed. Check .NET SDK/network access and try again."); return; }
        }
        session.AllowRetry();
        foreach (var editor in view.Editors.ToArray()) await AttachAsync(editor);
    }
    public async Task AttachAsync(EditorTab editor)
    {
        if (disposed || !editor.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || editors.ContainsKey(editor)) return;
        if (FindServer() is not { } executable) { editor.SetLanguageStatus("C# support: click C# server to install"); return; }
        editor.SetLanguageStatus("C# server loading…");
        try
        {
            await session.StartAsync(executable);
            if (disposed || session.Client is null || !view.Editors.Contains(editor) || editors.ContainsKey(editor)) return;
            var features = new EditorLanguageFeatures(editor, session.Document(editor.FilePath), view.OpenLocationAsync, log);
            editors.Add(editor, features);
            await features.OpenAsync();
        }
        catch (Exception ex) { editor.SetLanguageStatus("C# unavailable: use C# server to retry"); log("C# server: " + ex.Message); }
    }
    /// <summary>The shared server failed: drop this panel's editor features; the next attach or C# server click starts a new one.</summary>
    internal void ServerFailed(string message, bool report)
    {
        if (disposed) return;
        if (report) log(message);
        foreach (var features in editors.Values) features.Dispose();
        editors.Clear();
        foreach (var editor in view.Editors) editor.SetLanguageStatus("C# unavailable: use C# server to retry");
    }
    public void Detach(EditorTab editor)
    {
        if (editors.Remove(editor, out var features)) features.Dispose();
    }
    public async Task FilesChangedAsync(IReadOnlyDictionary<string, int> changes)
    {
        // Every panel of a project watches the same folder; only the first one forwards, so the shared server hears each change once.
        if (!session.IsPrimary(this) || session.ReadyClient is not { } client) return;
        var relevant = changes.Where(c => Path.GetExtension(c.Key) is ".cs" or ".csproj" or ".sln" or ".slnx" or ".props" or ".targets").ToArray();
        if (relevant.Length == 0) return;
        try { await client.NotifyAsync("workspace/didChangeWatchedFiles", new { changes = relevant.Select(c => new { uri = LanguageServerClient.FileUri(c.Key), type = c.Value }).ToArray() }); }
        catch (Exception ex) { if (!disposed) log("C# file refresh: " + ex.Message); }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var features in editors.Values) features.Dispose();
        editors.Clear(); session.Release(this);
    }
}

/// <summary>One csharp-ls process per project folder, reference-counted by the panels showing that project (UI thread only).
/// The process starts on the first C# file and stops with the last panel; open documents are shared by URI.</summary>
internal sealed class CSharpServerSession
{
    private static readonly Dictionary<string, CSharpServerSession> Sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<CSharpLanguageService> services = [];
    private readonly Dictionary<string, LanguageDocument> documents = new(StringComparer.OrdinalIgnoreCase);
    private LanguageServerClient? client;
    private Task? starting;
    private CSharpServerSession(string root) => this.root = root;
    internal LanguageServerClient? Client => client;
    internal LanguageServerClient? ReadyClient => starting is { IsCompletedSuccessfully: true } ? client : null;
    internal bool IsPrimary(CSharpLanguageService service) => services.Count > 0 && ReferenceEquals(services[0], service);

    internal static CSharpServerSession Acquire(string projectPath, CSharpLanguageService service)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        if (!Sessions.TryGetValue(root, out var session)) Sessions[root] = session = new(root);
        session.services.Add(service);
        return session;
    }
    internal void Release(CSharpLanguageService service)
    {
        if (!services.Remove(service) || services.Count > 0) return;
        if (Sessions.TryGetValue(root, out var current) && ReferenceEquals(current, this)) Sessions.Remove(root);
        Stop();
    }
    /// <summary>A failed start stays failed (so every editor does not retry it) until the C# server action asks again.</summary>
    internal void AllowRetry() { if (client is null) starting = null; }
    internal Task StartAsync(string executable) => starting ??= StartCoreAsync(executable);
    private async Task StartCoreAsync(string executable)
    {
        var server = new LanguageServerClient(executable, root);
        client = server;
        server.Notification += (method, parameters) =>
        {
            if (method != "textDocument/publishDiagnostics" || !parameters.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String || uri.GetString() is not { } key) return;
            dispatcher.BeginInvoke(() => { if (ReferenceEquals(client, server) && documents.TryGetValue(key, out var document)) document.Publish(parameters); });
        };
        server.Failed += message => dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(client, server)) return;
            Stop();
            foreach (var (index, service) in services.ToArray().Index()) service.ServerFailed(message, index == 0);
        });
        try { await server.InitializeAsync(); }
        catch { server.Dispose(); if (ReferenceEquals(client, server)) { client = null; documents.Clear(); } starting = null; throw; }
    }
    private void Stop() { client?.Dispose(); client = null; starting = null; documents.Clear(); }
    /// <summary>The server's copy of a file, shared by every editor buffer (in any panel) that shows it.</summary>
    internal LanguageDocument Document(string path)
    {
        var uri = LanguageServerClient.FileUri(path);
        if (!documents.TryGetValue(uri, out var document)) documents[uri] = document = new(this, client ?? throw new InvalidOperationException("The C# server is not running."), path);
        return document;
    }
    /// <summary>Removes a document whose last buffer closed; false when it belongs to a server that has since stopped.</summary>
    internal bool Forget(LanguageDocument document)
    {
        var uri = LanguageServerClient.FileUri(document.Path);
        return documents.TryGetValue(uri, out var current) && ReferenceEquals(current, document) && documents.Remove(uri);
    }
}

/// <summary>One file as the server sees it. didOpen is sent for the first buffer and didClose after the last; every change is a
/// full-text didChange with the next version, so the last writer wins. A buffer whose text was overwritten by another buffer of the
/// same file re-sends its text before a position request, and accepts only diagnostics published for its own version.</summary>
internal sealed class LanguageDocument
{
    private readonly CSharpServerSession session;
    private string text = "";
    private int users;
    internal LanguageDocument(CSharpServerSession session, LanguageServerClient server, string path) { this.session = session; Server = server; Path = path; }
    internal LanguageServerClient Server { get; }
    internal string Path { get; }
    internal int Version { get; private set; }
    /// <summary>The latest queued notification; didOpen, didChange and didClose for this file are sent in order.</summary>
    internal Task Sync { get; private set; } = Task.CompletedTask;
    internal JsonElement? LastDiagnostics { get; private set; }
    internal event Action<JsonElement>? Diagnostics;

    /// <summary>Adds a buffer and returns the version matching its text (no notification when it equals the server's text).</summary>
    internal int Open(string bufferText)
    {
        if (++users > 1 && bufferText == text) return Version;
        if (users > 1) return Change(bufferText);
        text = bufferText; var version = ++Version;
        Sync = Server.OpenAsync(Path, bufferText, version);
        return version;
    }
    internal int Change(string bufferText)
    {
        text = bufferText; var version = ++Version;
        Sync = After(Sync, () => Server.ChangeAsync(Path, bufferText, version));
        return version;
    }
    internal void Close()
    {
        if (--users > 0 || !session.Forget(this)) return;
        // Nobody awaits a closed document; a server that already stopped makes didClose fail, which is fine.
        Sync = After(Sync, () => Server.CloseAsync(Path));
        _ = Sync.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }
    internal bool Holds(string bufferText) => bufferText == text;
    internal void Publish(JsonElement parameters) { LastDiagnostics = parameters; Diagnostics?.Invoke(parameters); }
    private static async Task After(Task previous, Func<Task> send)
    {
        try { await previous; } catch (Exception) { /* Reported by whoever awaited it; full-text changes still resynchronize. */ }
        await send();
    }
}
