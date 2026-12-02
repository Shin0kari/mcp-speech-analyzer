using System.Collections.Concurrent;
using System.Text.Json;

namespace SpeechAnalyzer.Core;

// The application owns this host for one conversation. Registration is local-only.
public sealed class NotebookSourceHost : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, string> sources = new();
    private readonly ConcurrentDictionary<Guid, string> projects = new();
    private readonly LocalControlHost host;

    private sealed record Selection(Guid Id, string Path, bool Project);
    private readonly object registrationLock = new();
    private readonly string? registryFile;

    public static NotebookSourceHost OpenConversation(string conversationDirectory) =>
        new(null, Path.Combine(Path.GetFullPath(conversationDirectory), "selected-sources.json"));

    public Guid RegisterProject(string selectedDirectory) => Add(selectedDirectory, true);
    public Guid Register(string selectedFile) => Add(selectedFile, false);

    private Guid Add(string selectedPath, bool project)
    {
        string path = Path.GetFullPath(selectedPath);
        if (!project && (!ContextBundle.IsReadableSourceName(Path.GetFileName(path)) ||
            Path.GetFileName(path).Contains(':')))
            throw new ArgumentException("Select an eligible file.");
        var selection = new Selection(Guid.NewGuid(), path, project);
        lock (registrationLock)
        {
            if (registryFile != null)
            {
                var entries = projects.Select(x => new Selection(x.Key, x.Value, true))
                    .Concat(sources.Select(x => new Selection(x.Key, x.Value, false))).Append(selection);
                string temporary = registryFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, entries);
                        stream.Flush(true);
                    }
                    File.Move(temporary, registryFile, true);
                }
                finally { File.Delete(temporary); }
            }
            (project ? projects : sources)[selection.Id] = path;
        }
        return selection.Id;
    }
    private static async Task<object> InventoryAsync(string root, int? offset)
    {
        for (string? path = root; path != null; path = Path.GetDirectoryName(path))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked source directories are unavailable.");
        var pending = new Stack<string>();
        pending.Push(root);
        var paths = new List<string>();
        int examined = 0;
        int inaccessible = 0;
        bool limited = false;
        while (pending.TryPop(out var directory) && !limited)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++examined > 20_000) { limited = true; break; }
                    var flags = File.GetAttributes(entry);
                    if ((flags & FileAttributes.ReparsePoint) != 0) continue;
                    string name = Path.GetFileName(entry);
                    if ((flags & FileAttributes.Directory) != 0)
                    {
                        if (!ContextBundle.IsExcludedSourceDirectory(name)) pending.Push(entry);
                    }
                    else if (ContextBundle.IsReadableSourceName(name)) paths.Add(entry);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { inaccessible++; }
        }
        var ignored = await GitIgnoreFilter.FindIgnoredAsync(root, paths, CancellationToken.None);
        var eligible = paths.Where(path => !ignored.Contains(path)).ToArray();
        bool partial = limited || inaccessible > 0;
        if (offset is not int start) return new { count = eligible.Length, partial };
        var names = eligible.Select(path => Path.GetRelativePath(root, path))
            .Order(StringComparer.OrdinalIgnoreCase).Skip(start).Take(40).ToArray();
        return new { files = names, count = eligible.Length, partial };
    }
    internal sealed record MissingFile(string Name);
    private MissingFile? lastMissingFile;
    internal MissingFile? LastMissingFile => Volatile.Read(ref lastMissingFile);
    public string PipeName => host.PipeName;
    public Task Ready => host.Ready;

    public NotebookSourceHost(Action<string, string?, int>? observe = null) : this(observe, null) { }

    private NotebookSourceHost(Action<string, string?, int>? observe, string? registryFile)
    {
        this.registryFile = registryFile;
        if (registryFile != null && File.Exists(registryFile))
        {
            var entries = JsonSerializer.Deserialize<Selection[]>(File.ReadAllBytes(registryFile))
                ?? throw new InvalidDataException("Invalid source registry.");
            foreach (var entry in entries)
            {
                if (!Path.IsPathFullyQualified(entry.Path) || (!entry.Project &&
                    (!ContextBundle.IsReadableSourceName(Path.GetFileName(entry.Path)) || Path.GetFileName(entry.Path).Contains(':'))))
                    throw new InvalidDataException("Invalid source selection.");
                (entry.Project ? projects : sources).AddOrUpdate(entry.Id, entry.Path,
                    (_, _) => throw new InvalidDataException("Duplicate source selection."));
            }
        }
        host = new LocalControlHost(async (method, args) =>
        {
            object result;
            try { result = await ReadAsync(method, args); }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                if (args.TryGetProperty("sourceId", out var id) && id.TryGetGuid(out var key) &&
                    sources.TryGetValue(key, out var path))
                {
                    var missing = new MissingFile(Path.GetFileName(path));
                    Volatile.Write(ref lastMissingFile, missing);
                    throw new IOException($"Файл «{missing.Name}» недоступен: он отсутствует по выбранному пути.");
                }
                throw;
            }
            observe?.Invoke(method, args.TryGetProperty("relativePath", out var item) ? item.GetString() : null,
                JsonSerializer.SerializeToUtf8Bytes(new { ok = true, result }).Length + 1);
            return result;
        }, "sa-source-" + Guid.NewGuid().ToString("N"));

    }

    private async Task<object> ReadAsync(string method, JsonElement args)
    {
        if (method is not ("count_project_files" or "browse_project" or "read_notebook_output"))
            throw new ArgumentException("Unknown source operation.");
        var sourceId = args.GetProperty("sourceId").GetGuid();
        string? relativePath = args.TryGetProperty("relativePath", out var rp) ? rp.GetString() : null;
        int offset = args.TryGetProperty("offset", out var off) ? off.GetInt32() : 0;
        if (offset < 0) throw new ArgumentException("Invalid offset.");
        SelectedNotebook source;
        if (sources.TryGetValue(sourceId, out var selected))
        {
            if (relativePath != null || method == "count_project_files")
                throw new ArgumentException("This selection grants access to one file.");
            if (method == "browse_project")
                return await BrowseFileAsync(selected, offset, args.TryGetProperty("query", out var q) ? q.GetString() : null);
            source = new SelectedNotebook(selected);
        }
        else
        {
            if (!projects.TryGetValue(sourceId, out var project)) throw new ArgumentException("Unknown selected source.");
            if (method == "count_project_files" || (method == "browse_project" && relativePath == null))
                return await InventoryAsync(project, method == "browse_project" ? offset : null);
            string relative = relativePath ?? "";
            if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains(':'))
                throw new ArgumentException("Specify a project-relative notebook.");
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(part => part is "" or "." or ".." || part.TrimEnd(' ', '.') != part ||
                ContextBundle.IsExcludedSourceDirectory(part)) || !ContextBundle.IsReadableSourceName(parts[^1]))
                throw new ArgumentException("Ineligible source path.");
            string candidate = Path.Combine(project, Path.Combine(parts));
            var ignored = await GitIgnoreFilter.FindIgnoredAsync(project, new[] { candidate }, CancellationToken.None);
            if (ignored.Contains(candidate)) throw new ArgumentException("Ignored source.");
            if (method == "browse_project")
                return await BrowseFileAsync(candidate, offset, args.TryGetProperty("query", out var query) ? query.GetString() : null);
            source = new SelectedNotebook(candidate);
        }
        try
        {
            return await source.ReadOutputAsync(args.GetProperty("cellId").GetString()!,
                args.GetProperty("outputIndex").GetInt32(),
                args.TryGetProperty("availableRevision", out var revision) ? revision.GetString() : null);
        }
        catch (IOException error) when (error is not (FileNotFoundException or DirectoryNotFoundException)) { throw new IOException("Source or requested saved output unavailable."); }
        catch (UnauthorizedAccessException) { throw new IOException("Source access denied."); }
    }

    public ValueTask DisposeAsync() => host.DisposeAsync();

    private static async Task<object> BrowseFileAsync(string path, int offset, string? query)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are unavailable.");
        await using var stream = File.OpenRead(path);
        bool notebook = Path.GetExtension(path).Equals(".ipynb", StringComparison.OrdinalIgnoreCase);
        if (stream.Length > (notebook ? 16 * 1024 * 1024 : ContextBundle.MaxFileBytes))
            throw new IOException("Source exceeds the local read limit.");
        var rows = new List<object>();
        bool Matches(string text) => string.IsNullOrEmpty(query) || text.Contains(query, StringComparison.OrdinalIgnoreCase);
        static string Preview(string text) => text.Length <= 320 ? text : text[..320];
        int index = 0;
        if (notebook)
        {
            using var doc = await JsonDocument.ParseAsync(stream);
            foreach (var cell in doc.RootElement.GetProperty("cells").EnumerateArray())
            {
                int position = index++;
                if (position < offset) continue;
                string code = cell.TryGetProperty("source", out var src) ? Lines(src) : "";
                bool hasOutputs = cell.TryGetProperty("outputs", out var outputs);
                if (!Matches(code) && !(hasOutputs && outputs.EnumerateArray().Any(output =>
                    output.TryGetProperty("text", out var t) && Matches(Lines(t)) ||
                    output.TryGetProperty("data", out var d) && d.TryGetProperty("text/plain", out var v) && Matches(Lines(v))))) continue;
                rows.Add(new { position, cellId = cell.TryGetProperty("id", out var id) ? id.GetString() : null,
                    source = Preview(code), outputCount = hasOutputs ? outputs.GetArrayLength() : 0 });
                if (rows.Count == 20) break;
            }
        }
        else
        {
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync() is { } line)
            {
                int position = index++;
                if (position >= offset && Matches(line)) rows.Add(new { position, text = Preview(line) });
                if (rows.Count == 20) break;
            }
        }
        return new { rows, nextOffset = rows.Count == 20 ? (int?)index : null };
    }

    private static string Lines(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? string.Concat(value.EnumerateArray().Select(line => line.GetString())) : value.GetString() ?? "";
}


