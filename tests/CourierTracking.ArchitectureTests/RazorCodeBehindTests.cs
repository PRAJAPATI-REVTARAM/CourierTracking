using System.Text.RegularExpressions;

namespace CourierTracking.ArchitectureTests;

/// <summary>
/// Razor components keep markup in <c>.razor</c> and C# in a <c>.razor.cs</c> partial class:
/// no <c>@code</c>/<c>@functions</c> blocks and no <c>@inject</c> directives in markup files.
/// </summary>
public sealed partial class RazorCodeBehindTests
{
    private static readonly string WebFolder = Path.Combine(SolutionFolder(), "src", "CourierTracking.Web");

    [Fact]
    public void Razor_files_contain_no_code_blocks_or_injections()
    {
        var offenders = RazorFiles()
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(x => CodeDirective().IsMatch(x.Text))
            .Select(x => $"{Path.GetRelativePath(WebFolder, x.File)}:{x.Line}: {x.Text.Trim()}")
            .ToList();
        Assert.True(offenders.Count == 0, "Move these into the component's .razor.cs file:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Every_code_behind_file_sits_next_to_its_component()
    {
        var orphans = Directory.EnumerateFiles(WebFolder, "*.razor.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f) && !File.Exists(f[..^".cs".Length]))
            .Select(f => Path.GetRelativePath(WebFolder, f))
            .ToList();
        Assert.Empty(orphans);
    }

    private static IEnumerable<string> RazorFiles()
    {
        var files = Directory.EnumerateFiles(WebFolder, "*.razor", SearchOption.AllDirectories).Where(f => !IsBuildOutput(f)).ToList();
        Assert.NotEmpty(files);
        return files;
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string SolutionFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CourierTracking.slnx"))) return dir.FullName;
        throw new InvalidOperationException("CourierTracking.slnx was not found above the test output folder.");
    }

    [GeneratedRegex(@"^\s*@(code|functions)\b|^\s*@inject\s")]
    private static partial Regex CodeDirective();
}
