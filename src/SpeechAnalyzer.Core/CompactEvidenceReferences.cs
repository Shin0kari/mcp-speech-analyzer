using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpeechAnalyzer.Core;

internal sealed class CompactEvidenceReferences
{
    internal const int Version = 17;
    private const string Format = "Override sourceSegmentId/fragmentId: use shown id in {s:id,f:[fragmentIds]} per evidence owner and {s:id,f:fragmentId} for quote. Group adjacent same-source refs in order. 0=whole. Use the shown id for retrievalRequest.segmentId. Find unseen sources by text/channel.";
    private static readonly string[] Owners = ["entries", "questionReferences", "interpretations"];
    private readonly Dictionary<Guid, string> bySource = [];
    private readonly Dictionary<string, Guid> eligibleAliases = new(StringComparer.Ordinal);

    internal CompactEvidenceReferences(Guid operation, IEnumerable<TranscriptSegment> segments,
        IReadOnlyList<OriginalRetrievalBatch> batches, long cutoff)
    {
        string scope = Convert.ToBase64String(operation.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var sources = segments.Concat(batches.SelectMany(batch => batch.Passages.Select(passage => passage.Segment))).ToArray();
        var eligible = FragmentEvidence.Permitted(sources, cutoff);
        foreach (var segment in sources)
        {
            if (bySource.ContainsKey(segment.Id)) continue;
            string alias = scope + "." + (bySource.Count + 1).ToString(CultureInfo.InvariantCulture);
            bySource.Add(segment.Id, alias);
            if (eligible.TryGetValue(segment.Id, out var source) && FragmentEvidence.IsAvailable(source, cutoff))
                eligibleAliases.Add(alias, segment.Id);
        }
    }

    internal string Alias(Guid source) => bySource[source];

    internal Guid Resolve(string? alias)
    {
        if (alias is null || !eligibleAliases.TryGetValue(alias, out var source))
            throw new InvalidDataException("Unknown, stale or ineligible source alias.");
        return source;
    }

    internal string EncodeInput(string canonicalPrompt)
    {
        var input = JsonNode.Parse(canonicalPrompt)!.AsObject();
        ReplaceIds(input["segments"]!.AsArray());
        if (input["suppliedOriginals"] is JsonArray batches)
            foreach (var batch in batches)
            {
                ReplaceIds(batch!["passages"]!.AsArray());
                var query = batch["query"]!;
                if (query["segmentId"] is { } source) query["segmentId"] = Alias(source.GetValue<Guid>());
            }
        input["evidenceRefs"] = Format;
        return input.ToJsonString(ModelPromptJson.Readable);
    }

    private void ReplaceIds(JsonArray segments)
    {
        foreach (var segment in segments)
            segment!["id"] = Alias(segment["id"]!.GetValue<Guid>());
    }

    internal static JsonElement Schema(JsonElement visibleSchema)
    {
        var schema = JsonNode.Parse(visibleSchema.GetRawText())!;
        var envelope = schema["properties"]!;
        var result = envelope["finalResult"]!["anyOf"]![0]!["properties"]!;
        envelope["retrievalRequest"]!["properties"]!["segmentId"]!.AsObject().Remove("format");
        foreach (string owner in Owners)
            result[owner]!["items"]!["properties"]!["evidence"]!["items"] = SelectionSchema(group: true);
        var quote = result["quote"]!;
        var single = SelectionSchema(group: false);
        quote["properties"] = single["properties"]!.DeepClone();
        quote["required"] = single["required"]!.DeepClone();
        return JsonSerializer.SerializeToElement(schema);
    }

    private static JsonObject SelectionSchema(bool group) => new()
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["properties"] = new JsonObject
        {
            ["s"] = new JsonObject { ["type"] = "string" },
            ["f"] = group
                ? new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } }
                : new JsonObject { ["type"] = "integer" }
        },
        ["required"] = new JsonArray("s", "f")
    };

    internal JsonElement ExpandResult(JsonElement result)
    {
        try { return ExpandSelections(result); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
        { throw new InvalidDataException("Invalid compact evidence result.", error); }
    }

    private JsonElement ExpandSelections(JsonElement result)
    {
        var data = JsonNode.Parse(result.GetRawText())!.AsObject();
        foreach (string property in Owners)
            foreach (var owner in data[property]!.AsArray())
            {
                var evidence = new JsonArray();
                foreach (var group in owner!["evidence"]!.AsArray())
                {
                    var source = SelectedSource(group);
                    var fragments = group!["f"]!.AsArray();
                    if (fragments.Count == 0 || evidence.Count + fragments.Count > 16)
                        throw new InvalidDataException("Evidence requires 1 to 16 selections in nonempty groups.");
                    foreach (var fragment in fragments)
                        evidence.Add(Canonical(source, fragment));
                }
                owner["evidence"] = evidence;
            }
        if (data["quote"] is { } quote)
            data["quote"] = Canonical(SelectedSource(quote), quote["f"]);
        return JsonSerializer.SerializeToElement(data);
    }

    private Guid SelectedSource(JsonNode? selection)
    {
        if (selection is not JsonObject group || group.Count != 2 || !group.ContainsKey("f") ||
            group["s"] is not JsonValue alias || !alias.TryGetValue<string>(out var value))
            throw new InvalidDataException("Expected a source alias and fragment selection.");
        return Resolve(value);
    }

    private static JsonObject Canonical(Guid source, JsonNode? fragment)
    {
        if (fragment is not JsonValue id || !id.TryGetValue<int>(out int number))
            throw new InvalidDataException("Expected an integer fragment ID.");
        return new() { ["sourceSegmentId"] = source.ToString(), ["fragmentId"] = number };
    }
}
