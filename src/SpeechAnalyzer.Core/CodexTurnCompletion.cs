using System.Text.Json;

namespace SpeechAnalyzer.Core;

internal sealed class CodexTurnCompletion(Action<string>? rejectTrial)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(string TurnId, string Method, JsonElement Parameters)> beforeReply = [];
    private readonly Dictionary<string, string> messages = new(StringComparer.Ordinal);
    private string? expectedTurnId;
    private string? errorDetail;
    private int bufferedCharacters;
    private volatile string? terminalStatus;

    public Task<string> Task => completion.Task;
    public string? TerminalStatus => terminalStatus;

    public void Bind(string turnId)
    {
        lock (gate)
        {
            expectedTurnId = turnId;
            foreach (var notification in beforeReply)
                if (notification.TurnId == turnId && !Task.IsCompleted)
                    Apply(notification.Method, notification.Parameters);
            beforeReply.Clear();
        }
    }

    public void Fail(Exception error) => completion.TrySetException(error);

    public void Observe(string method, JsonElement parameters)
    {
        if (method is not ("item/completed" or "turn/completed" or "error") &&
            (rejectTrial is null || method is not ("item/started" or "model/rerouted"))) return;
        string? turnId = method == "turn/completed" ? String(parameters.GetProperty("turn"), "id") : String(parameters, "turnId");
        if (string.IsNullOrEmpty(turnId)) return;
        lock (gate)
        {
            if (Task.IsCompleted) return;
            if (expectedTurnId is null)
            {
                bufferedCharacters += parameters.GetRawText().Length;
                if (beforeReply.Count == 512 || bufferedCharacters > 2_000_000)
                {
                    beforeReply.Clear();
                    Fail(new IOException("Слишком много уведомлений Codex до подтверждения хода."));
                }
                else beforeReply.Add((turnId, method, parameters.Clone()));
            }
            else if (expectedTurnId == turnId) Apply(method, parameters);
        }
    }

    private void Apply(string method, JsonElement parameters)
    {
        if (method == "model/rerouted")
            rejectTrial?.Invoke("Codex reported a model reroute.");
        if (method is "item/started" or "item/completed")
        {
            var item = parameters.GetProperty("item");
            string? type = String(item, "type");
            if (type is not ("agentMessage" or "userMessage" or "reasoning"))
                rejectTrial?.Invoke("Unexpected item in the guarded model turn.");
            if (method == "item/completed" && type == "agentMessage" && String(item, "id") is { } id)
                messages[id] = String(item, "text") ?? "";
        }
        if (method == "error" && parameters.TryGetProperty("willRetry", out var retry) && retry.ValueKind == JsonValueKind.False)
            errorDetail = ErrorMessage(parameters);
        if (method != "turn/completed") return;

        var turn = parameters.GetProperty("turn");
        string status = String(turn, "status") ?? "unknown";
        terminalStatus = status;
        if (status != "completed")
        {
            string? detail = ErrorMessage(turn) ?? errorDetail;
            Fail(new CodexRequestException($"Ход Codex завершился со статусом {status}. {detail}".TrimEnd()));
            return;
        }
        if (turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray())
                if (String(item, "type") == "agentMessage" && String(item, "id") is { } id)
                    messages[id] = String(item, "text") ?? "";
        completion.TrySetResult(string.Join("\n", messages.Values));
    }

    private static string? ErrorMessage(JsonElement element) =>
        element.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? String(error, "message") : null;

    private static string? String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
