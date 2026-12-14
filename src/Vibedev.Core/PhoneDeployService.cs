using System.Text.RegularExpressions;

namespace Vibedev.Core;

/// <summary>A MonoGame Android project that can be built, installed and started on a connected phone.</summary>
public sealed record PhoneDeployTarget(string ProjectPath, string TargetFramework)
{
    public string Name => Path.GetFileNameWithoutExtension(ProjectPath);
}

public static partial class PhoneDeployService
{
    private const int MaxDepth = 4;
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs", ".vscode", ".claude", "node_modules", "packages" };

    /// <summary>
    /// Finds the MonoGame Android projects under the root. A project qualifies only when it references
    /// MonoGame.Framework.Android, targets a netX.Y-android framework and has an AndroidManifest.xml beside it.
    /// </summary>
    public static IReadOnlyList<PhoneDeployTarget> Find(string root)
    {
        var found = new List<PhoneDeployTarget>();
        Walk(root, 0, found);
        return found.OrderBy(t => t.ProjectPath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static PhoneDeployTarget? Inspect(string projectPath)
    {
        string text;
        try { text = File.ReadAllText(projectPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!MonoGameAndroidReference().IsMatch(text)) return null;
        var framework = AndroidFramework().Match(text);
        if (!framework.Success) return null;
        var folder = Path.GetDirectoryName(projectPath)!;
        if (!File.Exists(Path.Combine(folder, "AndroidManifest.xml")) && !File.Exists(Path.Combine(folder, "Platforms", "Android", "AndroidManifest.xml"))) return null;
        return new(projectPath, framework.Value);
    }

    /// <summary>Builds, installs and starts the app on the connected device (the .NET Android Run target).</summary>
    public static LaunchPlan Plan(PhoneDeployTarget target)
        => new(new("dotnet", ["build", target.ProjectPath, "-t:Run", "-f", target.TargetFramework, "-consoleloggerparameters:NoSummary;ForceNoAlign"],
            Path.GetDirectoryName(target.ProjectPath)!), []);

    private static void Walk(string folder, int depth, List<PhoneDeployTarget> found)
    {
        try
        {
            foreach (var project in Directory.EnumerateFiles(folder, "*.csproj"))
                if (Inspect(project) is { } target) found.Add(target);
            if (depth >= MaxDepth) return;
            foreach (var child in Directory.EnumerateDirectories(folder))
                if (!SkippedFolders.Contains(Path.GetFileName(child)) && !new DirectoryInfo(child).Attributes.HasFlag(FileAttributes.ReparsePoint)) Walk(child, depth + 1, found);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"<PackageReference\s+Include\s*=\s*""MonoGame\.Framework\.Android""", RegexOptions.IgnoreCase)]
    private static partial Regex MonoGameAndroidReference();
    [GeneratedRegex(@"net\d+\.\d+-android[\d.]*", RegexOptions.IgnoreCase)]
    private static partial Regex AndroidFramework();
}
