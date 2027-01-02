using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Msagl.Drawing;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Norn.Tests;

public sealed class BlockerRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public BlockerRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"norn-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        McpServerPolicy.AllowedRoot = null;
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }

    private string CreateSubDir(params string[] segments)
    {
        var path = Path.Combine(new[] { _tempRoot }.Concat(segments).ToArray());
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteNote(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static bool TryCreateDirectoryJunctionOrSymlink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                process?.WaitForExit(5000);
                if (process?.ExitCode == 0 && Directory.Exists(linkPath))
                {
                    return true;
                }
            }
            catch
            {
                // Fall back to symlink attempt.
            }
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // --- Blocker 1: Symlink/junction escape, cycle recursion & ignored dirs ---

    [Fact]
    public void EnumerateMarkdownFiles_SkipsIgnoredDirectoriesAndMatchesCaseInsensitiveExtension()
    {
        var vault = CreateSubDir("b1-ignored");
        WriteNote(vault, "Root.md", "root");
        WriteNote(vault, "Upper.MD", "upper");
        WriteNote(vault, ".git/ignored.md", "git");
        WriteNote(vault, ".obsidian/ignored.md", "obsidian");
        WriteNote(vault, ".trash/ignored.md", "trash");
        WriteNote(vault, "node_modules/pkg/ignored.md", "nm");

        var warnings = new List<string>();
        var files = VaultGraphModel.EnumerateMarkdownFiles(vault, warnings);
        var relative = files.Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/')).ToArray();

        Assert.Equal(["Root.md", "Upper.MD"], relative);
    }

    [Fact]
    public void EnumerateMarkdownFiles_RejectsEscapingJunctionOrSymlinkAndHandlesCycle()
    {
        var vault = CreateSubDir("b1-escape", "vault");
        var outside = CreateSubDir("b1-escape", "outside");
        WriteNote(vault, "Inside.md", "inside");
        WriteNote(outside, "Secret.md", "secret");

        var escapeLink = Path.Combine(vault, "escape");
        var createdEscape = TryCreateDirectoryJunctionOrSymlink(escapeLink, outside);
        var cycleLink = Path.Combine(vault, "sub", "cycle");
        Directory.CreateDirectory(Path.Combine(vault, "sub"));
        var createdCycle = TryCreateDirectoryJunctionOrSymlink(cycleLink, vault);

        if (!createdEscape && !createdCycle)
        {
            // Environment does not permit creating junctions or symlinks.
            return;
        }

        var warnings = new List<string>();
        var files = VaultGraphModel.EnumerateMarkdownFiles(vault, warnings);
        var relative = files.Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/')).ToArray();

        Assert.Equal(["Inside.md"], relative);
        Assert.NotEmpty(warnings);
        if (createdEscape)
        {
            Assert.Contains(warnings, w => w.Contains("escaping vault root", StringComparison.OrdinalIgnoreCase));
        }

        if (createdCycle)
        {
            Assert.Contains(warnings, w => w.Contains("cycle", StringComparison.OrdinalIgnoreCase));
        }
    }

    // --- Blocker 2: MCP destructive flag, UNC/device rejection & allowedRoot containment ---

    [Fact]
    public void McpTool_IsMarkedDestructive()
    {
        var method = typeof(NornMcpTools).GetMethod(nameof(NornMcpTools.GenerateObsidianGraphLayout));
        Assert.NotNull(method);

        var attr = method!.GetCustomAttribute<McpServerToolAttribute>();
        Assert.NotNull(attr);
        Assert.True(attr!.Destructive);
    }

    [Theory]
    [InlineData(@"\\server\share\vault")]
    [InlineData(@"//server/share/vault")]
    [InlineData(@"\\?\C:\vault")]
    [InlineData(@"\\.\C:\vault")]
    [InlineData("bad\0path")]
    public void RequestNormalize_RejectsUncDeviceAndNulPaths(string badPath)
    {
        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                badPath,
                outputDirectory: null,
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false));
    }

    [Fact]
    public void RequestNormalize_EnforcesAllowedRootForVaultAndOutput()
    {
        var allowed = CreateSubDir("b2", "allowed");
        var vaultInside = CreateSubDir("b2", "allowed", "vault");
        var outInside = Path.Combine(allowed, "out");
        var outside = CreateSubDir("b2", "outside");

        var ok = GraphGenerationRequest.Normalize(
            vaultInside,
            outInside,
            entryNote: null,
            LayoutMode.Sugiyama,
            RendererMode.Msagl,
            includeUnreachable: false,
            allowedRoot: allowed);
        Assert.Equal(Path.GetFullPath(vaultInside), ok.VaultRoot);

        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                outside,
                outInside,
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false,
                allowedRoot: allowed));

        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                vaultInside,
                Path.Combine(outside, "out"),
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false,
                allowedRoot: allowed));
    }

    [Fact]
    public async Task McpTool_ThrowsMcpExceptionOnAllowedRootViolationOrUncPath()
    {
        var allowed = CreateSubDir("b2-mcp", "allowed");
        var outside = CreateSubDir("b2-mcp", "outside");
        WriteNote(outside, "A.md", "a");
        McpServerPolicy.AllowedRoot = allowed;

        await Assert.ThrowsAsync<McpException>(() =>
            NornMcpTools.GenerateObsidianGraphLayout(outside, outputDir: Path.Combine(allowed, "out")));

        await Assert.ThrowsAsync<McpException>(() =>
            NornMcpTools.GenerateObsidianGraphLayout(@"\\server\share\vault"));
    }

    // --- Blocker 3: Lexical Markdown path-boundary bugs ---

    [Theory]
    [InlineData("note\0.md")]
    [InlineData("C:note.md")]
    [InlineData(@"C:\vault\note.md")]
    [InlineData(@"\\?\C:\vault\note.md")]
    [InlineData(@"\\server\share\note.md")]
    [InlineData("//server/share/note.md")]
    [InlineData("../../secret.md")]
    [InlineData("https://example.com/note.md")]
    [InlineData("mailto:user@example.com")]
    [InlineData("#section")]
    public void TryResolveMarkdownLinkStem_RejectsUnsafeOrExternalTargets(string rawTarget)
    {
        var vault = CreateSubDir("b3-vault");
        var source = new NoteRecord(
            VaultRoot: vault,
            Id: "sub/source",
            BaseName: "source",
            RelativePath: "sub/source.md",
            RelativeStem: "sub/source",
            FullPath: Path.Combine(vault, "sub", "source.md"),
            DirectoryPath: Path.Combine(vault, "sub"),
            Content: string.Empty);

        var ok = VaultGraphModel.TryResolveMarkdownLinkStem(source, rawTarget, out var stem);
        Assert.False(ok);
        Assert.Null(stem);
    }

    [Fact]
    public void TryResolveMarkdownLinkStem_ResolvesRootRelativeAgainstVaultRoot()
    {
        var vault = CreateSubDir("b3-root-rel");
        var source = new NoteRecord(
            VaultRoot: vault,
            Id: "sub/source",
            BaseName: "source",
            RelativePath: "sub/source.md",
            RelativeStem: "sub/source",
            FullPath: Path.Combine(vault, "sub", "source.md"),
            DirectoryPath: Path.Combine(vault, "sub"),
            Content: string.Empty);

        Assert.True(VaultGraphModel.TryResolveMarkdownLinkStem(source, "/top/note.md", out var rootRelStem));
        Assert.Equal("top/note", rootRelStem);

        Assert.True(VaultGraphModel.TryResolveMarkdownLinkStem(source, "./sibling.md", out var siblingStem));
        Assert.Equal("sub/sibling", siblingStem);

        Assert.True(VaultGraphModel.TryResolveMarkdownLinkStem(source, "../other.md", out var parentStem));
        Assert.Equal("other", parentStem);
    }

    // --- Blocker 4: Empty source-tree partition crash ---

    [Fact]
    public async Task GenerateAsync_ControlFlowOnlyVaultDoesNotCrash()
    {
        var vault = CreateSubDir("b4-cf-only", "vault");
        var outDir = Path.Combine(_tempRoot, "b4-cf-only", "out");
        WriteNote(vault, "Control Flow Map.md", "---\ngraph-family: control-flow\n---\n[[Flow Step]]");
        WriteNote(vault, "Flow Step.md", "---\ngraph-family: control-flow\n---\nEnd");

        var request = GraphGenerationRequest.Normalize(
            vault,
            outDir,
            entryNote: "Control Flow Map",
            LayoutMode.Sugiyama,
            RendererMode.Rich,
            includeUnreachable: false);

        var result = await GraphGenerator.GenerateAsync(request, CancellationToken.None);
        Assert.Single(result.Graphs);
        Assert.Equal("control-flow", result.Graphs[0].Key);
        Assert.Equal(2, result.Graphs[0].NodeCount);
    }

    [Fact]
    public void RichSvgRenderer_EmptyReportAndGraphDoesNotThrow()
    {
        var report = new LayoutReport
        {
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            VaultRoot = _tempRoot,
            GraphKey = "source-tree",
            GraphTitle = "Empty",
            EntryNote = null,
            LayoutMode = "sugiyama",
            NodeCount = 0,
            EdgeCount = 0,
            Warnings = [],
            Nodes = [],
            Edges = [],
        };

        var svg = RichSvgRenderer.Render(report, new Graph("empty"));
        var doc = XDocument.Parse(svg);
        Assert.Equal("svg", doc.Root?.Name.LocalName);
    }

    // --- Blocker 5: Duplicate sibling roots, UTF-16 surrogates & XML control chars ---

    [Fact]
    public void Load_DuplicateSiblingRootsWarnInsteadOfThrowing()
    {
        var vault = CreateSubDir("b5-dup-roots");
        WriteNote(vault, "Source Tree Map.md", "Root");
        WriteNote(vault, "a/Control Flow Map.md", "---\ngraph-family: control-flow\n---\nA");
        WriteNote(vault, "b/Control Flow Map.md", "---\ngraph-family: control-flow\n---\nB");

        var model = VaultGraphModel.Load(vault, entryNote: "Source Tree Map", includeUnreachable: true);
        Assert.Contains(model.Warnings, w => w.Contains("Ambiguous sibling family root", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TextSafety_PreservesSurrogatePairsAndStripsIllegalXmlChars()
    {
        var emojiText = "A🚀B🎯C🔥D";
        var truncated = TextSafety.TruncateWithEllipsis(emojiText, 6);
        Assert.Equal("A🚀B...", truncated);
        Assert.False(char.IsHighSurrogate(truncated[^1]));

        var withControls = "hi\x00\x01\x07\x0B\x0C\x0E\x1F\t\n\r🚀" + '\uD83D';
        var cleaned = TextSafety.StripIllegalXmlChars(withControls);
        Assert.Equal("hi\t\n\r🚀", cleaned);
    }

    [Fact]
    public async Task GenerateAsync_EmitsValidXmlWithEmojiTitles()
    {
        var vault = CreateSubDir("b5-xml", "vault");
        var outDir = Path.Combine(_tempRoot, "b5-xml", "out");
        WriteNote(vault, "🚀 Alpha Beta Gamma Delta Epsilon Zeta Eta Theta.md", "[[🎯 Target]]");
        WriteNote(vault, "🎯 Target.md", "done");

        var request = GraphGenerationRequest.Normalize(
            vault,
            outDir,
            entryNote: null,
            LayoutMode.Sugiyama,
            RendererMode.Rich,
            includeUnreachable: true);

        var result = await GraphGenerator.GenerateAsync(request, CancellationToken.None);
        var partition = Assert.Single(result.Graphs);

        var richDoc = XDocument.Parse(await File.ReadAllTextAsync(partition.RichSvgPath));
        Assert.Equal("svg", richDoc.Root?.Name.LocalName);

        var msaglDoc = XDocument.Parse(await File.ReadAllTextAsync(partition.MsaglSvgPath));
        Assert.Equal("svg", msaglDoc.Root?.Name.LocalName);
    }

    // --- Blocker 6: Code block/comment stripping & regex safety ---

    [Fact]
    public void LinkPatterns_HaveFiniteTimeoutAndRejectNewlines()
    {
        Assert.NotEqual(Regex.InfiniteMatchTimeout, LinkPatterns.Wikilinks.MatchTimeout);
        Assert.NotEqual(Regex.InfiniteMatchTimeout, LinkPatterns.MarkdownLinks.MatchTimeout);
        Assert.DoesNotMatch(LinkPatterns.Wikilinks, "[[Line1\nLine2]]");
        Assert.DoesNotMatch(LinkPatterns.MarkdownLinks, "[text](line1\nline2.md)");
    }

    [Fact]
    public void Load_IgnoresLinksInsideCodeBlocksInlineCodeAndComments()
    {
        var vault = CreateSubDir("b6-strip");
        WriteNote(vault, "Source.md", """
            Real link: [[RealTarget]]

            ```markdown
            [[FencedBacktick]]
            [md](FencedBacktick.md)
            ```

            ~~~
            [[FencedTilde]]
            ~~~

            Inline `[[InlineCode]]` and ``[md](InlineDouble.md)`` here.

            <!-- [[HtmlComment]] [md](HtmlComment.md) -->

            %% [[ObsidianComment]] [md](ObsidianComment.md) %%
            """);
        WriteNote(vault, "RealTarget.md", "real");
        WriteNote(vault, "FencedBacktick.md", "fake");
        WriteNote(vault, "FencedTilde.md", "fake");
        WriteNote(vault, "InlineCode.md", "fake");
        WriteNote(vault, "InlineDouble.md", "fake");
        WriteNote(vault, "HtmlComment.md", "fake");
        WriteNote(vault, "ObsidianComment.md", "fake");

        var model = VaultGraphModel.Load(vault, entryNote: null, includeUnreachable: true);
        var edge = Assert.Single(model.AllEdges);
        Assert.Equal("Source", edge.SourceId);
        Assert.Equal("RealTarget", edge.TargetId);
    }

    // --- Blocker 7: Broken -1 unreachable depth sentinel ---

    [Fact]
    public async Task Load_UnreachableNotesOmittedFromDepths_SeedBeatsOrphanAndWarningsFire()
    {
        var vault = CreateSubDir("b7-depth", "vault");
        var outDir = Path.Combine(_tempRoot, "b7-depth", "out");
        WriteNote(vault, "Source Tree Map.md", "root");
        WriteNote(vault, "Control Flow Map.md", "---\ngraph-family: control-flow\n---\n[[Flow Child]]");
        WriteNote(vault, "Flow Child.md", "---\ngraph-family: control-flow\n---\nchild");
        WriteNote(vault, "AAA Orphan Control Flow.md", "---\ngraph-family: control-flow\n---\norphan");

        var model = VaultGraphModel.Load(vault, entryNote: "Source Tree Map", includeUnreachable: true);

        Assert.False(model.DepthById.ContainsKey("AAA Orphan Control Flow"));
        Assert.Equal(0, model.DepthById["Control Flow Map"]);
        Assert.Contains(model.Warnings, w => w.Contains("Unreachable from entry note: AAA Orphan Control Flow.md", StringComparison.OrdinalIgnoreCase));

        var controlPartition = model.Partitions.Single(p => p.Key == "control-flow");
        Assert.Equal("Control Flow Map", controlPartition.EntryNoteId);

        // Verify JSON serialization still preserves -1 for unreachable nodes without poisoning internal sorting.
        var request = GraphGenerationRequest.Normalize(
            vault,
            outDir,
            entryNote: "Source Tree Map",
            LayoutMode.Sugiyama,
            RendererMode.Msagl,
            includeUnreachable: true);
        var result = await GraphGenerator.GenerateAsync(request, CancellationToken.None);
        var cfJson = await File.ReadAllTextAsync(result.Graphs.Single(g => g.Key == "control-flow").JsonPath);
        Assert.Contains("\"Depth\": -1", cfJson);
    }

    // --- Soul follow-up regressions: full-ancestor ResolveRealPath & output symlink escape ---

    [Fact]
    public void ResolveRealPath_ResolvesAncestorReparsePointWithNonExistentChild()
    {
        var realParent = CreateSubDir("soul-ancestor", "real-parent");
        var linkParent = Path.Combine(_tempRoot, "soul-ancestor", "link-parent");
        if (!TryCreateDirectoryJunctionOrSymlink(linkParent, realParent))
        {
            return;
        }

        var missingChild = Path.Combine(linkParent, "nested", "new-out");
        var resolved = PathBoundary.ResolveRealPath(missingChild);
        var expected = Path.GetFullPath(Path.Combine(realParent, "nested", "new-out"));
        Assert.Equal(expected, resolved, ignoreCase: !OperatingSystem.IsLinux());
    }

    [Fact]
    public void RequestNormalize_RejectsOutputDirEscapingAllowedRootViaAncestorJunction()
    {
        var allowed = CreateSubDir("soul-out-escape", "allowed");
        var vault = CreateSubDir("soul-out-escape", "allowed", "vault");
        var outside = CreateSubDir("soul-out-escape", "outside");
        var linkInAllowed = Path.Combine(allowed, "escape-link");
        if (!TryCreateDirectoryJunctionOrSymlink(linkInAllowed, outside))
        {
            return;
        }

        var sneakyOutput = Path.Combine(linkInAllowed, "new-sub", "out");
        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                vault,
                sneakyOutput,
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false,
                allowedRoot: allowed));
    }

    [Fact]
    public void EnsureOutputFileSafe_RejectsFileSymlinkEscapingOutputDir()
    {
        var outDir = CreateSubDir("soul-file-link", "out");
        var outsideDir = CreateSubDir("soul-file-link", "outside");
        var outsideFile = Path.Combine(outsideDir, "victim.txt");
        File.WriteAllText(outsideFile, "do not overwrite");

        var linkFile = Path.Combine(outDir, "manifest.json");
        try
        {
            File.CreateSymbolicLink(linkFile, outsideFile);
        }
        catch
        {
            // Windows without Developer Mode/admin cannot create file symlinks.
            return;
        }

        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(PathBoundary.ResolveRealPath(outDir), linkFile));
    }
}
