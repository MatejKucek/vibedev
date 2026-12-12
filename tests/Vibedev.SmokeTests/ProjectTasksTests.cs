using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vibedev;
using Vibedev.Services;
using Vibedev.Views;

internal static partial class Program
{
    private static async Task ExecuteProjectTasksAsync(MainWindow window, string root)
    {
        Check(window.WindowState == WindowState.Maximized, "The application starts maximized");
        var projectPath = Path.Combine(root, "task-project"); Directory.CreateDirectory(projectPath); window.AddPath(projectPath);
        window.OpenProject(window.Projects[0]);
        var view = (ProjectView)window.Documents().Single().Content;
        window.UpdateLayout();
        Check(view.TaskCount.Text == "0 tasks", "A project without tasks/open shows 0 tasks");
        var navigation = Descendants<TabControl>(view).Single(t => t.Items.OfType<TabItem>().Any(i => i.Content is ProjectTasksView));
        var tasksTab = navigation.Items.OfType<TabItem>().Single(t => t.Content is ProjectTasksView);
        navigation.SelectedItem = tasksTab; window.UpdateLayout();
        var list = Descendants<ListBox>((DependencyObject)tasksTab.Content).Single();
        Check(list.Items.Count == 0 && Descendants<TextBlock>((DependencyObject)tasksTab.Content).Any(t => t.Text == "No open tasks in tasks/open." && t.IsVisible),
            "The Tasks tab shows an empty state when there are no open tasks");
        var directory = Path.Combine(projectPath, "tasks", "open"); Directory.CreateDirectory(directory);
        var alpha = Path.Combine(directory, "1-alpha.md"); var unicode = Path.Combine(directory, "3-ž-task.MD");
        await File.WriteAllTextAsync(alpha, "# First task\nRead this task.\n");
        await File.WriteAllTextAsync(unicode, "# Unicode task\nSecond task.\n");
        await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "Not a task.");
        await File.WriteAllTextAsync(Path.Combine(directory, "backup.md.bak"), "Not a task.");
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        var nested = Path.Combine(directory, "nested", "2-alpha.md");
        await File.WriteAllTextAsync(nested, "# Nested task\n");
        Directory.CreateDirectory(Path.Combine(directory, "folder.md"));
        var closed = Path.Combine(projectPath, "tasks", "closed"); Directory.CreateDirectory(closed);
        await File.WriteAllTextAsync(Path.Combine(closed, "closed.md"), "Closed task.");
        await WaitUntilAsync(() => view.TaskCount.Text == "3 tasks" && list.Items.Count == 3,
            "The watcher updates the count and list for direct and nested Markdown files only");
        Check(list.Items.OfType<ListBoxItem>().Select(i => (string)i.Tag).SequenceEqual(new[] { alpha, nested, unicode }),
            "Open tasks are sorted by relative path and include Unicode and uppercase Markdown extensions");
        Check(list.Items.OfType<ListBoxItem>().Select(i => ((TextBlock)i.Content).Text).SequenceEqual(new[] { "1-alpha.md", Path.Combine("nested", "2-alpha.md"), Path.GetFileName(unicode) }),
            "Relative paths distinguish tasks with the same filename in subfolders");
        window.UpdateLayout();
        var first = list.Items.OfType<ListBoxItem>().First();
        ((TextBlock)first.Content).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent });
        await WaitUntilAsync(() => view.Editors.Any(e => e.FilePath == alpha), "A single click opens a task in the project's main file editor");
        Check(view.Editors.Single(e => e.FilePath == alpha).Editor.Text == await File.ReadAllTextAsync(alpha), "The editor displays the task file's Markdown contents");
        list.SelectedItem = list.Items[1];
        list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        await WaitUntilAsync(() => view.Editors.Count() == 2 && view.Editors.Any(e => e.FilePath == nested), "Enter opens the selected nested task file");
        ((TextBlock)first.Content).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent });
        await Task.Delay(100);
        Check(view.Editors.Count() == 2 && view.Editors.Single(e => e.FilePath == alpha).IsSelected, "Clicking an already open task selects its existing file tab");
        var renamed = Path.Combine(directory, "4-renamed.md"); File.Move(alpha, renamed);
        await WaitUntilAsync(() => list.Items.OfType<ListBoxItem>().Any(i => i.Tag as string == renamed) && view.TaskCount.Text == "3 tasks", "Renaming a task updates the list and preserves its count");
        File.Move(renamed, Path.Combine(closed, "4-renamed.md"));
        await WaitUntilAsync(() => view.TaskCount.Text == "2 tasks" && list.Items.Count == 2, "Moving a task out of open updates the list and count");
        File.Delete(nested);
        await WaitUntilAsync(() => view.TaskCount.Text == "1 task" && list.Items.Count == 1, "Deleting a nested task updates the list and singular count");
        var deepDirectory = Path.Combine(directory, "nested", "deeper"); Directory.CreateDirectory(deepDirectory);
        await File.WriteAllTextAsync(Path.Combine(deepDirectory, "5-deep.md"), "# Deep task\n");
        await WaitUntilAsync(() => view.TaskCount.Text == "2 tasks" && list.Items.Count == 2, "New Markdown tasks in deeper subfolders update the list and count");
        Directory.Delete(directory, true);
        await WaitUntilAsync(() => view.TaskCount.Text == "0 tasks" && list.Items.Count == 0, "Removing tasks/open returns the count and list to empty");
        Directory.CreateDirectory(directory); await File.WriteAllTextAsync(alpha, "# Existing task\n");
        using var another = new ProjectView(window, window.Projects[0]);
        Check(another.TaskCount.Text == "1 task", "Existing open task files are counted when a panel is constructed");
        var terminal = window.VisibleTerminal!;
        Check(terminal == window.TerminalOf(window.Projects[0]), "The bottom panel shows the active project's own terminal");
        await WaitUntilAsync(() => terminal.IsReady, "The terminal initializes during task navigation");
        await WaitUntilAsync(() => list.Items.Count == 1, "The task list updates after recreating tasks/open");
        await CaptureAsync(window, "project-tasks.png");

        // Tasks panel: a run button per row types the claude command into the project's terminal.
        var metaTask = Path.Combine(directory, "8-meta.md");
        await File.WriteAllTextAsync(metaTask, "---\nmodel: opus\neffort: xhigh\n---\n# Task with model and effort\n");
        var panel = view.TasksPanel; if (!view.TasksVisible) view.SetTasksVisible(true);
        await WaitUntilAsync(() => panel.List.Items.OfType<ListBoxItem>().Any(i => i.Tag as string == metaTask), "The tasks panel lists a task with model and effort frontmatter");
        var metaRow = (Grid)panel.List.Items.OfType<ListBoxItem>().Single(i => i.Tag as string == metaTask).Content;
        var runButton = metaRow.Children.OfType<Button>().Single(b => b.Tag is "run");
        Check(runButton.Content as string == "run" && runButton.IsEnabled && runButton.ToolTip as string == "claude --model opus --effort xhigh \"/task 8\"",
            "The run button's tooltip shows the exact claude command with --model and --effort");
        Check(metaRow.Children.OfType<Button>().Any(b => b.Content as string == "copy") && Grid.GetColumn(runButton) != Grid.GetColumn(metaRow.Children.OfType<Button>().Single(b => b.Content as string == "copy")),
            "The copy button stays, in its own column beside run");
        Check(await window.RunInTerminalAsync(window.Projects[0], "Write-Output ('vibedev' + '-typed')"), "A command can be typed into the project's interactive shell");
        var typed = false;
        for (var i = 0; i < 100 && !typed; i++)
        {
            await Task.Delay(100);
            var screen = await terminal.EvaluateAsync("(()=>{const b=terminal.buffer.active;let s='';for(let y=0;y<b.length;y++)s+=b.getLine(y).translateToString(true)+'\\n';return s;})()");
            typed = JsonSerializer.Deserialize<string>(screen)!.Split('\n').Any(line => line.Trim() == "vibedev-typed");
        }
        Check(typed && window.VisibleTerminal == terminal, "The typed command runs in the project's shell, followed by Enter");
        window.UpdateLayout(); await Task.Delay(300);
        await CaptureAsync(window, "review-tasks.png");
        File.WriteAllLines(Path.Combine(OutputDirectory, "tasks-results.txt"), Results);
        window.Close();
    }
}
