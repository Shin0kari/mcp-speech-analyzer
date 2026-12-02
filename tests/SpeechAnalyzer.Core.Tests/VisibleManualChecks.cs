using System.Text.Json;
using SpeechAnalyzer.Core;

internal static class VisibleManualChecks
{
    private sealed class Source(SessionJournal journal) : ITranscriptSource
    {
        public CaptureStatus Status => CaptureStatus.Capturing;
        public Task Finalization { get; set; } = Task.CompletedTask;
        public long CaptureBoundaryMs { get; set; }
        public long FinalizedThroughMs => CaptureBoundaryMs;
        public IReadOnlyList<TranscriptSegment> Segments => journal.Transcript;
        public long SnapshotBoundary() => CaptureBoundaryMs;
        public void Add(AudioChannel channel, string text)
        {
            long start = CaptureBoundaryMs;
            CaptureBoundaryMs += 1000;
            journal.AppendTranscript(new(Guid.NewGuid(), channel, start, CaptureBoundaryMs, DateTimeOffset.UnixEpoch, text, true));
        }
        public void Start() { }
        public void Stop() { }
        public void Advance() { }
        public void Pause() { }
        public void Resume() { }
        public Task WaitForFinalizationAsync(long boundaryMs, CancellationToken cancellationToken) => Finalization.WaitAsync(cancellationToken);
    }

    private sealed class Client(string firstOutcome) : IRetrievalModelClient
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<JsonElement> Inputs = [];
        public async Task<string> SendAsync(string prompt, JsonElement schema, string? effort,
            Func<ModelOperationPhase, string?, Task> persistPhase, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(prompt);
            Inputs.Add(doc.RootElement.Clone());
            await persistPhase(ModelOperationPhase.RequestSentUnknown, null);
            await persistPhase(ModelOperationPhase.RemoteAccepted, Guid.NewGuid().ToString());
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (schema.GetProperty("properties").TryGetProperty("answer", out _))
                return """{"answer":"Сообщение принято."}""";
            if (doc.RootElement.TryGetProperty("manualMembers", out var group))
            {
                var replies = group.EnumerateArray().Select((m, i) => new {
                    id = m.GetProperty("Id").GetGuid(), result = new { outcome = "FullAnswer",
                    displayText = $"Ответ на вопрос {i + 2}.", limitations = (string?)null, quote = (object?)null,
                    entries = Array.Empty<object>(), questions = Array.Empty<object>(), interpretations = Array.Empty<object>(),
                    questionReferences = Array.Empty<object>(), openQuestionIds = Array.Empty<string>() } });
                return JsonSerializer.Serialize(new { retrievalRequest = (object?)null, finalResult = new { members = replies } });
            }
            var outcome = Inputs.Count == 1 ? firstOutcome : "IntervalRecap";
            return JsonSerializer.Serialize(new { retrievalRequest = (object?)null, finalResult = new {
                outcome, displayText = outcome == "FullAnswer" ? "Первый ответ." : outcome == "IntervalRecap" ? Inputs.Count == 1 ? "Обсудили поставку." : "Подтвердили аренду." : null,
                quote = (object?)null, limitations = (string?)null, entries = Array.Empty<object>(), questions = Array.Empty<object>(),
                interpretations = Array.Empty<object>(), questionReferences = Array.Empty<object>(), openQuestionIds = Array.Empty<string>() } });
        }
        public Task<string> ReadAsync(Guid stepId, string? remoteTurnId, CancellationToken token) => throw new NotSupportedException();
    }

    internal static async Task Run()
    {
        await PreCaptureSend();
        await ThreeDistinctClicks();
        await CheckRecoveredAcceptance();
        await CheckPreparedGap();
        foreach (string first in new[] { "IntervalRecap", "Summary", "NoChange" })
        {
            string path = Path.Combine(Path.GetTempPath(), "visible-manual-" + Guid.NewGuid().ToString("N"));
            var journal = new SessionJournal(path);
            var source = new Source(journal);
            var client = new Client(first);
            var backend = ApplicationRetrievalBackend.CreateManualAnswerExperiment(client, journal, ManualAnswerArm.Structured);
            var engine = new ConversationEngine(new ManualClock(), source, backend, journal,
                rollingContext: new(30), visibleManualAnswers: true);
            await using var coordinator = new SessionCoordinator(engine, source);
            source.Add(AudioChannel.Other, "Обсудили поставку.");
            Require(await coordinator.AnswerAsync(), "first acceptance");
            await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            source.Add(AudioChannel.You, "Уточнение: согласовали аренду.");
            Require(await coordinator.AnswerAsync(), "second acceptance");
            Require(!await coordinator.AnswerAsync() && coordinator.Snapshot().Activity.Contains("в очереди"), "bounded pending slot");
            source.CaptureBoundaryMs = 3000;
            client.Release.SetResult();
            await engine.WhenIdleAsync();
            var ops = journal.ModelOperations.OrderBy(o => o.Request.BoundaryMs).ToArray();
            var second = ops[1];
            Require(ops.Length == 2 && second.Request.ManualStartMs == 1000 && second.Request.BoundaryMs == 2000, "frozen interval");
            Require(client.Inputs.Count == 2 && client.Inputs[1].GetProperty("manualStartExclusiveMs").GetInt64() == 1000, "prompt interval");
            Require(second.Request.Segments.Count == (first == "IntervalRecap" ? 1 : 2), "retained evidence");
            Require(second.Phase == ModelOperationPhase.Completed && journal.Read().Messages.Last().Text == "Подтвердили аренду.", coordinator.Snapshot().Error ?? "publication");
            Require(journal.Read().Messages.Count == (first == "IntervalRecap" ? 2 : 1), "publication count");
            Require(await coordinator.AnswerAsync(), "silence acceptance");
            await engine.WhenIdleAsync();
            Require(client.Inputs.Count == 2 && journal.Read().Messages.Last().Text.Contains("новых распознанных реплик нет"), "local silence");
            var reopened = new SessionJournal(path);
            Require(reopened.Read().Messages.Count == journal.Read().Messages.Count &&
                reopened.ModelOperations.Single(o => o.OperationId == second.OperationId).Request.ManualStartMs == 1000, "journal replay");
            Console.WriteLine($"PASS {first}, interval, coalescing, local silence and journal replay");
        }
    }
    private static async Task PreCaptureSend()
    {
        var journal = new SessionJournal(Directory.CreateTempSubdirectory("sa-prestart-send-").FullName);
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock) { DemoSpeechEnabled = false };
        var client = new Client("IntervalRecap");
        var backend = ApplicationRetrievalBackend.CreateManualAnswerExperiment(client, journal, ManualAnswerArm.Structured);
        await using var engine = new ConversationEngine(clock, source, backend, journal,
            rollingContext: new(30), visibleManualAnswers: true);
        Require(engine.SendMessage("intro"), "intro admission");
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(source.Status == CaptureStatus.Stopped && engine.SendMessage("question"), "send before capture");
        engine.Start();
        client.Release.SetResult();
        await engine.WhenIdleAsync();
        Require(client.Inputs.Select(p => p.GetProperty("message").GetString()).SequenceEqual(new[] { "intro", "question" }),
            "two ordinary messages delivered once");
        Require(journal.Read().Messages.Count == 2 && journal.Transcript.Count == 0 &&
            journal.ModelOperations.All(o => o.Request.Kind == OperationKind.ConversationSend &&
                o.Phase == ModelOperationPhase.Completed && o.Request.ManualStartMs is null), "ordinary cards and intervals");
        Console.WriteLine("PASS ordinary messages before capture and Start during held turn");
    }

    private static async Task ThreeDistinctClicks()
    {
        var journal = new SessionJournal(Directory.CreateTempSubdirectory("sa-three-clicks-").FullName);
        var source = new Source(journal);
        var client = new Client("FullAnswer");
        var backend = ApplicationRetrievalBackend.CreateManualAnswerExperiment(client, journal, ManualAnswerArm.Structured);
        var engine = new ConversationEngine(new ManualClock(), source, backend, journal,
            rollingContext: new(30), visibleManualAnswers: true);
        await using var coordinator = new SessionCoordinator(engine, source);
        source.Add(AudioChannel.Other, "Первый вопрос.");
        Require(await coordinator.AnswerAsync("first"), "first click");
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Add(AudioChannel.You, "Второй вопрос.");
        Require(await coordinator.AnswerAsync("second"), "second click");
        source.Add(AudioChannel.You, "Третий вопрос.");
        Require(await coordinator.AnswerAsync("third"), "third distinct click must be admitted");
        var saved = new SessionJournal(journal.DirectoryPath).ModelOperations;
        Require(saved.Select(o => o.OperationId).Distinct().Count() == 3 &&
            saved.Select(o => o.Request.BoundaryMs).SequenceEqual(new long[] { 1000, 2000, 3000 }) &&
            saved.Select(o => o.Request.UserInstruction).SequenceEqual(new[] { "first", "second", "third" }),
            "all click identities, instructions and cutoffs must survive reopen");
        Require(coordinator.Snapshot().PendingOperations == 2, "two questions waiting");
        client.Release.SetResult();
        await engine.WhenIdleAsync();
        var reopened = new SessionJournal(journal.DirectoryPath);
        var cards = reopened.Read().Messages;
        Require(client.Inputs.Count == 2 && cards.Count == 2, "two turns and two cards: " + coordinator.Snapshot().Error);
        var grouped = reopened.ModelOperations.Single(op => op.Request.ManualMembers is not null);
        Require(grouped.Result!.MemberReplies!.Select(m => m.Id).SequenceEqual(saved.Skip(1).Select(op => op.OperationId)) &&
            cards[1].Text.Contains("Ответ на вопрос 2.") && cards[1].Text.Contains("Ответ на вопрос 3."), "ordered grouped publication");
        Console.WriteLine("PASS three clicks, two model turns, two cards and durable ordered member replies");
    }
    private static async Task CheckPreparedGap()
    {
        var journal = new SessionJournal(Path.Combine(Path.GetTempPath(), "visible-gap-" + Guid.NewGuid().ToString("N")));
        var source = new Source(journal) { CaptureBoundaryMs = 1000 };
        var request = new ProcessingRequest(Guid.NewGuid(), OperationKind.Answer, 1000, journal.Read().State, [], "", "", "")
        {
            ManualStartMs = 0, RollingContextSeconds = 30,
            CaptureGaps = [new(1, Guid.NewGuid(), Guid.NewGuid(), AudioChannel.Other, 0, null, 0, "Synthetic gap", 0)]
        };
        journal.PrepareModelOperation(new(request.OperationId, request, new("", "", "", null), ModelOperationPhase.Prepared,
            null, null, DateTimeOffset.UnixEpoch));
        var client = new Client("NoChange");
        client.Release.SetResult();
        var backend = ApplicationRetrievalBackend.CreateManualAnswerExperiment(client, journal, ManualAnswerArm.Structured);
        var engine = new ConversationEngine(new ManualClock(), source, backend, journal, rollingContext: new(30),
            deferRecoveredOperations: true, visibleManualAnswers: true);
        await using var coordinator = new SessionCoordinator(engine, source);
        await coordinator.RetryAsync();
        await engine.WhenIdleAsync();
        Require(client.Inputs.Count == 1 && journal.Read().Messages.Count == 0 &&
            journal.ModelOperations.Single().Phase == ModelOperationPhase.ValidationRejected, "gap cannot be converted to silence");
        Console.WriteLine("PASS known gap in recovered prepared evidence bypasses local silence");
    }

    private static async Task CheckRecoveredAcceptance()
    {
        var journal = new SessionJournal(Path.Combine(Path.GetTempPath(), "visible-recovered-" + Guid.NewGuid().ToString("N")));
        var source = new Source(journal) { CaptureBoundaryMs = 2000 };
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Finalization = pending.Task;
        var client = new Client("IntervalRecap");
        var backend = ApplicationRetrievalBackend.CreateManualAnswerExperiment(client, journal, ManualAnswerArm.Structured);
        var versions = new ModelOperationVersions("", "", "", null);
        var request = new ProcessingRequest(Guid.NewGuid(), OperationKind.Answer, 2000, journal.Read().State, [], "", "", "")
            { ManualStartMs = 1000, RollingContextSeconds = 30 };
        journal.PrepareModelOperation(new(request.OperationId, request, versions, ModelOperationPhase.Accepted, null, null, DateTimeOffset.UnixEpoch));
        var reopened = new SessionJournal(journal.DirectoryPath);
        var engine = new ConversationEngine(new ManualClock(), source, backend, reopened, rollingContext: new(30),
            deferRecoveredOperations: true, visibleManualAnswers: true);
        await using var coordinator = new SessionCoordinator(engine, source);
        Require(coordinator.Snapshot().CanRetry && !coordinator.Snapshot().IsBusy && client.Inputs.Count == 0, "passive reopen");
        await coordinator.RetryAsync();
        Require(coordinator.Snapshot().IsBusy && reopened.Read().Messages.Count == 0, "pending transcription is not silence");
        pending.SetException(new SttCoverageException("Synthetic missing pre-cutoff evidence."));
        await engine.WhenIdleAsync();
        Require(client.Inputs.Count == 0 && reopened.Read().Messages.Count == 0 &&
            reopened.ModelOperations.Single().Phase == ModelOperationPhase.Abandoned &&
            coordinator.Snapshot().Error!.Contains(request.OperationId.ToString("N")), "known coverage failure");
        Console.WriteLine("PASS passive reopen, explicit retry, pending STT and terminal coverage failure");
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }
}
