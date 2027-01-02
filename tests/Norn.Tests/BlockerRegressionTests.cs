using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Msagl.Drawing;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Norn.Tests;

internal sealed class FileSymlinkFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> SkipReason = new(ProbeFileSymlinkSupport);

    public FileSymlinkFactAttribute()
    {
        if (SkipReason.Value is not null)
        {
            Skip = SkipReason.Value;
        }
    }

    private static string? ProbeFileSymlinkSupport()
    {
        var probeDir = Path.Combine(Path.GetTempPath(), $"norn-symlink-probe-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(probeDir);
            var target = Path.Combine(probeDir, "target.txt");
            var link = Path.Combine(probeDir, "link.txt");
            File.WriteAllText(target, "probe");
            File.CreateSymbolicLink(link, target);
            return null;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return $"OS file symlinks require Developer Mode or elevation on Windows: {ex.Message}";
        }
        finally
        {
            try
            {
                if (Directory.Exists(probeDir))
                {
                    Directory.Delete(probeDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of probe directory.
            }
        }
    }
}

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

    private static void CreateDirectoryJunctionOrSymlink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"mklink /J failed (exit {process.ExitCode}) for '{linkPath}' -> '{targetPath}'. stdout: {stdout} stderr: {stderr}");
            }

            return;
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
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
        CreateDirectoryJunctionOrSymlink(escapeLink, outside);
        var cycleLink = Path.Combine(vault, "sub", "cycle");
        Directory.CreateDirectory(Path.Combine(vault, "sub"));
        CreateDirectoryJunctionOrSymlink(cycleLink, vault);

        var warnings = new List<string>();
        var files = VaultGraphModel.EnumerateMarkdownFiles(vault, warnings);
        var relative = files.Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/')).ToArray();

        Assert.Equal(["Inside.md"], relative);
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Contains("escaping vault root", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings, w => w.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    // --- Blocker 2: MCP destructive flag, UNC/device rejection & allowedRoot containment ---

    [Fact]
    public void McpTool_IsMarkedDestructiveAndNotIdempotent()
    {
        var method = typeof(NornMcpTools).GetMethod(nameof(NornMcpTools.GenerateObsidianGraphLayout));
        Assert.NotNull(method);

        var attr = method!.GetCustomAttribute<McpServerToolAttribute>();
        Assert.NotNull(attr);
        Assert.True(attr!.Destructive);
        Assert.False(attr.Idempotent);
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
        CreateDirectoryJunctionOrSymlink(linkParent, realParent);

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
        CreateDirectoryJunctionOrSymlink(linkInAllowed, outside);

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

    [FileSymlinkFact]
    public void EnsureOutputFileSafe_RejectsExternalAndInternalFileSymlinks()
    {
        var outDir = CreateSubDir("soul-file-link", "out");
        var outsideDir = CreateSubDir("soul-file-link", "outside");
        var outsideFile = Path.Combine(outsideDir, "victim.txt");
        File.WriteAllText(outsideFile, "do not overwrite");
        var siblingFile = Path.Combine(outDir, "warnings.txt");
        File.WriteAllText(siblingFile, "sibling");

        var escapingLink = Path.Combine(outDir, "manifest.json");
        File.CreateSymbolicLink(escapingLink, outsideFile);

        var internalLink = Path.Combine(outDir, "cross-links.json");
        File.CreateSymbolicLink(internalLink, siblingFile);

        var canonicalOut = PathBoundary.ResolveRealPath(outDir);
        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(canonicalOut, escapingLink));
        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(canonicalOut, internalLink));
    }

    // --- Round 2 Blocker 1: MCP --allowed-root fail-closed parsing & IsRequested ---

    [Fact]
    public void McpOptions_Parse_SupportsSpaceAndEqualsForms()
    {
        var allowed = CreateSubDir("r2-b1", "allowed");
        var expected = PathBoundary.ResolveRealPath(allowed);

        var spaceForm = McpOptions.Parse(["--mcp", "--allowed-root", allowed], _ => null);
        Assert.False(spaceForm.ShowHelp);
        Assert.Equal(expected, spaceForm.AllowedRoot, ignoreCase: !OperatingSystem.IsLinux());

        var equalsForm = McpOptions.Parse(["--mcp", $"--allowed-root={allowed}"], _ => null);
        Assert.False(equalsForm.ShowHelp);
        Assert.Equal(expected, equalsForm.AllowedRoot, ignoreCase: !OperatingSystem.IsLinux());

        var reversedForm = McpOptions.Parse([$"--allowed-root={allowed}", "--mcp"], _ => null);
        Assert.False(reversedForm.ShowHelp);
        Assert.Equal(expected, reversedForm.AllowedRoot, ignoreCase: !OperatingSystem.IsLinux());
    }

    [Fact]
    public void McpOptions_Parse_RejectsEmptyFlagLikeTyposDuplicatesAndNonexistentRoots()
    {
        var allowed = CreateSubDir("r2-b1-neg", "allowed");
        var missing = Path.Combine(_tempRoot, "r2-b1-neg", "does-not-exist");

        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root"], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root", ""], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root", "   "], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root="], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root=   "], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root", "--mcp"], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root=--mcp"], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--alowed-root", allowed], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--vault-root", allowed], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root", allowed, "--allowed-root", allowed], _ => null));
        Assert.Throws<ArgumentException>(() => McpOptions.Parse(["--mcp", "--allowed-root", missing], _ => null));
    }

    [Fact]
    public void McpOptions_Parse_ValidatesNornAllowedRootEagerly()
    {
        var allowed = CreateSubDir("r2-b1-env", "allowed");
        var expected = PathBoundary.ResolveRealPath(allowed);
        var missing = Path.Combine(_tempRoot, "r2-b1-env", "missing");

        var fromEnv = McpOptions.Parse(["--mcp"], key => key == "NORN_ALLOWED_ROOT" ? allowed : null);
        Assert.Equal(expected, fromEnv.AllowedRoot, ignoreCase: !OperatingSystem.IsLinux());

        Assert.Throws<ArgumentException>(() =>
            McpOptions.Parse(["--mcp"], key => key == "NORN_ALLOWED_ROOT" ? "   " : null));
        Assert.Throws<ArgumentException>(() =>
            McpOptions.Parse(["--mcp"], key => key == "NORN_ALLOWED_ROOT" ? @"\\server\share\vault" : null));
        Assert.Throws<ArgumentException>(() =>
            McpOptions.Parse(["--mcp"], key => key == "NORN_ALLOWED_ROOT" ? missing : null));

        // CLI --allowed-root overrides NORN_ALLOWED_ROOT.
        var cliOverride = McpOptions.Parse(["--mcp", $"--allowed-root={allowed}"], key => key == "NORN_ALLOWED_ROOT" ? missing : null);
        Assert.Equal(expected, cliOverride.AllowedRoot, ignoreCase: !OperatingSystem.IsLinux());
    }

    [Fact]
    public async Task McpServerMode_IsRequestedAndRunAsync_HandleHelpEntryNoteAndTyposCleanly()
    {
        var allowed = CreateSubDir("r2-b1-req", "allowed");

        Assert.False(McpServerMode.IsRequested(["--entry-note", "--mcp", "--vault-root", allowed]));
        Assert.False(McpServerMode.IsRequested(["--help", "--mcp"]));
        Assert.False(McpServerMode.IsRequested(["-h", "--mcp"]));
        Assert.False(McpServerMode.IsRequested(["--mcp", "--help"]));
        Assert.True(McpServerMode.IsRequested(["--mcp"]));
        Assert.True(McpServerMode.IsRequested(["--allowed-root", allowed, "--mcp"]));

        Assert.True(CliOptions.Parse(["--mcp", "--help"]).ShowHelp);
        Assert.True(CliOptions.Parse(["--help", "--mcp"]).ShowHelp);
        Assert.True(McpOptions.Parse(["--mcp", "--help"], _ => null).ShowHelp);

        Assert.Equal(0, await McpServerMode.RunAsync(["--mcp", "--help"]));
        Assert.Equal(1, await McpServerMode.RunAsync(["--mcp", "--alowed-root", allowed]));
        Assert.Equal(1, await McpServerMode.RunAsync(["--mcp", "--allowed-root="]));
    }

    // --- Round 2 Blocker 2: Two-hop symlink escape, fail-closed errors, SMB pre-check, skipped dir & dedup ---

    [Fact]
    public void ResolveRealPath_FollowsTwoHopJunctionEscapeAndBlocksAllowedRootBypass()
    {
        var allowed = CreateSubDir("r2-b2-twohop", "allowed");
        var outside = CreateSubDir("r2-b2-twohop", "outside");
        var outsideSub = CreateSubDir("r2-b2-twohop", "outside", "sub");
        WriteNote(outsideSub, "Secret.md", "secret");

        var link2 = Path.Combine(allowed, "link2");
        CreateDirectoryJunctionOrSymlink(link2, outside);
        var link1 = Path.Combine(allowed, "link1");
        CreateDirectoryJunctionOrSymlink(link1, Path.Combine(link2, "sub"));

        var resolved = PathBoundary.ResolveRealPath(Path.Combine(link1, "Secret.md"));
        var expected = Path.GetFullPath(Path.Combine(outsideSub, "Secret.md"));
        Assert.Equal(expected, resolved, ignoreCase: !OperatingSystem.IsLinux());

        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                link1,
                Path.Combine(allowed, "out"),
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false,
                allowedRoot: allowed));
    }

    [Fact]
    public void ResolveRealPath_FailsClosedOnDanglingJunction()
    {
        var ephemeralTarget = CreateSubDir("r2-b2-dangling", "target");
        var danglingLink = Path.Combine(_tempRoot, "r2-b2-dangling", "link");
        CreateDirectoryJunctionOrSymlink(danglingLink, ephemeralTarget);
        Directory.Delete(ephemeralTarget);

        Assert.Throws<IOException>(() => PathBoundary.ResolveRealPath(danglingLink));
    }

    [Fact]
    public void ResolveRealPathCore_RejectsUncTargetBeforeAnyProbe_AndFailsClosedOnCycleAndErrors()
    {
        var root = Path.GetPathRoot(_tempRoot)!;
        var baseDir = Path.Combine(root, "norn-sim");
        var evilLink = Path.Combine(baseDir, "smb-link");
        var probed = new List<string>();

        Assert.Throws<UnauthorizedAccessException>(() =>
            PathBoundary.ResolveRealPathCore(
                Path.Combine(evilLink, "note.md"),
                path =>
                {
                    probed.Add(path);
                    if (PathBoundary.PathComparer.Equals(path, evilLink))
                    {
                        return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: @"\\evil.example\share\leak");
                    }

                    return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: null);
                }));

        Assert.DoesNotContain(probed, p => p.StartsWith(@"\\evil", StringComparison.OrdinalIgnoreCase));

        // Cyclic symlink hits hop limit and throws IOException.
        var linkA = Path.Combine(baseDir, "a");
        var linkB = Path.Combine(baseDir, "b");
        Assert.Throws<IOException>(() =>
            PathBoundary.ResolveRealPathCore(
                linkA,
                path =>
                {
                    if (PathBoundary.PathComparer.Equals(path, linkA))
                    {
                        return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: linkB);
                    }

                    if (PathBoundary.PathComparer.Equals(path, linkB))
                    {
                        return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: linkA);
                    }

                    return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: null);
                }));

        // Access errors during probe fail closed instead of falling back to lexical path.
        var denied = Path.Combine(baseDir, "denied");
        Assert.Throws<UnauthorizedAccessException>(() =>
            PathBoundary.ResolveRealPathCore(
                denied,
                path => PathBoundary.PathComparer.Equals(path, denied)
                    ? throw new UnauthorizedAccessException("access denied")
                    : new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: null)));
    }

    [Fact]
    public void EnumerateMarkdownFiles_BlocksTwoHopEscapeSkippedDirJunctionAndInternalDuplicates()
    {
        var vault = CreateSubDir("r2-b2-enum", "vault");
        var outside = CreateSubDir("r2-b2-enum", "outside");
        var outsideSub = CreateSubDir("r2-b2-enum", "outside", "sub");
        WriteNote(vault, "Root.md", "root");
        WriteNote(vault, "sub/Real.md", "real");
        WriteNote(vault, ".git/hidden.md", "hidden");
        WriteNote(outsideSub, "Leak.md", "leak");

        // Junction pointing into ignored .git directory.
        CreateDirectoryJunctionOrSymlink(Path.Combine(vault, "x"), Path.Combine(vault, ".git"));
        // Internal junction pointing to sub (must not duplicate sub/Real.md).
        CreateDirectoryJunctionOrSymlink(Path.Combine(vault, "alias"), Path.Combine(vault, "sub"));
        // Two-hop escape out of vault.
        var link2 = Path.Combine(vault, "link2");
        CreateDirectoryJunctionOrSymlink(link2, outside);
        CreateDirectoryJunctionOrSymlink(Path.Combine(vault, "link1"), Path.Combine(link2, "sub"));

        var warnings = new List<string>();
        var files = VaultGraphModel.EnumerateMarkdownFiles(vault, warnings);
        var relative = files.Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/')).ToArray();

        Assert.Equal(["Root.md", "sub/Real.md"], relative);
        Assert.Contains(warnings, w => w.Contains("ignored directory", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings, w => w.Contains("escaping vault root", StringComparison.OrdinalIgnoreCase));
    }

    [FileSymlinkFact]
    public void EnumerateMarkdownFiles_RejectsFileSymlinkToNonMarkdownTarget()
    {
        var vault = CreateSubDir("r2-b2-nonmd", "vault");
        WriteNote(vault, "Good.md", "good");
        var secretTxt = Path.Combine(vault, "secrets.txt");
        File.WriteAllText(secretTxt, "top secret");

        File.CreateSymbolicLink(Path.Combine(vault, "leak.md"), secretTxt);

        var warnings = new List<string>();
        var files = VaultGraphModel.EnumerateMarkdownFiles(vault, warnings);
        var relative = files.Select(f => Path.GetRelativePath(vault, f).Replace('\\', '/')).ToArray();

        Assert.Equal(["Good.md"], relative);
        Assert.Contains(warnings, w => w.Contains("non-markdown target", StringComparison.OrdinalIgnoreCase));
    }

    // --- Round 2 Blocker 3: Output safety TOCTOU, parent-swap, internal reparse & atomic write ---

    [Fact]
    public void EnsureOutputFileSafe_RejectsParentMismatchAndInternalOrExternalReparsePoints()
    {
        var outDir = CreateSubDir("r2-b3-safe", "out");
        var otherDir = CreateSubDir("r2-b3-safe", "other");
        var innerSub = CreateSubDir("r2-b3-safe", "out", "inner");
        var canonicalOut = PathBoundary.ResolveRealPath(outDir);

        // Parent mismatch.
        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(canonicalOut, Path.Combine(otherDir, "manifest.json")));

        // External reparse point at output path.
        var externalReparse = Path.Combine(outDir, "manifest.json");
        CreateDirectoryJunctionOrSymlink(externalReparse, otherDir);
        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(canonicalOut, externalReparse));

        // Internal reparse point at output path (points inside canonicalOutputDir!).
        var internalReparse = Path.Combine(outDir, "cross-links.json");
        CreateDirectoryJunctionOrSymlink(internalReparse, innerSub);
        Assert.Throws<UnauthorizedAccessException>(() =>
            GraphGenerator.EnsureOutputFileSafe(canonicalOut, internalReparse));
    }

    [Fact]
    public async Task GenerateAsync_PreflightsAllOutputsAndLeavesNoPartialWritesWhenManifestIsReparsePoint()
    {
        var vault = CreateSubDir("r2-b3-preflight", "vault");
        var outDir = CreateSubDir("r2-b3-preflight", "out");
        var target = CreateSubDir("r2-b3-preflight", "target");
        WriteNote(vault, "A.md", "[[B]]");
        WriteNote(vault, "B.md", "done");

        // Pre-place a reparse point at manifest.json (the last file normally written).
        CreateDirectoryJunctionOrSymlink(Path.Combine(outDir, "manifest.json"), target);

        var request = GraphGenerationRequest.Normalize(
            vault,
            outDir,
            entryNote: null,
            LayoutMode.Sugiyama,
            RendererMode.Rich,
            includeUnreachable: true);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            GraphGenerator.GenerateAsync(request, CancellationToken.None));

        // Preflight must abort BEFORE writing any partition SVG/JSON/cross-links/warnings/temp files.
        Assert.False(File.Exists(Path.Combine(outDir, "source-tree.svg")));
        Assert.False(File.Exists(Path.Combine(outDir, "source-tree.msagl.svg")));
        Assert.False(File.Exists(Path.Combine(outDir, "source-tree.rich.svg")));
        Assert.False(File.Exists(Path.Combine(outDir, "source-tree.json")));
        Assert.False(File.Exists(Path.Combine(outDir, "cross-links.json")));
        Assert.False(File.Exists(Path.Combine(outDir, "warnings.txt")));
        Assert.Empty(Directory.GetFiles(outDir, ".norn-tmp-*"));
    }

    [Fact]
    public async Task WriteTextFileAtomicallyAsync_ReplacesContentCleanlyWithoutTempLeftovers()
    {
        var outDir = CreateSubDir("r2-b3-atomic", "out");
        var canonicalOut = PathBoundary.ResolveRealPath(outDir);
        var target = Path.Combine(canonicalOut, "manifest.json");
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        await GraphGenerator.WriteTextFileAtomicallyAsync(canonicalOut, target, "{\"v\":1}", utf8NoBom, CancellationToken.None);
        await GraphGenerator.WriteTextFileAtomicallyAsync(canonicalOut, target, "{\"v\":2}", utf8NoBom, CancellationToken.None);

        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.GetFiles(canonicalOut, ".norn-tmp-*"));
    }

    // --- Round 2 Blocker 4: Linux case-sensitivity preservation & deterministic Ordinal tie-breakers ---

    [Fact]
    public void VaultGraphModel_OrdinalComparerPreservesDistinctCaseOnlyNotesEndToEnd()
    {
        var vault = CreateSubDir("r2-b4-case", "vault");
        var outDir = Path.Combine(_tempRoot, "r2-b4-case", "out");
        var notes = new[]
        {
            new NoteRecord(
                VaultRoot: vault,
                Id: "Docs/api",
                BaseName: "api",
                RelativePath: "Docs/api.md",
                RelativeStem: "Docs/api",
                FullPath: Path.Combine(vault, "Docs", "api.md"),
                DirectoryPath: Path.Combine(vault, "Docs"),
                Content: "Links to [[Docs/Api]]"),
            new NoteRecord(
                VaultRoot: vault,
                Id: "Docs/Api",
                BaseName: "Api",
                RelativePath: "Docs/Api.md",
                RelativeStem: "Docs/Api",
                FullPath: Path.Combine(vault, "Docs", "Api.md"),
                DirectoryPath: Path.Combine(vault, "Docs"),
                Content: "Links to [[Docs/api]]"),
            new NoteRecord(
                VaultRoot: vault,
                Id: "Control Flow Map",
                BaseName: "Control Flow Map",
                RelativePath: "Control Flow Map.md",
                RelativeStem: "Control Flow Map",
                FullPath: Path.Combine(vault, "Control Flow Map.md"),
                DirectoryPath: vault,
                Content: "---\ngraph-family: control-flow\n---\n[[Docs/api]] and [[Docs/Api]]"),
        };

        var warnings = new List<string>();
        var model = VaultGraphModel.BuildFromNotes(
            vault,
            notes,
            warnings,
            entryNote: null,
            includeUnreachable: true,
            pathComparer: StringComparer.Ordinal);

        Assert.Equal(3, model.NotesById.Count);
        Assert.True(model.NotesById.ContainsKey("Docs/Api"));
        Assert.True(model.NotesById.ContainsKey("Docs/api"));

        var sourcePartition = model.Partitions.Single(p => p.Key == "source-tree");
        Assert.Equal(2, sourcePartition.IncludedNoteIds.Count);

        var request = new GraphGenerationRequest(vault, outDir, null, LayoutMode.Sugiyama, RendererMode.Rich, true);
        var built = GraphLayoutBuilder.Build(sourcePartition, model, request);
        var report = LayoutReport.From(sourcePartition, model, built, request);

        // Deterministic Ordinal tie-breaker: "Docs/Api" ('A' = 65) precedes "Docs/api" ('a' = 97).
        Assert.Equal(["Docs/Api", "Docs/api"], report.Nodes.Select(n => n.Id).ToArray());

        var crossLinks = CrossFamilyLinkReport.From(model);
        Assert.Equal(["Docs/Api", "Docs/api"], crossLinks.Links.Select(l => l.TargetId).ToArray());

        var richSvg = RichSvgRenderer.Render(report, built.Graph, built.NoteIdByMsaglId);
        var doc = XDocument.Parse(richSvg);
        var nodeElements = doc.Descendants().Where(e => e.Attribute("data-node-id") is not null).ToArray();
        Assert.Equal(2, nodeElements.Length);
        Assert.Equal(2, nodeElements.Select(e => e.Attribute("id")?.Value).Distinct(StringComparer.Ordinal).Count());
    }

    // --- Round 2 Blocker 6: Sanitize node.Id and GraphTitle for MSAGL XML 1.0 + numeric char refs ---

    [Fact]
    public void GraphLayoutBuilder_SanitizesControlCharsInNodeIdsAndGraphTitleAndDisambiguatesCollisions()
    {
        var vault = CreateSubDir("r2-b6-xml", "vault");
        var outDir = Path.Combine(_tempRoot, "r2-b6-xml", "out");
        var notes = new[]
        {
            new NoteRecord(vault, "Clean", "Clean", "Clean.md", "Clean", Path.Combine(vault, "Clean.md"), vault, "root"),
            new NoteRecord(vault, "Clean\u0001", "Clean\u0001", "Clean\u0001.md", "Clean\u0001", Path.Combine(vault, "Clean1.md"), vault, "[[Clean]]"),
            new NoteRecord(vault, "Clean\u0007", "Clean\u0007", "Clean\u0007.md", "Clean\u0007", Path.Combine(vault, "Clean7.md"), vault, "[[Clean]]"),
        };

        var warnings = new List<string>();
        var model = VaultGraphModel.BuildFromNotes(
            vault,
            notes,
            warnings,
            entryNote: null,
            includeUnreachable: true,
            pathComparer: StringComparer.Ordinal);

        var request = new GraphGenerationRequest(
            vault,
            outDir,
            EntryNote: "Title\u0001With\u0007Controls\u000B\u000C\u001F",
            LayoutMode.Sugiyama,
            RendererMode.Rich,
            IncludeUnreachable: true);

        Assert.Equal("Obsidian Graph - TitleWithControls", request.GraphTitle);

        var partition = Assert.Single(model.Partitions);
        var built = GraphLayoutBuilder.Build(partition, model, request);

        Assert.Equal("Clean", built.MsaglIdByNoteId["Clean"]);
        Assert.Equal(3, built.MsaglIdByNoteId.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(built.MsaglIdByNoteId.Values, id => Assert.Equal(TextSafety.StripIllegalXmlChars(id), id));

        using var svgStream = new MemoryStream();
        var writer = new SvgGraphWriter(svgStream, built.Graph) { Precision = 2 };
        writer.Write();
        var msaglSvg = TextSafety.SanitizeXmlOutput(Encoding.UTF8.GetString(svgStream.ToArray()).TrimStart('\uFEFF'));
        var msaglDoc = XDocument.Parse(msaglSvg);
        Assert.Equal("svg", msaglDoc.Root?.Name.LocalName);

        var report = LayoutReport.From(partition, model, built, request);
        var richSvg = TextSafety.SanitizeXmlOutput(RichSvgRenderer.Render(report, built.Graph, built.NoteIdByMsaglId));
        var richDoc = XDocument.Parse(richSvg);
        Assert.Equal("svg", richDoc.Root?.Name.LocalName);
    }

    [Fact]
    public void TextSafety_StripIllegalXmlCharRefs_StripsIllegalAndPreservesLegalRefs()
    {
        var input = "ok&#x9;&#10;&#xD;&#x20;&#x1F680;bad&#x0;&#0;&#x7;&#7;&#xB;&#11;&#xC;&#x1F;&#xD800;&#xFFFE;end";
        var cleaned = TextSafety.StripIllegalXmlCharRefs(input);
        Assert.Equal("ok&#x9;&#10;&#xD;&#x20;&#x1F680;badend", cleaned);
    }

    // --- Round 2 High Friction: Drive-relative, ADS, reserved Windows device names & MCP exception mapping ---

    [Theory]
    [InlineData("C:sub")]
    [InlineData("C:")]
    [InlineData("out:stream")]
    [InlineData(@"C:\vault\out:stream")]
    [InlineData("CON")]
    [InlineData("NUL")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData(@"C:\tmp\con.txt")]
    [InlineData(@"C:\tmp\nul\sub")]
    public async Task UnsafeWindowsPaths_RejectedInNormalizeAllowedRootAndMcpTool(string unsafePath)
    {
        var validVault = CreateSubDir("r2-hf-paths", "vault");
        WriteNote(validVault, "A.md", "a");

        Assert.Throws<ArgumentException>(() => PathBoundary.NormalizeAllowedRoot(unsafePath));

        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                unsafePath,
                outputDirectory: null,
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false));

        Assert.Throws<ArgumentException>(() =>
            GraphGenerationRequest.Normalize(
                validVault,
                outputDirectory: unsafePath,
                entryNote: null,
                LayoutMode.Sugiyama,
                RendererMode.Msagl,
                includeUnreachable: false));

        await Assert.ThrowsAsync<McpException>(() =>
            NornMcpTools.GenerateObsidianGraphLayout(unsafePath));
    }

    [Fact]
    public void ResolveRealPathCore_ExpandsSymlinkBeforeCollapsingDotDot()
    {
        var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var allowed = Path.Combine(root, "allowed");
        var vault = Path.Combine(allowed, "vault");
        var outside = Path.Combine(root, "outside");
        var outsideDeep = Path.Combine(outside, "deep");
        var outsideSub = Path.Combine(outside, "sub");
        var link1 = Path.Combine(vault, "link1");
        var link2 = Path.Combine(vault, "link2");

        var links = new Dictionary<string, string>(PathBoundary.PathComparer)
        {
            [link1] = Path.Combine("link2", "..", "sub"),
            [link2] = outsideDeep,
        };
        var existing = new HashSet<string>(PathBoundary.PathComparer)
        {
            allowed,
            vault,
            outside,
            outsideDeep,
            outsideSub,
        };

        var resolved = PathBoundary.ResolveRealPathCore(
            Path.Combine(link1, "new_out"),
            path =>
            {
                if (links.TryGetValue(path, out var target))
                {
                    return new PathBoundary.LinkProbeResult(Exists: true, LinkTarget: target);
                }

                return new PathBoundary.LinkProbeResult(Exists: existing.Contains(path), LinkTarget: null);
            });

        Assert.Equal(Path.Combine(outsideSub, "new_out"), resolved);
        Assert.False(PathBoundary.IsWithinDirectory(resolved, allowed));
    }

    [Fact]
    public async Task GenerateAsync_EnforcesAllowedRootBeforeCreateDirectory()
    {
        var allowed = CreateSubDir("r2-s2-allowed", "allowed");
        var vault = CreateSubDir("r2-s2-allowed", "allowed", "vault");
        var outside = CreateSubDir("r2-s2-allowed", "outside");
        WriteNote(vault, "Root.md", "hello");

        var escapingOutput = Path.Combine(outside, "should-not-be-created");
        var request = new GraphGenerationRequest(
            vault,
            escapingOutput,
            EntryNote: null,
            LayoutMode.Sugiyama,
            RendererMode.Msagl,
            IncludeUnreachable: false,
            AllowedRoot: allowed);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            GraphGenerator.GenerateAsync(request, CancellationToken.None));
        Assert.False(Directory.Exists(escapingOutput));
    }

    [Fact]
    public async Task MsaglSvgOutput_ProducesWellFormedXmlForAmpersandsAndXmlMetaChars()
    {
        var vault = CreateSubDir("r3-msagl-xml", "vault");
        var outDir = CreateSubDir("r3-msagl-xml", "out");
        WriteNote(vault, "Source Tree Map.md", "[[R&D]]");
        WriteNote(vault, "R&D.md", "Research & Development");

        var request = GraphGenerationRequest.Normalize(
            vault,
            outDir,
            entryNote: null,
            LayoutMode.Sugiyama,
            RendererMode.Msagl,
            includeUnreachable: true);

        var result = await GraphGenerator.GenerateAsync(request, CancellationToken.None);
        var msaglSvgPath = Path.Combine(outDir, "source-tree.msagl.svg");
        var svgContent = await File.ReadAllTextAsync(msaglSvgPath);
        var doc = System.Xml.Linq.XDocument.Parse(svgContent);
        Assert.NotNull(doc.Root);
        Assert.Contains("R&amp;D", svgContent, StringComparison.Ordinal);

        // Also test raw XML/SVG metacharacters directly through GraphLayoutBuilder + SvgGraphWriter
        // (covers Linux-legal filenames containing <, >, ", ' even when tested on Windows).
        var weird = "lt<gt>amp&quot\"apos'";
        var notes = new[]
        {
            new NoteRecord(vault, "root", "root", "root.md", "root", Path.Combine(vault, "root.md"), vault, "root"),
            new NoteRecord(vault, weird, weird, weird + ".md", weird, Path.Combine(vault, "x.md"), vault, "body"),
        };
        var model = VaultGraphModel.BuildFromNotes(vault, notes, [], "root", includeUnreachable: true, pathComparer: StringComparer.Ordinal);
        var partition = model.Partitions[0];
        var built = GraphLayoutBuilder.Build(partition, model, request);
        using var ms = new MemoryStream();
        var writer = new Microsoft.Msagl.Drawing.SvgGraphWriter(ms, built.Graph) { Precision = 2 };
        writer.Write();
        ms.Position = 0;
        using var reader = new StreamReader(ms, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var rawSvg = TextSafety.SanitizeXmlOutput(await reader.ReadToEndAsync());
        var doc2 = System.Xml.Linq.XDocument.Parse(rawSvg);
        Assert.NotNull(doc2.Root);
    }

    [Fact]
    public void LayoutAndRendererModeParse_RejectNullWithoutNullReferenceException()
    {
        Assert.Throws<ArgumentException>(() => LayoutModeExtensions.Parse(null));
        Assert.Throws<ArgumentException>(() => RendererModeExtensions.Parse(null));
    }
}
