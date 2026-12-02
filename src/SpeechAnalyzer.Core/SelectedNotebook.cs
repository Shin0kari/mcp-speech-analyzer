using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpeechAnalyzer.Core;

public sealed record NotebookEvidence(string CellId, string Revision, string? Text);

// An instance represents one operator-selected file. Tool arguments never supply a disk path.
public sealed class SelectedNotebook
{
    private readonly string path;
    private const int MaxNotebookBytes = 16 * 1024 * 1024;
    private const int MaxOutputBytes = 32 * 1024;

    public SelectedNotebook(string selectedPath)
    {
        path = Path.GetFullPath(selectedPath);
        string name = Path.GetFileName(path);
        if (!Path.GetExtension(name).Equals(".ipynb", StringComparison.OrdinalIgnoreCase) ||
            !ContextBundle.IsReadableSourceName(name) || name.Contains(':'))
            throw new ArgumentException("Select an eligible notebook.");
    }

    public async Task<NotebookEvidence> ReadOutputAsync(string cellId, int outputIndex,
        string? availableRevision = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(cellId) || outputIndex < 0)
            throw new ArgumentException("Specify a cell ID and a nonnegative output index.");
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked notebook paths are unavailable.");

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (stream.Length > MaxNotebookBytes) throw new IOException("Notebook exceeds the local read limit.");
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var cells = document.RootElement.GetProperty("cells").EnumerateArray();
        JsonElement? match = null;
        foreach (var cell in cells)
        {
            if (!cell.TryGetProperty("id", out var id) || id.GetString() != cellId) continue;
            if (match.HasValue) throw new InvalidDataException("Ambiguous notebook cell ID.");
            match = cell;
        }
        if (match is not { } selected || !selected.TryGetProperty("outputs", out var outputs) ||
            outputs.ValueKind != JsonValueKind.Array || outputIndex >= outputs.GetArrayLength())
            throw new InvalidDataException("Requested saved output is unavailable.");
        var output = outputs[outputIndex];
        if (!output.TryGetProperty("text", out var value) &&
            !(output.TryGetProperty("data", out var data) && data.TryGetProperty("text/plain", out value)))
            throw new InvalidDataException("Saved output has no plain text representation.");
        string text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Array => string.Concat(value.EnumerateArray().Select(line => line.GetString()
                ?? throw new InvalidDataException("Invalid notebook output line."))),
            _ => throw new InvalidDataException("Invalid notebook output text.")
        };
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxOutputBytes) throw new IOException("Selected output exceeds the delivery limit.");
        string revision = Convert.ToHexString(SHA256.HashData(bytes));
        return new(cellId, revision, revision == availableRevision ? null : text);
    }
}

