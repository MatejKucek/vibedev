using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Indentation.CSharp;
using Vibedev.Core;
using Vibedev.Services;

namespace Vibedev.Views;

public sealed class EditorTab : TabItem, IDisposable
{
    private TextFile file;
    private readonly TextEditor editor;
    private readonly TextBlock title;
    private readonly TextBox find = new() { Width = 150, ToolTip = "Find text", Tag = "Find…" };
    private readonly TextBox replace = new() { Width = 150, ToolTip = "Replacement", Tag = "Replace with…" };
    private readonly Border search;
    private readonly TextBlock searchStatus = Ui.Text("", 11, "#9898A6");
    private readonly TextBlock location = Ui.Text("", 10, "#777784");
    private readonly Action changed;
    private string languageStatus = "";
    private string saveStatus = "Autosave on";
    private readonly DispatcherTimer autosave = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private readonly SemaphoreSlim saveLock = new(1, 1);
    private bool saving, disposed, autosavePaused;
    private readonly MarkdownPreview? markdown;
    private readonly Button? previewButton, editButton;
    public event Action? Saved;
    private static readonly HashSet<string> DarkDefinitions = [];
    public string FilePath => file.Path;
    private long changeCount, checkedCount = -1;
    private bool dirty;
    private bool loading, caseSensitive, useRegex;
    private readonly Button caseButton, regexButton;
    // Exact comparison, done at most once per edit: callers ask several times per keystroke.
    public bool IsDirty { get { if (checkedCount != changeCount) { dirty = editor.Document.TextLength != file.Text.Length || editor.Text != file.Text; checkedCount = changeCount; } return dirty; } }
    public TextEditor Editor => editor;
    internal MarkdownPreview? Markdown => markdown;
    internal bool IsPreviewVisible => markdown?.Visibility == Visibility.Visible;

    public EditorTab(TextFile file, Action<EditorTab> close, Action changed, string? projectRoot = null, Func<string, Task>? openFile = null)
    {
        Style = (Style)Application.Current.FindResource(typeof(TabItem));
        this.file = file; this.changed = changed;
        title = new TextBlock { Text = Path.GetFileName(file.Path), FontSize = 12, TextWrapping = TextWrapping.NoWrap };
        title.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
        var x = Ui.Button("×", () => close(this)); x.Padding = new(5, 0, 5, 0); x.Margin = new(10, 0, 0, 0); x.BorderThickness = new(0); x.Background = Brushes.Transparent;
        Header = Ui.Row(title, x); ToolTip = file.Path;
        x.ToolTip = "Close file (Ctrl+W, or middle-click the tab)"; Ui.CloseOnMiddleClick(this, () => close(this));
        editor = new TextEditor
        {
            Text = file.Text, Background = Ui.Brush("#18181B"), Foreground = Ui.Brush("#D4D4DC"),
            FontFamily = new("Cascadia Code, Consolas"), FontSize = 13,
            Padding = new(8, 10, 8, 10),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            SyntaxHighlighting = Highlight(file.Path)
        };
        checkedCount = -1;
        EditorGutter.Apply(editor);
        editor.Options.ConvertTabsToSpaces = true; editor.Options.IndentationSize = 4; editor.Options.EnableEmailHyperlinks = false; editor.Options.EnableHyperlinks = false;
        editor.TextArea.SelectionBrush = Ui.Brush("#55416F"); editor.TextArea.Caret.CaretBrush = Ui.Brush("#A78BFA");
        if (Path.GetExtension(file.Path).Equals(".cs", StringComparison.OrdinalIgnoreCase)) editor.TextArea.IndentationStrategy = new CSharpIndentationStrategy(editor.Options);
        autosave.Tick += async (_, _) => { autosave.Stop(); await SaveAsync(true); };
        editor.TextChanged += (_, _) =>
        {
            changeCount++; if (loading) return;
            title.Text = Path.GetFileName(file.Path) + (IsDirty ? " ●" : ""); changed();
            autosave.Stop(); if (!disposed && !autosavePaused && IsDirty) autosave.Start();
            if (IsPreviewVisible) markdown!.Update(editor.Text);
        };
        editor.TextArea.Caret.PositionChanged += (_, _) => UpdateLocation();
        var layout = new Grid(); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new()); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.PreviewKeyDown += async (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            switch (e.Key)
            {
                case Key.S: e.Handled = true; await SaveAsync(); break;
                case Key.F: case Key.H: e.Handled = true; ShowSearch(); break;
                case Key.W: e.Handled = true; close(this); break;
            }
        };
        var editing = new Grid(); editing.Children.Add(editor);
        if (MarkdownPreviewRenderer.Supports(file.Path))
        {
            editor.WordWrap = true;
            markdown = new MarkdownPreview(file.Path, projectRoot ?? Path.GetDirectoryName(file.Path)!, openFile);
            editing.Children.Add(markdown);
            var modes = new DockPanel { Margin = new(10, 6, 6, 6) };
            previewButton = Ui.Button("Preview", () => ShowMarkdownPreview(true));
            editButton = Ui.Button("Edit", () => ShowMarkdownPreview(false));
            previewButton.Padding = editButton.Padding = new(10, 4, 10, 4);
            previewButton.ToolTip = "Read the rendered Markdown, including unsaved edits";
            editButton.ToolTip = "Edit Markdown source";
            var buttons = Ui.Row(previewButton, editButton); DockPanel.SetDock(buttons, Dock.Right); modes.Children.Add(buttons);
            var label = Ui.Section("MARKDOWN"); label.VerticalAlignment = VerticalAlignment.Center; modes.Children.Add(label);
            layout.Children.Add(modes);
            ShowMarkdownPreview(true);
        }
        var tools = new WrapPanel { Margin = new(6) };
        caseButton = Ui.Button("Aa", () => { caseSensitive = !caseSensitive; StyleToggle(caseButton!, caseSensitive); UpdateSearchStatus(); });
        regexButton = Ui.Button(".*", () => { useRegex = !useRegex; StyleToggle(regexButton!, useRegex); UpdateSearchStatus(); });
        caseButton.ToolTip = "Match case"; regexButton.ToolTip = "Regular expression"; StyleToggle(caseButton, false); StyleToggle(regexButton, false);
        tools.Children.Add(find); tools.Children.Add(Ui.Button("Prev", () => FindNext(false))); tools.Children.Add(Ui.Button("Next", () => FindNext(true))); tools.Children.Add(caseButton); tools.Children.Add(regexButton); tools.Children.Add(replace);
        tools.Children.Add(Ui.Button("Replace", ReplaceOne)); tools.Children.Add(Ui.Button("All", ReplaceAll)); tools.Children.Add(Ui.Button("×", CloseSearch)); tools.Children.Add(searchStatus);
        search = new Border { Child = tools, Background = Ui.Brush("#24242A"), Visibility = Visibility.Collapsed };
        find.TextChanged += (_, _) => UpdateSearchStatus();
        find.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { FindNext((Keyboard.Modifiers & ModifierKeys.Shift) == 0); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseSearch(); e.Handled = true; }
        };
        replace.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { ReplaceOne(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseSearch(); e.Handled = true; }
        };
        Grid.SetRow(search, 1); layout.Children.Add(search); Grid.SetRow(editing, 2); layout.Children.Add(editing);
        var footer = new Border { Background = Ui.Brush("#202024"), Padding = new(12, 5, 12, 5), Child = location }; Grid.SetRow(footer, 3); layout.Children.Add(footer);
        Content = layout; UpdateLocation();
    }
    private void UpdateLocation() => location.Text = $"Ln {editor.TextArea.Caret.Line}, Col {editor.TextArea.Caret.Column}     {file.Encoding.WebName.ToUpperInvariant()}     {Path.GetExtension(file.Path).TrimStart('.').ToUpperInvariant()}     {saveStatus}     {languageStatus}";
    internal void SetLanguageStatus(string text) { languageStatus = text; UpdateLocation(); }
    public void ShowSearch() { ShowMarkdownPreview(false); search.Visibility = Visibility.Visible; if (editor.SelectedText.Length > 0) find.Text = editor.SelectedText; find.Focus(); find.SelectAll(); }
    internal void ShowMarkdownPreview(bool preview)
    {
        if (markdown is null) return;
        markdown.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        editor.Visibility = preview ? Visibility.Collapsed : Visibility.Visible;
        previewButton!.Background = Ui.Brush(preview ? "#343044" : "#2A2A30");
        previewButton.BorderBrush = Ui.Brush(preview ? "#A78BFA" : "#3C3C44");
        editButton!.Background = Ui.Brush(preview ? "#2A2A30" : "#343044");
        editButton.BorderBrush = Ui.Brush(preview ? "#3C3C44" : "#A78BFA");
        if (preview) { if (search is not null) search.Visibility = Visibility.Collapsed; markdown.Update(editor.Text); }
        else editor.Focus();
    }
    private static void StyleToggle(Button b, bool on) { b.Background = Ui.Brush(on ? "#343044" : "#2A2A30"); b.BorderBrush = Ui.Brush(on ? "#A78BFA" : "#3C3C44"); }
    private void CloseSearch() { search.Visibility = Visibility.Collapsed; editor.Focus(); }
    // Builds the matcher from the find box and toggles; reports problems in searchStatus. Zero-length matches are ignored.
    private bool Scan(out Regex? rx, out string text, out List<Match> hits)
    {
        rx = null; text = ""; hits = [];
        if (find.Text.Length == 0) { searchStatus.Text = ""; return false; }
        try { rx = new Regex(useRegex ? find.Text : Regex.Escape(find.Text), (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
        catch (ArgumentException) { searchStatus.Text = "Invalid pattern"; return false; }
        text = editor.Text;
        try { for (var m = rx.Match(text); m.Success; m = m.NextMatch()) if (m.Length > 0) hits.Add(m); }
        catch (RegexMatchTimeoutException) { searchStatus.Text = "Pattern too slow"; return false; }
        return true;
    }
    private void ShowCount(List<Match> hits)
    {
        if (hits.Count == 0) { searchStatus.Text = "No matches"; return; }
        var current = hits.FindIndex(m => m.Index == editor.SelectionStart && m.Length == editor.SelectionLength);
        searchStatus.Text = current >= 0 ? $"{current + 1} of {hits.Count}" : $"{hits.Count} matches";
    }
    private void UpdateSearchStatus() { if (Scan(out _, out _, out var hits)) ShowCount(hits); }
    private void FindNext(bool forward = true)
    {
        if (!Scan(out _, out _, out var hits)) return;
        if (hits.Count == 0) { searchStatus.Text = "No matches"; return; }
        Match hit;
        if (forward) { var end = editor.SelectionStart + editor.SelectionLength; hit = hits.FirstOrDefault(m => m.Index >= end) ?? hits[0]; }
        else { var start = editor.SelectionStart; hit = hits.LastOrDefault(m => m.Index < start) ?? hits[^1]; }
        editor.Select(hit.Index, hit.Length); editor.ScrollToLine(editor.Document.GetLineByOffset(hit.Index).LineNumber);
        searchStatus.Text = $"{hits.IndexOf(hit) + 1} of {hits.Count}";
    }
    private string Expand(Match m) => useRegex ? m.Result(replace.Text) : replace.Text;
    private void ReplaceOne()
    {
        if (!Scan(out _, out _, out var hits)) return;
        var hit = hits.FirstOrDefault(m => m.Index == editor.SelectionStart && m.Length == editor.SelectionLength);
        if (hit is null) { FindNext(true); return; }
        editor.Document.Replace(hit.Index, hit.Length, Expand(hit)); FindNext(true);
    }
    private void ReplaceAll()
    {
        if (!Scan(out var rx, out var text, out var hits)) return;
        if (hits.Count == 0) { searchStatus.Text = "No matches"; return; }
        string result;
        try { result = rx!.Replace(text, m => m.Length == 0 ? "" : Expand(m)); }
        catch (RegexMatchTimeoutException) { searchStatus.Text = "Pattern too slow"; return; }
        editor.Document.Replace(0, editor.Document.TextLength, result); searchStatus.Text = $"Replaced {hits.Count}";
    }
    public Task<bool> SaveAsync() => SaveAsync(false);
    private async Task<bool> SaveAsync(bool automatic)
    {
        autosave.Stop();
        await saveLock.WaitAsync();
        try
        {
            if (disposed) return !IsDirty;
            if (automatic && autosavePaused) return !IsDirty;
            if (!IsDirty) { if (!automatic) ResumeAutosave("Autosave on"); return true; }
            var snapshot = editor.Text; var generation = changeCount;
            saving = true;
            try
            {
                try { await file.SaveAsync(snapshot); }
                catch (IOException ex) when (!automatic && ex.Message.StartsWith("The file changed on disk", StringComparison.Ordinal))
                {
                    PauseAutosave(ex);
                    if (MessageBox.Show(Window.GetWindow(this), ex.Message + "\n\nOverwrite the disk version?", "File changed", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
                    await file.SaveAsync(snapshot, true);
                }
            }
            catch (Exception ex)
            {
                PauseAutosave(ex);
                if (!automatic) Ui.Error(ex.Message, Window.GetWindow(this));
                return false;
            }
            finally { saving = false; }
            checkedCount = -1;
            ResumeAutosave(automatic ? "Autosaved" : "Saved");
            title.Text = Path.GetFileName(file.Path) + (IsDirty ? " ●" : ""); changed(); Saved?.Invoke();
            if (!disposed && IsDirty) { autosave.Stop(); autosave.Start(); }
            return true;
        }
        finally { saveLock.Release(); }
    }
    public async Task<bool> CanCloseAsync()
    {
        autosave.Stop();
        await saveLock.WaitAsync(); saveLock.Release();
        if (!IsDirty) return true;
        var answer = MessageBox.Show(Window.GetWindow(this), $"Save changes to {Path.GetFileName(file.Path)}?", "Unsaved changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel && !disposed && !autosavePaused) autosave.Start();
        return answer == MessageBoxResult.No || (answer == MessageBoxResult.Yes && await SaveAsync());
    }
    public void Dispose() { if (disposed) return; disposed = true; autosave.Stop(); markdown?.Dispose(); }
    private void PauseAutosave(Exception error)
    {
        autosavePaused = true; autosave.Stop(); saveStatus = "Autosave paused · Ctrl+S to resolve";
        location.ToolTip = error.Message; location.Foreground = Ui.Brush("#FBBF24"); UpdateLocation();
    }
    private void ResumeAutosave(string status)
    {
        autosavePaused = false; saveStatus = status; location.ToolTip = null;
        location.Foreground = Ui.Brush("#9898A6"); UpdateLocation();
    }
    public async Task RefreshFromDiskAsync()
    {
        if (disposed || saving || IsDirty || !File.Exists(FilePath)) return;
        var generation = changeCount;
        var updated = await TextFile.OpenAsync(FilePath);
        if (disposed || saving || IsDirty || changeCount != generation) return;
        file = updated; checkedCount = -1;
        ResumeAutosave("Autosave on");
        if (editor.Text != updated.Text)
        {
            var offset = editor.CaretOffset;
            loading = true;
            try { editor.Text = updated.Text; editor.CaretOffset = Math.Min(offset, editor.Document.TextLength); editor.Document.UndoStack.ClearAll(); checkedCount = -1; }
            finally { loading = false; }
            if (IsPreviewVisible) markdown!.Update(updated.Text);
            title.Text = Path.GetFileName(FilePath); changed();
        }
    }
    private static IHighlightingDefinition? Highlight(string path)
    {
        if (MarkdownPreviewRenderer.Supports(path)) return MarkdownHighlighting.Definition;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var fallback = extension is ".json" or ".jsonc" ? "JavaScript" : extension is ".csproj" or ".props" or ".targets" or ".xaml" ? "XML" : extension == ".cs" ? "C#" : null;
        var definition = HighlightingManager.Instance.GetDefinitionByExtension(extension) ?? (fallback is null ? null : HighlightingManager.Instance.GetDefinition(fallback));
        if (definition is null || !DarkDefinitions.Add(definition.Name)) return definition;
        foreach (var color in definition.NamedHighlightingColors)
        {
            var name = color.Name.ToLowerInvariant();
            color.Foreground = new SimpleHighlightingBrush((Color)ColorConverter.ConvertFromString(
                name.Contains("comment") ? "#6A9955" : name.Contains("string") || name.Contains("char") ? "#CE9178" : name.Contains("number") || name.Contains("digit") ? "#B5CEA8" : name.Contains("keyword") || name.Contains("modifier") ? "#C586C0" : name.Contains("type") || name.Contains("class") ? "#4EC9B0" : name.Contains("tag") ? "#569CD6" : name.Contains("attribute") ? "#9CDCFE" : "#DCDCAA"));
        }
        return definition;
    }
}
