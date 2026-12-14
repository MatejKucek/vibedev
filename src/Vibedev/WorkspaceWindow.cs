using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using AvalonDock.Serializer.Xml;
using AvalonDock.Themes;
using Microsoft.Win32;
using Vibedev.Core;
using Vibedev.Services;
using Vibedev.Views;

namespace Vibedev;

public partial class MainWindow : Window
{
    private readonly WorkspaceStore store;
    private readonly WorkspaceState state;
    private readonly GitService git = new();
    private readonly DashboardView dashboard;
    // One terminal per project, created the first time it is shown or used; the fallback serves when no project is active.
    private readonly Dictionary<ProjectState, TerminalControl> terminals = [];
    private TerminalControl? fallbackTerminal, visibleTerminal;
    private ProjectState? terminalProject;
    private readonly Dictionary<string, ProjectView> views = [];
    private readonly HashSet<LayoutDocument> allowedClose = [];
    private readonly HashSet<LayoutDocument> replacing = [];
    private readonly List<SidebarRow> sidebarRows = [];
    private readonly List<(int Offset, string Directory)> outputContexts = [];
    private int outputLength;
    private readonly DispatcherTimer refreshTimer;
    private readonly DispatcherTimer fileStatusTimer;
    private readonly DispatcherTimer claudeTimer;
    private readonly DispatcherTimer workspaceSaveTimer;
    private readonly DispatcherTimer fetchTimer;
    private readonly ClaudeSessionReader claudeSessions;
    private readonly HashSet<ProjectState> pendingGitRefresh = [];
    private readonly HashSet<ProjectState> fetchFailed = [];
    private bool fetching;
    private readonly Dictionary<ProjectState, (GitStatus? Git, bool Busy, bool Failed, string Activity)> viewStates = [];
    private ProjectState? viewRunningProject;
    private ListBoxItem? sidebarDrag;
    private readonly string baseTitle;
    private bool readingClaude, pendingGitRefreshAll, refreshingAll, sidebarRebuildPending, restoringSession, savingLayout;
    private bool closing, checkingClose, listing, refreshing, pulling, loaded;
    private ProjectFocusMode? focusMode;
    private LayoutDocument? focusedDocument;
    private (ILayoutElement Element, ILayoutContainer Parent)[] focusLayout = [];
    private Window? focusedFloatingWindow;
    private WindowState previousFloatingState;
    private CancellationTokenSource operations = new();
    public List<ProjectState> Projects { get; } = [];
    public IReadOnlyList<ProjectState> OpenProjects => Documents().Select(d => d.Content).OfType<ProjectView>().Select(v => v.Project).Distinct().ToArray();
    public ProjectState? RunningProject { get; private set; }
    public bool ProjectSidebarVisible => ProjectsSidebar.Visibility == Visibility.Visible;
    public bool TerminalVisible => TerminalPanel.Visibility == Visibility.Visible;
    public bool DashboardVisible => DashboardHost.Visibility == Visibility.Visible;
    public bool FocusModeActive => focusedDocument is not null;
    internal bool IsPulling => pulling;
    internal GitService Git => git;
    internal DashboardView Dashboard => dashboard;
    /// <summary>The terminal shown in the bottom Terminal tab: the active project's, or the shared fallback.</summary>
    internal TerminalControl? VisibleTerminal => visibleTerminal;
    internal TerminalControl? TerminalOf(ProjectState project) => terminals.GetValueOrDefault(project);

    public MainWindow() : this(null) { }
    public MainWindow(string? stateDirectory, ClaudeSessionReader? claudeSessions = null)
    {
        this.claudeSessions = claudeSessions ?? new();
        InitializeComponent(); baseTitle = Title;
        store = new(stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vibedev"));
        try { state = store.Load(); }
        catch (Exception ex) { state = new(); Log("Could not read saved workspace: " + ex.Message); }
        Width = Math.Clamp(state.Width, 1000, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(state.Height, 640, SystemParameters.VirtualScreenHeight);
        SetProjectSidebarVisible(state.ProjectSidebarVisible);
        SetTerminalVisible(state.TerminalVisible);
        foreach (var entry in state.Projects.DistinctBy(p => p.Id)) Projects.Add(new(entry));
        dashboard = new(this); DashboardHost.Child = dashboard; DashboardHost.ContextMenu = dashboard.ContextMenu;
        BottomTabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.Source, BottomTabs) && BottomTabs.SelectedIndex == 0) ShowTerminal(terminalProject); };
        OperationOutput.PreviewMouseLeftButtonDown += async (_, e) =>
        {
            if (e.ClickCount != 2 && Keyboard.Modifiers != ModifierKeys.Control) return;
            var index = OperationOutput.GetCharacterIndexFromPoint(e.GetPosition(OperationOutput), true);
            if (index < 0) return;
            var line = OperationOutput.GetLineIndexFromCharacterIndex(index);
            var directory = outputContexts.LastOrDefault(c => c.Offset <= index).Directory ?? Environment.CurrentDirectory;
            if (BuildLocation.Parse(OperationOutput.GetLineText(line), directory) is not { } location) return;
            e.Handled = true; await OpenLocationAsync(location);
        };
        OperationOutput.ToolTip = "Ctrl+click or double-click a build error to open its file and line";
        Dock.Theme = new Vs2013DarkTheme();
        var tabMenu = new ContextMenu { Style = (Style)FindResource("ProjectContextMenu") };
        tabMenu.Opened += (_, _) =>
        {
            tabMenu.Items.Clear();
            if (tabMenu.DataContext is not LayoutItem { LayoutElement: LayoutDocument document }) return;
            PopulateProjectMenu(tabMenu, document);
        };
        Dock.DocumentContextMenu = tabMenu;
        Dock.LayoutChanged += (_, _) => { ExitFocusMode(); ConfigureProjectPanes(); ScheduleWorkspaceSave(); };
        InitializeLayout();
        Dock.DocumentClosing += async (_, e) =>
        {
            if (focusedDocument == e.Document) ExitFocusMode();
            if (allowedClose.Remove(e.Document) || e.Document.Content is not ProjectView view) return;
            e.Cancel = true;
            if (await view.CanCloseAsync()) { allowedClose.Add(e.Document); e.Document.Close(); }
        };
        Dock.DocumentClosed += (_, e) =>
        {
            if (e.Document.ContentId is { } id && views.Remove(id, out var view)) view.Dispose();
            if (!closing) { dashboard.Refresh(); UpdateSidebarActiveProject(); ScheduleWorkspaceSave(); }
        };
        Dock.ActiveContentChanged += (_, _) =>
        {
            if (focusedDocument is not null && !ReferenceEquals(Dock.ActiveContent, focusedDocument.Content)) ExitFocusMode();
            UpdateActiveProjectBorders();
            UpdateDashboardButton();
        };
        SourceInitialized += (_, _) => { var flag = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref flag, sizeof(int)); };
        Loaded += async (_, _) =>
        {
            if (loaded) return; loaded = true; restoringSession = true;
            try
            {
                RestoreLayout(); Redraw(); ShowTerminal(sidebarActiveProject);
                foreach (var (id, view) in views.ToArray())
                    if (state.OpenFiles.TryGetValue(id, out var paths))
                        foreach (var path in paths.Where(File.Exists)) await view.OpenFileAsync(path);
            }
            // Saving a half-restored session would drop the files not yet reopened.
            finally { restoringSession = false; }
            await RefreshStatusesAsync();
            await RefreshClaudeSessionsAsync();
        };
        Closing += Window_Closing;
        Closed += (_, _) => LaunchPendingUpdate();
        PreviewKeyDown += (_, e) =>
        {
            HandleFocusKey(e);
            if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; ToggleProjectSidebar(); }
            if (e.Key == Key.Oem3 && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; ToggleTerminal(); }
        };
        refreshTimer = new(TimeSpan.FromSeconds(15), DispatcherPriority.Background, async (_, _) => await RefreshStatusesAsync(), Dispatcher);
        fileStatusTimer = new(TimeSpan.FromMilliseconds(750), DispatcherPriority.Background, async (_, _) =>
        {
            fileStatusTimer!.Stop();
            var only = pendingGitRefreshAll ? null : pendingGitRefresh.ToArray();
            pendingGitRefreshAll = false; pendingGitRefresh.Clear();
            await RefreshStatusesAsync(only);
        }, Dispatcher);
        fileStatusTimer.Stop();
        claudeTimer = new(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) => await RefreshClaudeSessionsAsync(), Dispatcher);
        workspaceSaveTimer = new(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            workspaceSaveTimer!.Stop();
            if (closing || !loaded || restoringSession) return;
            SaveWorkspace();
            // Focus mode collapses sibling panes; ExitFocusMode schedules the layout save instead.
            if (!FocusModeActive) SaveLayout();
        }, Dispatcher);
        workspaceSaveTimer.Stop();
        // git status never contacts the remote; fetch about 20 s after startup, then every 10 minutes, so "behind" counts stay current.
        fetchTimer = new(TimeSpan.FromSeconds(20), DispatcherPriority.Background, async (_, _) => { fetchTimer!.Interval = TimeSpan.FromMinutes(10); await FetchAllAsync(); }, Dispatcher);
    }
    /// <summary>Quiet background `git fetch` for every Git project, four at a time; no Busy state, no output tab switch, one logged failure per project until it succeeds again.</summary>
    internal async Task FetchAllAsync()
    {
        if (fetching || pulling || closing || !loaded) return;
        fetching = true;
        try
        {
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(Projects.Where(p => p.Git?.IsRepository == true).ToArray().Select(async project =>
            {
                await gate.WaitAsync();
                try
                {
                    if (project.Busy || pulling || closing || !Projects.Contains(project)) return;
                    // A hanging remote would hold the project's Git lock and stall status refreshes.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operations.Token); timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    CommandResult result;
                    try { result = await git.FetchAsync(project.Entry.Path, null, timeout.Token); }
                    catch (OperationCanceledException) when (!operations.IsCancellationRequested) { result = new(-1, "timed out after 2 minutes"); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { result = new(-1, ex.Message); }
                    if (closing || !Projects.Contains(project)) return;
                    if (result.Success) fetchFailed.Remove(project);
                    else if (fetchFailed.Add(project)) Log($"[{project.Entry.Name}] Background fetch failed: {result.Output.Trim()}");
                    ScheduleGitRefresh(project);
                }
                finally { gate.Release(); }
            }));
        }
        finally { fetching = false; }
    }
    /// <summary>Makes the project's terminal (null = shared fallback) the visible one. It is created only when the Terminal tab displays it or <paramref name="create"/> is set.</summary>
    private TerminalControl? ShowTerminal(ProjectState? project, bool create = false)
    {
        if (closing || !loaded) return null;
        if (project is not null && !Projects.Contains(project)) project = null;
        terminalProject = project;
        var target = project is null ? fallbackTerminal : terminals.GetValueOrDefault(project);
        if (target is null && (create || TerminalVisible && BottomTabs.SelectedIndex == 0)) target = CreateTerminal(project);
        if (!ReferenceEquals(target, visibleTerminal))
        {
            // Hidden (not collapsed) keeps every terminal at the panel size, so background shells keep their layout.
            foreach (var child in TerminalHost.Children.OfType<TerminalControl>()) child.Visibility = ReferenceEquals(child, target) ? Visibility.Visible : Visibility.Hidden;
            visibleTerminal = target;
        }
        UpdateTerminalLabel();
        return target;
    }
    private TerminalControl CreateTerminal(ProjectState? project)
    {
        var terminal = new TerminalControl(project?.Entry.Path, project?.Entry.Name) { Visibility = Visibility.Hidden };
        terminal.Log += Log;
        terminal.TaskOutput += (line, directory) => LogAt(line, directory);
        terminal.LocationActivated += async location => await OpenLocationAsync(location);
        terminal.StateChanged += _ => { if (ReferenceEquals(terminal, visibleTerminal)) UpdateTerminalLabel(); Redraw(); };
        if (project is null) fallbackTerminal = terminal; else terminals[project] = terminal;
        TerminalHost.Children.Add(terminal);
        return terminal;
    }
    private void UpdateTerminalLabel()
    {
        TerminalLabel.Text = visibleTerminal?.State ?? "PowerShell · " + (terminalProject?.Entry.Name ?? "shared");
        StopButton.IsEnabled = visibleTerminal?.IsRunning == true;
    }
    /// <summary>Shows the bottom panel with the project's terminal, creating it if needed.</summary>
    private TerminalControl? RevealTerminal(ProjectState project)
    {
        terminalProject = project;
        SetTerminalVisible(true); BottomTabs.SelectedIndex = 0;
        return ShowTerminal(project, true);
    }
    /// <summary>Types a command into the project's interactive shell, unless a project run occupies that terminal.</summary>
    internal async Task<bool> RunInTerminalAsync(ProjectState project, string command)
    {
        if (closing || !Projects.Contains(project)) return false;
        if (RunningProject == project || TerminalOf(project)?.IsRunning == true) { SetStatus($"{project.Entry.Name}'s terminal is busy with a project run; stop it first."); return false; }
        if (RevealTerminal(project) is not { } terminal) return false;
        try
        {
            if (!await terminal.SendLineAsync(command)) { SetStatus($"{project.Entry.Name}'s terminal is busy; command not sent."); return false; }
            terminal.FocusTerminal(); SetStatus($"{project.Entry.Name} · {command}"); return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { SetStatus("Terminal is not ready: " + ex.Message); return false; }
    }
    /// <summary>Debounced save of workspace state and the dock layout, so a crash keeps the current session.</summary>
    internal void ScheduleWorkspaceSave()
    {
        if (closing || !loaded || restoringSession || savingLayout) return;
        workspaceSaveTimer.Stop(); workspaceSaveTimer.Start();
    }
    private void SaveLayout()
    {
        savingLayout = true;
        try
        {
            Directory.CreateDirectory(store.DirectoryPath);
            var temp = store.LayoutPath + ".tmp"; new XmlLayoutSerializer(Dock).Serialize(temp); File.Move(temp, store.LayoutPath, true);
        }
        catch (Exception ex) { Log("Layout save failed: " + ex.Message); }
        finally { savingLayout = false; }
    }
    internal async Task RefreshClaudeSessionsAsync()
    {
        if (readingClaude || closing || !loaded) return;
        readingClaude = true;
        var projects = Projects.ToArray();
        try
        {
            var updates = await Task.Run(() =>
            {
                var snapshot = claudeSessions.Read();
                var matches = ClaudeProjectMatcher.MatchAll(projects.Select(p => p.Entry.Path), snapshot.Sessions);
                return projects.Select(project => (Project: project, Sessions: matches[project.Entry.Path], snapshot.Warning)).ToArray();
            });
            if (closing) return;
            var changed = false; var newlyWaiting = 0;
            foreach (var update in updates)
            {
                if (!Projects.Contains(update.Project)) continue;
                var activity = update.Project.Claude;
                var wasWaiting = IsWaiting(update.Project);
                changed |= !activity.Sessions.SequenceEqual(update.Sessions) || activity.Warning != update.Warning;
                activity.Update(update.Sessions, update.Warning);
                if (!wasWaiting && IsWaiting(update.Project)) newlyWaiting++;
            }
            if (changed) RefreshClaudeIndicators();
            // Floating project windows count as Vibedev being in front.
            if (newlyWaiting > 0 && !(Application.Current?.Windows.OfType<Window>().Any(w => w.IsActive) ?? IsActive)) FlashTaskbar();
        }
        catch (Exception ex)
        {
            if (!closing)
            {
                foreach (var project in projects) project.Claude.Update(project.Claude.Sessions, "Cannot refresh Claude sessions: " + ex.Message);
                RefreshClaudeIndicators();
            }
        }
        finally { readingClaude = false; }
    }
    internal void UpdateOpenTaskCount(ProjectState project, int count)
    {
        if (project.OpenTaskCount == count) return;
        project.OpenTaskCount = count;
        if (closing) return;
        if (sidebarRows.FirstOrDefault(r => r.Project == project) is { } row) SetTaskCount(row.Tasks, count);
        RefreshClaudeIndicators();
    }
    private void RefreshClaudeIndicators()
    {
        foreach (var row in sidebarRows) DashboardView.UpdateIndicator(row.Indicator, row.Project);
        dashboard.Refresh(); UpdateWaitingTitle();
    }
    private static bool IsWaiting(ProjectState project) => project.Claude.Light(project.OpenTaskCount) == ClaudeActivityLight.Orange;
    private void UpdateWaitingTitle()
    {
        var waiting = Projects.Count(IsWaiting);
        var title = waiting > 0 ? $"{baseTitle} · {waiting} waiting" : baseTitle;
        if (Title != title) Title = title;
    }
    /// <summary>Flashes the taskbar button until Vibedev comes to the foreground.</summary>
    private void FlashTaskbar()
    {
        var handle = new WindowInteropHelper(this).Handle; if (handle == IntPtr.Zero) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = 3 /* FLASHW_ALL */ | 12 /* FLASHW_TIMERNOFG */ };
        FlashWindowEx(ref info);
    }
    // W opens the next project whose Claude session waits for input, in sidebar order after the active project.
    private bool OpenNextWaitingProject()
    {
        var active = (Documents().FirstOrDefault(d => d.IsActive)?.Content as ProjectView)?.Project ?? sidebarActiveProject;
        var start = active is null ? -1 : Projects.IndexOf(active);
        for (var i = 1; i <= Projects.Count; i++)
        {
            var project = Projects[(start + i) % Projects.Count];
            if (IsWaiting(project)) { OpenProject(project); return true; }
        }
        return false;
    }
    private void ConfigureProjectPanes()
    {
        Dock.Layout.Updated -= ProjectLayoutUpdated;
        Dock.Layout.Updated += ProjectLayoutUpdated;
        ProjectLayoutUpdated(null, EventArgs.Empty);
    }
    private void ProjectLayoutUpdated(object? sender, EventArgs e)
    {
        if (FocusModeActive && !focusLayout.SequenceEqual(Dock.Layout.Descendents().Select(element => (element, element.Parent)))) ExitFocusMode();
        foreach (var pane in Dock.Layout.Descendents().OfType<LayoutDocumentPane>()) pane.ShowHeader = false;
        UpdateActiveProjectBorders();
        UpdateDashboardButton();
        if (!closing && !dashboard.DisplayedProjects.SequenceEqual(OpenProjects)) dashboard.Refresh();
        ScheduleWorkspaceSave();
    }
    private void InitializeLayout()
    {
        var pane = new LayoutDocumentPane();
        Dock.Layout = new LayoutRoot { RootPanel = new LayoutPanel(new LayoutDocumentPaneGroup(pane)) };
        SetDashboardVisible(state.DashboardVisible);
    }
    internal void RestoreLayout()
    {
        if (!File.Exists(store.LayoutPath)) return;
        try
        {
            var serializer = new XmlLayoutSerializer(Dock);
            serializer.LayoutSerializationCallback += (_, e) =>
            {
                var id = e.Model.ContentId;
                if (id == "dashboard") { e.Cancel = true; return; }
                if (id is null || !state.PanelProjects.TryGetValue(id, out var path) || Projects.FirstOrDefault(p => p.Entry.Id == new ProjectEntry(path).Id) is not { } project) { e.Cancel = true; return; }
                e.Content = CreateView(project, id);
            };
            serializer.Deserialize(store.LayoutPath);
            Dock.Layout.CollectGarbage();
            foreach (var pane in Dock.Layout.Descendents().OfType<LayoutDocumentPane>())
                if (!pane.Children.Any(d => d.IsSelected) && pane.Children.FirstOrDefault() is { } first) first.IsSelected = true;
            foreach (var doc in Documents()) WireView(doc);
            SetDashboardVisible(state.DashboardVisible);
        }
        catch (Exception ex) { foreach (var view in views.Values) view.Dispose(); views.Clear(); InitializeLayout(); Log("Saved layout could not be restored: " + ex.Message); }
    }
    internal IEnumerable<LayoutDocument> Documents() => Dock.Layout.Descendents().OfType<LayoutDocument>();
    private LayoutDocumentPane MainPane()
    {
        var pane = Dock.Layout.RootPanel.Descendents().OfType<LayoutDocumentPane>().FirstOrDefault();
        if (pane is not null) return pane;
        pane = new(); Dock.Layout.RootPanel.Children.Add(new LayoutDocumentPaneGroup(pane)); return pane;
    }
    private ProjectView CreateView(ProjectState project, string id)
    {
        var view = new ProjectView(this, project); views[id] = view; return view;
    }
    private LayoutDocument NewProjectDocument(ProjectState project)
    {
        var id = "project-" + Guid.NewGuid().ToString("N");
        var doc = new LayoutDocument { ContentId = id, Title = project.Entry.Name, Content = CreateView(project, id), CanClose = true, CanFloat = true };
        WireView(doc); return doc;
    }
    private void WireView(LayoutDocument doc)
    {
        if (doc.Content is not ProjectView view) return;
        doc.IsActiveChanged -= ProjectActiveChanged;
        doc.IsActiveChanged += ProjectActiveChanged;
        view.SetActive(doc.IsActive);
        view.PreviewMouseDown += (_, e) =>
        {
            doc.IsSelected = true; doc.IsActive = true;
            if (!IsTextInput(e.OriginalSource as DependencyObject) && !IsDropDown(e.OriginalSource as DependencyObject)) view.Focus();
        };
        view.GotKeyboardFocus += (_, _) => { doc.IsSelected = true; doc.IsActive = true; };
        view.SplitRequested = orientation => Split(doc, orientation);
        view.FloatRequested = () => { ExitFocusMode(); doc.Float(); };
        view.CloseRequested = () => doc.Close();
        view.DragRequested = point => DragProjectDocument(doc, point);
        var menu = CreateProjectContextMenu(() => doc);
        view.ContextMenu = menu;
        view.ProjectTitle.ContextMenu = menu;
        doc.ToolTip = view.Project.Entry.Path + "\nRight-click to reorder, replace or swap project panels";
    }
    private void ProjectActiveChanged(object? sender, EventArgs e) => UpdateActiveProjectBorders();
    private void UpdateActiveProjectBorders()
    {
        foreach (var document in Documents())
            if (document.Content is ProjectView view) view.SetActive(document.IsActive);
        UpdateSidebarActiveProject();
    }
    // Keep the last active project highlighted while focus is in the terminal or sidebar.
    private ProjectState? sidebarActiveProject;
    internal ProjectState? SidebarActiveProject => sidebarActiveProject;
    private void UpdateSidebarActiveProject()
    {
        var open = Documents().Select(d => d.Content).OfType<ProjectView>().Select(v => v.Project).ToHashSet();
        var previous = sidebarActiveProject;
        sidebarActiveProject =(Documents().FirstOrDefault(d => d.IsActive)?.Content as ProjectView)?.Project
            ?? (sidebarActiveProject is not null && open.Contains(sidebarActiveProject) ? sidebarActiveProject : null);
        foreach (var row in sidebarRows)
        {
            var active = row.Project == sidebarActiveProject;
            row.Frame.Background = active ? Ui.Brush("#2C2838") : System.Windows.Media.Brushes.Transparent;
            row.Frame.BorderBrush = active ? Ui.Brush("#A78BFA") : System.Windows.Media.Brushes.Transparent;
            row.Name.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            row.Name.Foreground = Ui.Brush(active || open.Contains(row.Project) ? "#F4F4F5" : "#D4D4DC");
        }
        // The bottom Terminal tab follows the same notion of the active project; a Run may show another until this changes.
        if (previous != sidebarActiveProject) ShowTerminal(sidebarActiveProject);
    }
    // Tests synthesize key events, which cannot change the real keyboard state.
    // 1-9 switch to the numbered sidebar project; C jumps to the active project's commit message;
    // W cycles through projects whose Claude session waits for input.
    private bool HandleProjectKey(KeyEventArgs e)
    {
        var number = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D0 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad0 : 0;
        if (number > 0)
        {
            e.Handled = true;
            if (!e.IsRepeat && number <= numberedProjects.Count) OpenProject(numberedProjects[number - 1]);
            return true;
        }
        if (e.Key == Key.W)
        {
            if (!Projects.Any(IsWaiting)) return false;
            e.Handled = true;
            if (!e.IsRepeat) OpenNextWaitingProject();
            return true;
        }
        if (e.Key is not (Key.C or Key.R)) return false;
        if (Documents().FirstOrDefault(d => d.IsActive && d.Content is ProjectView)?.Content is not ProjectView active) return false;
        e.Handled = true;
        if (e.IsRepeat) return true;
        if (e.Key == Key.C) active.ShowCommit(); else _ = PullOneAsync(active.Project);
        return true;
    }
    /// <summary>Pulls one project with the same sidebar spinner and result mark as Pull all.</summary>
    internal async Task PullOneAsync(ProjectState project)
    {
        if (project.Busy || pulling || closing) return;
        project.Pull = PullState.Pulling; Redraw(project);
        try { project.Pull = await GitActionAsync(project, "pull") ? PullState.Succeeded : PullState.Failed; }
        finally { if (project.Pull == PullState.Pulling) project.Pull = PullState.None; Redraw(project); }
    }
    private List<ProjectState> numberedProjects = [];
    internal Func<ModifierKeys> Modifiers { get; set; } = () => Keyboard.Modifiers;
    internal void HandleFocusKey(KeyEventArgs e)
    {
        var modifiers = Modifiers();
        if (!e.Handled && modifiers == ModifierKeys.None && !IsTextInput(e.OriginalSource as DependencyObject) && HandleProjectKey(e)) return;
        if (e.Handled || e.Key != Key.F || modifiers is not (ModifierKeys.None or ModifierKeys.Shift) || IsTextInput(e.OriginalSource as DependencyObject)) return;
        if (e.IsRepeat) { e.Handled = true; return; }
        var active = Documents().FirstOrDefault(d => d.IsActive && d.Content is ProjectView)?.Content as ProjectView;
        if (modifiers == ModifierKeys.Shift)
        {
            if (!FocusModeActive && active is null) return;
            e.Handled = true;
            ToggleFocusMode();
        }
        else if (active is not null)
        {
            e.Handled = true;
            _ = active.ShowFileFinderAsync();
        }
    }
    private static bool IsTextInput(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is TextBoxBase or PasswordBox or ICSharpCode.AvalonEdit.TextEditor or TerminalControl || element is ComboBox { IsEditable: true }) return true;
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }
    // Stealing focus from a ComboBox closes its dropdown before the click selects anything.
    private static bool IsDropDown(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ComboBox or ComboBoxItem) return true;
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }
    public void ToggleFocusMode()
    {
        if (FocusModeActive) { ExitFocusMode(); return; }
        var document = Documents().FirstOrDefault(d => d.IsActive && d.Content is ProjectView);
        if (document?.Content is not ProjectView view) return;
        view.UpdateLayout();
        focusedDocument = document;
        focusLayout = Dock.Layout.Descendents().Select(element => (element, element.Parent)).ToArray();
        focusMode = new(view);
        if (document.IsFloating && Application.Current.Windows.OfType<LayoutFloatingWindowControl>()
            .FirstOrDefault(window => window.Model.Descendents().Contains(document)) is { } floating)
        {
            focusedFloatingWindow = floating; previousFloatingState = floating.WindowState;
            SetFloatingFocusState(floating, WindowState.Maximized);
        }
    }
    private void ExitFocusMode()
    {
        if (focusedDocument is not null) ScheduleWorkspaceSave();
        focusedDocument = null;
        focusMode?.Dispose(); focusMode = null; focusLayout = [];
        if (focusedFloatingWindow is { } floating)
        {
            focusedFloatingWindow = null;
            SetFloatingFocusState(floating, previousFloatingState);
        }
    }
    private static void SetFloatingFocusState(Window window, WindowState state)
    {
        // AvalonDock tracks native maximize/restore commands and rejects direct WindowState restores.
        SendMessage(new WindowInteropHelper(window).Handle, 0x0112 /* WM_SYSCOMMAND */,
            new IntPtr(state == WindowState.Maximized ? 0xF030 /* SC_MAXIMIZE */ : 0xF120 /* SC_RESTORE */), IntPtr.Zero);
    }
    internal ContextMenu CreateProjectContextMenu(ProjectState project) => CreateProjectContextMenu(() =>
        Documents().FirstOrDefault(d => d.Content is ProjectView v && v.Project == project && d.IsActive) ??
        Documents().FirstOrDefault(d => d.Content is ProjectView v && v.Project == project));

    private ContextMenu CreateProjectContextMenu(Func<LayoutDocument?> target)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("ProjectContextMenu") };
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            if (target() is { } document) PopulateProjectMenu(menu, document);
        };
        return menu;
    }
    internal void PopulateProjectMenu(ContextMenu menu, LayoutDocument document)
    {
        if (document.Content is ProjectView current)
        {
            var gitMenu = new MenuItem { Header = "Git", IsEnabled = current.Project.Git?.IsRepository == true && !current.Project.Busy };
            var review = new MenuItem { Header = "Review changes / commit staged" };
            review.Click += (_, _) => { document.IsActive = true; document.IsSelected = true; current.ShowGit(); };
            gitMenu.Items.Add(review);
            foreach (var (label, action) in new[] { ("Pull", "pull"), ("Push", "push"), ("Commit all changes…", "commit") })
            {
                var item = new MenuItem { Header = label };
                item.Click += (_, _) => GitAction(current.Project, action); gitMenu.Items.Add(item);
            }
            var refresh = new MenuItem { Header = "Refresh status" }; refresh.Click += (_, _) => RefreshStatuses();
            menu.Items.Add(gitMenu); menu.Items.Add(refresh); menu.Items.Add(new Separator());
            var swap = new MenuItem { Header = "Swap with project", ToolTip = "Exchange tab positions or split/floating panel positions" };
            var peers = Documents().Where(d => d != document && d.Content is ProjectView).ToArray();
            for (var i = 0; i < peers.Length; i++)
            {
                var target = peers[i]; var item = new MenuItem { Header = $"{i + 1}. {((ProjectView)target.Content).Project.Entry.Name}", ToolTip = ((ProjectView)target.Content).Project.Entry.Path };
                item.Click += (_, _) => SwapProjectDocuments(document, target); swap.Items.Add(item);
            }
            swap.IsEnabled = peers.Length > 0; menu.Items.Add(swap);
            var replace = new MenuItem { Header = "Replace project", ToolTip = "Open a different project in this panel, checking unsaved files first" };
            foreach (var project in Projects.Where(p => p != current.Project))
            {
                var item = new MenuItem { Header = project.Entry.Name, ToolTip = project.Entry.Path };
                item.Click += async (_, _) => await ReplaceProjectAsync(document, project); replace.Items.Add(item);
            }
            replace.IsEnabled = replace.Items.Count > 0 && !replacing.Contains(document); menu.Items.Add(replace);
            if (document.Parent is LayoutDocumentPane pane)
            {
                var left = new MenuItem { Header = "Move tab left", IsEnabled = pane.Children.IndexOf(document) > 0 };
                left.Click += (_, _) => { var index = pane.Children.IndexOf(document); if (index > 0) pane.MoveChild(index, index - 1); }; menu.Items.Add(left);
                var right = new MenuItem { Header = "Move tab right", IsEnabled = pane.Children.IndexOf(document) < pane.Children.Count - 1 };
                right.Click += (_, _) => { var index = pane.Children.IndexOf(document); if (index >= 0 && index < pane.Children.Count - 1) pane.MoveChild(index, index + 1); }; menu.Items.Add(right);
            }
            var isFloating = document.IsFloating;
            var floating = new MenuItem { Header = isFloating ? "Dock project" : "Float project", IsEnabled = isFloating ? document.CanMove : document.CanFloat && Dock.AllowFloatingWindows };
            floating.Click += (_, _) =>
            {
                ExitFocusMode();
                if (document.IsFloating) document.Dock(); else document.Float();
                document.IsActive = true; document.IsSelected = true; dashboard.Refresh(); SaveWorkspace(); ScheduleWorkspaceSave();
            };
            menu.Items.Add(floating);
            menu.Items.Add(new Separator());
        }
        var close = new MenuItem { Header = "Close project", IsEnabled = document.CanClose }; close.Click += (_, _) => document.Close(); menu.Items.Add(close);
        if (document.Content is ProjectView owner)
        {
            var remove = new MenuItem { Header = "Remove from workspace", ToolTip = "Close its panels and unregister it; files on disk are kept", IsEnabled = !owner.Project.Busy && RunningProject != owner.Project };
            remove.Click += async (_, _) => await RemoveProjectAsync(owner.Project); menu.Items.Add(remove);
        }
        foreach (var item in menu.Items.OfType<MenuItem>()) item.Style = (Style)FindResource("ProjectMenuItem");
    }
    internal async Task<bool> ReplaceProjectAsync(LayoutDocument document, ProjectState project)
    {
        if (closing || !Projects.Contains(project) || document.Content is not ProjectView previous || previous.Project == project || !replacing.Add(document)) return false;
        try
        {
            if (!await previous.CanCloseAsync() || closing || !ReferenceEquals(document.Content, previous) || !Documents().Contains(document)) return false;
            ExitFocusMode();
            var replacement = CreateView(project, document.ContentId);
            document.Content = replacement; document.Title = project.Entry.Name; WireView(document);
            previous.Dispose();
            document.IsSelected = true; document.IsActive = true; UpdateSidebarActiveProject();
            dashboard.Refresh(); SaveWorkspace(); ScheduleWorkspaceSave(); return true;
        }
        finally { replacing.Remove(document); }
    }
    internal void SwapProjectDocuments(LayoutDocument first, LayoutDocument second)
    {
        if (first == second || first.Content is not ProjectView || second.Content is not ProjectView || first.Parent is not LayoutDocumentPane firstPane || second.Parent is not LayoutDocumentPane secondPane) return;
        ExitFocusMode();
        if (ReferenceEquals(firstPane, secondPane))
        {
            var a = firstPane.Children.IndexOf(first); var b = firstPane.Children.IndexOf(second);
            firstPane.MoveChild(a, b); firstPane.MoveChild(a < b ? b - 1 : b + 1, a);
        }
        else
        {
            var placeholder = new LayoutDocument();
            firstPane.ReplaceChild(first, placeholder); secondPane.ReplaceChild(second, first); firstPane.ReplaceChild(placeholder, second);
        }
        first.IsActive = true; dashboard.Refresh(); SaveWorkspace(); ScheduleWorkspaceSave();
    }
    public void OpenProject(ProjectState project)
    {
        var existing = Documents().FirstOrDefault(d => d.Content is ProjectView v && v.Project == project);
        if (existing is null) { existing = NewProjectDocument(project); MainPane().Children.Add(existing); }
        existing.IsActive = true; existing.IsSelected = true; UpdateSidebarActiveProject(); ShowTerminal(project);
        dashboard.Refresh(); ScheduleWorkspaceSave();
    }
    internal LayoutDocument OpenProjectWindow(ProjectState project)
    {
        ExitFocusMode();
        var document = NewProjectDocument(project);
        document.FloatingWidth = Math.Clamp(Dock.ActualWidth, 640, 1000);
        document.FloatingHeight = Math.Clamp(Dock.ActualHeight, 400, 700);
        MainPane().Children.Add(document);
        document.IsSelected = true; document.IsActive = true;
        document.Float();
        dashboard.Refresh(); ScheduleWorkspaceSave();
        return document;
    }
    private void DragProjectDocument(LayoutDocument document, Point screenPosition)
    {
        if (closing || !document.CanFloat || !document.CanMove || !Dock.AllowFloatingWindows || !Documents().Contains(document)) return;
        ExitFocusMode();
        document.IsSelected = true; document.IsActive = true;
        var floating = document.FindParent<LayoutFloatingWindow>();
        if (floating is null || floating.Descendents().OfType<LayoutDocument>().Count() > 1) document.Float();
        // Float queues its window creation. Start the native move after that window is ready;
        // AvalonDock's move loop then supplies its normal docking targets and drop handling.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (closing || !Documents().Contains(document)) return;
            var window = Application.Current.Windows.OfType<LayoutFloatingWindowControl>()
                .FirstOrDefault(w => w.Model.Descendents().Contains(document));
            if (window is null || !window.IsVisible) return;
            var transform = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformFromDevice;
            var position = transform?.Transform(screenPosition) ?? screenPosition;
            window.WindowState = WindowState.Normal;
            window.Left = position.X - 24; window.Top = position.Y - 12;
            window.Activate();
            if (Mouse.LeftButton != MouseButtonState.Pressed) return;
            var coordinates = new IntPtr(unchecked((int)(((uint)(int)screenPosition.Y << 16) | ((uint)(int)screenPosition.X & 0xffff))));
            SendMessage(new WindowInteropHelper(window).Handle, 0x00A1 /* WM_NCLBUTTONDOWN */, new IntPtr(2) /* HTCAPTION */, coordinates);
            if (!closing) { SaveWorkspace(); ScheduleWorkspaceSave(); }
        });
    }
    private void Split(LayoutDocument source, Orientation orientation)
    {
        if (source.Parent is not LayoutDocumentPane pane) { Ui.Error("Dock this floating panel before splitting it.", this); return; }
        var project = ChooseProject(); if (project is null) return;
        SplitWithProject(source, orientation, project);
    }
    internal void SplitWithProject(LayoutDocument source, Orientation orientation, ProjectState project)
    {
        if (source.Parent is not LayoutDocumentPane pane || pane.Parent is not ILayoutContainer parent) return;
        ExitFocusMode();
        var group = new LayoutDocumentPaneGroup { Orientation = orientation, DockWidth = pane.DockWidth, DockHeight = pane.DockHeight };
        parent.ReplaceChild(pane, group); group.Children.Add(pane);
        var newPane = new LayoutDocumentPane(); var doc = NewProjectDocument(project); newPane.Children.Add(doc); group.Children.Add(newPane); doc.IsActive = true;
        dashboard.Refresh(); ScheduleWorkspaceSave();
    }
    private ProjectState? ChooseProject()
    {
        var dialog = new Window { Title = "Choose project for new panel", Owner = this, Width = 480, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new(20) };
        var text = Ui.Text("Choose a project to open beside this panel.", 14); text.Margin = new(0, 0, 0, 16); DockPanel.SetDock(text, System.Windows.Controls.Dock.Top); panel.Children.Add(text);
        var list = new ListBox(); foreach (var p in Projects) list.Items.Add(new ListBoxItem { Content = p.Entry.Name + "\n" + p.Entry.Path, Tag = p });
        var open = Ui.Button("Open panel", () => { if (list.SelectedItem is not null) dialog.DialogResult = true; }, true); open.Margin = new(0, 12, 0, 0); DockPanel.SetDock(open, System.Windows.Controls.Dock.Bottom); panel.Children.Add(open); panel.Children.Add(list);
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is not null) dialog.DialogResult = true; };
        dialog.Content = panel; return dialog.ShowDialog() == true ? (list.SelectedItem as ListBoxItem)?.Tag as ProjectState : null;
    }
    public void AddProject()
    {
        var picker = new OpenFolderDialog { Title = "Add existing coding project" };
        if (picker.ShowDialog(this) != true) return;
        AddPath(picker.FolderName); SaveWorkspace(); Redraw(); RefreshStatuses();
    }
    internal void AddPath(string path)
    {
        var entry = new ProjectEntry(Path.GetFullPath(path));
        if (Projects.All(p => p.Entry.Id != entry.Id)) Projects.Add(new(entry));
    }
    public async void Scan()
    {
        var picker = new OpenFolderDialog { Title = "Find Git repositories in this directory and all subdirectories" };
        if (state.ScanRoot is { } root && Directory.Exists(root)) picker.InitialDirectory = root;
        if (picker.ShowDialog(this) != true) return;
        state.ScanRoot = picker.FolderName; SetStatus("Scanning " + picker.FolderName + "…");
        try
        {
            var result = await Task.Run(() => RepositoryDiscovery.Scan(picker.FolderName, operations.Token));
            foreach (var path in result.Repositories) AddPath(path);
            foreach (var warning in result.Warnings) Log("[scan] " + warning);
            SetStatus($"Found {result.Repositories.Count} repositories" + (result.Warnings.Count > 0 ? $" · {result.Warnings.Count} unreadable directories" : ""));
            SaveWorkspace(); Redraw(); await RefreshStatusesAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Ui.Error(ex.Message, this); }
    }
    public async void RefreshStatuses() { await RefreshStatusesAsync(); await RefreshClaudeSessionsAsync(); }
    /// <summary>Refreshes Git status 750 ms after the last request; only the requested projects, or all for null.</summary>
    internal void ScheduleGitRefresh(ProjectState? project = null)
    {
        if (closing) return;
        if (project is null) pendingGitRefreshAll = true; else pendingGitRefresh.Add(project);
        fileStatusTimer.Stop(); fileStatusTimer.Start();
    }
    internal async Task<bool> SaveProjectFilesAsync(ProjectState project, IEnumerable<string> paths)
    {
        var selected = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var editor in views.Values.Where(v => v.Project == project).SelectMany(v => v.Editors).Where(e => selected.Contains(e.FilePath)).ToArray())
            if (!await editor.SaveAsync()) return false;
        return true;
    }
    internal async Task<bool> ChangeGitIndexAsync(ProjectState project, Func<Task<CommandResult>> action)
    {
        if (project.Busy || closing) return false;
        project.Busy = true; Redraw(project);
        try
        {
            var result = await action(); project.Failed = !result.Success;
            if (result.Output.Length > 0) Log($"[{project.Entry.Name}] {result.Output}");
            project.Activity = result.Success ? "" : "Git operation failed";
            project.Git = await git.StatusAsync(project.Entry.Path, operations.Token);
            return result.Success;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) { project.Failed = true; project.Activity = ex.Message; Log($"[{project.Entry.Name}] {ex.Message}"); return false; }
        finally { project.Busy = false; Redraw(project); foreach (var view in views.Values.Where(v => v.Project == project).ToArray()) _ = view.GitView.RefreshAsync(); }
    }
    /// <summary>Reads Git status and task counts for the given projects (null = all), four at a time.</summary>
    internal async Task RefreshStatusesAsync(IReadOnlyCollection<ProjectState>? only = null)
    {
        if (closing) return;
        if (refreshing)
        {
            // A running full pass covers another full request; anything else runs after this pass,
            // because the pass may already have read a project before its files changed.
            if (only is null) { if (!refreshingAll) pendingGitRefreshAll = true; }
            else pendingGitRefresh.UnionWith(only);
            return;
        }
        refreshing = true; refreshingAll = only is null;
        try
        {
            var targets = (only ?? Projects).Where(Projects.Contains).Distinct().ToArray();
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(targets.Select(async project =>
            {
                await gate.WaitAsync();
                try
                {
                    if (project.Busy || closing) return;
                    try { project.Git = await git.StatusAsync(project.Entry.Path, operations.Token); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { project.Git = new(false, "Unavailable", 0, ex.Message); }
                    try { project.OpenTaskCount = await Task.Run(() => ProjectTasksView.CountOpenTasks(project.Entry.Path)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                finally { gate.Release(); }
            }));
            if (!closing) Redraw();
        }
        finally
        {
            refreshing = refreshingAll = false;
            if (!closing && (pendingGitRefreshAll || pendingGitRefresh.Count > 0)) { fileStatusTimer.Stop(); fileStatusTimer.Start(); }
        }
    }
    public async void GitAction(ProjectState project, string action)
    {
        if (project.Busy) return;
        string? message = null;
        if (action == "commit")
        {
            message = Ui.Prompt(this, "Commit all", $"Stage and commit all changed files in {project.Entry.Name}.\nIgnored files are excluded. Unsaved editor files will be saved first.");
            if (message is null) return;
            foreach (var view in views.Values.Where(v => v.Project == project)) if (!await view.SaveAllAsync()) return;
        }
        await GitActionAsync(project, action, message);
    }
    internal async Task<bool> GitActionAsync(ProjectState project, string action, string? message = null)
    {
        if (project.Busy || closing) return false;
        project.Busy = true; project.Activity = action + "…"; project.Failed = false; Redraw(project); SetTerminalVisible(true); BottomTabs.SelectedIndex = 1;
        Log($"[{project.Entry.Name}] git {action}");
        try
        {
            if (action == "sync")
                foreach (var view in views.Values.Where(v => v.Project == project).ToArray())
                    if (!await view.SaveAllAsync()) { project.Activity = "sync cancelled · save cancelled"; Log($"[{project.Entry.Name}] {project.Activity}"); return false; }
            Action<string> output = line => Log($"[{project.Entry.Name}] {line}");
            var result = action switch
            {
                "pull" => await git.PullAsync(project.Entry.Path, output, operations.Token),
                "push" => await git.PushAsync(project.Entry.Path, output, operations.Token),
                "commit" => await git.CommitAllAsync(project.Entry.Path, message!, output, operations.Token),
                "sync" => await git.CommitAllAndSyncAsync(project.Entry.Path, message!, output, operations.Token),
                _ => throw new ArgumentException("Unknown Git action.")
            };
            project.Failed = !result.Success;
            project.Activity = result.Success ? $"{action} completed" : $"{action} failed · exit {result.ExitCode}";
            Log($"[{project.Entry.Name}] {project.Activity}");
            project.Git = await git.StatusAsync(project.Entry.Path, operations.Token);
            if (action is "pull" or "sync")
                foreach (var view in views.Values.Where(v => v.Project == project).ToArray())
                {
                    view.RefreshTree(); view.LoadLaunches();
                    foreach (var editor in view.Editors.ToArray())
                        try { await editor.RefreshFromDiskAsync(); }
                        catch (Exception ex) { Log($"[{project.Entry.Name}] Cannot refresh {editor.FilePath}: {ex.Message}"); }
                }
            return result.Success;
        }
        catch (OperationCanceledException) { project.Activity = action + " cancelled"; return false; }
        catch (Exception ex) { project.Failed = true; project.Activity = action + " failed"; Log($"[{project.Entry.Name}] {ex.Message}"); return false; }
        finally { project.Busy = false; SetStatus(project.Entry.Name + " · " + project.Activity); if (!closing) { Redraw(project); foreach (var view in views.Values.Where(v => v.Project == project).ToArray()) _ = view.GitView.RefreshAsync(); } }
    }
    public async void PullAll(bool openOnly = false) => await PullAllAsync(openOnly ? OpenProjects : Projects, openOnly ? "open projects" : "all");
    /// <summary>Pulls the projects a few at a time; each sidebar row shows queued, pulling, then a check or a cross.</summary>
    internal async Task PullAllAsync(IEnumerable<ProjectState> projects, string label)
    {
        if (pulling || closing) return;
        var targets = projects.Where(p => p.Git?.IsRepository != false).ToArray();
        if (targets.Length == 0) { SetStatus("No Git repositories to pull."); return; }
        pulling = true;
        foreach (var project in Projects) project.Pull = targets.Contains(project) ? PullState.Queued : PullState.None;
        Redraw();
        using var gate = new SemaphoreSlim(4);
        try
        {
            await Task.WhenAll(targets.Select(async project =>
            {
                await gate.WaitAsync();
                try
                {
                    if (closing) { project.Pull = PullState.None; return; }
                    project.Pull = PullState.Pulling; Redraw(project);
                    project.Pull = await GitActionAsync(project, "pull") ? PullState.Succeeded : PullState.Failed;
                    Redraw(project);
                }
                finally { gate.Release(); }
            }));
            SetStatus($"Pull {label} finished · {targets.Count(p => p.Pull == PullState.Succeeded)} succeeded · {targets.Count(p => p.Pull == PullState.Failed)} failed or busy");
        }
        finally { pulling = false; Redraw(); }
    }
    public async void RunProject(ProjectView view)
    {
        if (RunningProject is not null) { SetStatus("Stop the active project first."); return; }
        if (view.SelectedLaunch is not { } config) { SetStatus("Add a .NET launch configuration to .vscode/launch.json."); return; }
        await RunInProjectTerminalAsync(view, config.Name, () => LaunchService.Resolve(view.Project.Entry.Path, config), "Run");
    }
    /// <summary>Builds the MonoGame Android project, installs it on the connected phone and starts it.</summary>
    public async void DeployToPhone(ProjectView view)
    {
        if (RunningProject is not null) { SetStatus("Stop the active project first."); return; }
        if (view.PhoneTarget is not { } target) { SetStatus("No MonoGame Android project found."); return; }
        await RunInProjectTerminalAsync(view, "deploy " + target.Name + " to phone", () => PhoneDeployService.Plan(target), "Deploy");
    }
    private async Task RunInProjectTerminalAsync(ProjectView view, string label, Func<LaunchPlan> resolve, string action)
    {
        RunningProject = view.Project; Redraw();
        try
        {
            foreach (var panel in views.Values.Where(panel => panel.Project == view.Project).ToArray())
                if (!await panel.SaveAllAsync()) return;
            var plan = resolve();
            if (RevealTerminal(view.Project) is not { } terminal) return;
            SetStatus($"{(action == "Run" ? "Running" : "Deploying")} {view.Project.Entry.Name} / {label}");
            await terminal.RunAsync(view.Project.Entry.Name + " / " + label, plan);
            SetStatus(action + " finished · " + view.Project.Entry.Name);
        }
        catch (Exception ex) { Log($"[{action.ToLowerInvariant()}] " + ex.Message); Ui.Error(ex.Message, this); }
        finally { RunningProject = null; if (!closing) Redraw(); }
    }
    public void OnEditorChanged(ProjectView view)
    {
        var doc = Documents().FirstOrDefault(d => ReferenceEquals(d.Content, view));
        if (doc is not null) doc.Title = view.Project.Entry.Name + (view.Editors.Any(e => e.IsDirty) ? " ●" : "");
        view.ProjectTitle.Text = view.Project.Entry.Name + (view.Editors.Any(e => e.IsDirty) ? " ●" : "");
    }
    /// <summary>One sidebar row; its parts are updated in place so drags, tooltips and spinners survive refreshes.</summary>
    private sealed record SidebarRow(ProjectState Project, ListBoxItem Item, Border Frame, Grid Grid, TextBlock Name, TextBlock Branch, System.Windows.Shapes.Ellipse Indicator, TextBlock Tasks, TextBlock Dirty, TextBlock Number)
    {
        public FrameworkElement? Pull { get; set; }
        public PullState PullShown { get; set; }
    }
    /// <summary>Updates the sidebar, dashboard and project views. With a project, only that row and its views refresh.</summary>
    private void Redraw(ProjectState? only = null)
    {
        if (closing) return;
        var listed = ListedProjects.ToList();
        if (!listed.SequenceEqual(sidebarRows.Select(r => r.Project)))
        {
            // Removing the dragged ListBoxItem would cancel the drag; rebuild once it ends.
            if (sidebarDrag is not null) sidebarRebuildPending = true;
            else { RebuildSidebar(listed); only = null; }
        }
        foreach (var row in sidebarRows) if (only is null || row.Project == only) UpdateSidebarRow(row);
        ProjectCount.Text = Projects.Count.ToString(); ScanRootLabel.Text = state.ScanRoot ?? "Find repositories in subfolders";
        PullAllButton.IsEnabled = !pulling && ProjectList.Items.Count > 0;
        if (only is null) { UpdateSidebarActiveProject(); UpdateWaitingTitle(); }
        dashboard.Refresh();
        RefreshViews(only);
    }
    // Each view on its Git tab spawns git processes in RefreshState, so only refresh views whose project changed.
    private void RefreshViews(ProjectState? only)
    {
        var changed = new HashSet<ProjectState>();
        IEnumerable<ProjectState> targets = only is null ? Projects : [only];
        foreach (var project in targets)
        {
            var snapshot = (project.Git, project.Busy, project.Failed, project.Activity);
            if (only is not null || !viewStates.TryGetValue(project, out var previous) || previous != snapshot) { viewStates[project] = snapshot; changed.Add(project); }
        }
        if (only is null) foreach (var gone in viewStates.Keys.Where(p => !Projects.Contains(p)).ToArray()) viewStates.Remove(gone);
        // The Run button depends on whether any project runs.
        var all = viewRunningProject != RunningProject; viewRunningProject = RunningProject;
        foreach (var view in views.Values.ToArray()) if (all || changed.Contains(view.Project)) view.RefreshState();
    }
    private void RebuildSidebar(List<ProjectState> listed)
    {
        listing = true;
        var selected = (ProjectList.SelectedItem as ListBoxItem)?.Tag as ProjectState;
        ProjectList.Items.Clear(); sidebarRows.Clear();
        numberedProjects = listed.Take(9).ToList();
        foreach (var p in listed)
        {
            var text = new StackPanel(); var title = Ui.Text(p.Entry.Name, 12); title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextWrapping = TextWrapping.NoWrap;
            var indicator = DashboardView.CreateIndicator(p);
            var heading = new DockPanel(); heading.Children.Add(indicator); heading.Children.Add(title); text.Children.Add(heading);
            var branch = Ui.Text("", 11); branch.TextTrimming = TextTrimming.CharacterEllipsis; branch.TextWrapping = TextWrapping.NoWrap; branch.Margin = new(18, 3, 0, 0); text.Children.Add(branch);
            var grid = new Grid { ColumnDefinitions = { new() { Width = new GridLength(20) }, new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = new GridLength(24) }, new() { Width = new GridLength(30) }, new() { Width = new GridLength(30) } } };
            Grid.SetColumn(text, 1); grid.Children.Add(text);
            var tasks = Ui.Text("", 11); tasks.TextAlignment = TextAlignment.Right; tasks.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(tasks, 3); grid.Children.Add(tasks);
            var dirty = Ui.Text("", 11, "#FB923C"); dirty.FontWeight = FontWeights.SemiBold; dirty.TextAlignment = TextAlignment.Right; dirty.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(dirty, 4); grid.Children.Add(dirty);
            var number = Ui.Text("", 11, "#A78BFA"); number.FontWeight = FontWeights.SemiBold; number.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(number);
            var frame = new Border { Child = grid, Padding = new(8, 8, 10, 8), BorderThickness = new(2, 0, 0, 0), BorderBrush = System.Windows.Media.Brushes.Transparent, CornerRadius = new(3) };
            var item = new ListBoxItem { Content = frame, Tag = p, Padding = new(0), Margin = new(0, 0, 0, 2) }; ProjectList.Items.Add(item); if (p == selected) ProjectList.SelectedItem = item;
            AttachSidebarDrag(item, p);
            item.ContextMenu = CreateSidebarProjectMenu(p);
            sidebarRows.Add(new(p, item, frame, grid, title, branch, indicator, tasks, dirty, number));
        }
        listing = false;
    }
    private void UpdateSidebarRow(SidebarRow row)
    {
        var p = row.Project;
        DashboardView.UpdateIndicator(row.Indicator, p);
        SetText(row.Branch, p.Failed ? p.Activity : p.Git?.Summary ?? "Local project", p.Failed ? "#F87171" : "#A1A1AA");
        SetTaskCount(row.Tasks, p.OpenTaskCount);
        var changed = p.Git?.IsRepository == true ? p.Git.Changes : 0;
        SetText(row.Dirty, changed > 0 ? changed.ToString() : ""); SetTip(row.Dirty, changed == 1 ? "1 uncommitted file" : $"{changed} uncommitted files");
        var slot = numberedProjects.IndexOf(p);
        SetText(row.Number, slot >= 0 ? (slot + 1).ToString() : ""); SetTip(row.Number, slot >= 0 ? $"Press {slot + 1} to open this project" : null);
        SetTip(row.Item, p.Entry.Path + (p.Git?.IsRepository == true ? "\n" + p.Git.Branch : "") + "\nClick to open; drag out to create a new project window");
        // A new indicator element would restart the spinner, so replace it only when the pull state changes.
        if (row.Pull is null || row.PullShown != p.Pull)
        {
            var pull = PullIndicator(p); Grid.SetColumn(pull, 2);
            var index = row.Pull is null ? 1 : row.Grid.Children.IndexOf(row.Pull);
            if (row.Pull is not null) row.Grid.Children.Remove(row.Pull);
            row.Grid.Children.Insert(index, pull); row.Pull = pull; row.PullShown = p.Pull;
        }
        else if (row.Pull is TextBlock label) SetTip(label, PullGlyph(p).Tip);
    }
    private static void SetText(TextBlock block, string text, string? color = null)
    {
        if (block.Text != text) block.Text = text;
        if (color is not null && Ui.Brush(color) is var brush && (block.Foreground as SolidColorBrush)?.Color != brush.Color) block.Foreground = brush;
    }
    private static void SetTip(FrameworkElement element, string? tip) { if (!Equals(element.ToolTip, tip)) element.ToolTip = tip; }
    private void AttachSidebarDrag(ListBoxItem item, ProjectState project)
    {
        Point? origin = null; var reordering = false; ProjectState? target = null;
        item.Cursor = Cursors.SizeAll;
        ProjectState? TargetAt(Point inList)
        {
            var items = ProjectList.Items.OfType<ListBoxItem>().ToArray();
            if (items.Length == 0) return null;
            foreach (var li in items)
            {
                var top = li.TranslatePoint(new Point(0, 0), ProjectList).Y;
                if (inList.Y >= top && inList.Y < top + li.ActualHeight) return li.Tag as ProjectState;
            }
            return (inList.Y < 0 ? items[0] : items[^1]).Tag as ProjectState;
        }
        void Highlight(ProjectState? next)
        {
            foreach (var li in ProjectList.Items.OfType<ListBoxItem>())
                if (li.Content is Border b) b.Background = next is not null && next != project && ReferenceEquals(li.Tag, next) ? Ui.Brush("#2F2545") : null;
            target = next;
            if (next is null) UpdateSidebarActiveProject();
        }
        void Reset() { origin = null; reordering = false; Highlight(null); if (item.IsMouseCaptured) item.ReleaseMouseCapture(); EndSidebarDrag(item); }
        item.PreviewMouseLeftButtonDown += (_, e) => { if (!item.CaptureMouse()) return; origin = e.GetPosition(item); sidebarDrag = item; e.Handled = true; };
        item.PreviewMouseMove += (_, e) =>
        {
            if (origin is not { } start) return;
            if (e.LeftButton != MouseButtonState.Pressed) { Reset(); return; }
            var position = e.GetPosition(item);
            if (!reordering && !ProjectDragHandle.PassedThreshold(start, position)) return;
            e.Handled = true;
            var inList = e.GetPosition(ProjectList);
            if (inList.X >= 0 && inList.X <= ProjectList.ActualWidth) { reordering = true; Highlight(TargetAt(inList)); return; }
            // Dragged out sideways: tear off into a new project window.
            var screen = item.PointToScreen(position); Reset();
            if (!closing && Projects.Contains(project) && Dock.AllowFloatingWindows) DragProjectDocument(OpenProjectWindow(project), screen);
        };
        item.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (origin is null) return;
            var inside = new Rect(item.RenderSize).Contains(e.GetPosition(item)); var wasReordering = reordering; var drop = target;
            Reset(); e.Handled = true;
            if (wasReordering)
            {
                if (drop is null || drop == project || !Projects.Contains(drop)) return;
                var to = Projects.IndexOf(drop); Projects.Remove(project); Projects.Insert(to, project); SaveWorkspace(); Redraw();
            }
            else if (inside) { if (ProjectList.SelectedItem == item) OpenProject(project); else ProjectList.SelectedItem = item; }
        };
        item.LostMouseCapture += (_, _) => { origin = null; reordering = false; EndSidebarDrag(item); };
    }
    private void EndSidebarDrag(ListBoxItem item)
    {
        if (sidebarDrag != item) return;
        sidebarDrag = null;
        if (sidebarRebuildPending) { sidebarRebuildPending = false; Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Redraw()); }
    }
    private IEnumerable<ProjectState> ListedProjects => Projects.Where(p => p.Entry.Name.Contains(ProjectFilter.Text, StringComparison.OrdinalIgnoreCase) || p.Entry.Path.Contains(ProjectFilter.Text, StringComparison.OrdinalIgnoreCase));
    private static void SetTaskCount(TextBlock label, int count)
    {
        SetText(label, count.ToString(), count > 0 ? "#A78BFA" : "#5A5A66");
        SetTip(label, count == 1 ? "1 open task in tasks/open" : $"{count} open tasks in tasks/open");
    }
    private static FrameworkElement PullIndicator(ProjectState project)
    {
        if (project.Pull == PullState.Pulling)
        {
            // A three-quarter arc spinning around the centre of its fixed box.
            var spinner = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 7,2 A 5,5 0 1 1 2,7"), Width = 14, Height = 14, Stroke = Ui.Brush("#A78BFA"), StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new(0.5, 0.5), ToolTip = "Pulling…" };
            var rotation = new RotateTransform(); spinner.RenderTransform = rotation;
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
            return spinner;
        }
        var (glyph, color, tip) = PullGlyph(project);
        var label = Ui.Text(glyph, 13, color); label.FontWeight = FontWeights.Bold; label.TextAlignment = TextAlignment.Center; label.VerticalAlignment = VerticalAlignment.Center; label.ToolTip = tip;
        return label;
    }
    private static (string Glyph, string Color, string? Tip) PullGlyph(ProjectState project) => project.Pull switch
    {
        PullState.Queued => ("•", "#5A5A66", "Waiting to pull"),
        PullState.Succeeded => ("✓", "#4ADE80", "Pull succeeded"),
        PullState.Failed => ("✗", "#F87171", "Pull failed" + (project.Activity.Length > 0 ? " · " + project.Activity : "")),
        _ => ("", "#5A5A66", null)
    };
    internal ContextMenu CreateSidebarProjectMenu(ProjectState project)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("ProjectContextMenu") };
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            var open = new MenuItem { Header = "Open project" }; open.Click += (_, _) => OpenProject(project); menu.Items.Add(open);
            var window = new MenuItem { Header = "Open in new window", IsEnabled = Dock.AllowFloatingWindows }; window.Click += (_, _) => OpenProjectWindow(project); menu.Items.Add(window);
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = "Remove from workspace", ToolTip = "Close its panels and unregister it; files on disk are kept", IsEnabled = !project.Busy && RunningProject != project };
            remove.Click += async (_, _) => await RemoveProjectAsync(project); menu.Items.Add(remove);
            foreach (var item in menu.Items.OfType<MenuItem>()) item.Style = (Style)FindResource("ProjectMenuItem");
        };
        return menu;
    }
    internal async Task RemoveProjectAsync(ProjectState project)
    {
        if (project.Busy || RunningProject == project) { SetStatus("Wait for this project's operation to finish before removing it."); return; }
        var docs = Documents().Where(d => d.Content is ProjectView v && v.Project == project).ToArray();
        foreach (var doc in docs) if (!await ((ProjectView)doc.Content).CanCloseAsync()) return;
        foreach (var doc in docs) { allowedClose.Add(doc); doc.Close(); }
        Projects.Remove(project); fetchFailed.Remove(project);
        if (terminals.Remove(project, out var terminal))
        {
            TerminalHost.Children.Remove(terminal); terminal.Dispose();
            if (ReferenceEquals(visibleTerminal, terminal)) visibleTerminal = null;
        }
        if (terminalProject == project || visibleTerminal is null) ShowTerminal(sidebarActiveProject);
        SaveWorkspace(); Redraw();
    }
    internal async Task OpenLocationAsync(BuildLocation location)
    {
        var project = Projects.Where(p => location.FilePath.StartsWith(Path.TrimEndingDirectorySeparator(p.Entry.Path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.Entry.Path.Length).FirstOrDefault();
        if (project is null) { SetStatus("This file is outside the registered projects: " + location.FilePath); return; }
        var document = Documents().FirstOrDefault(d => d.IsActive && d.Content is ProjectView active && active.Project == project)
            ?? Documents().FirstOrDefault(d => d.Content is ProjectView existing && existing.Project == project);
        if (document is null) { OpenProject(project); document = Documents().First(d => d.Content is ProjectView v && v.Project == project); }
        document.IsActive = true; document.IsSelected = true;
        await ((ProjectView)document.Content).OpenLocationAsync(location);
    }
    public void Log(string line) => LogAt(line, visibleTerminal?.CurrentDirectory ?? Environment.CurrentDirectory);
    private void LogAt(string line, string directory)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => LogAt(line, directory)); return; }
        if (closing) return;
        // Text.Length materializes the whole output, so track the length instead.
        outputContexts.Add((outputLength, directory));
        var entry = $"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}";
        OperationOutput.AppendText(entry); outputLength += entry.Length;
        if (outputLength > 400000)
        {
            var text = OperationOutput.Text; var removed = text.Length - 300000;
            OperationOutput.Text = text[removed..]; outputLength = text.Length - removed;
            var retained = outputContexts.LastOrDefault(c => c.Offset <= removed).Directory ?? directory;
            var contexts = outputContexts.Where(c => c.Offset > removed).Select(c => (c.Offset - removed, c.Directory)).ToArray();
            outputContexts.Clear(); outputContexts.Add((0, retained)); outputContexts.AddRange(contexts);
        }
        OperationOutput.ScrollToEnd();
    }
    private void SetStatus(string text) { if (!closing) StatusLabel.Text = text; }
    internal void SaveWorkspace()
    {
        try
        {
            state.Projects = Projects.Select(p => p.Entry).ToList();
            state.Width = RestoreBounds.Width > 0 ? RestoreBounds.Width : Width; state.Height = RestoreBounds.Height > 0 ? RestoreBounds.Height : Height;
            state.PanelProjects = views.ToDictionary(v => v.Key, v => v.Value.Project.Entry.Path);
            state.OpenFiles = views.ToDictionary(v => v.Key, v => v.Value.Editors.Select(e => e.FilePath).ToList());
            state.ProjectSidebarVisible = ProjectSidebarVisible;
            state.DashboardVisible = DashboardVisible;
            state.TerminalVisible = TerminalVisible;
            if (TerminalVisible && TerminalRow.ActualHeight > 0) state.TerminalHeight = TerminalRow.ActualHeight;
            if (ProjectSidebarVisible && ProjectsColumn.ActualWidth > 0) state.ProjectSidebarWidth = ProjectsColumn.ActualWidth;
            store.Save(state);
        }
        catch (Exception ex) { Log("Workspace save failed: " + ex.Message); }
    }
    private string? pendingUpdateScript;
    private void Update_Click(object sender, RoutedEventArgs e)
    {
        string? script = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && script is null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Pull Build and Run Vibedev.bat");
            if (File.Exists(candidate)) script = candidate;
        }
        if (script is null) { Ui.Error("Cannot find 'Pull Build and Run Vibedev.bat' above " + AppContext.BaseDirectory, this); return; }
        pendingUpdateScript = script;
        Close();
    }
    private void LaunchPendingUpdate()
    {
        if (pendingUpdateScript is null) return;
        // Wait for this process to exit so the publish step can overwrite the running binaries.
        var script = pendingUpdateScript.Replace("'", "''");
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(pendingUpdateScript)!,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; & '{script}'\""
            });
        }
        catch (Exception ex) { MessageBox.Show("Update failed to start: " + ex.Message, "Vibedev", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (closing) return; e.Cancel = true; if (checkingClose) return; checkingClose = true;
        try
        {
            foreach (var view in views.Values.ToArray()) if (!await view.CanCloseAsync()) return;
            if ((RunningProject is not null || Projects.Any(p => p.Busy)) && MessageBox.Show(this, "Stop the active run and Git operations, then close?", "Work is running", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            SaveWorkspace();
            ExitFocusMode();
            SaveLayout();
            closing = true; refreshTimer.Stop(); fileStatusTimer.Stop(); claudeTimer.Stop(); workspaceSaveTimer.Stop(); fetchTimer.Stop(); operations.Cancel(); foreach (var view in views.Values) view.Dispose();
            foreach (var terminal in terminals.Values.Append(fallbackTerminal).OfType<TerminalControl>()) terminal.Dispose();
            _ = Dispatcher.BeginInvoke(Close);
        }
        finally { checkingClose = false; }
    }
    public void SetProjectSidebarVisible(bool visible)
    {
        if (!visible && ProjectSidebarVisible && ProjectsColumn.ActualWidth > 0) state.ProjectSidebarWidth = ProjectsColumn.ActualWidth;
        ProjectsSidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ProjectsSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ProjectsColumn.MinWidth = visible ? 260 : 0;
        ProjectsColumn.Width = new GridLength(visible ? Math.Max(260, double.IsFinite(state.ProjectSidebarWidth) ? state.ProjectSidebarWidth : 300) : 0);
        ProjectsSplitterColumn.Width = new GridLength(visible ? 4 : 0);
        ProjectsToggleButton.Background = visible ? Views.Ui.Brush("#343044") : System.Windows.Media.Brushes.Transparent;
        state.ProjectSidebarVisible = visible;
    }
    public void ToggleProjectSidebar() { SetProjectSidebarVisible(!ProjectSidebarVisible); SaveWorkspace(); }
    private void ToggleProjects_Click(object sender, RoutedEventArgs e) => ToggleProjectSidebar();
    private void AddProject_Click(object sender, RoutedEventArgs e) => AddProject();
    private void Scan_Click(object sender, RoutedEventArgs e) => Scan();
    private async void PullAll_Click(object sender, RoutedEventArgs e) => await PullAllAsync(ListedProjects.ToArray(), ProjectFilter.Text.Length > 0 ? "listed projects" : "all");
    public void SetDashboardVisible(bool visible)
    {
        DashboardHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible) dashboard.Refresh();
        state.DashboardVisible = visible;
        UpdateDashboardButton();
    }
    private void UpdateDashboardButton() => DashboardToggleButton.Background = DashboardVisible ? Ui.Brush("#343044") : System.Windows.Media.Brushes.Transparent;
    public void ToggleDashboard() { SetDashboardVisible(!DashboardVisible); SaveWorkspace(); }
    private void Dashboard_Click(object sender, RoutedEventArgs e) => ToggleDashboard();
    public void SetTerminalVisible(bool visible)
    {
        if (!visible && TerminalVisible && TerminalRow.ActualHeight > 0) state.TerminalHeight = TerminalRow.ActualHeight;
        TerminalPanel.Visibility = TerminalSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TerminalRow.MinHeight = visible ? 100 : 0;
        TerminalRow.Height = new GridLength(visible ? Math.Max(100, double.IsFinite(state.TerminalHeight) ? state.TerminalHeight : 240) : 0);
        TerminalSplitterRow.Height = new GridLength(visible ? 4 : 0);
        TerminalToggleButton.Background = visible ? Ui.Brush("#343044") : System.Windows.Media.Brushes.Transparent;
        state.TerminalVisible = visible;
        if (visible) ShowTerminal(terminalProject);
    }
    public void ToggleTerminal() { SetTerminalVisible(!TerminalVisible); if (TerminalVisible) visibleTerminal?.FocusTerminal(); SaveWorkspace(); }
    private void Terminal_Click(object sender, RoutedEventArgs e) => ToggleTerminal();
    private void HideTerminal_Click(object sender, RoutedEventArgs e) { SetTerminalVisible(false); SaveWorkspace(); }
    private void Stop_Click(object sender, RoutedEventArgs e) => visibleTerminal?.Stop();
    private void ClearTerminal_Click(object sender, RoutedEventArgs e) { if (BottomTabs.SelectedIndex == 0) visibleTerminal?.Clear(); else { OperationOutput.Clear(); outputContexts.Clear(); outputLength = 0; } }
    private void ProjectFilter_Changed(object sender, TextChangedEventArgs e) { if (loaded) Redraw(); }
    private void ProjectList_Changed(object sender, SelectionChangedEventArgs e) { if (!listing && ProjectList.SelectedItem is ListBoxItem { Tag: ProjectState p }) OpenProject(p); }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags; public uint Count; public uint Timeout; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FlashWindowEx(ref FlashInfo info);
}
