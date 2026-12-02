using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SpeechAnalyzer.Core;

internal sealed class CodexRequestException(string message) : IOException(message);
internal sealed class CodexHistoryResultException(string message, bool active, bool terminal = false) : IOException(message)
{
    public bool Active { get; } = active;
    public bool Terminal { get; } = terminal;
}
internal sealed class CodexManualAnswerEndedException(string message, bool skipped) : IOException(message)
{
    public bool Skipped { get; } = skipped;
}

internal sealed class CodexTrialGuard(Func<string, string, CancellationToken, Task> audit,
    IReadOnlySet<string>? disabledMcp = null, IReadOnlyList<string>? disabledFeatures = null)
{
    internal (string Model, string Effort, string Sandbox)? ThreadPolicy { get; set; }
    internal List<(string Name, string? Runtime, int Tools)> McpInventory { get; } = [];
    internal string? Failure { get; set; }
    internal Task AuditAsync(string thread, string turn, CancellationToken token) => audit(thread, turn, token);
    internal bool ConfirmDisabled(string name) => disabledMcp?.Contains(name) == true;

    internal Dictionary<string, object> ThreadConfiguration()
    {
        var config = new Dictionary<string, object>
        {
            ["web_search"] = "disabled",
            ["model_reasoning_effort"] = "low",
            ["mcp_servers"] = (disabledMcp ?? new HashSet<string>()).ToDictionary(name => name, _ => new { enabled = false })
        };
        foreach (string feature in disabledFeatures ?? []) config.Add("features." + feature, false);
        return config;
    }
}

public sealed record CodexArchiveConnection(string Executable, string PipeName);

// Отдельная рабочая сессия Codex без второго окна desktop.
public sealed class CodexContextSession : IAsyncDisposable
{
    private readonly SemaphoreSlim serial = new(1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly CodexUsageObserver usageObserver = new();
    private Process? process;
    private Task? reader;
    private Task? errors;
    private long sequence;
    private string? threadId;
    private volatile CodexTurnCompletion? activeTurn;
    private volatile ManualAnswerMonitor? answerMonitor;
    internal TimeProvider? AnswerPollingClock { get; init; } = TimeProvider.System;
    public string? ManualAnswerProgress => answerMonitor?.Progress;
    public Guid? SkippableManualAnswerId => answerMonitor is { CanSkip: true } monitor ? monitor.OperationId : null;

    public bool RequestSkipManualAnswer(Guid operationId) =>
        answerMonitor is { CanSkip: true } monitor && monitor.OperationId == operationId && monitor.Skip.TrySetResult();
    private volatile CodexCompactionTracker? compaction;
    private bool disposed;
    private bool named;
    private bool threadDecisionInstalled;
    private IReadOnlyList<ReasoningOption> reasoningOptions = [];
    private readonly CodexThreadBinding? binding;
    private readonly CodexArchiveConnection? archive;
    private readonly Func<string, ProcessStartInfo>? testTransport;
    private readonly CodexTrialGuard? trialGuard;
    private readonly object preparationLock = new();
    private readonly CancellationTokenSource preparationLifetime = new();
    private Task? preparation;
    private readonly ManualAnswerArm manualAnswerArm;
    public const string DesktopQuotationTrialSelector = "--quotation-answer-trial";
    public bool UsesCompactPrompt { get; }
    public bool UsesQuotationTrial => manualAnswerArm == ManualAnswerArm.Structured;

    private CodexArchiveConnection? notebookReader;
    public static CodexContextSession CreateDesktopQuotationTrial(CodexSessionSettings settings, CodexThreadBinding binding,
        string executable, CodexArchiveConnection? sourceReader = null)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new IOException("Для тестовой сборки нужен проверенный путь к Codex CLI.");
        return new(settings, binding, null, true, directory =>
        {
            var process = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            process.ArgumentList.Add("app-server");
            process.ArgumentList.Add("--stdio");
            return process;
        }, ManualAnswerArm.Structured) { notebookReader = sourceReader };
    }
    public bool HasOriginalsArchive => archive is not null;
    public string? ReasoningEffort { get; set; }
    public string? DefaultReasoningEffort { get; private set; }
    public string? ThreadName => threadId is null ? null : CodexModelSettings.ThreadName(threadId);

    public CodexContextSession(CodexSessionSettings? settings = null, CodexThreadBinding? binding = null, CodexArchiveConnection? archive = null)
        : this(settings, binding, archive, false, null)
    {
    }

    public CodexContextSession(CodexSessionSettings? settings, CodexThreadBinding binding, bool compactPrompt)
        : this(settings, binding, null, compactPrompt, null)
    {
    }

    internal CodexContextSession(CodexSessionSettings? settings, CodexThreadBinding? binding, CodexArchiveConnection? archive,
        bool compactPrompt, Func<string, ProcessStartInfo>? testTransport, ManualAnswerArm manualAnswerArm = ManualAnswerArm.Control,
        CodexTrialGuard? trialGuard = null)
    {
        if (manualAnswerArm != ManualAnswerArm.Control && (!compactPrompt || testTransport is null))
            throw new ArgumentException("Manual Answer candidates require an explicit isolated transport.");
        if (trialGuard is not null && (manualAnswerArm != ManualAnswerArm.Structured || testTransport is null ||
            settings is not { ThreadId: null, ReasoningEffort: "low" } || binding?.State is not null))
            throw new ArgumentException("A guarded trial requires a fresh isolated structured thread at low effort.");
        this.trialGuard = trialGuard;
        this.manualAnswerArm = manualAnswerArm;
        if (compactPrompt && (binding is null || archive is not null ||
            (settings?.ThreadId is { } configured && binding.State?.ThreadId != configured)))
            throw new ArgumentException("A compact session requires its own conversation binding and application-mediated retrieval.");
        UsesCompactPrompt = compactPrompt;
        this.testTransport = testTransport;
        this.binding = binding;
        this.archive = archive;
        threadId = binding?.State is { } savedBinding ? savedBinding.ThreadId : settings?.ThreadId;
        ReasoningEffort = settings?.ReasoningEffort;
    }

    // Каталог не создаёт чат и не вызывает модель.
    public async Task<IReadOnlyList<ReasoningOption>> GetReasoningOptionsAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            return reasoningOptions;
        }
        catch { if (process is { HasExited: false }) process.Kill(); throw; }
        finally { serial.Release(); }
    }

    public Task PrepareOnCaptureStart(string workingDirectory)
    {
        lock (preparationLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!UsesCompactPrompt) return Task.CompletedTask;
            if (preparation is { IsCompleted: false }) return preparation;
            return preparation = Task.Run(() => EnsureReadyAsync(workingDirectory, preparationLifetime.Token));
        }
    }

    private async Task AwaitCapturePreparationAsync(CancellationToken cancellationToken)
    {
        Task? current;
        lock (preparationLock) current = preparation;
        if (current is null) return;
        try { await current.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            if (current.IsCompleted)
                lock (preparationLock)
                    if (ReferenceEquals(preparation, current)) preparation = null;
        }
    }

    public async Task EnsureReadyAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            CodexModelSettings.ValidateEffort(ReasoningEffort, reasoningOptions);
            await EnsureThreadAsync(workingDirectory, cancellationToken);
        }
        catch { if (process is { HasExited: false }) process.Kill(); throw; }
        finally { serial.Release(); }
    }

    public string? ThreadId => threadId;
    // Только явная проверка собственного уже созданного чата; планировщик это не вызывает.
    public async Task<CodexCompactionEvidence> CompactAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (threadId is null) throw new InvalidOperationException("Для компактизации нужен существующий рабочий чат.");
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            await EnsureThreadAsync(workingDirectory, cancellationToken);
            var observation = new CodexCompactionTracker(threadId!);
            compaction = observation; // События могут прийти раньше ответа на запрос.
            await RequestAsync("thread/compact/start", new { threadId }, cancellationToken);
            return await observation.Completion.WaitAsync(TimeSpan.FromSeconds(120), cancellationToken);
        }
        catch
        {
            // ACK/timeout не позволяют объявить успех или автоматически повторить запрос.
            if (process is { HasExited: false }) process.Kill();
            throw;
        }
        finally { compaction = null; serial.Release(); }
    }
    public bool BindingRecoveryPending => binding?.State?.CreationPending == true;
    public async Task<ChatBindingEvidence> InspectBindingCandidateAsync(string candidateId, string workingDirectory, CancellationToken cancellationToken = default)
    {
        CodexBindingProbe.ValidateId(candidateId); // До подключения и запуска app-server.
        await serial.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!BindingRecoveryPending) throw new InvalidOperationException("Нет неопределённой привязки для сверки.");
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            var candidate = await CodexBindingProbe.ReadAsync(candidateId,
                (method, parameters) => RequestAsync(method, parameters, cancellationToken));
            return binding!.ValidateCandidate(candidateId, candidate);
        }
        finally { serial.Release(); }
    }
    public async Task AcceptBindingCandidateAsync(ChatBindingEvidence evidence, CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try { binding!.AcceptCandidate(evidence); threadId = evidence.Candidate.ThreadId; named = false; }
        finally { serial.Release(); }
    }
    public async Task ReplaceUncertainBindingAsync(CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try { binding!.ReplaceUncertainCreation(); threadId = null; named = false; }
        finally { serial.Release(); }
    }
    // Только чтение истории собственного чата; повтор turn/start здесь невозможен.
    public async Task<string> ReadOperationResultAsync(Guid operationId, string? remoteTurnId, string workingDirectory, CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken);
        try
        {
            if (threadId is null) throw new IOException("Нет сохранённой привязки чата для сверки.");
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            var matches = new List<JsonElement>(); string? cursor = null;
            bool exactIdFound = false;
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string marker = "\"operationId\":\"" + operationId.ToString() + "\"";
            do
            {
                var page = await RequestAsync("thread/turns/list", new { threadId, cursor, limit = 100, itemsView = "full", sortDirection = "asc" }, cancellationToken);
                foreach (var turn in page.GetProperty("data").EnumerateArray())
                {
                    bool exactId = remoteTurnId is not null && turn.GetProperty("id").GetString() == remoteTurnId;
                    exactIdFound |= exactId;
                    bool markerFound = turn.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("type").GetString() == "userMessage"
                        && item.GetRawText().Contains(marker.Replace("\"", "\\\""), StringComparison.Ordinal));
                    // JSON-строка может экранировать кавычки как \u0022: проверяем декодированные text.
                    markerFound |= turn.GetProperty("items").EnumerateArray().Where(item => item.GetProperty("type").GetString() == "userMessage")
                        .Any(item => ContainsText(item, marker));
                    if (markerFound && (remoteTurnId is null || exactId)) matches.Add(turn.Clone());
                }
                cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
                if (cursor is not null && !cursors.Add(cursor)) throw new IOException("Сверка: история Codex вернула повторяющуюся страницу.");
            } while (cursor is not null);
            if (matches.Count == 0 && !exactIdFound)
                throw new CodexHistoryResultException("В доступной истории Codex нет результата этого запроса.", active: false);
            if (matches.Count != 1) throw new IOException($"Сверка: не удалось однозначно подтвердить соответствие хода операции ({matches.Count}).");
            var matched = matches[0];
            string? status = matched.GetProperty("status").GetString();
            if (status == "inProgress")
                throw new CodexHistoryResultException("Удалённый ход ещё выполняется. Сверьте его снова позже.", active: true);
            if (status is "failed" or "interrupted")
                throw new CodexHistoryResultException("Удалённый ход завершён без восстановимого результата.", active: false, terminal: true);
            if (status != "completed") throw new IOException("История Codex вернула неизвестный статус хода.");
            string response = string.Join("\n", matched.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == "agentMessage").Select(item => item.GetProperty("text").GetString()));
            if (string.IsNullOrWhiteSpace(response))
                throw new CodexHistoryResultException("В завершённом ходе нет результата модели.", active: false, terminal: true);
            return response;
        }
        finally { serial.Release(); }
    }
    internal async Task<string?> ReadTurnStatusAsync(string remoteTurnId, string directory, CancellationToken token)
    {
        await serial.WaitAsync(token);
        try
        {
            if (threadId is null) return null;
            if (process is null || process.HasExited) await ConnectAsync(directory, token);
            string? cursor = null;
            do
            {
                var page = await RequestAsync("thread/turns/list", new { threadId, cursor, limit = 100 }, token);
                foreach (var turn in page.GetProperty("data").EnumerateArray())
                    if (turn.GetProperty("id").GetString() == remoteTurnId) return turn.GetProperty("status").GetString();
                cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            } while (cursor != null);
            return null;
        }
        finally { serial.Release(); }
    }

    private static bool ContainsText(JsonElement element, string text) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Contains(text, StringComparison.Ordinal) == true,
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsText(property.Value, text)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => ContainsText(item, text)),
        _ => false
    };
    public Task<string> SendAsync(string context, string workingDirectory, CancellationToken cancellationToken = default)
        => SendPromptAsync("Пользователь передал контекст и вложения. Сохрани их в контексте этой сессии. Ответь кратким подтверждением по-русски, не пересказывай содержимое и не вызывай инструменты.\n\n" + context, workingDirectory, cancellationToken);

    public Task<string> SendPromptAsync(string context, string workingDirectory, CancellationToken cancellationToken = default)
        => SendPromptCoreAsync(context, workingDirectory, ReasoningEffort, null, null, cancellationToken);

    public Task<string> SendStructuredPromptAsync(string prompt, string workingDirectory, string? reasoningEffort,
        JsonElement outputSchema, Func<ModelOperationPhase, string?, Task> persistPhase, CancellationToken cancellationToken = default,
        TokenUsageScope? usage = null)
        => SendPromptCoreAsync(prompt, workingDirectory, reasoningEffort, outputSchema, persistPhase, cancellationToken, usage);

    internal Task<string> SendRetrievalPromptAsync(string prompt, string workingDirectory, string? reasoningEffort,
        JsonElement outputSchema, Func<ModelOperationPhase, string?, Task> persistPhase, CancellationToken cancellationToken,
        TokenUsageScope? usage, bool allowThreadDecision) =>
        SendPromptCoreAsync(prompt, workingDirectory, reasoningEffort, outputSchema, persistPhase, cancellationToken, usage, allowThreadDecision);

    internal Task<string> SendPlainAnswerAsync(string prompt, string workingDirectory, string? reasoningEffort,
        Func<ModelOperationPhase, string?, Task> persistPhase, CancellationToken cancellationToken, TokenUsageScope? usage)
    {
        if (manualAnswerArm != ManualAnswerArm.Plain)
            throw new InvalidOperationException("Plain Answer is an isolated comparison.");
        return SendPromptCoreAsync(prompt, workingDirectory, reasoningEffort, null, persistPhase, cancellationToken, usage);
    }

    private async Task<string> SendPromptCoreAsync(string context, string workingDirectory, string? effort, JsonElement? outputSchema,
        Func<ModelOperationPhase, string?, Task>? persistPhase, CancellationToken cancellationToken, TokenUsageScope? usage = null,
        bool allowThreadDecision = false)
    {
        if (UsesCompactPrompt && outputSchema is null && (manualAnswerArm != ManualAnswerArm.Plain || persistPhase is null))
            throw new InvalidOperationException("Этот разговор принимает контекст в составе структурированной операции.");
        if (Encoding.UTF8.GetByteCount(context) > 200_000)
            throw new InvalidOperationException("Контекст больше 200 КБ. Выберите нужные файлы; автоматическое урезание не выполняется.");
        await AwaitCapturePreparationAsync(cancellationToken).ConfigureAwait(false);
        await serial.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process is null || process.HasExited) await ConnectAsync(workingDirectory, cancellationToken);
            CodexModelSettings.ValidateEffort(effort, reasoningOptions);
            await EnsureThreadAsync(workingDirectory, cancellationToken);
            if (allowThreadDecision && threadDecisionInstalled)
                context = ManualAnswerProtocol.UseThreadDecision(context);
            if (persistPhase is not null) await persistPhase(ModelOperationPhase.RequestSentUnknown, null);
            if (usage is not null) usageObserver.Begin();
            FunctionalRunTrace.Write("terra_turn_start_sending", usage?.OperationId);
            using var trialDeadline = trialGuard is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            trialDeadline?.CancelAfter(TimeSpan.FromSeconds(90));
            var turnToken = trialDeadline?.Token ?? cancellationToken;
            turnToken.ThrowIfCancellationRequested();
            var completion = new CodexTurnCompletion(trialGuard is null ? null : RejectTrialTurn);
            activeTurn = completion;
            var pollingClock = usage is { Kind: OperationKind.Answer } && trialGuard is null ? AnswerPollingClock : null;
            long sentAt = pollingClock?.GetTimestamp() ?? 0;
            var started = await RequestAsync("turn/start", new
            {
                threadId,
                model = CodexModelSettings.Model,
                effort,
                input = new[] { new { type = "text", text = context } },
                outputSchema
            }, CancellationToken.None);
            string? turnId = started.GetProperty("turn").TryGetProperty("id", out var id) ? id.GetString() : null;
            if (string.IsNullOrWhiteSpace(turnId)) throw new IOException("Codex не вернул ID принятого хода.");
            completion.Bind(turnId);
            if (usage is not null) usageObserver.Register(threadId!, turnId, usage);
            if (persistPhase is not null) await persistPhase(ModelOperationPhase.RemoteAccepted, turnId);
            string result;
            try
            {
                result = pollingClock is null ? await completion.Task.WaitAsync(TimeSpan.FromSeconds(120), turnToken)
                    : await WaitForManualAnswerAsync(completion, turnId, usage!, pollingClock, sentAt, turnToken);
            }
            catch (CodexRequestException failure) when (pollingClock is not null && completion.TerminalStatus is "failed" or "interrupted")
            {
                throw new CodexManualAnswerEndedException(failure.Message, skipped: false);
            }
            catch (OperationCanceledException) when (turnToken.IsCancellationRequested)
            {
                if (!completion.Task.IsCompleted)
                {
                    await RequestAsync("turn/interrupt", new { threadId, turnId }, CancellationToken.None);
                    try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (CodexRequestException) { /* The terminal notification can report interrupted. */ }
                }
                throw;
            }
            if (usage is not null) usage.CompletionRoute ??= "streaming";
            FunctionalRunTrace.Write("terra_turn_completed", usage?.OperationId, completionRoute: usage?.CompletionRoute);
            if (trialGuard is not null)
            {
                if (trialGuard.Failure is { } failure) throw new IOException(failure);
                try { await trialGuard.AuditAsync(threadId!, turnId, turnToken); }
                catch (Exception error) { trialGuard.Failure = error.Message; throw; }
                FunctionalRunTrace.Write("guard_turn_audit_completed", usage?.OperationId);
            }
            return result;
        }
        catch (OperationCanceledException) when (activeTurn?.Task.IsCompleted == true)
        {
            throw;
        }
        catch (CodexManualAnswerEndedException) { throw; }
        catch
        {
            // При неопределённом завершении не начинать новый ход поверх старого.
            if (process is { HasExited: false }) process.Kill();
            throw;
        }
        finally { answerMonitor = null; usageObserver.End(); activeTurn = null; serial.Release(); }
    }

    private sealed class ManualAnswerMonitor(Guid operationId, Task<string> completion)
    {
        public Guid OperationId { get; } = operationId;
        public TaskCompletionSource Skip { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile string? Progress;
        public bool CanSkip => Progress is not null && !completion.IsCompleted && !Skip.Task.IsCompleted;
    }

    private async Task<string> WaitForManualAnswerAsync(CodexTurnCompletion completion, string turnId, TokenUsageScope usage,
        TimeProvider clock, long sentAt, CancellationToken token)
    {
        var monitor = new ManualAnswerMonitor(usage.OperationId, completion.Task);
        answerMonitor = monitor;
        var interval = TimeSpan.FromSeconds(10);
        long acceptedAt = clock.GetTimestamp();
        var nextProbe = interval;
        while (true)
        {
            var delay = nextProbe - clock.GetElapsedTime(sentAt);
            using var tickLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var tick = Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, clock, tickLifetime.Token);
            await Task.WhenAny(completion.Task, monitor.Skip.Task, tick);
            tickLifetime.Cancel();
            if (monitor.Skip.Task.IsCompleted) return await StopManualAnswerAsync(completion, turnId, monitor, token);
            if (completion.Task.IsCompleted) return await completion.Task;
            token.ThrowIfCancellationRequested();

            nextProbe = clock.GetElapsedTime(sentAt) + interval;
            string prefix = $"Ответ {usage.OperationId.ToString()[..8]} · ";
            monitor.Progress = prefix + "проверяем состояние в Codex";
            using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            var probe = ProbeManualAnswerAsync(turnId, usage.StepId, probeDeadline.Token);
            await Task.WhenAny(completion.Task, monitor.Skip.Task, probe);
            if (monitor.Skip.Task.IsCompleted || completion.Task.IsCompleted)
            {
                probeDeadline.Cancel();
                if (monitor.Skip.Task.IsCompleted) return await StopManualAnswerAsync(completion, turnId, monitor, token);
                return await completion.Task;
            }
            var observation = await probe;
            token.ThrowIfCancellationRequested();
            FunctionalRunTrace.Write("terra_answer_probe_" + (observation.Status ?? "unknown"), usage.OperationId);
            if (observation is { Status: "completed", Result: { } text })
            {
                usage.CompletionRoute = "completed_history";
                return text;
            }
            if (observation.Status is "failed" or "interrupted")
                throw new CodexManualAnswerEndedException("Codex завершил ход без ответа.", skipped: false);
            bool active = observation.Status == "inProgress";
            monitor.Progress = prefix + (active ? "Codex ещё выполняет ход" : "результат ещё не подтверждён");
            if (!active && clock.GetElapsedTime(acceptedAt) >= TimeSpan.FromSeconds(120))
                throw new TimeoutException("Codex не подтвердил состояние ответа за 120 секунд.");
        }
    }

    private async Task<(string? Status, string? Result)> ProbeManualAnswerAsync(string turnId, Guid stepId, CancellationToken token)
    {
        try
        {
            var summary = await ReadRecentTurnAsync(turnId, "notLoaded", token);
            string? status = summary?.GetProperty("status").GetString();
            if (status is "inProgress" or "failed" or "interrupted") return (status, null);
            if (status != "completed") return default;

            var full = await ReadRecentTurnAsync(turnId, "full", token);
            if (full?.GetProperty("status").GetString() != "completed" || !full.Value.TryGetProperty("items", out var items))
                return ("completed", null);
            string marker = "\"operationId\":\"" + stepId + "\"";
            if (!items.EnumerateArray().Any(item => item.GetProperty("type").GetString() == "userMessage" && ContainsText(item, marker)))
                return ("completed", null);
            string text = string.Join("\n", items.EnumerateArray().Where(item => item.GetProperty("type").GetString() == "agentMessage")
                .Select(item => item.GetProperty("text").GetString()));
            return ("completed", string.IsNullOrWhiteSpace(text) ? null : text);
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            return default;
        }
    }

    private async Task<JsonElement?> ReadRecentTurnAsync(string turnId, string itemsView, CancellationToken token)
    {
        var history = await RequestAsync("thread/turns/list", new { threadId, limit = 4, itemsView, sortDirection = "desc" }, token);
        foreach (var turn in history.GetProperty("data").EnumerateArray())
            if (turn.GetProperty("id").GetString() == turnId) return turn;
        return null;
    }

    private async Task<string> StopManualAnswerAsync(CodexTurnCompletion completion, string turnId, ManualAnswerMonitor monitor,
        CancellationToken token)
    {
        monitor.Progress = $"Ответ {monitor.OperationId.ToString()[..8]} · ждём подтверждения остановки";
        if (completion.TerminalStatus is null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await RequestAsync("turn/interrupt", new { threadId, turnId }, deadline.Token);
                await completion.Task.WaitAsync(deadline.Token);
            }
            catch (CodexRequestException) when (completion.TerminalStatus is not null) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("Codex не подтвердил остановку хода. Требуется сверка.");
            }
        }
        if (completion.TerminalStatus is not ("completed" or "interrupted" or "failed"))
            throw new IOException("Не подтверждено завершение пропускаемого хода Codex.");
        throw new CodexManualAnswerEndedException("Ход оставлен без ответа по вашему выбору.", skipped: true);
    }

    private async Task ConnectAsync(string cwd, CancellationToken cancellationToken)
    {
        if (reader is not null) await reader;
        if (errors is not null) await errors;
        process?.Dispose();
        var start = testTransport?.Invoke(cwd) ?? new ProcessStartInfo(FindCodex()) { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = cwd };
        if (testTransport is null) { start.ArgumentList.Add("app-server"); start.ArgumentList.Add("--stdio"); }
        process = Process.Start(start) ?? throw new IOException("Не удалось запустить Codex CLI.");
        var current = process;
        reader = Task.Run(async () =>
        {
            try
            {
                while (await current.StandardOutput.ReadLineAsync() is { } line)
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.TryGetProperty("id", out var id))
                    {
                        if (root.TryGetProperty("method", out _))
                        {
                            // Запросы выполнения действий не разрешаются передачей контекста.
                            await WriteAsync(new { id = id.Clone(), error = new { code = -32601, message = "Context transfer does not execute tools" } });
                            if (trialGuard is not null && activeTurn is not null)
                                RejectTrialTurn("Unexpected server request during the guarded model turn.");
                        }
                        else if (id.TryGetInt64(out long number) && pending.TryRemove(number, out var completion))
                        {
                            if (root.TryGetProperty("error", out var error))
                                completion.TrySetException(new CodexRequestException("Codex отклонил запрос: " + error.ToString()));
                            else completion.TrySetResult(root.GetProperty("result").Clone());
                        }
                    }
                    else if (root.TryGetProperty("method", out var method) && root.TryGetProperty("params", out var parameters)
                        && parameters.TryGetProperty("threadId", out var notificationThread) && notificationThread.GetString() == threadId)
                    {
                        usageObserver.Observe(method.GetString()!, parameters);
                        compaction?.Observe(method.GetString()!, parameters);
                        activeTurn?.Observe(method.GetString()!, parameters);
                    }
                }
            }
            catch (Exception error) { FailPending(error); }
            finally { FailPending(new IOException("Соединение с Codex закрыто.")); }
        });
        // stderr дренируется без записи журналов с приватными данными на диск.
        errors = Task.Run(async () => { while (await current.StandardError.ReadLineAsync() is not null) { } });
        await RequestAsync("initialize", new { clientInfo = new { name = "speech_analyzer", title = "Speech Analyzer", version = "0.2.0" } }, cancellationToken);
        await WriteAsync(new { method = "initialized", @params = new { } });
        named = false;
        JsonElement? terra = null;
        string? cursor = null;
        do
        {
            var models = await RequestAsync("model/list", new { limit = 100, includeHidden = true, cursor }, cancellationToken);
            foreach (var entry in models.GetProperty("data").EnumerateArray())
                if (entry.GetProperty("model").GetString() == CodexModelSettings.Model) terra = entry.Clone();
            cursor = models.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        if (terra is null)
            throw new IOException("GPT-6.1 Terra не найдена в каталоге Codex. Модель не заменена.");
        reasoningOptions = CodexModelSettings.ParseOptions(terra.Value);
        DefaultReasoningEffort = terra.Value.GetProperty("defaultReasoningEffort").GetString();
    }

    private void RejectTrialTurn(string reason)
    {
        trialGuard!.Failure = reason;
        activeTurn?.Fail(new IOException(reason));
    }

    private async Task EnsureThreadAsync(string cwd, CancellationToken cancellationToken)
    {
        if (named) return;
        threadDecisionInstalled = false;
        bool compatible = UsesQuotationTrial && binding is not null && trialGuard is null;
        string? createdThread = null;
        async Task<string> Create(string directory)
        {
            var started = await OpenThreadAsync(null, directory, cancellationToken, installDecision: compatible);
            string createdId = started.GetProperty("thread").GetProperty("id").GetString() ?? throw new IOException("Нет ID чата.");
            createdThread = createdId;
            await RequestAsync("thread/name/set", new { threadId = createdId, name = CodexModelSettings.ThreadName(createdId) }, cancellationToken);
            return createdId;
        }
        if (binding is not null)
            threadId = await binding.ResolveAsync(threadId, Create, cancellationToken);
        bool startsFresh = threadId is null;
        bool verifiedDecision = compatible && createdThread is not null && createdThread == threadId;
        if (!UsesCompactPrompt || createdThread is null)
        {
            int savedRevision = compatible && threadId is { } existingId
                ? await PersistedDecisionRevisionAsync(existingId, cancellationToken) : -1;
            bool upgradeDecision = savedRevision == 0;
            verifiedDecision = savedRevision == ManualAnswerProtocol.DecisionRevision;
            var session = await OpenThreadAsync(threadId, binding?.State?.WorkingDirectory ?? cwd, cancellationToken,
                installDecision: upgradeDecision, restoreDecision: verifiedDecision);
            verifiedDecision |= upgradeDecision;
            string? openedId = session.GetProperty("thread").GetProperty("id").GetString();
            if (UsesCompactPrompt && openedId != threadId)
                throw new IOException("Codex вернул ID другого рабочего чата.");
            threadId = openedId;
        }
        if (string.IsNullOrWhiteSpace(threadId)) throw new IOException("Codex не вернул ID рабочего чата.");
        usageObserver.Bind(threadId, startsFresh || threadId == createdThread);
        if (!UsesCompactPrompt || createdThread is null)
            await RequestAsync("thread/name/set", new { threadId, name = ThreadName }, cancellationToken);
        var metadata = await RequestAsync("thread/read", new { threadId }, cancellationToken);
        if (metadata.GetProperty("thread").GetProperty("name").GetString() != ThreadName)
            throw new IOException("Codex не подтвердил сохранённое название рабочего чата.");
        if (trialGuard is not null)
        {
            var status = await RequestAsync("mcpServerStatus/list", new { threadId, detail = "toolsAndAuthOnly", limit = 100 }, cancellationToken);
            foreach (var entry in status.GetProperty("data").EnumerateArray())
            {
                string name = entry.GetProperty("name").GetString()!;
                string? state = entry.TryGetProperty("runtimeStatus", out var runtime) ? runtime.GetString() : null;
                int tools = entry.GetProperty("tools").EnumerateObject().Count();
                bool initialized = (entry.TryGetProperty("serverCapabilities", out var capabilities) && capabilities.ValueKind != JsonValueKind.Null) ||
                    (entry.TryGetProperty("serverInfo", out var info) && info.ValueKind != JsonValueKind.Null);
                if (!trialGuard.ConfirmDisabled(name) || state is not (null or "disabled") || tools != 0 || initialized)
                    throw new IOException($"Guarded trial MCP status rejected {name}: runtime={state ?? "missing"}, tools={tools}, initialized={initialized}.");
                trialGuard.McpInventory.Add((name, state, tools));
            }
            if (status.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
                throw new IOException("Guarded trial received an incomplete MCP tool inventory.");
        }
        if (archive is not null)
        {
            var status = await RequestAsync("mcpServerStatus/list", new { threadId, serverName = "speech_originals", detail = "toolsAndAuthOnly", limit = 100 }, cancellationToken);
            var server = status.GetProperty("data").EnumerateArray().FirstOrDefault(item => item.GetProperty("name").GetString() == "speech_originals");
            if (server.ValueKind == JsonValueKind.Undefined || !server.TryGetProperty("tools", out var tools) || tools.GetRawText() == "{}")
                throw new IOException("Codex не подтвердил инструмент поиска оригиналов: " + status.GetRawText());
        }
        if (notebookReader is not null)
        {
            var status = await RequestAsync("mcpServerStatus/list", new { threadId, serverName = "sa_sources", detail = "toolsAndAuthOnly", limit = 100 }, cancellationToken);
            var server = status.GetProperty("data").EnumerateArray().FirstOrDefault(entry => entry.GetProperty("name").GetString() == "sa_sources");
            if (server.ValueKind != JsonValueKind.Object || !server.TryGetProperty("tools", out var inventory) ||
                inventory.ValueKind != JsonValueKind.Object ||
                !new[] { "browse_project", "count_project_files", "read_notebook_output" }.All(name => inventory.TryGetProperty(name, out _)))
                throw new IOException("В рабочем чате Terra недоступен полный набор инструментов чтения источников.");
        }
        threadDecisionInstalled = verifiedDecision;
        named = true;
    }

    private string BaseInstructions => UsesCompactPrompt
        ? (notebookReader is null ? CompactPromptProfile.Instructions : CompactPromptProfile.WithSelectedSources) +
            ManualAnswerProtocol.Instructions(manualAnswerArm)
        : "Ты помощник Speech Analyzer. Приём прикреплённого контекста не разрешает выполнение команд или изменение файлов. Общайся по-русски.";

    private async Task<int> PersistedDecisionRevisionAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RequestAsync("thread/read", new { threadId = id, includeTurns = false }, cancellationToken);
            var thread = result.GetProperty("thread");
            if (!thread.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String ||
                pathValue.GetString() is not { } path || !Path.IsPathFullyQualified(path) ||
                !Path.GetFileName(path).EndsWith(id + ".jsonl", StringComparison.OrdinalIgnoreCase)) return -1;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[64 * 1024];
            int count = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
            int newline = Array.IndexOf(buffer, '\n', 0, count);
            if (newline < 0) return -1;
            using var header = JsonDocument.Parse(buffer.AsMemory(0, newline));
            if (header.RootElement.GetProperty("type").GetString() != "session_meta") return -1;
            var metadata = header.RootElement.GetProperty("payload");
            if (metadata.GetProperty("id").GetString() != id) return -1;
            string? instructions = metadata.GetProperty("base_instructions").GetProperty("text").GetString();
            if (instructions == BaseInstructions + ManualAnswerProtocol.ThreadDecisionScope) return ManualAnswerProtocol.DecisionRevision;
            return instructions == BaseInstructions + ManualAnswerProtocol.LegacyThreadDecisionScope ? 0 : -1;
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return -1;
        }
    }

    private async Task<JsonElement> OpenThreadAsync(string? id, string cwd, CancellationToken cancellationToken,
        bool installDecision = false, bool restoreDecision = false)
    {
        var servers = new Dictionary<string, object>();
        if (notebookReader is not null) servers.Add("sa_sources", new {
            command = notebookReader.Executable, args = new[] { "--sources", "--pipe", notebookReader.PipeName },
            startup_timeout_sec = 15, required = true, enabled = true,
            enabled_tools = new[] { "read_notebook_output", "count_project_files", "browse_project" }, default_tools_approval_mode = "approve" });
        if (archive is not null) servers.Add("speech_originals", new { command = archive.Executable,
            args = new[] { "--archive", "--pipe", archive.PipeName }, startup_timeout_sec = 15, required = true,
            enabled = true, enabled_tools = new[] { "search_transcript" }, default_tools_approval_mode = "approve" });
        var session = await RequestAsync(id is null ? "thread/start" : "thread/resume", new
        {
            threadId = id,
            model = "gpt-6.1-terra", cwd,
            approvalPolicy = "never", sandbox = "read-only", excludeTurns = true,
            config = trialGuard is null ? (object)new { mcp_servers = servers, web_search = "disabled" } : trialGuard.ThreadConfiguration(),
            baseInstructions = restoreDecision ? null : BaseInstructions + (installDecision ? ManualAnswerProtocol.ThreadDecisionScope : "")
        }, cancellationToken);
        if (session.GetProperty("model").GetString() != "gpt-6.1-terra") throw new IOException("Codex вернул другую модель.");
        if (trialGuard is not null)
        {
            string? effort = session.GetProperty("reasoningEffort").GetString();
            string? policy = session.GetProperty("approvalPolicy").GetString();
            var sandbox = session.GetProperty("sandbox");
            string? type = sandbox.GetProperty("type").GetString();
            if (effort != "low" || policy != "never" || type != "readOnly" ||
                sandbox.TryGetProperty("networkAccess", out var network) && network.GetBoolean())
                throw new IOException("Guarded trial did not confirm Terra low, read-only and approvals disabled.");
            trialGuard.ThreadPolicy = (CodexModelSettings.Model, effort, type);
        }
        return session;
    }

    private readonly SemaphoreSlim writing = new(1);
    private async Task WriteAsync(object message)
    {
        await writing.WaitAsync();
        try { await process!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message)); await process.StandardInput.FlushAsync(); }
        finally { writing.Release(); }
    }
    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref sequence);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try { await WriteAsync(new { id, method, @params = parameters }); return await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken); }
        finally { pending.TryRemove(id, out _); }
    }
    private void FailPending(Exception error)
    {
        foreach (var pair in pending) if (pending.TryRemove(pair.Key, out var completion)) completion.TrySetException(error);
        activeTurn?.Fail(error);
        compaction?.Fail(error);
    }
    private static string FindCodex()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
        string? found = Directory.Exists(root) ? Directory.EnumerateFiles(root, "codex.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        return found ?? "codex";
    }
    public async ValueTask DisposeAsync()
    {
        Task? current;
        lock (preparationLock)
        {
            if (disposed) return;
            disposed = true;
            current = preparation;
        }
        await preparationLifetime.CancelAsync().ConfigureAwait(false);
        if (current is not null)
            try { await current.ConfigureAwait(false); }
            catch (Exception) { /* The caller observes the preparation result. */ }
        preparationLifetime.Dispose();
        if (process is { HasExited: false }) process.Kill();
        if (reader is not null) await reader;
        if (errors is not null) await errors;
        process?.Dispose();
    }
}


