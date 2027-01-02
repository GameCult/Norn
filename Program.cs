using System.ComponentModel;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Msagl.Core.Geometry;
using Microsoft.Msagl.Core.Geometry.Curves;
using Microsoft.Msagl.Core.Routing;
using Microsoft.Msagl.Drawing;
using Microsoft.Msagl.Layout.Layered;
using Microsoft.Msagl.Layout.MDS;
using Microsoft.Msagl.Miscellaneous;
using ModelContextProtocol;
using ModelContextProtocol.Server;

var exitCode = McpServerMode.IsRequested(args)
    ? await McpServerMode.RunAsync(args)
    : await ProgramEntry.RunAsync(args);
return exitCode;

static class McpServerMode
{
    private static readonly HashSet<string> ValueTakingCliOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--vault-root",
        "--output-dir",
        "--entry-note",
        "--layout",
        "--renderer",
        "--allowed-root",
    };

    public static bool IsRequested(string[] args)
    {
        var sawMcp = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (ValueTakingCliOptions.Contains(arg))
            {
                i++;
                continue;
            }

            if (string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase))
            {
                sawMcp = true;
            }
        }

        return sawMcp;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        McpOptions options;
        try
        {
            options = McpOptions.Parse(args);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        if (options.ShowHelp)
        {
            ProgramEntry.PrintUsage();
            return 0;
        }

        McpServerPolicy.AllowedRoot = options.AllowedRoot;

        var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(consoleLogOptions =>
        {
            consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<NornMcpTools>();

        await builder.Build().RunAsync();
        return 0;
    }
}

sealed record McpOptions(string? AllowedRoot, bool ShowHelp)
{
    private const string AllowedRootOption = "--allowed-root";
    private const string AllowedRootPrefix = "--allowed-root=";

    public static McpOptions Parse(string[] args, Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        string? cliAllowedRoot = null;
        var sawAllowedRoot = false;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                showHelp = true;
                continue;
            }

            if (string.Equals(arg, AllowedRootOption, StringComparison.OrdinalIgnoreCase))
            {
                if (sawAllowedRoot)
                {
                    throw new ArgumentException("Duplicate '--allowed-root' argument.");
                }

                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException("Missing value for '--allowed-root'.");
                }

                cliAllowedRoot = ValidateRawAllowedRootValue(args[++i]);
                sawAllowedRoot = true;
                continue;
            }

            if (arg.StartsWith(AllowedRootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (sawAllowedRoot)
                {
                    throw new ArgumentException("Duplicate '--allowed-root' argument.");
                }

                cliAllowedRoot = ValidateRawAllowedRootValue(arg[AllowedRootPrefix.Length..]);
                sawAllowedRoot = true;
                continue;
            }

            throw new ArgumentException($"Unknown argument '{arg}' in MCP mode.");
        }

        if (showHelp)
        {
            return new McpOptions(null, ShowHelp: true);
        }

        if (sawAllowedRoot)
        {
            return new McpOptions(PathBoundary.NormalizeAllowedRoot(cliAllowedRoot!), ShowHelp: false);
        }

        var envAllowedRoot = getEnvironmentVariable("NORN_ALLOWED_ROOT");
        if (envAllowedRoot is not null)
        {
            if (string.IsNullOrWhiteSpace(envAllowedRoot))
            {
                throw new ArgumentException("NORN_ALLOWED_ROOT must not be empty or whitespace when set.");
            }

            return new McpOptions(PathBoundary.NormalizeAllowedRoot(envAllowedRoot), ShowHelp: false);
        }

        return new McpOptions(null, ShowHelp: false);
    }

    private static string ValidateRawAllowedRootValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Allowed root must not be empty.");
        }

        if (raw.StartsWith("-", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid value '{raw}' for '--allowed-root': value must be a path, not a flag.");
        }

        return raw;
    }
}

static class ProgramEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        CliOptions options;
        try
        {
            options = CliOptions.Parse(args);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            PrintUsage(Console.Error);
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        try
        {
            var result = await GraphGenerator.GenerateAsync(options.Request!, CancellationToken.None);
            Console.WriteLine($"Wrote manifest: {result.ManifestPath}");
            Console.WriteLine($"Wrote cross-links: {result.CrossLinksPath}");
            Console.WriteLine($"Wrote warnings: {result.WarningsPath}");
            Console.WriteLine($"Seeds: {string.Join(", ", result.SeedNoteIds)}");
            Console.WriteLine($"Graphs: {result.Graphs.Count}, Notes: {result.TotalNoteCount}, Edges: {result.TotalEdgeCount}, Warnings: {result.Warnings.Count}");

            foreach (var graph in result.Graphs
                .OrderBy(graph => graph.Key, StringComparer.OrdinalIgnoreCase)
                .ThenBy(graph => graph.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"[{graph.Key}] {graph.NodeCount} nodes, {graph.EdgeCount} edges");
                Console.WriteLine($"  SVG: {graph.SvgPath}");
                Console.WriteLine($"  JSON: {graph.JsonPath}");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    internal static void PrintUsage(TextWriter? writer = null)
    {
        var output = writer ?? Console.Out;
        output.WriteLine("""
Usage:
  norn --vault-root <path> [--output-dir <path>] [--entry-note <name>] [--layout sugiyama|mds] [--renderer msagl|rich] [--include-unreachable]
  norn --mcp [--allowed-root <path> | --allowed-root=<path>]

Examples:
  norn --vault-root "<path-to-vault>" --entry-note "Source Tree Map"
  norn --vault-root "<path-to-vault>" --entry-note "Source Tree Map" --layout mds --renderer rich --output-dir ".\out\mds"
  norn --mcp --allowed-root "<path-to-allowed-root>"

Environment:
  NORN_ALLOWED_ROOT   Optional confinement root for MCP mode (validated at startup; overridden by --allowed-root)

Outputs:
  manifest.json       overall run summary plus partition outputs
  source-tree.svg     primary rendered SVG for source-tree notes
  source-tree.msagl.svg raw MSAGL SVG for source-tree notes
  source-tree.rich.svg  custom SVG renderer output for source-tree notes
  source-tree.json    node and edge positions plus metadata for the source-tree partition
  control-flow.svg    primary rendered SVG for control-flow notes
  control-flow.msagl.svg raw MSAGL SVG for control-flow notes
  control-flow.rich.svg  custom SVG renderer output for control-flow notes
  control-flow.json   node and edge positions plus metadata for the control-flow partition
  cross-links.json    links that cross between graph families
  warnings.txt        unresolved or ambiguous link warnings

Modes:
  --mcp           expose the generator as an MCP stdio server
""");
    }
}

sealed record CliOptions(GraphGenerationRequest? Request, bool ShowHelp)
{
    public static CliOptions Parse(string[] args)
    {
        string? vaultRoot = null;
        string? outputDirectory = null;
        string? entryNote = null;
        var layoutMode = LayoutMode.Sugiyama;
        var rendererMode = RendererMode.Msagl;
        var includeUnreachable = false;
        var showHelp = false;

        // Detect --help / -h up front while skipping option values so `--mcp --help` and
        // `--help --mcp` print usage cleanly instead of failing on `--mcp`.
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                return new CliOptions(null, true);
            }

            if (arg is "--vault-root" or "--output-dir" or "--entry-note" or "--layout" or "--renderer" or "--allowed-root")
            {
                i++;
            }
        }

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help":
                case "-h":
                    showHelp = true;
                    break;
                case "--vault-root":
                    vaultRoot = ReadValue(args, ref i, "--vault-root");
                    break;
                case "--output-dir":
                    outputDirectory = ReadValue(args, ref i, "--output-dir");
                    break;
                case "--entry-note":
                    entryNote = ReadValue(args, ref i, "--entry-note");
                    break;
                case "--layout":
                {
                    var raw = ReadValue(args, ref i, "--layout");
                    layoutMode = LayoutModeExtensions.Parse(raw);
                    break;
                }
                case "--renderer":
                {
                    var raw = ReadValue(args, ref i, "--renderer");
                    rendererMode = RendererModeExtensions.Parse(raw);
                    break;
                }
                case "--include-unreachable":
                    includeUnreachable = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }

        if (showHelp)
        {
            return new CliOptions(null, true);
        }

        return new CliOptions(
            GraphGenerationRequest.Normalize(vaultRoot, outputDirectory, entryNote, layoutMode, rendererMode, includeUnreachable),
            false);
    }

    private static string ReadValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for '{option}'.");
        }

        index++;
        return args[index];
    }
}

sealed record GraphGenerationRequest(
    string VaultRoot,
    string OutputDirectory,
    string? EntryNote,
    LayoutMode LayoutMode,
    RendererMode RendererMode,
    bool IncludeUnreachable,
    string? AllowedRoot = null)
{
    public string GraphTitle =>
        TextSafety.StripIllegalXmlChars(
            string.IsNullOrWhiteSpace(EntryNote)
                ? $"Obsidian Graph - {Path.GetFileName(VaultRoot)}"
                : $"Obsidian Graph - {EntryNote}");

    public static GraphGenerationRequest Normalize(
        string? vaultRoot,
        string? outputDirectory,
        string? entryNote,
        LayoutMode layoutMode,
        RendererMode rendererMode,
        bool includeUnreachable,
        string? allowedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
        {
            throw new ArgumentException("Missing required vault root.");
        }

        PathBoundary.ValidatePathInput(vaultRoot, "vault root");
        var realVaultRoot = PathBoundary.ResolveRealPath(vaultRoot);
        PathBoundary.ValidatePathInput(realVaultRoot, "vault root");

        if (!Directory.Exists(realVaultRoot))
        {
            throw new ArgumentException($"Vault root does not exist: {realVaultRoot}");
        }

        string rawOutput;
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            PathBoundary.ValidatePathInput(outputDirectory, "output directory");
            rawOutput = outputDirectory;
        }
        else
        {
            rawOutput = Path.Combine(Environment.CurrentDirectory, "out");
        }

        var realOutput = PathBoundary.ResolveRealPath(rawOutput);
        PathBoundary.ValidatePathInput(realOutput, "output directory");

        string? normalizedAllowedRoot = null;
        if (!string.IsNullOrWhiteSpace(allowedRoot))
        {
            normalizedAllowedRoot = PathBoundary.NormalizeAllowedRoot(allowedRoot);

            if (!PathBoundary.IsWithinDirectory(realVaultRoot, normalizedAllowedRoot))
            {
                throw new ArgumentException($"Vault root '{vaultRoot}' (resolved: '{realVaultRoot}') is outside allowed root '{normalizedAllowedRoot}'.");
            }

            if (!PathBoundary.IsWithinDirectory(realOutput, normalizedAllowedRoot))
            {
                throw new ArgumentException($"Output directory '{rawOutput}' (resolved: '{realOutput}') is outside allowed root '{normalizedAllowedRoot}'.");
            }
        }

        var normalizedEntryNote = string.IsNullOrWhiteSpace(entryNote) ? null : entryNote.Trim();

        return new GraphGenerationRequest(
            realVaultRoot,
            realOutput,
            normalizedEntryNote,
            layoutMode,
            rendererMode,
            includeUnreachable,
            normalizedAllowedRoot);
    }
}

static class GraphGenerator
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static async Task<GraphGenerationResult> GenerateAsync(
        GraphGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var canonicalVaultRoot = PathBoundary.ResolveRealPath(request.VaultRoot);
        PathBoundary.ValidatePathInput(canonicalVaultRoot, "vault root");

        var preCreateOutputDir = PathBoundary.ResolveRealPath(request.OutputDirectory);
        PathBoundary.ValidatePathInput(preCreateOutputDir, "output directory");

        string? normalizedAllowedRoot = null;
        if (!string.IsNullOrWhiteSpace(request.AllowedRoot))
        {
            normalizedAllowedRoot = PathBoundary.NormalizeAllowedRoot(request.AllowedRoot);
            if (!PathBoundary.IsWithinDirectory(canonicalVaultRoot, normalizedAllowedRoot))
            {
                throw new UnauthorizedAccessException($"Vault root '{canonicalVaultRoot}' is outside allowed root '{normalizedAllowedRoot}'.");
            }

            if (!PathBoundary.IsWithinDirectory(preCreateOutputDir, normalizedAllowedRoot))
            {
                throw new UnauthorizedAccessException($"Output directory '{preCreateOutputDir}' is outside allowed root '{normalizedAllowedRoot}'.");
            }
        }

        var model = VaultGraphModel.Load(canonicalVaultRoot, request.EntryNote, request.IncludeUnreachable);

        var outputDirectory = Directory.CreateDirectory(preCreateOutputDir);
        var canonicalOutputDir = PathBoundary.ResolveRealPath(outputDirectory.FullName);
        if (PathBoundary.IsUncOrDevicePath(canonicalOutputDir))
        {
            throw new UnauthorizedAccessException($"Output directory resolves to disallowed UNC or device path: '{canonicalOutputDir}'.");
        }

        if (normalizedAllowedRoot is not null && !PathBoundary.IsWithinDirectory(canonicalOutputDir, normalizedAllowedRoot))
        {
            throw new UnauthorizedAccessException($"Output directory '{canonicalOutputDir}' is outside allowed root '{normalizedAllowedRoot}'.");
        }

        var manifestPath = Path.Combine(canonicalOutputDir, "manifest.json");
        var crossLinksPath = Path.Combine(canonicalOutputDir, "cross-links.json");
        var warningsPath = Path.Combine(canonicalOutputDir, "warnings.txt");

        var plannedFiles = new List<string> { manifestPath, crossLinksPath, warningsPath };
        var partitionPlans = new List<(GraphPartitionModel Partition, string SvgPath, string MsaglSvgPath, string RichSvgPath, string JsonPath)>();

        foreach (var partition in model.Partitions)
        {
            var slug = partition.Key;
            var svgPath = Path.Combine(canonicalOutputDir, $"{slug}.svg");
            var msaglSvgPath = Path.Combine(canonicalOutputDir, $"{slug}.msagl.svg");
            var richSvgPath = Path.Combine(canonicalOutputDir, $"{slug}.rich.svg");
            var jsonPath = Path.Combine(canonicalOutputDir, $"{slug}.json");

            plannedFiles.Add(msaglSvgPath);
            plannedFiles.Add(jsonPath);
            plannedFiles.Add(richSvgPath);
            plannedFiles.Add(svgPath);
            partitionPlans.Add((partition, svgPath, msaglSvgPath, richSvgPath, jsonPath));
        }

        // Preflight ALL planned output paths before writing any file to avoid partial writes.
        foreach (var plannedFile in plannedFiles)
        {
            EnsureOutputFileSafe(canonicalOutputDir, plannedFile);
        }

        var partitionResults = new List<GraphPartitionResult>();
        foreach (var (partition, svgPath, msaglSvgPath, richSvgPath, jsonPath) in partitionPlans)
        {
            var builtGraph = GraphLayoutBuilder.Build(partition, model, request);
            var drawingGraph = builtGraph.Graph;

            string msaglSvg;
            using (var svgStream = new MemoryStream())
            {
                var writer = new SvgGraphWriter(svgStream, drawingGraph)
                {
                    Precision = 2,
                };
                writer.Write();
                var rawMsaglSvg = Encoding.UTF8.GetString(svgStream.ToArray()).TrimStart('\uFEFF');
                msaglSvg = TextSafety.SanitizeXmlOutput(rawMsaglSvg);
            }

            var report = LayoutReport.From(partition, model, builtGraph, request);
            var reportJson = JsonSerializer.Serialize(report, JsonOptions);
            var richSvg = TextSafety.SanitizeXmlOutput(RichSvgRenderer.Render(report, drawingGraph, builtGraph.NoteIdByMsaglId));
            var preferredSvg = request.RendererMode switch
            {
                RendererMode.Rich => richSvg,
                _ => msaglSvg,
            };

            await WriteTextFileAtomicallyAsync(canonicalOutputDir, msaglSvgPath, msaglSvg, Utf8NoBom, cancellationToken);
            await WriteTextFileAtomicallyAsync(canonicalOutputDir, jsonPath, reportJson, Utf8NoBom, cancellationToken);
            await WriteTextFileAtomicallyAsync(canonicalOutputDir, richSvgPath, richSvg, Utf8NoBom, cancellationToken);
            await WriteTextFileAtomicallyAsync(canonicalOutputDir, svgPath, preferredSvg, Utf8NoBom, cancellationToken);

            partitionResults.Add(new GraphPartitionResult
            {
                Key = partition.Key,
                Title = partition.Title,
                SvgPath = svgPath,
                MsaglSvgPath = msaglSvgPath,
                RichSvgPath = richSvgPath,
                JsonPath = jsonPath,
                RendererMode = request.RendererMode.ToApiValue(),
                NodeCount = report.NodeCount,
                EdgeCount = report.EdgeCount,
            });
        }

        var crossLinksJson = JsonSerializer.Serialize(CrossFamilyLinkReport.From(model), JsonOptions);
        await WriteTextFileAtomicallyAsync(canonicalOutputDir, crossLinksPath, crossLinksJson, Utf8NoBom, cancellationToken);

        var warningsText = model.Warnings.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, model.Warnings) + Environment.NewLine;
        await WriteTextFileAtomicallyAsync(canonicalOutputDir, warningsPath, warningsText, Utf8NoBom, cancellationToken);

        var result = new GraphGenerationResult
        {
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            VaultRoot = request.VaultRoot,
            EntryNoteId = model.EntryNoteId,
            SeedNoteIds = model.SeedNoteIds,
            OutputDirectory = canonicalOutputDir,
            ManifestPath = manifestPath,
            CrossLinksPath = crossLinksPath,
            WarningsPath = warningsPath,
            LayoutMode = request.LayoutMode.ToApiValue(),
            RendererMode = request.RendererMode.ToApiValue(),
            TotalNoteCount = model.IncludedNoteIds.Count,
            TotalEdgeCount = model.AllEdges.Count,
            Graphs = partitionResults,
            Warnings = model.Warnings,
        };

        var manifestJson = JsonSerializer.Serialize(result, JsonOptions);
        await WriteTextFileAtomicallyAsync(canonicalOutputDir, manifestPath, manifestJson, Utf8NoBom, cancellationToken);

        return result;
    }

    internal static async Task WriteTextFileAtomicallyAsync(
        string canonicalOutputDir,
        string targetPath,
        string content,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        EnsureOutputFileSafe(canonicalOutputDir, targetPath);

        var tempPath = Path.Combine(
            canonicalOutputDir,
            $".norn-tmp-{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            await using (var writer = new StreamWriter(stream, encoding))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
            }

            // Re-verify parent and target are not symlinks/reparse points immediately before move.
            EnsureOutputFileSafe(canonicalOutputDir, targetPath);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    internal static void EnsureOutputFileSafe(string canonicalOutputDir, string filePath)
    {
        var normalizedOutputDir = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(canonicalOutputDir));
        var fullFilePath = Path.GetFullPath(filePath);
        if (PathBoundary.IsUncOrDevicePath(fullFilePath))
        {
            throw new UnauthorizedAccessException($"Output file '{filePath}' uses a disallowed UNC or device path.");
        }

        var parentDir = Path.GetDirectoryName(fullFilePath);
        if (string.IsNullOrEmpty(parentDir))
        {
            throw new UnauthorizedAccessException($"Output file '{filePath}' has no valid parent directory.");
        }

        var resolvedParent = PathBoundary.TrimTrailingSeparators(PathBoundary.ResolveRealPath(parentDir));
        if (!PathBoundary.PathComparer.Equals(resolvedParent, normalizedOutputDir))
        {
            throw new UnauthorizedAccessException(
                $"Output file parent '{parentDir}' (resolved: '{resolvedParent}') does not match canonical output directory '{normalizedOutputDir}'.");
        }

        var fileInfo = new FileInfo(fullFilePath);
        if (fileInfo.LinkTarget is not null || new DirectoryInfo(fullFilePath).LinkTarget is not null)
        {
            throw new UnauthorizedAccessException($"Output file '{filePath}' is a symlink or reparse point.");
        }

        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(fullFilePath);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            throw new UnauthorizedAccessException($"Output file parent directory does not exist: '{parentDir}'.");
        }

        if (attrs.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new UnauthorizedAccessException($"Output file '{filePath}' is a symlink or reparse point.");
        }

        if (attrs.HasFlag(FileAttributes.Directory))
        {
            throw new UnauthorizedAccessException($"Output file path '{filePath}' is a directory.");
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort cleanup of temp file.
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };
}

sealed class GraphGenerationResult
{
    public required string GeneratedAtUtc { get; init; }
    public required string VaultRoot { get; init; }
    public required string? EntryNoteId { get; init; }
    public required IReadOnlyList<string> SeedNoteIds { get; init; }
    public required string OutputDirectory { get; init; }
    public required string ManifestPath { get; init; }
    public required string CrossLinksPath { get; init; }
    public required string WarningsPath { get; init; }
    public required string LayoutMode { get; init; }
    public required string RendererMode { get; init; }
    public required int TotalNoteCount { get; init; }
    public required int TotalEdgeCount { get; init; }
    public required IReadOnlyList<GraphPartitionResult> Graphs { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}

static class LayoutModeExtensions
{
    public static LayoutMode Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Layout mode must not be null or empty. Use 'sugiyama' or 'mds'.");
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "sugiyama" => LayoutMode.Sugiyama,
            "mds" => LayoutMode.Mds,
            _ => throw new ArgumentException($"Unsupported layout mode '{raw}'. Use 'sugiyama' or 'mds'."),
        };
    }

    public static string ToApiValue(this LayoutMode layoutMode) =>
        layoutMode switch
        {
            LayoutMode.Sugiyama => "sugiyama",
            LayoutMode.Mds => "mds",
            _ => throw new ArgumentOutOfRangeException(nameof(layoutMode), layoutMode, null),
        };
}

static class RendererModeExtensions
{
    public static RendererMode Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Renderer mode must not be null or empty. Use 'msagl' or 'rich'.");
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "msagl" => RendererMode.Msagl,
            "rich" => RendererMode.Rich,
            _ => throw new ArgumentException($"Unsupported renderer mode '{raw}'. Use 'msagl' or 'rich'."),
        };
    }

    public static string ToApiValue(this RendererMode rendererMode) =>
        rendererMode switch
        {
            RendererMode.Msagl => "msagl",
            RendererMode.Rich => "rich",
            _ => throw new ArgumentOutOfRangeException(nameof(rendererMode), rendererMode, null),
        };
}

static class McpServerPolicy
{
    public static string? AllowedRoot { get; set; }

    public static string? GetEffectiveAllowedRoot()
    {
        if (AllowedRoot is not null)
        {
            return PathBoundary.NormalizeAllowedRoot(AllowedRoot);
        }

        var env = Environment.GetEnvironmentVariable("NORN_ALLOWED_ROOT");
        if (env is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(env))
        {
            throw new ArgumentException("NORN_ALLOWED_ROOT must not be empty or whitespace when set.");
        }

        return PathBoundary.NormalizeAllowedRoot(env);
    }
}

[McpServerToolType]
sealed class NornMcpTools
{
    [McpServerTool(
        Name = "generate_obsidian_graph_layout",
        Title = "Generate Obsidian Graph Layout",
        UseStructuredContent = true,
        Destructive = true,
        Idempotent = false,
        OpenWorld = false,
        ReadOnly = false)]
    [Description("Scan an Obsidian vault subtree, resolve note links, split the note set into source-tree and control-flow graph families, run MSAGL layout for each partition, and write manifest.json, partition SVG/JSON files, cross-links.json, and warnings.txt.")]
    public static async Task<GraphGenerationResult> GenerateObsidianGraphLayout(
        [Description("Path to the Obsidian vault folder that contains markdown notes.")] string vaultRoot,
        [Description("Optional entry note name or relative note path. When set, only reachable notes are kept unless includeUnreachable is true.")] string? entryNote = null,
        [Description("Optional output directory for manifest.json, partition SVG/JSON files, cross-links.json, and warnings.txt. Defaults to ./out relative to the server process working directory.")] string? outputDir = null,
        [Description("Layout algorithm to use. Choose 'sugiyama' for layered hierarchies or 'mds' for freer spread-out graphs.")] string layout = "sugiyama",
        [Description("Renderer to use for the primary partition SVG. Choose 'msagl' for the raw stock output or 'rich' for the custom readability-focused SVG.")] string renderer = "msagl",
        [Description("When true and entryNote is set, keep notes that are not reachable from the entry note.")] bool includeUnreachable = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var request = GraphGenerationRequest.Normalize(
                vaultRoot,
                outputDir,
                entryNote,
                LayoutModeExtensions.Parse(layout),
                RendererModeExtensions.Parse(renderer),
                includeUnreachable,
                allowedRoot: McpServerPolicy.GetEffectiveAllowedRoot());

            return await GraphGenerator.GenerateAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            throw new McpException(ex.Message);
        }
    }
}

enum LayoutMode
{
    Sugiyama,
    Mds,
}

enum RendererMode
{
    Msagl,
    Rich,
}

sealed class VaultGraphModel
{
    public required string VaultRoot { get; init; }
    public required string? EntryNoteId { get; init; }
    public required IReadOnlyList<string> SeedNoteIds { get; init; }
    public required IReadOnlyDictionary<string, NoteRecord> NotesById { get; init; }
    public required IReadOnlyList<EdgeRecord> AllEdges { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlySet<GraphFamily>> FamiliesByNoteId { get; init; }
    public required IReadOnlyDictionary<string, int> DepthById { get; init; }
    public required IReadOnlyCollection<string> IncludedNoteIds { get; init; }
    public required IReadOnlyList<GraphPartitionModel> Partitions { get; init; }
    public required IReadOnlyList<EdgeRecord> CrossFamilyEdges { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public StringComparer PathComparer { get; init; } = PathBoundary.PathComparer;

    private static readonly string[] SkippedDirectoryNames =
    [
        ".git",
        ".obsidian",
        ".trash",
        "node_modules",
    ];

    public static VaultGraphModel Load(
        string vaultRoot,
        string? entryNote,
        bool includeUnreachable,
        StringComparer? pathComparer = null)
    {
        var comparer = pathComparer ?? PathBoundary.PathComparer;
        var canonicalVaultRoot = PathBoundary.ResolveRealPath(vaultRoot);
        var warnings = new List<string>();
        var noteFiles = EnumerateMarkdownFiles(canonicalVaultRoot, warnings, comparer);

        if (noteFiles.Count == 0)
        {
            throw new InvalidOperationException($"No markdown notes were found under '{canonicalVaultRoot}'.");
        }

        var loadedNotes = new List<NoteRecord>(noteFiles.Count);
        foreach (var path in noteFiles)
        {
            try
            {
                loadedNotes.Add(NoteRecord.FromFile(canonicalVaultRoot, path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Skipped unreadable note '{path}': {ex.Message}");
            }
        }

        return BuildFromNotes(canonicalVaultRoot, loadedNotes, warnings, entryNote, includeUnreachable, comparer);
    }

    internal static VaultGraphModel BuildFromNotes(
        string canonicalVaultRoot,
        IReadOnlyList<NoteRecord> noteRecords,
        List<string> warnings,
        string? entryNote,
        bool includeUnreachable,
        StringComparer? pathComparer = null)
    {
        var comparer = pathComparer ?? PathBoundary.PathComparer;
        var tupleComparer = StringTupleComparer.For(comparer);
        var notes = new Dictionary<string, NoteRecord>(comparer);
        var byRelativeStem = new Dictionary<string, NoteRecord>(comparer);

        foreach (var note in noteRecords)
        {
            if (!notes.TryAdd(note.Id, note))
            {
                warnings.Add($"Case-colliding note path skipped: {note.RelativePath} (conflicts with {notes[note.Id].RelativePath})");
                continue;
            }

            if (!byRelativeStem.TryAdd(note.RelativeStem, note))
            {
                warnings.Add($"Case-colliding note stem skipped: {note.RelativePath} (conflicts with {byRelativeStem[note.RelativeStem].RelativePath})");
            }
        }

        if (notes.Count == 0)
        {
            throw new InvalidOperationException($"No readable markdown notes were found under '{canonicalVaultRoot}'.");
        }

        var familiesByNoteId = notes.Values.ToDictionary(
            note => note.Id,
            NoteFamilyClassifier.Classify,
            comparer);

        var byBaseName = notes.Values
            .GroupBy(note => note.BaseName, comparer)
            .ToDictionary(group => group.Key, group => group.ToArray(), comparer);

        var edgeSet = new HashSet<(string source, string target)>(tupleComparer);
        foreach (var note in notes.Values)
        {
            foreach (var targetId in ExtractTargets(note, byRelativeStem, byBaseName, warnings, comparer))
            {
                if (!comparer.Equals(note.Id, targetId))
                {
                    edgeSet.Add((note.Id, targetId));
                }
            }
        }

        var edges = edgeSet
            .OrderBy(edge => edge.source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.source, StringComparer.Ordinal)
            .ThenBy(edge => edge.target, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.target, StringComparer.Ordinal)
            .Select(edge => new EdgeRecord(edge.source, edge.target))
            .ToArray();

        var outgoing = BuildAdjacency(edges, source => source.SourceId, edge => edge.TargetId, comparer);

        string? entryNoteId = null;
        if (!string.IsNullOrWhiteSpace(entryNote))
        {
            entryNoteId = ResolveEntryNote(entryNote, byRelativeStem, byBaseName);
            if (entryNoteId is null)
            {
                throw new InvalidOperationException($"Could not resolve entry note '{entryNote}'.");
            }
        }

        var seedNoteIds = entryNoteId is null
            ? Array.Empty<string>()
            : ResolveSeedNotes(entryNoteId, notes, familiesByNoteId, byBaseName, warnings, comparer);

        var included = includeUnreachable || entryNoteId is null
            ? new HashSet<string>(notes.Keys, comparer)
            : TraverseFromEntries(seedNoteIds, outgoing, comparer);

        var depths = entryNoteId is null
            ? notes.Keys.ToDictionary(id => id, _ => 0, comparer)
            : CalculateDepths(seedNoteIds, outgoing, included, comparer);

        var filteredEdges = edges
            .Where(edge => included.Contains(edge.SourceId) && included.Contains(edge.TargetId))
            .ToArray();
        var crossFamilyEdges = filteredEdges
            .Where(edge => !ShareFamily(familiesByNoteId[edge.SourceId], familiesByNoteId[edge.TargetId]))
            .ToArray();

        var referencedOnlyIncoming = included
            .Where(id => entryNoteId is not null)
            .Where(id => !depths.ContainsKey(id))
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();

        foreach (var orphan in referencedOnlyIncoming)
        {
            warnings.Add($"Unreachable from entry note: {notes[orphan].RelativePath}");
        }

        var partitions = BuildPartitions(familiesByNoteId, filteredEdges, depths, included, entryNoteId, comparer);

        return new VaultGraphModel
        {
            VaultRoot = canonicalVaultRoot,
            EntryNoteId = entryNoteId,
            SeedNoteIds = seedNoteIds,
            NotesById = notes,
            AllEdges = filteredEdges,
            FamiliesByNoteId = familiesByNoteId,
            DepthById = depths,
            IncludedNoteIds = included,
            Partitions = partitions,
            CrossFamilyEdges = crossFamilyEdges,
            Warnings = warnings,
            PathComparer = comparer,
        };
    }

    internal static IReadOnlyList<string> EnumerateMarkdownFiles(
        string vaultRoot,
        List<string> warnings,
        StringComparer? pathComparer = null)
    {
        var comparer = pathComparer ?? PathBoundary.PathComparer;
        var skippedDirs = new HashSet<string>(SkippedDirectoryNames, comparer);
        var fullVaultRoot = Path.GetFullPath(vaultRoot);
        var canonicalVaultRoot = PathBoundary.ResolveRealPath(fullVaultRoot);
        var results = new List<string>();
        var visitedDirs = new HashSet<string>(comparer) { canonicalVaultRoot };
        var visitedFiles = new HashSet<string>(comparer);
        var queue = new Queue<string>();
        queue.Enqueue(canonicalVaultRoot);

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            RecurseSubdirectories = false,
            MatchCasing = MatchCasing.CaseInsensitive,
        };

        while (queue.Count > 0)
        {
            var currentDir = queue.Dequeue();
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(currentDir)
                    .EnumerateFileSystemInfos("*", enumOptions)
                    .OrderBy(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 1 : 0)
                    .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(entry => entry.Name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Skipped inaccessible directory '{currentDir}': {ex.Message}");
                continue;
            }

            foreach (var entry in entries)
            {
                try
                {
                    if (entry is DirectoryInfo dir)
                    {
                        if (skippedDirs.Contains(dir.Name))
                        {
                            continue;
                        }

                        var isReparse = dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || dir.LinkTarget is not null;
                        if (isReparse)
                        {
                            if (dir.LinkTarget is null)
                            {
                                warnings.Add($"Skipped unsupported or unreadable directory reparse point: '{dir.FullName}'.");
                                continue;
                            }

                            var strippedTarget = PathBoundary.StripLocalNtPrefix(dir.LinkTarget);
                            if (PathBoundary.IsUncOrDevicePath(strippedTarget))
                            {
                                warnings.Add($"Skipped directory link pointing to disallowed UNC or device path: '{dir.FullName}'.");
                                continue;
                            }
                        }

                        string realDirPath;
                        try
                        {
                            realDirPath = PathBoundary.ResolveRealPath(dir.FullName);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            warnings.Add($"Skipped unresolved or dangling directory link '{dir.FullName}': {ex.Message}");
                            continue;
                        }

                        if (PathBoundary.IsUncOrDevicePath(realDirPath) ||
                            !PathBoundary.IsWithinDirectory(realDirPath, canonicalVaultRoot))
                        {
                            warnings.Add($"Skipped directory link escaping vault root: '{dir.FullName}' -> '{realDirPath}'.");
                            continue;
                        }

                        if (HasSkippedDirectorySegment(canonicalVaultRoot, realDirPath, skippedDirs))
                        {
                            warnings.Add($"Skipped directory link targeting ignored directory: '{dir.FullName}' -> '{realDirPath}'.");
                            continue;
                        }

                        if (!Directory.Exists(realDirPath))
                        {
                            warnings.Add($"Skipped dangling directory link '{dir.FullName}'.");
                            continue;
                        }

                        if (!visitedDirs.Add(realDirPath))
                        {
                            warnings.Add($"Skipped directory cycle or duplicate target: '{dir.FullName}' -> '{realDirPath}'.");
                            continue;
                        }

                        queue.Enqueue(realDirPath);
                    }
                    else if (entry is FileInfo file)
                    {
                        if (!string.Equals(file.Extension, ".md", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var isReparse = file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.LinkTarget is not null;
                        if (isReparse)
                        {
                            if (file.LinkTarget is null)
                            {
                                warnings.Add($"Skipped unsupported or unreadable file reparse point: '{file.FullName}'.");
                                continue;
                            }

                            var strippedTarget = PathBoundary.StripLocalNtPrefix(file.LinkTarget);
                            if (PathBoundary.IsUncOrDevicePath(strippedTarget))
                            {
                                warnings.Add($"Skipped file link pointing to disallowed UNC or device path: '{file.FullName}'.");
                                continue;
                            }
                        }

                        string realFilePath;
                        try
                        {
                            realFilePath = PathBoundary.ResolveRealPath(file.FullName);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            warnings.Add($"Skipped unresolved or dangling file link '{file.FullName}': {ex.Message}");
                            continue;
                        }

                        if (PathBoundary.IsUncOrDevicePath(realFilePath) ||
                            !PathBoundary.IsWithinDirectory(realFilePath, canonicalVaultRoot))
                        {
                            warnings.Add($"Skipped file link escaping vault root: '{file.FullName}' -> '{realFilePath}'.");
                            continue;
                        }

                        var realParent = Path.GetDirectoryName(realFilePath);
                        if (!string.IsNullOrEmpty(realParent) &&
                            HasSkippedDirectorySegment(canonicalVaultRoot, realParent, skippedDirs))
                        {
                            warnings.Add($"Skipped file link targeting ignored directory: '{file.FullName}' -> '{realFilePath}'.");
                            continue;
                        }

                        if (!string.Equals(Path.GetExtension(realFilePath), ".md", StringComparison.OrdinalIgnoreCase))
                        {
                            warnings.Add($"Skipped file link with non-markdown target: '{file.FullName}' -> '{realFilePath}'.");
                            continue;
                        }

                        if (!File.Exists(realFilePath))
                        {
                            warnings.Add($"Skipped dangling file link '{file.FullName}'.");
                            continue;
                        }

                        if (!visitedFiles.Add(realFilePath))
                        {
                            warnings.Add($"Skipped duplicate file link target: '{file.FullName}' -> '{realFilePath}'.");
                            continue;
                        }

                        results.Add(ToVaultRootedPath(fullVaultRoot, canonicalVaultRoot, realFilePath));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"Skipped inaccessible entry '{entry.FullName}': {ex.Message}");
                }
            }
        }

        return results
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasSkippedDirectorySegment(string canonicalVaultRoot, string resolvedDirPath, HashSet<string> skippedDirs)
    {
        var relative = Path.GetRelativePath(canonicalVaultRoot, resolvedDirPath);
        if (relative == "." || string.IsNullOrEmpty(relative))
        {
            return false;
        }

        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (skippedDirs.Contains(segment))
            {
                return true;
            }
        }

        return false;
    }

    private static string ToVaultRootedPath(string fullVaultRoot, string canonicalVaultRoot, string canonicalPath)
    {
        var relative = Path.GetRelativePath(canonicalVaultRoot, canonicalPath);
        return relative == "." ? fullVaultRoot : Path.Combine(fullVaultRoot, relative);
    }

    private static IEnumerable<string> ExtractTargets(
        NoteRecord source,
        IReadOnlyDictionary<string, NoteRecord> byRelativeStem,
        IReadOnlyDictionary<string, NoteRecord[]> byBaseName,
        List<string> warnings,
        StringComparer comparer)
    {
        var yielded = new HashSet<string>(comparer);
        var scannableContent = MarkdownContentStripper.StripNonLinkRegions(source.Content);

        Match[] wikilinkMatches;
        try
        {
            wikilinkMatches = LinkPatterns.Wikilinks.Matches(scannableContent).Cast<Match>().ToArray();
        }
        catch (RegexMatchTimeoutException)
        {
            warnings.Add($"Wikilink regex timed out in {source.RelativePath}.");
            wikilinkMatches = [];
        }

        foreach (var match in wikilinkMatches)
        {
            var rawTarget = match.Groups[1].Value;
            if (TryResolveWikilinkTarget(source, rawTarget, byRelativeStem, byBaseName, comparer, out var resolved, out var warning) && resolved is not null)
            {
                if (yielded.Add(resolved.Id))
                {
                    yield return resolved.Id;
                }
            }
            else if (warning is not null)
            {
                warnings.Add(warning);
            }
        }

        Match[] markdownMatches;
        try
        {
            markdownMatches = LinkPatterns.MarkdownLinks.Matches(scannableContent).Cast<Match>().ToArray();
        }
        catch (RegexMatchTimeoutException)
        {
            warnings.Add($"Markdown link regex timed out in {source.RelativePath}.");
            markdownMatches = [];
        }

        foreach (var match in markdownMatches)
        {
            var rawTarget = match.Groups[1].Value;
            if (!TryResolveMarkdownLinkStem(source, rawTarget, out var relativeStem))
            {
                continue;
            }

            if (byRelativeStem.TryGetValue(relativeStem!, out var resolved))
            {
                if (yielded.Add(resolved.Id))
                {
                    yield return resolved.Id;
                }
            }
            else
            {
                warnings.Add($"Unresolved markdown link in {source.RelativePath}: {rawTarget}");
            }
        }
    }

    internal static bool TryResolveMarkdownLinkStem(NoteRecord source, string rawTarget, out string? relativeStem)
    {
        relativeStem = null;
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return false;
        }

        var trimmed = rawTarget.Trim();
        if (trimmed.Contains('\0'))
        {
            return false;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        if (PathBoundary.IsUncOrDevicePath(trimmed))
        {
            return false;
        }

        if (PathBoundary.HasWindowsDrivePrefix(trimmed) ||
            PathBoundary.HasAlternateDataStream(trimmed) ||
            PathBoundary.ContainsReservedWindowsDeviceName(trimmed))
        {
            return false;
        }

        var canonicalVaultRoot = Path.GetFullPath(source.VaultRoot);
        string resolvedPath;
        try
        {
            if (trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
            {
                var rootRelative = trimmed.TrimStart('/', '\\');
                resolvedPath = Path.GetFullPath(Path.Combine(canonicalVaultRoot, rootRelative));
            }
            else
            {
                resolvedPath = Path.GetFullPath(Path.Combine(source.DirectoryPath, trimmed));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!PathBoundary.IsWithinDirectory(resolvedPath, canonicalVaultRoot) ||
            !resolvedPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(canonicalVaultRoot, resolvedPath);
        relativeStem = NormalizePathStem(relativePath, out _);
        return !string.IsNullOrWhiteSpace(relativeStem);
    }

    private static bool TryResolveWikilinkTarget(
        NoteRecord source,
        string rawTarget,
        IReadOnlyDictionary<string, NoteRecord> byRelativeStem,
        IReadOnlyDictionary<string, NoteRecord[]> byBaseName,
        StringComparer comparer,
        out NoteRecord? resolved,
        out string? warning)
    {
        warning = null;
        resolved = null;

        var normalized = NormalizePathStem(rawTarget, out var isRootAnchored);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        if (isRootAnchored)
        {
            if (byRelativeStem.TryGetValue(normalized, out resolved))
            {
                return true;
            }

            warning = $"Unresolved wikilink in {source.RelativePath}: [[{rawTarget}]]";
            return false;
        }

        var comparison = comparer == StringComparer.Ordinal
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        if (normalized.Contains('/'))
        {
            if (byRelativeStem.TryGetValue(normalized, out resolved))
            {
                return true;
            }

            var suffixMatches = byRelativeStem
                .Where(pair => pair.Key.EndsWith("/" + normalized, comparison))
                .Select(pair => pair.Value)
                .DistinctBy(note => note.Id, comparer)
                .ToArray();

            if (suffixMatches.Length == 1)
            {
                resolved = suffixMatches[0];
                return true;
            }

            warning = $"Unresolved wikilink in {source.RelativePath}: [[{rawTarget}]]";
            return false;
        }

        if (byBaseName.TryGetValue(normalized, out var baseMatches))
        {
            if (baseMatches.Length == 1)
            {
                resolved = baseMatches[0];
                return true;
            }

            var orderedMatches = baseMatches
                .OrderBy(match => match.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(match => match.RelativePath, StringComparer.Ordinal);
            warning =
                $"Ambiguous wikilink in {source.RelativePath}: [[{rawTarget}]] -> " +
                string.Join(", ", orderedMatches.Select(match => match.RelativePath));
            return false;
        }

        warning = $"Unresolved wikilink in {source.RelativePath}: [[{rawTarget}]]";
        return false;
    }

    private static string? ResolveEntryNote(
        string entryNote,
        IReadOnlyDictionary<string, NoteRecord> byRelativeStem,
        IReadOnlyDictionary<string, NoteRecord[]> byBaseName)
    {
        var normalized = NormalizePathStem(entryNote, out var isRootAnchored);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (byRelativeStem.TryGetValue(normalized, out var direct))
        {
            return direct.Id;
        }

        if (isRootAnchored)
        {
            return null;
        }

        return byBaseName.TryGetValue(normalized, out var candidates) && candidates.Length == 1
            ? candidates[0].Id
            : null;
    }

    private static Dictionary<string, HashSet<string>> BuildAdjacency(
        IEnumerable<EdgeRecord> edges,
        Func<EdgeRecord, string> keySelector,
        Func<EdgeRecord, string> valueSelector,
        StringComparer comparer)
    {
        var adjacency = new Dictionary<string, HashSet<string>>(comparer);
        foreach (var edge in edges)
        {
            var key = keySelector(edge);
            if (!adjacency.TryGetValue(key, out var values))
            {
                values = new HashSet<string>(comparer);
                adjacency[key] = values;
            }

            values.Add(valueSelector(edge));
        }

        return adjacency;
    }

    private static IReadOnlyList<string> ResolveSeedNotes(
        string entryNoteId,
        IReadOnlyDictionary<string, NoteRecord> notes,
        IReadOnlyDictionary<string, IReadOnlySet<GraphFamily>> familiesByNoteId,
        IReadOnlyDictionary<string, NoteRecord[]> byBaseName,
        List<string> warnings,
        StringComparer comparer)
    {
        var seeds = new HashSet<string>(comparer) { entryNoteId };
        var entryFamilies = familiesByNoteId[entryNoteId];
        var entryNote = notes[entryNoteId];

        // Only auto-include sibling family roots when the chosen entry note is one of the
        // explicit family maps. That keeps subtree runs narrow while still letting the top-level
        // source tree map pull in the separate control-flow map.
        if (!entryFamilies.Any(family => string.Equals(entryNote.BaseName, family.GetDefaultRootTitle(), StringComparison.OrdinalIgnoreCase)))
        {
            return seeds
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToArray();
        }

        foreach (var family in Enum.GetValues<GraphFamily>())
        {
            if (entryFamilies.Contains(family))
            {
                continue;
            }

            var rootTitle = family.GetDefaultRootTitle();
            var candidates = notes.Values
                .Where(candidate => string.Equals(candidate.BaseName, rootTitle, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (candidates.Length == 0)
            {
                continue;
            }

            var matches = candidates
                .Where(candidate => familiesByNoteId[candidate.Id].Contains(family))
                .OrderBy(candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Id, StringComparer.Ordinal)
                .ToArray();
            if (matches.Length == 1)
            {
                seeds.Add(matches[0].Id);
            }
            else if (matches.Length > 1)
            {
                warnings.Add(
                    $"Ambiguous sibling family root for '{rootTitle}': " +
                    string.Join(", ", matches.Select(match => match.RelativePath)));
            }
        }

        return seeds
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();
    }

    private static HashSet<string> TraverseFromEntries(
        IReadOnlyCollection<string> entryNoteIds,
        IReadOnlyDictionary<string, HashSet<string>> outgoing,
        StringComparer comparer)
    {
        var visited = new HashSet<string>(entryNoteIds, comparer);
        var queue = new Queue<string>();
        foreach (var entryNoteId in entryNoteIds)
        {
            queue.Enqueue(entryNoteId);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!outgoing.TryGetValue(current, out var neighbors))
            {
                continue;
            }

            foreach (var neighbor in neighbors)
            {
                if (visited.Add(neighbor))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        return visited;
    }

    private static Dictionary<string, int> CalculateDepths(
        IReadOnlyCollection<string> entryNoteIds,
        IReadOnlyDictionary<string, HashSet<string>> outgoing,
        IReadOnlyCollection<string> included,
        StringComparer comparer)
    {
        var depths = entryNoteIds.ToDictionary(
            id => id,
            _ => 0,
            comparer);

        var queue = new Queue<string>(entryNoteIds);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var currentDepth = depths[current];
            if (!outgoing.TryGetValue(current, out var neighbors))
            {
                continue;
            }

            foreach (var neighbor in neighbors.Where(included.Contains))
            {
                if (depths.TryAdd(neighbor, currentDepth + 1))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        return depths;
    }

    private static string NormalizePathStem(string raw, out bool isRootAnchored)
    {
        var normalized = raw
            .Replace('\\', '/')
            .Trim();
        isRootAnchored = normalized.StartsWith('/');

        if (normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^3];
        }

        var segments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".");
        return string.Join('/', segments);
    }

    private static IReadOnlyList<GraphPartitionModel> BuildPartitions(
        IReadOnlyDictionary<string, IReadOnlySet<GraphFamily>> familiesByNoteId,
        IReadOnlyList<EdgeRecord> filteredEdges,
        IReadOnlyDictionary<string, int> depths,
        IReadOnlyCollection<string> included,
        string? entryNoteId,
        StringComparer comparer)
    {
        var partitions = new List<GraphPartitionModel>();

        var sourceTreeNodes = included
            .Where(id => familiesByNoteId[id].Contains(GraphFamily.SourceTree))
            .ToHashSet(comparer);

        if (sourceTreeNodes.Count > 0)
        {
            var sourceTreeEdges = filteredEdges
                .Where(edge => sourceTreeNodes.Contains(edge.SourceId) && sourceTreeNodes.Contains(edge.TargetId))
                .ToArray();

            var sourceTreeRoles = sourceTreeNodes.ToDictionary(
                id => id,
                _ => GraphPartitionNodeRole.Primary,
                comparer);

            partitions.Add(new GraphPartitionModel
            {
                Key = "source-tree",
                Title = "Source Tree Graph",
                Family = GraphFamily.SourceTree,
                IncludedNoteIds = sourceTreeNodes,
                Edges = sourceTreeEdges,
                NodeRoles = sourceTreeRoles,
                EntryNoteId = entryNoteId is not null && sourceTreeNodes.Contains(entryNoteId) ? entryNoteId : null,
                PathComparer = comparer,
            });
        }

        var controlFlowPrimaryNodes = included
            .Where(id => familiesByNoteId[id].Contains(GraphFamily.ControlFlow))
            .ToHashSet(comparer);

        if (controlFlowPrimaryNodes.Count > 0)
        {
            var controlFlowAnchorNodes = filteredEdges
                .Where(edge =>
                    controlFlowPrimaryNodes.Contains(edge.SourceId) ^ controlFlowPrimaryNodes.Contains(edge.TargetId))
                .Select(edge => controlFlowPrimaryNodes.Contains(edge.SourceId) ? edge.TargetId : edge.SourceId)
                .Where(id =>
                    !controlFlowPrimaryNodes.Contains(id) &&
                    !comparer.Equals(id, entryNoteId))
                .ToHashSet(comparer);

            var controlFlowNodes = controlFlowPrimaryNodes
                .Concat(controlFlowAnchorNodes)
                .ToHashSet(comparer);

            var controlFlowEdges = filteredEdges
                .Where(edge =>
                    controlFlowNodes.Contains(edge.SourceId) &&
                    controlFlowNodes.Contains(edge.TargetId) &&
                    (controlFlowPrimaryNodes.Contains(edge.SourceId) || controlFlowPrimaryNodes.Contains(edge.TargetId)))
                .ToArray();

            var roles = new Dictionary<string, GraphPartitionNodeRole>(comparer);
            foreach (var nodeId in controlFlowPrimaryNodes)
            {
                roles[nodeId] = GraphPartitionNodeRole.Primary;
            }

            foreach (var nodeId in controlFlowAnchorNodes)
            {
                roles[nodeId] = GraphPartitionNodeRole.Anchor;
            }

            var controlEntry = controlFlowPrimaryNodes
                .OrderBy(id => depths.GetValueOrDefault(id, int.MaxValue))
                .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(id => id, StringComparer.Ordinal)
                .FirstOrDefault();

            partitions.Add(new GraphPartitionModel
            {
                Key = "control-flow",
                Title = "Control Flow Graph",
                Family = GraphFamily.ControlFlow,
                IncludedNoteIds = controlFlowNodes,
                Edges = controlFlowEdges,
                NodeRoles = roles,
                EntryNoteId = controlEntry,
                PathComparer = comparer,
            });
        }

        return partitions;
    }

    private static bool ShareFamily(IReadOnlySet<GraphFamily> left, IReadOnlySet<GraphFamily> right) =>
        left.Any(right.Contains);
}

sealed record NoteRecord(
    string VaultRoot,
    string Id,
    string BaseName,
    string RelativePath,
    string RelativeStem,
    string FullPath,
    string DirectoryPath,
    string Content)
{
    public static NoteRecord FromFile(string vaultRoot, string path)
    {
        var fullPath = Path.GetFullPath(path);
        var relativePath = Path.GetRelativePath(vaultRoot, fullPath).Replace('\\', '/');
        var relativeStem = Path.ChangeExtension(relativePath, null)!.Replace('\\', '/');
        return new NoteRecord(
            vaultRoot,
            relativeStem,
            Path.GetFileNameWithoutExtension(fullPath),
            relativePath,
            relativeStem,
            fullPath,
            Path.GetDirectoryName(fullPath)!,
            File.ReadAllText(fullPath));
    }
}

sealed record EdgeRecord(string SourceId, string TargetId);

sealed class GraphPartitionModel
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required GraphFamily Family { get; init; }
    public required IReadOnlyCollection<string> IncludedNoteIds { get; init; }
    public required IReadOnlyList<EdgeRecord> Edges { get; init; }
    public required IReadOnlyDictionary<string, GraphPartitionNodeRole> NodeRoles { get; init; }
    public required string? EntryNoteId { get; init; }
    public StringComparer PathComparer { get; init; } = PathBoundary.PathComparer;
}

sealed record BuiltLayoutGraph(
    Graph Graph,
    IReadOnlyDictionary<string, string> MsaglIdByNoteId,
    IReadOnlyDictionary<string, string> NoteIdByMsaglId);

static class GraphLayoutBuilder
{
    public static BuiltLayoutGraph Build(GraphPartitionModel partition, VaultGraphModel model, GraphGenerationRequest request)
    {
        var comparer = partition.PathComparer;
        var graphTitle = TextSafety.StripIllegalXmlChars($"{request.GraphTitle} - {partition.Title}");
        var graph = new Graph(graphTitle)
        {
            Attr =
            {
                LayerDirection = LayerDirection.TB,
                NodeSeparation = partition.Family == GraphFamily.ControlFlow ? 56 : 42,
                LayerSeparation = partition.Family == GraphFamily.ControlFlow ? 104 : 86,
                BackgroundColor = Color.White,
            },
        };

        graph.LayoutAlgorithmSettings = CreateLayoutSettings(request.LayoutMode, partition);
        var orderedNoteIds = partition.IncludedNoteIds
            .OrderBy(id => model.DepthById.GetValueOrDefault(id, int.MaxValue))
            .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();

        var (msaglIdByNoteId, noteIdByMsaglId) = SanitizeNodeIds(orderedNoteIds, comparer);
        var metricsByMsaglId = new Dictionary<string, LabelMetrics>(StringComparer.Ordinal);

        foreach (var noteId in orderedNoteIds)
        {
            var note = model.NotesById[noteId];
            var depth = model.DepthById.GetValueOrDefault(noteId, int.MaxValue);
            var isRoot = comparer.Equals(noteId, partition.EntryNoteId);
            var families = model.FamiliesByNoteId[noteId];
            var role = partition.NodeRoles[noteId];
            var label = CreateDisplayLabel(note);
            var metrics = LabelMetrics.Estimate(label, depth, isRoot, role == GraphPartitionNodeRole.Anchor);
            var msaglId = msaglIdByNoteId[noteId];
            metricsByMsaglId[msaglId] = metrics;

            var node = graph.AddNode(msaglId);
            // Microsoft.Msagl.Drawing SvgGraphWriter writes LabelText verbatim inside <tspan>
            // without XML-escaping &, <, >, ", or '; escape it here while keeping metrics based on raw text.
            node.LabelText = System.Net.WebUtility.HtmlEncode(label);
            node.Attr.Shape = Shape.Box;
            ApplyNodeStyle(node, depth, isRoot, families, role, metrics);
            node.NodeBoundaryDelegate = _ => CurveFactory.CreateRectangle(metrics.Width, metrics.Height, new Point());

            if (node.Label is not null)
            {
                node.Label.Width = metrics.LabelWidth;
                node.Label.Height = metrics.LabelHeight;
                node.Label.FontSize = isRoot ? 16 : role == GraphPartitionNodeRole.Anchor ? 12 : 13;
            }
        }

        foreach (var edgeRecord in partition.Edges)
        {
            var edge = graph.AddEdge(msaglIdByNoteId[edgeRecord.SourceId], msaglIdByNoteId[edgeRecord.TargetId]);
            var sourceRole = partition.NodeRoles[edgeRecord.SourceId];
            var targetRole = partition.NodeRoles[edgeRecord.TargetId];
            edge.Attr.Color = sourceRole == GraphPartitionNodeRole.Anchor || targetRole == GraphPartitionNodeRole.Anchor
                ? Color.DarkGray
                : partition.Family == GraphFamily.ControlFlow ? Color.IndianRed : Color.Gray;
            edge.Attr.LineWidth = sourceRole == GraphPartitionNodeRole.Anchor || targetRole == GraphPartitionNodeRole.Anchor
                ? 0.9
                : 1.1;
        }

        graph.CreateGeometryGraph();

        foreach (var drawingNode in graph.Nodes)
        {
            var metrics = metricsByMsaglId[drawingNode.Id];
            drawingNode.GeometryNode.BoundaryCurve =
                NodeBoundaryCurves.GetNodeBoundaryCurve(drawingNode, metrics.Width, metrics.Height);

            if (drawingNode.Label is not null)
            {
                drawingNode.Label.GeometryLabel = new Microsoft.Msagl.Core.Layout.Label(
                    metrics.LabelWidth,
                    metrics.LabelHeight,
                    drawingNode.GeometryNode);
            }
        }

        LayoutHelpers.CalculateLayout(graph.GeometryGraph, graph.LayoutAlgorithmSettings, null);
        return new BuiltLayoutGraph(graph, msaglIdByNoteId, noteIdByMsaglId);
    }

    internal static (Dictionary<string, string> MsaglIdByNoteId, Dictionary<string, string> NoteIdByMsaglId) SanitizeNodeIds(
        IReadOnlyList<string> orderedNoteIds,
        StringComparer noteIdComparer)
    {
        var msaglIdByNoteId = new Dictionary<string, string>(noteIdComparer);
        var noteIdByMsaglId = new Dictionary<string, string>(StringComparer.Ordinal);
        var reservedMsaglIds = new HashSet<string>(StringComparer.Ordinal);

        // First reserve all unmodified legal XML IDs so clean notes never get renamed when a
        // dirty note collides with them after control-char stripping.
        foreach (var noteId in orderedNoteIds)
        {
            var sanitized = TextSafety.StripIllegalXmlChars(noteId);
            if (!string.IsNullOrEmpty(sanitized) && string.Equals(sanitized, noteId, StringComparison.Ordinal))
            {
                reservedMsaglIds.Add(sanitized);
            }
        }

        var usedMsaglIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var noteId in orderedNoteIds)
        {
            var sanitized = TextSafety.StripIllegalXmlChars(noteId);
            var isClean = !string.IsNullOrEmpty(sanitized) && string.Equals(sanitized, noteId, StringComparison.Ordinal);
            var baseId = string.IsNullOrEmpty(sanitized) ? "node" : sanitized;

            string candidate;
            if (isClean && usedMsaglIds.Add(baseId))
            {
                candidate = baseId;
            }
            else if (!isClean && !reservedMsaglIds.Contains(baseId) && usedMsaglIds.Add(baseId))
            {
                candidate = baseId;
            }
            else
            {
                var suffix = 2;
                do
                {
                    candidate = $"{baseId}~{suffix}";
                    suffix++;
                }
                while (reservedMsaglIds.Contains(candidate) || !usedMsaglIds.Add(candidate));
            }

            msaglIdByNoteId[noteId] = candidate;
            noteIdByMsaglId[candidate] = noteId;
        }

        return (msaglIdByNoteId, noteIdByMsaglId);
    }

    private static void ApplyNodeStyle(
        Node node,
        int depth,
        bool isRoot,
        IReadOnlySet<GraphFamily> families,
        GraphPartitionNodeRole role,
        LabelMetrics metrics)
    {
        node.Attr.LabelMargin = metrics.Padding;
        if (isRoot)
        {
            node.Attr.FillColor = Color.LightSteelBlue;
            node.Attr.Color = Color.MidnightBlue;
            node.Attr.LineWidth = 2.2;
            return;
        }

        if (role == GraphPartitionNodeRole.Anchor)
        {
            node.Attr.FillColor = Color.Gainsboro;
            node.Attr.Color = Color.DimGray;
            node.Attr.LineWidth = 1.0;
            return;
        }

        if (families.Contains(GraphFamily.ControlFlow))
        {
            node.Attr.FillColor = depth switch
            {
                >= 0 and <= 1 => Color.MistyRose,
                2 => Color.Linen,
                _ => Color.SeaShell,
            };
            node.Attr.Color = Color.IndianRed;
            node.Attr.LineWidth = 1.5;
            return;
        }

        node.Attr.FillColor = depth switch
        {
            0 => Color.LightSteelBlue,
            1 => Color.LightGoldenrodYellow,
            2 => Color.Honeydew,
            3 => Color.AliceBlue,
            _ => Color.White,
        };
        node.Attr.Color = Color.DarkSlateGray;
        node.Attr.LineWidth = 1.2;
    }

    private static Microsoft.Msagl.Core.Layout.LayoutAlgorithmSettings CreateLayoutSettings(
        LayoutMode layoutMode,
        GraphPartitionModel partition)
    {
        return layoutMode switch
        {
            LayoutMode.Mds => new MdsLayoutSettings
            {
                NodeSeparation = partition.Family == GraphFamily.ControlFlow ? 88 : 60,
                ScaleX = partition.Family == GraphFamily.ControlFlow ? 1.45 : 1.24,
                ScaleY = partition.Family == GraphFamily.ControlFlow ? 1.3 : 1.38,
                IterationsWithMajorization = partition.Family == GraphFamily.ControlFlow ? 52 : 46,
                EdgeRoutingSettings =
                {
                    EdgeRoutingMode = EdgeRoutingMode.StraightLine,
                },
            },
            _ => new SugiyamaLayoutSettings
            {
                NodeSeparation = partition.Family == GraphFamily.ControlFlow ? 90 : 56,
                LayerSeparation = partition.Family == GraphFamily.ControlFlow ? 132 : 112,
                EdgeRoutingSettings =
                {
                    EdgeRoutingMode = EdgeRoutingMode.Spline,
                },
            },
        };
    }

    private static string CreateDisplayLabel(NoteRecord note)
    {
        var sanitized = TextSafety.StripIllegalXmlChars(note.BaseName);
        return TextSafety.TruncateWithEllipsis(sanitized, 36);
    }
}

readonly record struct LabelMetrics(double Width, double Height, double LabelWidth, double LabelHeight, int Padding)
{
    public static LabelMetrics Estimate(string label, int depth, bool isRoot, bool isAnchor)
    {
        var fontSize = isRoot ? 16 : isAnchor ? 12 : 13;
        var padding = isRoot ? 16 : isAnchor ? 10 : 12;
        var charactersPerLine = isAnchor ? 24 : depth <= 1 ? 26 : 22;
        var wrappedLines = Math.Max(1, (int)Math.Ceiling(label.Length / (double)charactersPerLine));
        var lineHeight = fontSize * 1.55;
        var labelHeight = Math.Max(lineHeight, wrappedLines * lineHeight);
        var longestLine = Math.Min(label.Length, charactersPerLine);
        var labelWidth = Math.Max(80, longestLine * (fontSize * 0.64));
        return new LabelMetrics(
            Width: labelWidth + padding * 2,
            Height: labelHeight + padding * 2,
            LabelWidth: labelWidth,
            LabelHeight: labelHeight,
            Padding: padding);
    }
}

sealed class LayoutReport
{
    public required string GeneratedAtUtc { get; init; }
    public required string VaultRoot { get; init; }
    public required string GraphKey { get; init; }
    public required string GraphTitle { get; init; }
    public required string? EntryNote { get; init; }
    public required string LayoutMode { get; init; }
    public required int NodeCount { get; init; }
    public required int EdgeCount { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required IReadOnlyList<LayoutNodeRecord> Nodes { get; init; }
    public required IReadOnlyList<LayoutEdgeRecord> Edges { get; init; }

    [JsonIgnore]
    internal StringComparer PathComparer { get; init; } = PathBoundary.PathComparer;

    public static LayoutReport From(GraphPartitionModel partition, VaultGraphModel model, BuiltLayoutGraph builtGraph, GraphGenerationRequest request)
    {
        var comparer = partition.PathComparer;
        var graph = builtGraph.Graph;
        var nodeLookup = graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var nodes = partition.IncludedNoteIds
            .OrderBy(id => model.DepthById.GetValueOrDefault(id, int.MaxValue))
            .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id, StringComparer.Ordinal)
            .Select(id =>
            {
                var note = model.NotesById[id];
                var msaglId = builtGraph.MsaglIdByNoteId[id];
                var node = nodeLookup[msaglId];
                return new LayoutNodeRecord
                {
                    Id = id,
                    Title = note.BaseName,
                    RelativePath = note.RelativePath,
                    Depth = model.DepthById.GetValueOrDefault(id, -1),
                    FamilyMembership = model.FamiliesByNoteId[id]
                        .Select(f => f.ToApiValue())
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToArray(),
                    Role = partition.NodeRoles[id].ToApiValue(),
                    Bounds = new BoundsRecord
                    {
                        Left = node.BoundingBox.Left,
                        Bottom = node.BoundingBox.Bottom,
                        Width = node.BoundingBox.Width,
                        Height = node.BoundingBox.Height,
                    },
                    IsEntry = comparer.Equals(id, partition.EntryNoteId),
                };
            })
            .ToArray();

        var edges = graph.Edges
            .Select(edge => new LayoutEdgeRecord
            {
                SourceId = builtGraph.NoteIdByMsaglId.GetValueOrDefault(edge.SourceNode.Id, edge.SourceNode.Id),
                TargetId = builtGraph.NoteIdByMsaglId.GetValueOrDefault(edge.TargetNode.Id, edge.TargetNode.Id),
                Label = edge.LabelText,
            })
            .ToArray();

        return new LayoutReport
        {
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            VaultRoot = model.VaultRoot,
            GraphKey = partition.Key,
            GraphTitle = partition.Title,
            EntryNote = partition.EntryNoteId,
            LayoutMode = request.LayoutMode.ToApiValue(),
            NodeCount = nodes.Length,
            EdgeCount = edges.Length,
            Warnings = model.Warnings,
            Nodes = nodes,
            Edges = edges,
            PathComparer = comparer,
        };
    }
}

sealed class LayoutNodeRecord
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string RelativePath { get; init; }
    public required int Depth { get; init; }
    public required IReadOnlyList<string> FamilyMembership { get; init; }
    public required string Role { get; init; }
    public required bool IsEntry { get; init; }
    public required BoundsRecord Bounds { get; init; }
}

sealed class LayoutEdgeRecord
{
    public required string SourceId { get; init; }
    public required string TargetId { get; init; }
    public string? Label { get; init; }
}

sealed class BoundsRecord
{
    public required double Left { get; init; }
    public required double Bottom { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
}

sealed class GraphPartitionResult
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string SvgPath { get; init; }
    public required string MsaglSvgPath { get; init; }
    public required string RichSvgPath { get; init; }
    public required string JsonPath { get; init; }
    public required string RendererMode { get; init; }
    public required int NodeCount { get; init; }
    public required int EdgeCount { get; init; }
}

sealed class CrossFamilyLinkReport
{
    public required int Count { get; init; }
    public required IReadOnlyList<CrossFamilyLinkRecord> Links { get; init; }

    public static CrossFamilyLinkReport From(VaultGraphModel model)
    {
        var links = model.CrossFamilyEdges
            .OrderBy(edge => edge.SourceId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.SourceId, StringComparer.Ordinal)
            .ThenBy(edge => edge.TargetId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(edge => edge.TargetId, StringComparer.Ordinal)
            .Select(edge => new CrossFamilyLinkRecord
            {
                SourceId = edge.SourceId,
                SourceTitle = model.NotesById[edge.SourceId].BaseName,
                SourceFamilies = model.FamiliesByNoteId[edge.SourceId]
                    .Select(f => f.ToApiValue())
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray(),
                TargetId = edge.TargetId,
                TargetTitle = model.NotesById[edge.TargetId].BaseName,
                TargetFamilies = model.FamiliesByNoteId[edge.TargetId]
                    .Select(f => f.ToApiValue())
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray(),
            })
            .ToArray();

        return new CrossFamilyLinkReport
        {
            Count = links.Length,
            Links = links,
        };
    }
}

sealed class CrossFamilyLinkRecord
{
    public required string SourceId { get; init; }
    public required string SourceTitle { get; init; }
    public required IReadOnlyList<string> SourceFamilies { get; init; }
    public required string TargetId { get; init; }
    public required string TargetTitle { get; init; }
    public required IReadOnlyList<string> TargetFamilies { get; init; }
}

static class LinkPatterns
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public static readonly Regex Wikilinks = new(
        @"\[\[([^\]|#\r\n]+)(?:#[^\]|\r\n]+)?(?:\|[^\]\r\n]+)?\]\]",
        RegexOptions.Compiled,
        MatchTimeout);

    public static readonly Regex MarkdownLinks = new(
        @"\[[^\]\r\n]+\]\(([^)#\r\n]+)(?:#[^)\r\n]+)?\)",
        RegexOptions.Compiled,
        MatchTimeout);
}

static class PathBoundary
{
    internal const int MaxSymlinkHops = 40;

    internal readonly record struct LinkProbeResult(bool Exists, string? LinkTarget);

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static bool IsUncOrDevicePath(string raw)
    {
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) ||
            raw.StartsWith("//", StringComparison.Ordinal) ||
            raw.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return true;
        }

        if (raw.Length >= 2 &&
            ((raw[0] == '\\' && raw[1] == '/') || (raw[0] == '/' && raw[1] == '\\')))
        {
            return true;
        }

        return false;
    }

    public static bool HasWindowsDrivePrefix(string raw) =>
        raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':';

    public static bool IsWindowsDriveRelativePath(string raw) =>
        HasWindowsDrivePrefix(raw) &&
        (raw.Length == 2 || (raw[2] != '\\' && raw[2] != '/'));

    public static bool HasAlternateDataStream(string raw)
    {
        var searchStart = HasWindowsDrivePrefix(raw) ? 2 : 0;
        return raw.IndexOf(':', searchStart) >= 0;
    }

    public static bool ContainsReservedWindowsDeviceName(string raw)
    {
        var segments = raw.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (i == 0 && segment.Length == 2 && HasWindowsDrivePrefix(segment))
            {
                continue;
            }

            var trimmed = segment.TrimEnd(' ', '.');
            if (trimmed.Length == 0)
            {
                continue;
            }

            var dotIndex = trimmed.IndexOf('.');
            var stem = dotIndex >= 0 ? trimmed[..dotIndex] : trimmed;
            if (ReservedWindowsDeviceNames.Contains(stem))
            {
                return true;
            }
        }

        return false;
    }

    public static void ValidatePathInput(string raw, string label)
    {
        if (raw.Contains('\0'))
        {
            throw new ArgumentException($"{label} must not contain NUL characters.");
        }

        if (IsUncOrDevicePath(raw))
        {
            throw new ArgumentException($"UNC and device paths are not allowed for {label}: {raw}");
        }

        if (IsWindowsDriveRelativePath(raw))
        {
            throw new ArgumentException($"Drive-relative paths are not allowed for {label}: {raw}");
        }

        if (HasAlternateDataStream(raw))
        {
            throw new ArgumentException($"Alternate Data Streams are not allowed for {label}: {raw}");
        }

        if (ContainsReservedWindowsDeviceName(raw))
        {
            throw new ArgumentException($"Reserved Windows device names are not allowed for {label}: {raw}");
        }
    }

    public static string NormalizeAllowedRoot(string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(allowedRoot))
        {
            throw new ArgumentException("Allowed root must not be empty.");
        }

        ValidatePathInput(allowedRoot, "allowed root");

        var full = Path.GetFullPath(allowedRoot);
        ValidatePathInput(full, "allowed root");

        var real = ResolveRealPath(full);
        ValidatePathInput(real, "allowed root");

        if (!Directory.Exists(real))
        {
            throw new ArgumentException($"Allowed root directory does not exist: {real}");
        }

        return real;
    }

    public static string ResolveRealPath(string fullPath) =>
        ResolveRealPathCore(fullPath, ProbeFileSystem);

    internal static string ResolveRealPathCore(string fullPath, Func<string, LinkProbeResult> probe)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("Path must not be empty.", nameof(fullPath));
        }

        if (fullPath.Contains('\0'))
        {
            throw new ArgumentException("Path must not contain NUL characters.", nameof(fullPath));
        }

        if (IsUncOrDevicePath(fullPath))
        {
            throw new UnauthorizedAccessException($"UNC and device paths are not allowed: {fullPath}");
        }

        string anchored;
        if (Path.IsPathFullyQualified(fullPath))
        {
            anchored = fullPath;
        }
        else if (Path.IsPathRooted(fullPath))
        {
            var cwdRoot = Path.GetPathRoot(Environment.CurrentDirectory) ?? string.Empty;
            anchored = Path.Combine(cwdRoot, fullPath.TrimStart('\\', '/'));
        }
        else
        {
            anchored = Path.Combine(Environment.CurrentDirectory, fullPath);
        }

        if (IsUncOrDevicePath(anchored))
        {
            throw new UnauthorizedAccessException($"UNC and device paths are not allowed: {anchored}");
        }

        var root = Path.GetPathRoot(anchored);
        if (string.IsNullOrEmpty(root))
        {
            return Path.GetFullPath(anchored);
        }

        var pending = new Queue<string>();
        EnqueueSegments(pending, anchored[root.Length..]);

        var current = root;
        var hops = 0;
        var mustExistRemaining = 0;

        while (pending.Count > 0)
        {
            var segment = pending.Dequeue();
            var segmentMustExist = mustExistRemaining > 0;
            if (mustExistRemaining > 0)
            {
                mustExistRemaining--;
            }

            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                var trimmed = TrimTrailingSeparators(current);
                var parent = Path.GetDirectoryName(trimmed);
                current = string.IsNullOrEmpty(parent) ? (Path.GetPathRoot(current) ?? current) : parent;
                continue;
            }

            var candidate = Path.Combine(current, segment);
            var probeResult = probe(candidate);

            if (probeResult.LinkTarget is not null)
            {
                hops++;
                if (hops > MaxSymlinkHops)
                {
                    throw new IOException($"Symlink resolution exceeded maximum hop limit ({MaxSymlinkHops}) at '{candidate}'.");
                }

                var targetText = StripLocalNtPrefix(probeResult.LinkTarget);
                if (targetText.Contains('\0'))
                {
                    throw new UnauthorizedAccessException($"Symlink '{candidate}' target contains NUL character.");
                }

                if (IsUncOrDevicePath(targetText))
                {
                    throw new UnauthorizedAccessException($"Symlink '{candidate}' points to disallowed UNC or device path '{probeResult.LinkTarget}'.");
                }

                if (IsWindowsDriveRelativePath(targetText))
                {
                    throw new UnauthorizedAccessException($"Symlink '{candidate}' points to disallowed drive-relative path '{probeResult.LinkTarget}'.");
                }

                string nextCurrent;
                string[] targetSegments;
                if (Path.IsPathFullyQualified(targetText))
                {
                    var targetRoot = Path.GetPathRoot(targetText);
                    if (string.IsNullOrEmpty(targetRoot))
                    {
                        throw new IOException($"Could not determine root for symlink target '{targetText}'.");
                    }

                    nextCurrent = targetRoot;
                    targetSegments = SplitSegments(targetText[targetRoot.Length..]);
                }
                else if (Path.IsPathRooted(targetText))
                {
                    var currentRoot = Path.GetPathRoot(current);
                    if (string.IsNullOrEmpty(currentRoot))
                    {
                        throw new IOException($"Could not determine root for symlink target '{targetText}'.");
                    }

                    nextCurrent = currentRoot;
                    targetSegments = SplitSegments(targetText.TrimStart('\\', '/'));
                }
                else
                {
                    // Relative target: preserve symlink-before-`..` order by keeping `current`
                    // and prepending raw target segments without lexical `Path.GetFullPath` collapse.
                    nextCurrent = current;
                    targetSegments = SplitSegments(targetText);
                }

                var remaining = pending.ToArray();
                pending.Clear();

                foreach (var targetSegment in targetSegments)
                {
                    pending.Enqueue(targetSegment);
                }

                foreach (var rem in remaining)
                {
                    pending.Enqueue(rem);
                }

                current = nextCurrent;
                mustExistRemaining = targetSegments.Length + mustExistRemaining;
                continue;
            }

            if (!probeResult.Exists)
            {
                if (segmentMustExist)
                {
                    throw new IOException($"Dangling symlink target does not exist: '{candidate}'.");
                }

                current = candidate;
                var hasParentTraversal = false;
                foreach (var rem in pending)
                {
                    if (rem == "..")
                    {
                        hasParentTraversal = true;
                        break;
                    }
                }

                if (!hasParentTraversal)
                {
                    while (pending.Count > 0)
                    {
                        var nextSeg = pending.Dequeue();
                        if (nextSeg != ".")
                        {
                            current = Path.Combine(current, nextSeg);
                        }
                    }

                    var resolvedMissing = Path.GetFullPath(current);
                    if (IsUncOrDevicePath(resolvedMissing))
                    {
                        throw new UnauthorizedAccessException($"Path resolves to disallowed UNC or device path: '{resolvedMissing}'.");
                    }

                    return resolvedMissing;
                }

                continue;
            }

            current = candidate;
        }

        var resolvedFinal = Path.GetFullPath(current);
        if (IsUncOrDevicePath(resolvedFinal))
        {
            throw new UnauthorizedAccessException($"Path resolves to disallowed UNC or device path: '{resolvedFinal}'.");
        }

        return resolvedFinal;
    }

    internal static string StripLocalNtPrefix(string target)
    {
        // Windows NTFS junctions can expose local drive targets with a `\??\C:\...` or `\\?\C:\...` prefix.
        // Only strip the prefix when followed by an explicit local drive root (`X:\`), never for UNC/device targets.
        if ((target.StartsWith(@"\??\", StringComparison.Ordinal) ||
             target.StartsWith(@"\\?\", StringComparison.Ordinal)) &&
            target.Length >= 7 &&
            char.IsAsciiLetter(target[4]) &&
            target[5] == ':' &&
            (target[6] == '\\' || target[6] == '/'))
        {
            return target[4..];
        }

        return target;
    }

    internal static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed) || (!string.IsNullOrEmpty(root) && trimmed.Length < root.Length))
        {
            return root ?? path;
        }

        return trimmed;
    }

    private static LinkProbeResult ProbeFileSystem(string path)
    {
        var fileInfo = new FileInfo(path);
        var fileLinkTarget = fileInfo.LinkTarget;
        if (fileLinkTarget is not null)
        {
            return new LinkProbeResult(Exists: true, LinkTarget: fileLinkTarget);
        }

        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var dirLinkTarget = new DirectoryInfo(path).LinkTarget;
            if (dirLinkTarget is not null)
            {
                return new LinkProbeResult(Exists: true, LinkTarget: dirLinkTarget);
            }

            return new LinkProbeResult(Exists: false, LinkTarget: null);
        }

        if (attrs.HasFlag(FileAttributes.ReparsePoint))
        {
            var reparseTarget = attrs.HasFlag(FileAttributes.Directory)
                ? new DirectoryInfo(path).LinkTarget
                : fileInfo.LinkTarget;
            if (reparseTarget is not null)
            {
                return new LinkProbeResult(Exists: true, LinkTarget: reparseTarget);
            }

            throw new UnauthorizedAccessException($"Path '{path}' is an unsupported or unreadable reparse point.");
        }

        return new LinkProbeResult(Exists: true, LinkTarget: null);
    }

    private static void EnqueueSegments(Queue<string> queue, string remainder)
    {
        foreach (var segment in SplitSegments(remainder))
        {
            queue.Enqueue(segment);
        }
    }

    private static string[] SplitSegments(string remainder) =>
        remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    public static bool IsWithinDirectory(string candidatePath, string rootDirectory)
    {
        var relative = Path.GetRelativePath(rootDirectory, candidatePath);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}

static class TextSafety
{
    private static readonly Regex NumericCharRefPattern = new(
        @"&#(?:[xX]([0-9A-Fa-f]+)|([0-9]+));",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static string SanitizeXmlOutput(string value) =>
        StripIllegalXmlCharRefs(StripIllegalXmlChars(value));

    public static string StripIllegalXmlCharRefs(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("&#", StringComparison.Ordinal))
        {
            return value;
        }

        return NumericCharRefPattern.Replace(value, static match =>
        {
            int codePoint;
            var parsed = match.Groups[1].Success
                ? int.TryParse(match.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out codePoint)
                : int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out codePoint);
            return parsed && IsLegalXmlCodePoint(codePoint) ? match.Value : string.Empty;
        });
    }

    public static string StripIllegalXmlChars(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder?.Append(ch);
                    builder?.Append(value[i + 1]);
                    i++;
                    continue;
                }

                builder ??= new StringBuilder(value.Length).Append(value, 0, i);
                continue;
            }

            if (char.IsLowSurrogate(ch) || !IsLegalXmlChar(ch))
            {
                builder ??= new StringBuilder(value.Length).Append(value, 0, i);
                continue;
            }

            builder?.Append(ch);
        }

        return builder is null ? value : builder.ToString();
    }

    public static string TruncateWithEllipsis(string value, int maxTextElements, string ellipsis = "...")
    {
        if (string.IsNullOrEmpty(value) || maxTextElements <= 0)
        {
            return string.Empty;
        }

        var count = new StringInfo(value).LengthInTextElements;
        if (count <= maxTextElements)
        {
            return value;
        }

        var ellipsisLength = new StringInfo(ellipsis).LengthInTextElements;
        var keep = Math.Max(1, maxTextElements - ellipsisLength);
        return TakeTextElements(value, keep) + ellipsis;
    }

    public static string TakeTextElements(string value, int count)
    {
        if (string.IsNullOrEmpty(value) || count <= 0)
        {
            return string.Empty;
        }

        var enumerator = StringInfo.GetTextElementEnumerator(value);
        var builder = new StringBuilder();
        var taken = 0;
        while (taken < count && enumerator.MoveNext())
        {
            builder.Append((string)enumerator.Current);
            taken++;
        }

        return builder.ToString();
    }

    public static int CountTextElements(string value) =>
        string.IsNullOrEmpty(value) ? 0 : new StringInfo(value).LengthInTextElements;

    private static bool IsLegalXmlChar(char ch) =>
        IsLegalXmlCodePoint(ch);

    private static bool IsLegalXmlCodePoint(int codePoint) =>
        codePoint == 0x9 ||
        codePoint == 0xA ||
        codePoint == 0xD ||
        (codePoint >= 0x20 && codePoint <= 0xD7FF) ||
        (codePoint >= 0xE000 && codePoint <= 0xFFFD) ||
        (codePoint >= 0x10000 && codePoint <= 0x10FFFF);
}

static class MarkdownContentStripper
{
    public static string StripNonLinkRegions(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return content;
        }

        var result = new StringBuilder(content.Length);
        var i = 0;
        var atLineStart = true;
        char fenceChar = '\0';
        var fenceLength = 0;

        while (i < content.Length)
        {
            if (fenceChar != '\0')
            {
                if (atLineStart && TryMatchClosingFence(content, i, fenceChar, fenceLength, out var lineEnd))
                {
                    fenceChar = '\0';
                    fenceLength = 0;
                    i = AppendNewlineIfPresent(content, lineEnd, result);
                    atLineStart = true;
                    continue;
                }

                if (content[i] == '\n')
                {
                    result.Append('\n');
                    atLineStart = true;
                }
                else if (content[i] == '\r')
                {
                    result.Append('\r');
                    atLineStart = i + 1 >= content.Length || content[i + 1] != '\n';
                }
                else
                {
                    result.Append(' ');
                    atLineStart = false;
                }

                i++;
                continue;
            }

            if (atLineStart && TryMatchOpeningFence(content, i, out var matchedChar, out var matchedLength, out var openLineEnd))
            {
                fenceChar = matchedChar;
                fenceLength = matchedLength;
                i = AppendNewlineIfPresent(content, openLineEnd, result);
                atLineStart = true;
                continue;
            }

            if (StartsWithAt(content, i, "<!--"))
            {
                var close = content.IndexOf("-->", i + 4, StringComparison.Ordinal);
                var end = close >= 0 ? close + 3 : content.Length;
                AppendPreservingNewlines(content, i, end, result);
                i = end;
                atLineStart = i > 0 && (content[i - 1] == '\n' || content[i - 1] == '\r');
                continue;
            }

            if (StartsWithAt(content, i, "%%"))
            {
                var close = content.IndexOf("%%", i + 2, StringComparison.Ordinal);
                var end = close >= 0 ? close + 2 : content.Length;
                AppendPreservingNewlines(content, i, end, result);
                i = end;
                atLineStart = i > 0 && (content[i - 1] == '\n' || content[i - 1] == '\r');
                continue;
            }

            if (content[i] == '`')
            {
                var tickStart = i;
                while (i < content.Length && content[i] == '`')
                {
                    i++;
                }

                var tickCount = i - tickStart;
                var closeIndex = FindMatchingBacktickRun(content, i, tickCount);
                if (closeIndex >= 0)
                {
                    var end = closeIndex + tickCount;
                    AppendPreservingNewlines(content, tickStart, end, result);
                    i = end;
                    atLineStart = false;
                    continue;
                }

                result.Append('`', tickCount);
                atLineStart = false;
                continue;
            }

            var ch = content[i];
            result.Append(ch);
            if (ch == '\n')
            {
                atLineStart = true;
            }
            else if (ch == '\r')
            {
                atLineStart = i + 1 >= content.Length || content[i + 1] != '\n';
            }
            else
            {
                atLineStart = false;
            }

            i++;
        }

        return result.ToString();
    }

    private static bool TryMatchOpeningFence(string content, int start, out char fenceChar, out int fenceLength, out int lineEnd)
    {
        fenceChar = '\0';
        fenceLength = 0;
        lineEnd = start;

        var pos = SkipUpToThreeSpaces(content, start);
        if (pos >= content.Length || (content[pos] != '`' && content[pos] != '~'))
        {
            return false;
        }

        var ch = content[pos];
        var runStart = pos;
        while (pos < content.Length && content[pos] == ch)
        {
            pos++;
        }

        var runLen = pos - runStart;
        if (runLen < 3)
        {
            return false;
        }

        // CommonMark: backtick fence info strings may not contain backticks.
        var endOfLine = FindLineEnd(content, pos);
        if (ch == '`' && content.IndexOf('`', pos, endOfLine - pos) >= 0)
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = runLen;
        lineEnd = endOfLine;
        return true;
    }

    private static bool TryMatchClosingFence(string content, int start, char fenceChar, int minLength, out int lineEnd)
    {
        lineEnd = start;
        var pos = SkipUpToThreeSpaces(content, start);
        var runStart = pos;
        while (pos < content.Length && content[pos] == fenceChar)
        {
            pos++;
        }

        if (pos - runStart < minLength)
        {
            return false;
        }

        var endOfLine = FindLineEnd(content, pos);
        for (var j = pos; j < endOfLine; j++)
        {
            if (content[j] != ' ' && content[j] != '\t')
            {
                return false;
            }
        }

        lineEnd = endOfLine;
        return true;
    }

    private static int SkipUpToThreeSpaces(string content, int start)
    {
        var pos = start;
        var spaces = 0;
        while (pos < content.Length && content[pos] == ' ' && spaces < 3)
        {
            pos++;
            spaces++;
        }

        return pos;
    }

    private static int FindLineEnd(string content, int start)
    {
        var pos = start;
        while (pos < content.Length && content[pos] != '\r' && content[pos] != '\n')
        {
            pos++;
        }

        return pos;
    }

    private static int AppendNewlineIfPresent(string content, int lineEnd, StringBuilder result)
    {
        if (lineEnd < content.Length && content[lineEnd] == '\r')
        {
            result.Append('\r');
            lineEnd++;
        }

        if (lineEnd < content.Length && content[lineEnd] == '\n')
        {
            result.Append('\n');
            lineEnd++;
        }

        return lineEnd;
    }

    private static int FindMatchingBacktickRun(string content, int start, int targetCount)
    {
        var i = start;
        while (i < content.Length)
        {
            if (content[i] == '`')
            {
                var runStart = i;
                while (i < content.Length && content[i] == '`')
                {
                    i++;
                }

                if (i - runStart == targetCount)
                {
                    return runStart;
                }

                continue;
            }

            i++;
        }

        return -1;
    }

    private static void AppendPreservingNewlines(string content, int start, int end, StringBuilder result)
    {
        for (var i = start; i < end; i++)
        {
            var ch = content[i];
            result.Append(ch == '\r' || ch == '\n' ? ch : ' ');
        }
    }

    private static bool StartsWithAt(string content, int index, string value)
    {
        if (index + value.Length > content.Length)
        {
            return false;
        }

        return string.CompareOrdinal(content, index, value, 0, value.Length) == 0;
    }
}

enum GraphFamily
{
    SourceTree,
    ControlFlow,
}

enum GraphPartitionNodeRole
{
    Primary,
    Anchor,
}

static class GraphFamilyExtensions
{
    public static string GetDefaultRootTitle(this GraphFamily family) =>
        family switch
        {
            GraphFamily.SourceTree => "Source Tree Map",
            GraphFamily.ControlFlow => "Control Flow Map",
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, null),
        };

    public static string ToApiValue(this GraphFamily family) =>
        family switch
        {
            GraphFamily.SourceTree => "source-tree",
            GraphFamily.ControlFlow => "control-flow",
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, null),
        };
}

static class GraphPartitionNodeRoleExtensions
{
    public static string ToApiValue(this GraphPartitionNodeRole role) =>
        role switch
        {
            GraphPartitionNodeRole.Primary => "primary",
            GraphPartitionNodeRole.Anchor => "anchor",
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
        };
}

static class NoteFamilyClassifier
{
    public static IReadOnlySet<GraphFamily> Classify(NoteRecord note)
    {
        var annotated = FrontMatterGraphFamilyParser.TryParseFamilies(note.Content);
        if (annotated.Count > 0)
        {
            return annotated;
        }

        if (note.BaseName.Contains("Control Flow", StringComparison.OrdinalIgnoreCase))
        {
            return new HashSet<GraphFamily> { GraphFamily.ControlFlow };
        }

        return new HashSet<GraphFamily> { GraphFamily.SourceTree };
    }
}

static class FrontMatterGraphFamilyParser
{
    private static readonly string[] FamilyKeys =
    [
        "norn-family",
        "norn-families",
        "graph-family",
        "graph-families",
    ];

    public static IReadOnlySet<GraphFamily> TryParseFamilies(string content)
    {
        var result = new HashSet<GraphFamily>();
        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            return result;
        }

        var lines = content.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---")
        {
            return result;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim() == "---")
            {
                break;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            if (!FamilyKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(colon + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(value))
            {
                foreach (var family in ParseFamilyValues(value))
                {
                    result.Add(family);
                }
                continue;
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var nested = lines[j].Trim();
                if (nested == "---" || !nested.StartsWith("-", StringComparison.Ordinal))
                {
                    break;
                }

                foreach (var family in ParseFamilyValues(nested[1..].Trim()))
                {
                    result.Add(family);
                }
            }
        }

        return result;
    }

    private static IEnumerable<GraphFamily> ParseFamilyValues(string raw)
    {
        var normalized = raw
            .Trim()
            .Trim('[', ']');

        foreach (var token in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = token.Trim().Trim('"', '\'');
            if (cleaned.Equals("source-tree", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("source_tree", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("source tree", StringComparison.OrdinalIgnoreCase))
            {
                yield return GraphFamily.SourceTree;
            }
            else if (cleaned.Equals("control-flow", StringComparison.OrdinalIgnoreCase) ||
                     cleaned.Equals("control_flow", StringComparison.OrdinalIgnoreCase) ||
                     cleaned.Equals("control flow", StringComparison.OrdinalIgnoreCase))
            {
                yield return GraphFamily.ControlFlow;
            }
        }
    }
}

sealed class StringTupleComparer : IEqualityComparer<(string left, string right)>
{
    public static readonly StringTupleComparer Ordinal = new(StringComparer.Ordinal);
    public static readonly StringTupleComparer OrdinalIgnoreCase = new(StringComparer.OrdinalIgnoreCase);

    public static StringTupleComparer For(StringComparer comparer) =>
        ReferenceEquals(comparer, StringComparer.Ordinal) ? Ordinal :
        ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase) ? OrdinalIgnoreCase :
        new StringTupleComparer(comparer);

    private readonly StringComparer _comparer;

    private StringTupleComparer(StringComparer comparer)
    {
        _comparer = comparer;
    }

    public bool Equals((string left, string right) x, (string left, string right) y) =>
        _comparer.Equals(x.left, y.left) && _comparer.Equals(x.right, y.right);

    public int GetHashCode((string left, string right) obj) =>
        HashCode.Combine(_comparer.GetHashCode(obj.left), _comparer.GetHashCode(obj.right));
}

static class EnumerableExtensions
{
    public static IEnumerable<TSource> DistinctBy<TSource, TKey>(
        this IEnumerable<TSource> source,
        Func<TSource, TKey> keySelector,
        IEqualityComparer<TKey>? comparer = null)
    {
        var seen = new HashSet<TKey>(comparer);
        foreach (var item in source)
        {
            if (seen.Add(keySelector(item)))
            {
                yield return item;
            }
        }
    }

    public static TValue GetValueOrDefault<TKey, TValue>(
        this IReadOnlyDictionary<TKey, TValue> dictionary,
        TKey key,
        TValue fallback = default!)
        where TKey : notnull
    {
        return dictionary.TryGetValue(key, out var value) ? value : fallback;
    }
}
