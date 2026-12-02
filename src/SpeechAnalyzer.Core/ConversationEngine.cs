namespace SpeechAnalyzer.Core;

// One worker dispatches accepted operations in admission order.
// Источник аудио, модель и хранилище выполняют долгие операции вне gate.
public sealed class ConversationEngine : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IClock clock;
    private readonly ITranscriptSource source;
    private readonly IModelBackend model;
    private readonly IConversationStore store;
    private readonly string modelName;
    private readonly Func<ModelOperationVersions> operationVersions;
    private readonly CancellationTokenSource lifetime = new();
    private AnalysisMode mode;
    private TimeSpan? nextAnalysis;
    private readonly RollingContextConfiguration? rollingContext;
    private long cycleOriginMs, evaluatedTargetMs;
    public int? RollingContextSeconds => rollingContext?.Seconds;
    private readonly bool visibleManualAnswers;
    private long lastManualCutoff;
    private string? lastManualFailure;
    private Guid? queuedManualId;
    private readonly Queue<Work> admitted = new();
    private Work? pendingAnswer => admitted.FirstOrDefault(work => work.Kind == OperationKind.Answer);
    private Work? activeWork;

    private Work? failed;
    private readonly Queue<Work> recovered = new();
    private Guid? activeArchiveOperation;
    private TranscriptQueries? activeArchive;
    private Task? worker;
    private bool disposed;
    private bool reconciliationRequired;
    private Guid? unrecoverableAnswerId;
    private Guid? retryableAnswerId;
    private bool recoveryAwaitingUser;
    private string activity = "Ожидание старта";
    private string? error;
    private string context = "";
    private string fallback = "Кратко подведи итоги разговора и перечисли следующие действия.";
    public event Action? Changed;

    private sealed class Work
    {
        public Guid Id { get; init; }
        public OperationKind Kind { get; }
        public long Boundary;
        public long? ManualStartMs;
        public string Instruction { get; }
        public string Fallback { get; }
        public string Context { get; }
        public ModelOperationVersions Versions { get; }
        public int? RollingContextSeconds;
        public bool DurablePrepared;
        public bool Immediate;
        public ManualMember[]? Members;
        public CancellationTokenSource? PreparationLifetime;
        public volatile bool Cancelled;
        public bool RestoredAwaitingFinalization;
        public IReadOnlyList<Guid> RequiredFinalSegmentIds = [];
        public ProcessingRequest? Request;
        public ProcessingResult? Result;
        public ChatMessage? Message;
        public Work(OperationKind kind, long boundary, string instruction, string fallback, string context, ModelOperationVersions versions)
            => (Id, Kind, Boundary, Instruction, Fallback, Context, Versions) = (Guid.NewGuid(), kind, boundary, instruction, fallback, context, versions);
        public Work(DurableModelOperation operation)
        {
            Id = operation.OperationId; Kind = operation.Request.Kind; Boundary = operation.Request.BoundaryMs;
            Instruction = operation.Request.UserInstruction; Fallback = operation.Request.FallbackInstruction;
            ManualStartMs = operation.Request.ManualStartMs;
            Context = operation.Request.Context; Versions = operation.Versions;
            RollingContextSeconds = operation.Request.RollingContextSeconds;
            Request = operation.Phase == ModelOperationPhase.Accepted ? null : operation.Request;
            Members = operation.Request.ManualMembers;
            RestoredAwaitingFinalization = operation.Phase == ModelOperationPhase.Accepted;
            RequiredFinalSegmentIds = operation.Request.Segments.Where(segment => !segment.IsFinal).Select(segment => segment.Id).ToArray();
            Result = operation.Result; DurablePrepared = operation.Phase != ModelOperationPhase.Accepted;
        }
    }

    public ConversationEngine(IClock clock, ITranscriptSource source, IModelBackend model, IConversationStore store,
        Func<ModelOperationVersions>? operationVersions = null, string modelName = "имитатор",
        RollingContextConfiguration? rollingContext = null, bool deferRecoveredOperations = false, bool visibleManualAnswers = false)
    {
        (this.clock, this.source, this.model, this.store, this.modelName) = (clock, source, model, store, modelName);
        this.operationVersions = operationVersions ?? (() => new(OperationVersionHash.Of(context), OperationVersionHash.Of(""),
            OperationVersionHash.Of(mode.ToString()), null));
        this.visibleManualAnswers = visibleManualAnswers;
        if (visibleManualAnswers && store is IModelOperationStore history)
            lastManualCutoff = history.ModelOperations.Where(o => o.Request.Kind == OperationKind.Answer)
                .Select(o => o.Request.BoundaryMs).DefaultIfEmpty().Max();
        this.rollingContext = rollingContext;
        if (rollingContext is not null)
        {
            if (store is IModelOperationStore operations)
            {
                var accepted = operations.ModelOperations.Where(operation => operation.Request.RollingContextSeconds.HasValue).ToArray();
                if (accepted.Any(operation => operation.Request.RollingContextSeconds != rollingContext.Seconds))
                    throw new IOException("Rolling context configuration differs from the saved model operations.");
                cycleOriginMs = accepted.Where(operation => operation.Request.Kind == OperationKind.Answer)
                    .Select(operation => operation.Request.BoundaryMs).DefaultIfEmpty().Max();
            }
            evaluatedTargetMs = cycleOriginMs;
            SessionEventLog.Current?.Write("rolling_context_configured", new { version = RollingContextConfiguration.ScheduleVersion, seconds = rollingContext.Seconds, cycleOriginMs });
        }
        RecoverDurableOperations();
        recoveryAwaitingUser = deferRecoveredOperations && recovered.Count > 0;
        if (recoveryAwaitingUser)
            error ??= "Сохранённая операция ожидает явного повтора. Открытие разговора не отправляет запросы.";
    }

    private void RecoverDurableOperations()
    {
        if (store is not IModelOperationStore operationStore) return;
        var history = operationStore.ModelOperations;
        foreach (var retry in history.Where(item => item.RetryOfOperationId.HasValue))
        {
            var original = history.FirstOrDefault(item => item.OperationId == retry.RetryOfOperationId);
            if (original?.Phase == ModelOperationPhase.ReconciliationRequired)
                operationStore.AdvanceModelOperation(original.OperationId, ModelOperationPhase.Abandoned);
        }
        var grouped = history.Where(op => op.Request.ManualMembers is not null)
            .SelectMany(op => op.Request.ManualMembers!.SkipLast(1)).Select(member => member.Id).ToHashSet();
        foreach (var operation in operationStore.ModelOperations.Where(op => !grouped.Contains(op.OperationId))
            .OrderBy(item => item.RetryOfOperationId.HasValue ? 0 : 1))
        {
            if (operation.Phase == ModelOperationPhase.Completed) lastManualFailure = null;
            if (operation.Request.ManualStartMs.HasValue && operation.Phase == ModelOperationPhase.ValidationRejected)
                lastManualFailure = $"Ответ {operation.OperationId:N} отклонён при проверке результата.";
            if (operation.Request.Kind == OperationKind.Answer && operation.Phase == ModelOperationPhase.Abandoned &&
                operation.RemoteOperationId is not null)
                lastManualFailure = $"Запрос {operation.OperationId:N} оставлен без ответа.";
            if (operation.Phase is ModelOperationPhase.RequestSentUnknown or ModelOperationPhase.RemoteAccepted or ModelOperationPhase.ReconciliationRequired)
            {
                reconciliationRequired = true;
                error ??= "Есть модельная операция с неопределённым удалённым исходом; требуется сверка перед повтором.";
                if (operation.Phase != ModelOperationPhase.ReconciliationRequired)
                    try { operationStore.AdvanceModelOperation(operation.OperationId, ModelOperationPhase.ReconciliationRequired); }
                    catch (Exception failure) { error += " Фаза сверки не сохранена: " + failure.Message; }
                continue;
            }
            if (operation.Phase is not (ModelOperationPhase.Accepted or ModelOperationPhase.Prepared or ModelOperationPhase.ResultReceived)) continue;
            var work = new Work(operation);
            recovered.Enqueue(work);
        }
    }

    public void ResumeRecoveredOperations()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (recovered.Count > 0 || admitted.Count > 0) EnsureWorker();
        }
        Notify();
    }

    private bool IsRollingManual => rollingContext is not null && mode == AnalysisMode.Manual;
    private TimeSpan Interval => TimeSpan.FromSeconds(mode == AnalysisMode.Manual ? 60 : 5);

    public void Configure(string userContext, string fallbackInstruction)
    {
        lock (gate) { context = userContext; fallback = fallbackInstruction; }
    }

    public void SetMode(AnalysisMode value)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            mode = value;
            nextAnalysis = source.Status == CaptureStatus.Capturing && !IsRollingManual ? clock.Now + Interval : null;
        }
        Notify();
    }

    public void Start()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (source.Status != CaptureStatus.Stopped) return;
            source.Start();
            nextAnalysis = IsRollingManual ? null : clock.Now + Interval;
            if (worker is null && failed is null) activity = "Захват идёт";
        }
        Notify();
    }

    public void TogglePause()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (source.Status == CaptureStatus.Capturing) { source.Pause(); nextAnalysis = null; }
            else if (source.Status == CaptureStatus.Paused) { source.Resume(); nextAnalysis = IsRollingManual ? null : clock.Now + Interval; }
            if (worker is null && failed is null) activity = source.Status == CaptureStatus.Paused ? "Пауза" : "Захват идёт";
        }
        Notify();
    }

    public void Stop()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            source.Stop();
            nextAnalysis = null;
            if (worker is null && failed is null) activity = "Захват остановлен";
        }
        Notify();
    }

    // Presentation pulse — только будит движок. Сроки и политика таймеров принадлежат движку.
    public void Pulse()
    {
        lock (gate)
        {
            if (disposed) return;
            source.Advance();
            if (IsRollingManual) QueueRollingBackground();
            else if (!reconciliationRequired && !recoveryAwaitingUser && failed is null &&
                source.Status == CaptureStatus.Capturing && nextAnalysis is { } due && clock.Now >= due)
            {
                long boundary = (source as BufferedTranscriptSource)?.EvidenceThroughMs ?? source.FinalizedThroughMs;
                bool hasNewSpeech = source.Segments.Any(s => s.IsFinal && NewEvidence(s, store.Read().State) && s.EndMs <= boundary);
                if (!hasNewSpeech ||
                    AdmitAnalysis(new(mode == AnalysisMode.Manual ? OperationKind.Background : OperationKind.Automatic,
                        boundary, "", fallback, context, operationVersions()))) nextAnalysis = clock.Now + Interval;
                if (admitted.Count > 0) EnsureWorker();
            }
        }
        Notify();
    }

    private bool AdmitAnalysis(Work work)
    {
        var waiting = admitted.Where(item => item.Kind is OperationKind.Background or OperationKind.Automatic).ToArray();
        if (waiting.Length >= 2) return false;
        var state = store.Read().State;
        var covered = waiting.Select(item => item.Boundary).DefaultIfEmpty(-1).Max();
        if (activeWork is { Kind: OperationKind.Background or OperationKind.Automatic } running)
            covered = Math.Max(covered, running.Boundary);
        if (!source.Segments.Any(s => s.IsFinal && s.EndMs > covered && s.EndMs <= work.Boundary && NewEvidence(s, state)))
            return true;
        SaveAdmission(work);
        admitted.Enqueue(work);
        return true;
    }

    private void SaveAdmission(Work work)
    {
        if (store is IModelOperationStore journal)
        {
            var request = new ProcessingRequest(work.Id, work.Kind, work.Boundary, store.Read().State,
                [], work.Instruction, work.Fallback, work.Context) { RollingContextSeconds = work.RollingContextSeconds };
            journal.PrepareModelOperation(new(work.Id, request, work.Versions, ModelOperationPhase.Accepted,
                null, null, clock.UtcNow));
        }
    }

    public bool SendMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (gate)
        {
            ThrowIfDisposed();
            if (failed is not null || reconciliationRequired || recoveryAwaitingUser || admitted.Count >= 16) return false;
            var work = new Work(OperationKind.ConversationSend, store.Read().State.ProcessedThroughMs,
                text, "", context, operationVersions());
            SaveAdmission(work);
            admitted.Enqueue(work);
            EnsureWorker();
        }
        Notify();
        return true;
    }

    public Guid? PrepareSource(Guid sourceId, string name, bool project)
        => PrepareSource(() => sourceId, name, project);

    public Guid? PrepareSelectedSource(NotebookSourceHost host, string path, bool project)
        => PrepareSource(() => project ? host.RegisterProject(path) : host.Register(path),
            Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), project);

    private Guid? PrepareSource(Func<Guid> register, string name, bool project)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Missing selected source.");
        Work work;
        lock (gate)
        {
            ThrowIfDisposed();
            if (failed is not null || reconciliationRequired || recoveryAwaitingUser || admitted.Count >= 16) return null;
            var sourceId = register();
            if (sourceId == Guid.Empty) throw new ArgumentException("Missing selected source.");
            var descriptor = System.Text.Json.JsonSerializer.Serialize(new { sourceId, name, project });
            work = new(OperationKind.SourcePreparation, 0, "", "", descriptor, operationVersions());
            SaveAdmission(work);
            admitted.Enqueue(work);
            EnsureWorker();
        }
        Notify();
        return work.Id;
    }

    public bool CancelPreparation(Guid id)
    {
        lock (gate)
        {
            var work = activeWork?.Id == id ? activeWork : admitted.Concat(recovered).FirstOrDefault(item => item.Id == id);
            if (work?.Kind != OperationKind.SourcePreparation || store is not SessionJournal journal ||
                !journal.CancelSourcePreparation(id)) return false;
            work.Cancelled = true;
            work.PreparationLifetime?.Cancel();
            foreach (var queue in new[] { admitted, recovered })
                for (int i = queue.Count; i > 0; i--)
                {
                    var item = queue.Dequeue();
                    if (item.Id != id) queue.Enqueue(item);
                }
        }
        Notify();
        return true;
    }

    private void QueueRollingBackground()
    {
        if (reconciliationRequired || recoveryAwaitingUser || failed is not null || source.Status != CaptureStatus.Capturing) return;
        long unit = rollingContext!.UnitMs;
        long elapsed = source.CaptureBoundaryMs - cycleOriginMs;
        long evidence = (source as BufferedTranscriptSource)?.EvidenceThroughMs ?? source.FinalizedThroughMs;
        long releasedUnits = Math.Min(elapsed / unit - (RollingContextConfiguration.FirstEligibilityUnits - 1),
            (evidence - cycleOriginMs) / unit);
        if (releasedUnits <= 0) return;
        long target = cycleOriginMs + releasedUnits * unit;
        if (target <= evaluatedTargetMs) return;

        var previous = store.Read().State;
        if (source.Segments.Any(segment => segment.IsFinal && segment.EndMs <= target && NewEvidence(segment, previous)))
        {
            if (!AdmitAnalysis(new(OperationKind.Background, target, "", fallback, context, operationVersions())
            { RollingContextSeconds = rollingContext.Seconds })) return;
            EnsureWorker();
        }
        evaluatedTargetMs = target;
    }

    private TimeSpan? TimeUntilAnalysis()
    {
        if (IsRollingManual && source.Status == CaptureStatus.Capturing)
        {
            long unit = rollingContext!.UnitMs;
            long elapsed = source.CaptureBoundaryMs - cycleOriginMs;
            long nextTargetMs = evaluatedTargetMs + RollingContextConfiguration.FirstEligibilityUnits * unit - cycleOriginMs;
            return TimeSpan.FromMilliseconds(Math.Max(0, nextTargetMs - elapsed));
        }
        return nextAnalysis is { } due ? TimeSpan.FromTicks(Math.Max(0, (due - clock.Now).Ticks)) : null;
    }

    // false оставляет набранный запрос в UI, чтобы пользователь не потерял текст.
    public string? LastAdmissionNotice { get; private set; }
    public bool Answer(string instruction = "")
    {
        bool accepted;
        lock (gate)
        {
            ThrowIfDisposed();
            var clickId = Guid.NewGuid();
            LastAdmissionNotice = null;
            bool Decline(string reason, string message)
            {
                LastAdmissionNotice = message;
                FunctionalRunTrace.Write("answer_admission_" + reason, clickId, source.CaptureBoundaryMs, admitted.Count);
                return false;
            }
            if (reconciliationRequired || recoveryAwaitingUser || recovered.Count > 0 || failed is not null)
                return Decline("recovery", "Завершите восстановление предыдущего запроса.");
            if (!visibleManualAnswers && rollingContext is not null && pendingAnswer is { } pending)
                return !visibleManualAnswers && (instruction.Length == 0 || pending.Instruction == instruction);
            if (rollingContext is null) source.Advance();
            long boundary = source.SnapshotBoundary();
            if (visibleManualAnswers && admitted.Count >= 16)
                return Decline("full", "Очередь заполнена: уже ожидают 16 операций.");
            if (visibleManualAnswers && admitted.LastOrDefault() is { Kind: OperationKind.Answer } tail &&
                tail.Boundary == boundary && tail.Instruction == instruction && tail.Context == context &&
                tail.Fallback == fallback && tail.Versions == operationVersions() with
                    { ManualAnswerWorkflow = tail.Versions.ManualAnswerWorkflow, ManualDecisionRevision = tail.Versions.ManualDecisionRevision })
                return Decline("included", "Этот вопрос уже в очереди.");
            FunctionalRunTrace.Write("answer_cutoff", boundaryMs: boundary);
            if (rollingContext is null)
            {
                if (source.Status == CaptureStatus.Capturing) nextAnalysis = clock.Now + Interval;
            }
            if (admitted.Count == 0 && activeWork is { Kind: OperationKind.Answer } active && active.Boundary == boundary
                && active.Instruction == instruction && active.Context == context && active.Fallback == fallback)
                accepted = !visibleManualAnswers || Decline("included", "Этот вопрос уже обрабатывается.");
            else if (!visibleManualAnswers && pendingAnswer is not null && instruction.Length > 0 && pendingAnswer.Instruction != instruction)
                accepted = false;
            else
            {
                if (visibleManualAnswers || pendingAnswer is null)
                {
                    var versions = operationVersions();
                    if (visibleManualAnswers && model is ApplicationRetrievalBackend retrieval &&
                        retrieval.ManualWorkflowAtAcceptance(instruction) is { } workflow)
                        versions = versions with { ManualAnswerWorkflow = workflow, ManualDecisionRevision = ManualAnswerProtocol.DecisionRevision };
                    var acceptedWork = new Work(OperationKind.Answer, boundary, instruction, fallback, context, versions)
                    { Id = clickId, RollingContextSeconds = rollingContext?.Seconds, ManualStartMs = visibleManualAnswers ? lastManualCutoff : null };
                    if (store is IModelOperationStore operationStore)
                    {
                        var previous = store.Read().State;
                        var segments = source.Segments.Where(segment => NewEvidence(segment, previous) && segment.StartMs < boundary).ToArray();
                        var acceptedRequest = new ProcessingRequest(acceptedWork.Id, OperationKind.Answer, boundary,
                            previous, segments, instruction, fallback, context) { RollingContextSeconds = acceptedWork.RollingContextSeconds, ManualStartMs = acceptedWork.ManualStartMs };
                        // Подтверждаем приём лишь после сохранения инструкции и границы, до ожидания STT/модели.
                        operationStore.PrepareModelOperation(new(acceptedWork.Id, acceptedRequest, acceptedWork.Versions,
                            ModelOperationPhase.Accepted, null, null, clock.UtcNow));
                        acceptedWork.RequiredFinalSegmentIds = segments.Where(segment => !segment.IsFinal).Select(segment => segment.Id).ToArray();
                    }
                    FunctionalRunTrace.Write("answer_accepted", acceptedWork.Id, boundary, admitted.Count + 1);
                    if (visibleManualAnswers && activeWork is not null) queuedManualId = acceptedWork.Id;
                    acceptedWork.Immediate = worker is null && admitted.Count == 0;
                    admitted.Enqueue(acceptedWork);
                    lastManualCutoff = boundary;
                    if (rollingContext is not null)
                    {
                        cycleOriginMs = evaluatedTargetMs = boundary;
                        if (source.Status == CaptureStatus.Capturing && !IsRollingManual) nextAnalysis = clock.Now + Interval;
                        SessionEventLog.Current?.Write("rolling_context_reset", new { version = RollingContextConfiguration.ScheduleVersion, seconds = rollingContext.Seconds, cycleOriginMs });
                    }
                }
                // Повторный клик объединяется с ожидающим запросом, не меняя принятую границу.
                EnsureWorker();
                accepted = true;
            }
        }
        Notify();
        return accepted;
    }

    public void Retry()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (reconciliationRequired || !recoveryAwaitingUser && failed is null) return;
            recoveryAwaitingUser = false;
            EnsureWorker(explicitRetry: true);
        }
        Notify();
    }

    private static bool NewEvidence(TranscriptSegment segment, ConversationState state)
    {
        if (state.ConsumedEvidence is not { } cursor) return segment.EndMs > state.ProcessedThroughMs;
        long end = segment.EndSample ?? segment.EndMs * 16;
        return end > (segment.Channel == AudioChannel.You ? cursor.YouTextEnd : cursor.OtherTextEnd);
    }

    private static EvidenceCursor Consume(ProcessingRequest request)
    {
        var previous = request.Previous.ConsumedEvidence;
        long Text(AudioChannel channel, long? last) => request.Segments.Where(s => s.Channel == channel)
            .Select(s => s.EndSample ?? s.EndMs * 16).Append(last ?? request.Previous.ProcessedThroughMs * 16).Max();
        long Gap(AudioChannel channel, long? last) => (request.CaptureGaps ?? []).Where(g => g.Channel == channel && g.Resume.HasValue)
            .Select(g => g.Number).Append(last ?? 0).Max();
        return new(Text(AudioChannel.You, previous?.YouTextEnd), Text(AudioChannel.Other, previous?.OtherTextEnd),
            Gap(AudioChannel.You, previous?.YouGap), Gap(AudioChannel.Other, previous?.OtherGap));
    }

    private bool CanAbandonFailedRequest()
        => worker is null && !reconciliationRequired && failed is { Result: null }
            && (store is not IModelOperationStore operations
                || operations.ModelOperations.FirstOrDefault(item => item.OperationId == failed.Id)?.Phase is ModelOperationPhase.Prepared or ModelOperationPhase.Abandoned);

    public void AbandonFailedRequest()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (!CanAbandonFailedRequest())
                throw new InvalidOperationException("Отмена недоступна: дождитесь обработки, сохраните готовый результат или сначала сверьте неизвестный исход.");
            // Сначала долговечное решение. При отказе записи запрос остаётся доступным для повтора/отмены.
            if (store is IModelOperationStore operations)
                operations.AdvanceModelOperation(failed!.Id, ModelOperationPhase.Abandoned);
            failed = null;
            error = null;
            activity = "Неудачный запрос отменён; расшифровка сохранена. Можно отправить новый запрос.";
        }
        Notify();
    }

    public Task ReconcileAsync(Guid operationId, Func<DurableModelOperation, CancellationToken, Task<ProcessingResult>> readRemote)
        => ReconcileCoreAsync(operationId, async (operation, token) => await readRemote(operation, token).ConfigureAwait(false));
    public Task ReconcileIntermediateAsync(Guid operationId, Func<DurableModelOperation, CancellationToken, Task> readRemote)
        => ReconcileCoreAsync(operationId, async (operation, token) => { await readRemote(operation, token).ConfigureAwait(false); return null; });
    public Task ReconcileRetrievalAsync(Guid operationId, ApplicationRetrievalBackend backend)
        => ReconcileIntermediateAsync(operationId, (operation, token) => backend.ReconcileStepAsync(operationId,
            token, operation.Request, result => Validate(operation.Request, result)));

    public void LeaveAnswerUnanswered(Guid operationId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (worker is not null || unrecoverableAnswerId != operationId || store is not IModelOperationStore operations)
                return;
            if (operations.ModelOperations.Any(item => item.RetryOfOperationId == operationId))
                throw new InvalidOperationException("Повтор уже записан. Нажмите «Задать исходный вопрос заново».");
            operations.AdvanceModelOperation(operationId, ModelOperationPhase.Abandoned);
            unrecoverableAnswerId = null;
            retryableAnswerId = null;
            lastManualFailure = $"Запрос {operationId:N} оставлен без ответа.";
            ContinueAfterReconciliation(operations, continueQueue: true);
        }
        Notify();
    }

    public void RetryUnanswered(Guid operationId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (worker is not null || retryableAnswerId != operationId || store is not IModelOperationStore operations) return;
            var original = operations.ModelOperations.Single(item => item.OperationId == operationId);
            var retry = operations.ModelOperations.SingleOrDefault(item => item.RetryOfOperationId == operationId);
            if (retry is null)
            {
                var id = Guid.NewGuid();
                retry = new(id, original.Request with { OperationId = id }, original.Versions,
                    ModelOperationPhase.Prepared, null, null, clock.UtcNow) { RetryOfOperationId = operationId };
                operations.PrepareModelOperation(retry);
            }
            operations.AdvanceModelOperation(operationId, ModelOperationPhase.Abandoned);
            var successor = recovered.ToArray();
            recovered.Clear();
            recovered.Enqueue(new(retry));
            foreach (var waiting in successor) recovered.Enqueue(waiting);
            retryableAnswerId = unrecoverableAnswerId = null;
            FunctionalRunTrace.Write("answer_retry_prepared", retry.OperationId, retry.Request.BoundaryMs);
            ContinueAfterReconciliation(operations, continueQueue: true);
        }
        Notify();
    }

    private void ContinueAfterReconciliation(IModelOperationStore operations, bool continueQueue)
    {
        reconciliationRequired = operations.ModelOperations.Any(item => item.Phase is ModelOperationPhase.RequestSentUnknown
            or ModelOperationPhase.RemoteAccepted or ModelOperationPhase.ReconciliationRequired);
        if (continueQueue) recoveryAwaitingUser = false;
        error = reconciliationRequired ? "Другие операции ещё требуют сверки." : null;
        worker = null;
        EnsureWorker();
    }

    private Task ReconcileCoreAsync(Guid operationId, Func<DurableModelOperation, CancellationToken, Task<ProcessingResult?>> readRemote)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (worker is not null) throw new InvalidOperationException("Дождитесь завершения текущей операции.");
            if (store is not IModelOperationStore operations) throw new InvalidOperationException("У сессии нет долговечного журнала.");
            var operation = operations.ModelOperations.Single(item => item.OperationId == operationId);
            if (operation.Phase is not (ModelOperationPhase.ReconciliationRequired or ModelOperationPhase.RequestSentUnknown or ModelOperationPhase.RemoteAccepted))
                throw new InvalidOperationException("Операция не требует сверки.");
            retryableAnswerId = unrecoverableAnswerId = null;
            activity = $"Сверка запроса {operationId.ToString()[..8]}";
            worker = Task.Run(async () =>
            {
                try
                {
                    var result = await readRemote(operation, lifetime.Token).ConfigureAwait(false);
                    lifetime.Token.ThrowIfCancellationRequested();
                    bool rejected = false;
                    if (result is not null)
                        try { Validate(operation.Request, result); }
                        catch (Exception validationError) when (validationError is InvalidOperationException or InvalidDataException)
                        {
                            operations.AdvanceModelOperation(operationId, ModelOperationPhase.ValidationRejected, result: result);
                            rejected = true;
                            TraceRejection(operationId, operation.Request.BoundaryMs, result, validationError, "reconciliation");
                            if (operation.Request.ManualStartMs.HasValue)
                                lock (gate) lastManualFailure = $"Ответ {operationId:N} отклонён при сверке: {validationError.Message}";
                        }
                    if (!rejected)
                        operations.AdvanceModelOperation(operationId, result is null ? ModelOperationPhase.Prepared : ModelOperationPhase.ResultReceived, result: result);
                    lock (gate)
                    {
                        var waiting = recovered.ToArray(); recovered.Clear();
                        if (!rejected) recovered.Enqueue(new(operations.ModelOperations.Single(item => item.OperationId == operationId)));
                        foreach (var item in waiting) recovered.Enqueue(item);
                        ContinueAfterReconciliation(operations, continueQueue: operation.Request.ManualStartMs.HasValue);
                    }
                }
                catch (ReconciledAnswerRejection rejection)
                {
                    operations.AdvanceModelOperation(operationId, ModelOperationPhase.ValidationRejected, result: rejection.Proposal);
                    TraceRejection(operationId, operation.Request.BoundaryMs, rejection.Proposal, rejection.Failure, "reconciliation");
                    lock (gate)
                    {
                        lastManualFailure = $"Ответ {operationId:N} отклонён при сверке: {rejection.Message}";
                        activity = "Результат модели отклонён; расшифровка сохранена.";
                        ContinueAfterReconciliation(operations, continueQueue: true);
                    }
                }
                catch (CodexHistoryResultException history)
                {
                    lock (gate)
                    {
                        worker = null;
                        reconciliationRequired = true;
                        if (!history.Active && operation.Request.Kind == OperationKind.Answer)
                        {
                            unrecoverableAnswerId = operationId;
                            if (history.Terminal) retryableAnswerId = operationId;
                        }
                        error = $"Запрос {operationId.ToString()[..8]}: {history.Message}";
                        activity = history.Active ? "Ожидание удалённого результата" : "Ожидание решения по запросу";
                    }
                }
                catch (Exception failure)
                {
                    lock (gate) { worker = null; reconciliationRequired = true; error = "Сверка не завершена: " + failure.Message; activity = "Нужна сверка результата модели"; }
                }
                Notify();
            });
            return worker;
        }
    }

    public TranscriptPage ReadModelOriginals(Guid operationId, TranscriptQuery query, int limit = 100, string? cursor = null)
    {
        lock (gate)
        {
            if (worker is null || activeArchiveOperation != operationId || activeArchive is null || store is not IModelOperationStore operations)
                throw new InvalidOperationException("Нет активного запроса модели с таким ID.");
            var page = activeArchive.Read(query, limit, cursor);
            // Оригиналы подтверждены на диске до того, как ответ инструмента увидит модель.
            operations.RecordSourceRead(operationId, page.Segments.Select(s => s.Id).ToArray());
            return page;
        }
    }

    // Вызывается только под gate. Task.Run не выполняет модельную логику на UI-потоке.
    private void EnsureWorker(bool explicitRetry = false)
    {
        if (!reconciliationRequired && !recoveryAwaitingUser && (failed is null || explicitRetry) && worker is null)
            worker = Task.Run(ProcessQueueAsync);
    }

    private Work FreezeAdjacent(Work first, Queue<Work> queue)
    {
        if (first.Immediate || first.DurablePrepared || first.Members is not null || first.ManualStartMs is null ||
            model is not ApplicationRetrievalBackend || first.Versions.ManualAnswerWorkflow == CompactEvidenceReferences.Version)
            return first;
        var group = new List<Work> { first };
        while (group.Count < 8 && queue.TryPeek(out var next) && next.Kind == OperationKind.Answer &&
            !next.DurablePrepared && next.Members is null && next.ManualStartMs == group[^1].Boundary &&
            next.Versions == first.Versions && next.Context == first.Context && next.Fallback == first.Fallback &&
            next.RollingContextSeconds == first.RollingContextSeconds)
            group.Add(queue.Dequeue());
        var owner = group[^1];
        if (group.Count > 1)
        {
            owner.Members = group.Select(w => new ManualMember(w.Id, w.ManualStartMs!.Value, w.Boundary, w.Instruction)).ToArray();
            owner.RequiredFinalSegmentIds = group.SelectMany(w => w.RequiredFinalSegmentIds).Distinct().ToArray();
            SessionEventLog.Current?.Write("manual_batch_frozen", new { owner.Id, members = owner.Members.Select(m => new { m.Id, m.CutoffMs }) });
        }
        return owner;
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            Work? work;
            lock (gate)
            {
                if (disposed || reconciliationRequired) { worker = null; return; }
                var queue = recovered.Count > 0 ? recovered : admitted;
                work = failed ?? (queue.TryDequeue(out var head) ? FreezeAdjacent(head, queue) : null);
                if (work is null)
                {
                    worker = null;
                    activity = source.Status switch { CaptureStatus.Capturing => "Захват идёт", CaptureStatus.Paused => "Пауза", _ => "Ожидание старта / остановлено" };
                }
                else
                {
                    if (ReferenceEquals(work, failed)) failed = null;
                    activeWork = work;
                    if (work.Kind == OperationKind.SourcePreparation)
                        work.PreparationLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    error = null;
                    // The new operation owns the current status. Prior failures remain in the journal.
                    lastManualFailure = null;
                    activity = work.Kind == OperationKind.Answer ? "Ожидание финализации обоих каналов" : $"Фоновый анализ ({modelName})";
                }
            }
            Notify();
            if (work is null) return;
            FunctionalRunTrace.Write("operation_dequeued", work.Id, work.Boundary);
            try
            {
                // Решение отмены могло сохраниться перед потерей подтверждения записи.
                if (store is IModelOperationStore savedOperations && savedOperations.ModelOperations
                    .Any(item => item.OperationId == work.Id && item.Phase is ModelOperationPhase.Abandoned or ModelOperationPhase.ValidationRejected)) continue;
                if (work.Request is null)
                {
                    if (work.Kind == OperationKind.Answer)
                    {
                        if (work.RestoredAwaitingFinalization && work.RequiredFinalSegmentIds.Except(source.Segments.Select(segment => segment.Id)).Any())
                        {
                            if (source is BufferedTranscriptSource { DrainEnabled: true } restoredSource)
                            {
                                if (!restoredSource.HasDurableRestoredCoverage(work.Boundary))
                                    throw new SttCoverageException("Принятый запрос потерял незавершённый PCM при перезапуске.");
                                restoredSource.ValidateAnswerCoverage(work.Boundary);
                            }
                            else throw new IOException("Принятый запрос сохранён, но незавершённая расшифровка утрачена при перезапуске. Автоматическая подстановка тишины запрещена.");
                        }
                        await source.WaitForFinalizationAsync(work.Boundary, lifetime.Token).ConfigureAwait(false);
                        FunctionalRunTrace.Write("cutoff_text_ready", work.Id, work.Boundary);
                    }
                    var previous = store.Read().State;
                    long? earliest = work.Members?.First().StartMs ?? work.ManualStartMs;
                    var segments = work.Kind is OperationKind.SourcePreparation or OperationKind.ConversationSend ? Array.Empty<TranscriptSegment>() : source.Segments.Where(s => s.IsFinal && (NewEvidence(s, previous) || earliest is long start && s.EndMs > start) && s.EndMs <= work.Boundary)
                        .OrderBy(s => s.StartMs).ThenBy(s => s.Channel).ThenBy(s => s.Id).ToArray();
                    // Тик, накопившийся во время предыдущей операции, мог уже устареть.
                    if (work.Kind is OperationKind.Background or OperationKind.Automatic && segments.Length == 0)
                    {
                        (store as IModelOperationStore)?.AdvanceModelOperation(work.Id, ModelOperationPhase.Abandoned);
                        continue;
                    }
                    work.Request = new(work.Id, work.Kind, Math.Max(work.Boundary, previous.ProcessedThroughMs), previous,
                        segments, work.Instruction, work.Fallback, work.Context) { RollingContextSeconds = work.RollingContextSeconds, ManualStartMs = work.ManualStartMs, ManualMembers = work.Members };
                    if (work.Kind is not (OperationKind.SourcePreparation or OperationKind.ConversationSend) && source is BufferedTranscriptSource buffered)
                    {
                        var gaps = buffered.ReadEvidenceGaps(previous.ProcessedThroughMs, work.Boundary, previous.ConsumedEvidence);
                        if (work.ManualStartMs is long start)
                            gaps = gaps.Concat(buffered.ReadEvidenceGaps(start, work.Boundary)).DistinctBy(g => g.Id).ToArray();
                        if (gaps.Count > 0) work.Request = work.Request with { CaptureGaps = gaps };
                    }
                }
                var operationStore = store as IModelOperationStore;
                if (operationStore is not null && !work.DurablePrepared)
                {
                    operationStore.PrepareModelOperation(new(work.Id, work.Request, work.Versions, ModelOperationPhase.Prepared,
                        null, null, clock.UtcNow));
                    work.DurablePrepared = true;
                }
                lock (gate) activity = work.Result is null ? $"Обработка: {modelName}" : "Повтор сохранения результата";
                Notify();
                if (work.Kind is not (OperationKind.SourcePreparation or OperationKind.ConversationSend) && source is BufferedTranscriptSource { DrainEnabled: true } checkedSource) checkedSource.ValidateAnswerCoverage(work.Request.BoundaryMs);
                if (work.Result is null && work.Members is null && work.Request.ManualStartMs.HasValue && work.Request.Segments.Count == 0 &&
                    string.IsNullOrWhiteSpace(work.Instruction) && work.Request.Previous.Questions.All(q => q.Status != QuestionStatus.Open) &&
                    work.Request.CaptureGaps is not { Count: > 0 } &&
                    (source is BufferedTranscriptSource { GapContinuationEnabled: true } continuity ? continuity.EvidenceThroughMs : source.FinalizedThroughMs) >= work.Boundary)
                    work.Result = new(work.Request.Previous with { ProcessedThroughMs = work.Request.BoundaryMs },
                        "С прошлого нажатия новых распознанных реплик нет.");
                if (work.Result is null)
                {
                    var originals = work.Kind is OperationKind.SourcePreparation or OperationKind.ConversationSend ? Array.Empty<TranscriptSegment>() : source.Segments.Where(segment => segment.IsFinal && segment.EndMs <= work.Request.BoundaryMs).ToArray();
                    lock (gate)
                    {
                        activeArchiveOperation = work.Id;
                        activeArchive = new(() => originals, clock);
                    }
                    try
                    {
                        var modelToken = work.PreparationLifetime?.Token ?? lifetime.Token;
                        modelToken.ThrowIfCancellationRequested();
                        if (operationStore is not null && model is IDurableModelBackend durable)
                            work.Result = await durable.ProcessDurableAsync(work.Request, work.Versions,
                                (phase, remoteId) =>
                                {
                                    lock (gate)
                                    {
                                        if (!work.Cancelled) operationStore.AdvanceModelOperation(work.Id, phase, remoteId);
                                    }
                                    return Task.CompletedTask;
                                }, modelToken).ConfigureAwait(false);
                        else work.Result = await model.ProcessAsync(work.Request, modelToken).ConfigureAwait(false);
                    }
                    catch (SavedFinalResultException rejection)
                    {
                        if (!work.Cancelled) RejectResult(work, operationStore, rejection, "parsing");
                        continue;
                    }
                }
                if (work.Cancelled) continue;
                if (work.Kind is OperationKind.SourcePreparation or OperationKind.ConversationSend) work.Result = work.Result with { State = work.Request.Previous };
                else if (source is BufferedTranscriptSource { GapContinuationEnabled: true })
                    work.Result = work.Result with { State = work.Result.State with { ConsumedEvidence = Consume(work.Request) } };
                lifetime.Token.ThrowIfCancellationRequested();
                FunctionalRunTrace.Write("result_validation_started", work.Id, work.Boundary);
                try { Validate(work.Request, work.Result); }
                catch (Exception validationError) when (validationError is InvalidOperationException or InvalidDataException)
                {
                    // A completed response is not a failed remote call. Close its local outcome
                    // durably before continuing accepted work with the unconsumed evidence.
                    // If this write fails, keep Result for local retry; never resend the turn.
                    RejectResult(work, operationStore, validationError, "semantic_validation");
                    continue;
                }
                FunctionalRunTrace.Write("result_validated", work.Id, work.Boundary);
                if (operationStore is not null)
                {
                    var operation = operationStore.ModelOperations.Single(item => item.OperationId == work.Id);
                    if (operation.Phase != ModelOperationPhase.ResultReceived)
                        operationStore.AdvanceModelOperation(work.Id, ModelOperationPhase.ResultReceived, result: work.Result);
                }
                // Сохраняем исходный результат, а актуальность показа проверяем заново при каждом commit/восстановлении.
                var commitResult = work.Kind == OperationKind.Automatic ? RemoveResolvedAutomaticAnswer(work.Request, work.Result) : work.Result;
                string? publicationKey = UnresolvedPublicationKey(commitResult);
                if (work.Kind == OperationKind.Automatic && publicationKey is not null &&
                    store.Read().Messages.Any(message => message.OperationId != work.Id &&
                        (message.UnresolvedPublicationKey == publicationKey ||
                         publicationKey.EndsWith('/') && message.UnresolvedPublicationKey?.StartsWith(publicationKey, StringComparison.Ordinal) == true)))
                    commitResult = commitResult with { DisplayText = null };
                work.Message = commitResult.DisplayText is { Length: > 0 } text
                    ? new ChatMessage(work.Id, clock.UtcNow, WithLimitations(text, commitResult.Limitations),
                        work.Members is not null || work.Instruction.Length == 0 ? null : work.Instruction) { UnresolvedPublicationKey = publicationKey }
                    : null;
                if (work.Kind is not (OperationKind.SourcePreparation or OperationKind.ConversationSend) && source is BufferedTranscriptSource { DrainEnabled: true } committingSource) committingSource.ValidateAnswerCoverage(work.Request.BoundaryMs);
                FunctionalRunTrace.Write("result_commit_started", work.Id, work.Boundary);
                await store.CommitAsync(new(work.Id, commitResult, work.Message), lifetime.Token).ConfigureAwait(false);
                FunctionalRunTrace.Write("result_durably_committed", work.Id, work.Boundary);
                if (work.Message is not null) FunctionalRunTrace.Write("result_available_for_display", work.Id, work.Boundary);
                if (operationStore is not null && operationStore.ModelOperations.Single(item => item.OperationId == work.Id).Phase != ModelOperationPhase.Completed)
                    operationStore.AdvanceModelOperation(work.Id, ModelOperationPhase.Completed);
            }
            catch (Exception) when (work.Cancelled && !lifetime.IsCancellationRequested)
            {
                continue;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                lock (gate) { worker = null; activity = "Завершено"; }
                Notify();
                return;
            }
            catch (Exception exception)
            {
                var operationStore = store as IModelOperationStore;
                var operation = operationStore?.ModelOperations.FirstOrDefault(item => item.OperationId == work.Id);
                var ended = exception as CodexManualAnswerEndedException;
                if (ended is { Skipped: true } && operation?.Phase == ModelOperationPhase.RemoteAccepted)
                {
                    try
                    {
                        operationStore!.AdvanceModelOperation(work.Id, ModelOperationPhase.Abandoned);
                        lock (gate) lastManualFailure = $"Запрос {work.Id.ToString()[..8]} оставлен без ответа.";
                        FunctionalRunTrace.Write("answer_skipped", work.Id, work.Boundary);
                        continue;
                    }
                    catch (Exception saveError) { exception = saveError; ended = null; }
                }
                bool terminalCoverage = exception is SttCoverageException;
                if (terminalCoverage && operation?.Phase is ModelOperationPhase.Accepted or ModelOperationPhase.Prepared)
                    try { operationStore!.AdvanceModelOperation(work.Id, ModelOperationPhase.Abandoned); }
                    catch (Exception saveError) { exception = new IOException(exception.Message + " Не сохранён terminal отказ: " + saveError.Message, exception); }
                bool uncertain = operation?.Phase is ModelOperationPhase.RequestSentUnknown or ModelOperationPhase.RemoteAccepted
                    || exception is RetrievalOutcomeUncertainException;
                if (uncertain)
                {
                    // Барьер выставляется даже при устойчивом отказе диска; на диске остаётся неизвестная фаза.
                    lock (gate) reconciliationRequired = true;
                    try { operationStore!.AdvanceModelOperation(work.Id, ModelOperationPhase.ReconciliationRequired); }
                    catch (Exception failure) { exception = new IOException(exception.Message + " Фаза сверки не сохранена: " + failure.Message, exception); ended = null; }
                    string reason = exception is CodexRequestException
                        ? "Повтор модельного запроса заблокирован до сверки. "
                        : "Удалённый исход модели неизвестен; повтор заблокирован до сверки. ";
                    exception = new IOException(reason + exception.Message, exception);
                }
                lock (gate)
                {
                    if (uncertain && ended is { Skipped: false })
                        retryableAnswerId = unrecoverableAnswerId = work.Id;
                    failed = uncertain || terminalCoverage ? null : work;
                    worker = null;
                    error = exception is IOException and not CodexRequestException && !uncertain && !terminalCoverage
                        ? "Локальная ошибка хранения или связи: " + exception.Message : exception.Message;
                    if (work.ManualStartMs.HasValue)
                    {
                        error = $"Ответ {work.Id:N}: {error}";
                        if (terminalCoverage) lastManualFailure = error;
                    }
                    activity = terminalCoverage ? "Ответ завершён отказом: неполное покрытие" :
                        ended is { Skipped: false } ? "Ожидание решения по запросу" :
                        uncertain ? "Нужна сверка результата модели" : "Ошибка — данные сохранены для повтора";
                }
                Notify();
                return;
            }
            finally
            {
                lock (gate)
                {
                    work.PreparationLifetime?.Dispose();
                    work.PreparationLifetime = null;
                    if (ReferenceEquals(activeWork, work)) activeWork = null;
                    if (queuedManualId == work.Id && failed is null) queuedManualId = null;
                }
            }
        }
    }

    private void TraceRejection(Guid operationId, long boundary, ProcessingResult? result, Exception failure, string validationPhase)
    {
        var route = validationPhase == "reconciliation" ? "reconciliation" :
            (store as SessionJournal)?.ReadRetrieval(operationId)?.Steps.LastOrDefault()?.CompletionRoute;
        FunctionalRunTrace.Write("result_rejected", operationId, boundary, completionRoute: route,
            proposedOutcome: result?.Outcome?.ToString(), fieldRule: (failure as AnswerLimitationsException)?.Rule,
            validationPhase: validationPhase);
    }

    private void RejectResult(Work work, IModelOperationStore? operationStore, Exception failure, string validationPhase)
    {
        operationStore?.AdvanceModelOperation(work.Id, ModelOperationPhase.ValidationRejected, result: work.Result);
        TraceRejection(work.Id, work.Boundary, work.Result, failure, validationPhase);
        string reason = failure.Message;
        lock (gate)
        {
            error = work.ManualStartMs.HasValue ? $"Ответ {work.Id:N} отклонён: {reason}" : reason;
            if (work.ManualStartMs.HasValue) lastManualFailure = error;
            activity = "Результат модели отклонён; расшифровка сохранена. Можно отправить новый запрос.";
        }
        Notify();
    }

    private void Validate(ProcessingRequest request, ProcessingResult result)
    {
        if (request.ManualStartMs.HasValue && string.IsNullOrWhiteSpace(result.DisplayText))
            throw new InvalidDataException("Для принятого ручного запроса отсутствует текст ответа.");
        if (result.State.ProcessedThroughMs != request.BoundaryMs)
            throw new InvalidOperationException("Модель вернула неверную границу обработки.");
        if (request.Kind == OperationKind.Background && (result.DisplayText is not null
            || (result.DisplayedQuestionIds?.Count ?? 0) != 0
            || result.State.Questions.Any(question => question.Status == QuestionStatus.Displayed
                && !request.Previous.Questions.Any(previous => previous.Id == question.Id && previous.Status == QuestionStatus.Displayed))))
            throw new InvalidOperationException("Фоновый ручной анализ не должен создавать видимый ответ.");
        if (result.State.Questions.Select(q => q.Id).Distinct().Count() != result.State.Questions.Count)
            throw new InvalidOperationException("Модель вернула повторяющиеся ID вопросов.");
        var segmentIds = request.Segments.Select(segment => segment.Id).ToHashSet();
        if (store is IModelOperationStore operations)
            foreach (var id in operations.ModelOperations.FirstOrDefault(item => item.OperationId == request.OperationId)?.RetrievedSourceIds ?? [])
                segmentIds.Add(id);
        if ((result.SourceReferences ?? []).SelectMany(reference => reference.SourceSegmentIds).Any(id => !segmentIds.Contains(id)) ||
            (result.QuestionReferences ?? []).SelectMany(reference => reference.SourceSegmentIds).Any(id => !segmentIds.Contains(id)))
            throw new InvalidOperationException("Модель сослалась на сегмент, которого нет во входном срезе.");
        var questionIds = result.State.Questions.Select(question => question.Id).ToHashSet(StringComparer.Ordinal);
        if ((result.DisplayedQuestionIds ?? []).Any(id => !questionIds.Contains(id)))
            throw new InvalidOperationException("Модель пометила несуществующий вопрос как показанный.");
        InterpretationValidation.Validate(request, result, request.Segments.Concat(source.Segments
            .Where(s => segmentIds.Contains(s.Id) && !request.Segments.Any(input => input.Id == s.Id))).ToArray());
    }

    private ProcessingResult RemoveResolvedAutomaticAnswer(ProcessingRequest request, ProcessingResult result)
    {
        if (result.DisplayText is null) return result;
        var displayedIds = (result.DisplayedQuestionIds ?? []).Concat(result.State.Questions
            .Where(question => question.Status == QuestionStatus.Displayed
                && !request.Previous.Questions.Any(previous => previous.Id == question.Id && previous.Status == QuestionStatus.Displayed))
            .Select(question => question.Id)).ToHashSet(StringComparer.Ordinal);
        var later = source.Segments.Where(segment => segment.IsFinal && segment.EndMs > request.BoundaryMs).ToArray();
        var relevantIds = displayedIds.Concat(result.OpenQuestionIds ?? []).ToHashSet(StringComparer.Ordinal);
        var resolved = later.Where(segment => segment.QuestionId is not null && relevantIds.Contains(segment.QuestionId)
                && segment.Meaning is SegmentMeaning.ParticipantAnswer or SegmentMeaning.ObsoleteQuestion)
            .GroupBy(segment => segment.QuestionId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Meaning, StringComparer.Ordinal);
        // Реальный STT не размечает смысл и ID вопросов. При новом неразмеченном тексте откладываем
        // показ до следующего анализа остатка; не пытаемся угадать закрытие по ключевым словам.
        if (resolved.Count == 0 && !later.Any(segment => segment.QuestionId is null)) return result;
        var questions = result.State.Questions.Select(question => resolved.TryGetValue(question.Id, out var meaning)
            ? question with { Status = meaning == SegmentMeaning.ParticipantAnswer ? QuestionStatus.AnsweredByParticipant : QuestionStatus.Obsolete }
            : displayedIds.Contains(question.Id) ? question with { Status = QuestionStatus.Open } : question).ToArray();
        var refs = result.QuestionReferences?.Where(reference => !resolved.ContainsKey(reference.QuestionId)).ToArray();
        return result with { State = result.State with { Questions = questions }, DisplayText = null,
            QuestionReferences = refs, DisplayedQuestionIds = [] };
    }

    internal static string WithLimitations(string text, string? limitations) =>
        string.IsNullOrWhiteSpace(limitations) || text.Contains(limitations, StringComparison.Ordinal)
            ? text : text + "\n\n" + limitations;

    private static string? UnresolvedPublicationKey(ProcessingResult result)
    {
        if (result.Outcome is not (ResultOutcome.PartialAnswer or ResultOutcome.Clarification) || result.DisplayText is null ||
            (result.DisplayedQuestionIds?.Count ?? 0) != 0)
            return null;
        var open = (result.OpenQuestionIds ?? []).Order(StringComparer.Ordinal).ToArray();
        var evidence = (result.QuestionReferences ?? []).Where(reference => open.Contains(reference.QuestionId))
            .SelectMany(reference => reference.SourceSegmentIds).Distinct().Order().ToArray();
        string topic = OperationVersionHash.Of(System.Text.Json.JsonSerializer.Serialize(new
        {
            result.Outcome, text = open.Length != 0 ? null :
                string.Join(' ', result.DisplayText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            open
        }));
        return topic + "/" + (evidence.Length == 0 ? "" :
            OperationVersionHash.Of(System.Text.Json.JsonSerializer.Serialize(evidence)));
    }

    public EngineSnapshot Snapshot()
    {
        lock (gate)
        {
            var saved = store.Read();
            var outstanding = reconciliationRequired && worker is null && store is IModelOperationStore operations
                ? operations.ModelOperations.FirstOrDefault(item => item.Request.Kind == OperationKind.Answer &&
                    item.Phase is ModelOperationPhase.ReconciliationRequired or ModelOperationPhase.RemoteAccepted or ModelOperationPhase.RequestSentUnknown)
                : null;
            var waiting = recovered.FirstOrDefault(work => work.Kind == OperationKind.Answer) ?? pendingAnswer;
            return new(source.Status, mode, source.CaptureBoundaryMs, source.FinalizedThroughMs,
                saved.State.ProcessedThroughMs, TimeUntilAnalysis(),
                worker is not null, waiting is { ManualStartMs: not null } queued
                    ? $"{activity} ({activeWork?.Id.ToString()[..8]}) · вопросов в очереди: {admitted.Concat(recovered).Count(w => w.Kind == OperationKind.Answer)} · следующий {queued.Id.ToString()[..8]}"
                    : queuedManualId is { } queuedId && activeWork?.Id == queuedId
                        ? $"Следующий ответ обрабатывается ({queuedId.ToString()[..8]})"
                        : (source as BufferedTranscriptSource)?.ContinuityMessage ?? activity, error ?? lastManualFailure,
                !reconciliationRequired && (failed is not null || recoveryAwaitingUser),
                recovered.Count + admitted.Count, saved, CanAbandonFailedRequest(), outstanding?.OperationId,
                outstanding?.OperationId == unrecoverableAnswerId ? outstanding?.Request.BoundaryMs : null,
                outstanding?.OperationId == retryableAnswerId ? retryableAnswerId : null)
            {
                ActiveOperationId = activeWork?.Id,
                WaitingQuestions = admitted.Concat(recovered).Count(w => w.Kind == OperationKind.Answer)
            };
        }
    }

    public Task WhenIdleAsync() { lock (gate) return worker ?? Task.CompletedTask; }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
    private void Notify() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            admitted.Clear();
            nextAnalysis = null;
            lifetime.Cancel();
            // Ошибка остановки аудио не должна оставлять worker модели неотменённым.
            try { source.Stop(); }
            catch (Exception failure) { error = "Источник не подтвердил завершение: " + failure.Message; }
            running = worker;
        }
        if (running is not null) await running.ConfigureAwait(false);
        lifetime.Dispose();
    }
}
