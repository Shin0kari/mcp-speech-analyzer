using System.Threading.Channels;
using SpeechAnalyzer.Core;

internal static class SourceFifoChecks
{
    private sealed record Call(ProcessingRequest Request, TaskCompletionSource Done);
    private sealed class Backend : IModelBackend
    {
        public readonly Channel<Call> Calls = Channel.CreateUnbounded<Call>();
        public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Calls.Writer.WriteAsync(new(request, done), token);
            await done.Task.WaitAsync(token);
            return new(request.Previous with { ProcessedThroughMs = request.BoundaryMs },
                request.Kind == OperationKind.Background ? null : request.Kind.ToString());
        }
        public async Task<Call> Next(OperationKind kind)
        {
            var call = await Calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(call.Request.Kind == kind);
            return call;
        }
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("FIFO assertion failed.");
    }

    public static async Task Run()
    {
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock) { DemoSpeechEnabled = false, FinalizationDelay = TimeSpan.Zero };
        var journal = new SessionJournal(Directory.CreateTempSubdirectory("sa-fifo-").FullName);
        var backend = new Backend();
        await using var engine = new ConversationEngine(clock, source, backend, journal);
        engine.Start();
        source.Inject("first question", AudioChannel.You, delay: TimeSpan.FromSeconds(40));
        Require(engine.Answer("first"));
        clock.Advance(40); engine.Pulse();
        var answer = await backend.Next(OperationKind.Answer);
        clock.Advance(10);
        var preparationId = engine.PrepareSource(Guid.NewGuid(), "synthetic", true);
        Require(preparationId.HasValue);
        source.Inject("later speech", AudioChannel.Other);
        clock.Advance(10);
        answer.Done.SetResult();
        var preparation = await backend.Next(OperationKind.SourcePreparation);
        Require(journal.Read().Messages.Count == 1 && preparation.Request.Segments.Count == 0);
        engine.Pulse();
        Require(journal.ModelOperations.Last().Phase == ModelOperationPhase.Accepted);
        clock.Advance(10); preparation.Done.SetResult();
        var background = await backend.Next(OperationKind.Background);
        Require(journal.Read().State.ProcessedThroughMs == answer.Request.BoundaryMs);
        Require(journal.Read().Messages.Count(m => m.OperationId == preparationId) == 1);
        Require(background.Request.Segments.Single().Text == "later speech");
        clock.Advance(10); background.Done.SetResult();
        await engine.WhenIdleAsync();
        var reopened = new SessionJournal(journal.DirectoryPath);
        Require(reopened.ModelOperations.Count == 3 && reopened.ModelOperations.All(o => o.Phase == ModelOperationPhase.Completed));
        Require(reopened.Read().Messages.Count == 2);
        Console.WriteLine("PASS 00:40 Answer, 00:50 preparation admitted, 01:00 Answer saved/preparation dispatched/Background admitted, 01:10 card saved/Background dispatched, 01:20 silent commit; journal reopened");
        foreach (bool questionFirst in new[] { true, false })
            await Order(questionFirst);
        await SaturatedRegistry();
        await TwoBackgrounds();
        await Recovery();
        await CancelRecovered();
    }

    private static async Task SaturatedRegistry()
    {
        var path = Directory.CreateTempSubdirectory("sa-full-queue-").FullName;
        var journal = new SessionJournal(path);
        var clock = new ManualClock();
        var backend = new Backend();
        await using var host = NotebookSourceHost.OpenConversation(path);
        await using var engine = new ConversationEngine(clock, new SimulatedTranscriptSource(clock), backend, journal);
        Guid? Submit(int index) => engine.PrepareSelectedSource(host, Path.Combine(path, $"file-{index}.md"), false);
        Require(Submit(0).HasValue);
        var first = await backend.Next(OperationKind.SourcePreparation);
        for (int index = 1; index <= 16; index++) Require(Submit(index).HasValue);
        string registry = Path.Combine(path, "selected-sources.json");
        string before = File.ReadAllText(registry);
        Require(Submit(17) is null && File.ReadAllText(registry) == before && journal.ModelOperations.Count == 17);
        first.Done.SetResult();
        for (int index = 1; index <= 16; index++) (await backend.Next(OperationKind.SourcePreparation)).Done.SetResult();
        await engine.WhenIdleAsync();
        Require(journal.Read().Messages.Count == 17);
        Console.WriteLine("PASS saturated queue leaves reader registry and journal unchanged; accepted selections complete once");
    }

    private static async Task Order(bool questionFirst)
    {
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock) { DemoSpeechEnabled = false, FinalizationDelay = TimeSpan.Zero };
        var backend = new Backend();
        await using var engine = new ConversationEngine(clock, source, backend, new MemoryConversationStore());
        engine.Start();
        engine.PrepareSource(Guid.NewGuid(), "source", true);
        var prep = await backend.Next(OperationKind.SourcePreparation);
        if (questionFirst) Require(engine.Answer("typed"));
        source.Inject("new", AudioChannel.Other);
        clock.Advance(60); engine.Pulse();
        if (!questionFirst) Require(engine.Answer("typed"));
        long cutoff = source.CaptureBoundaryMs;
        source.Inject("after click", AudioChannel.You);
        prep.Done.SetResult();
        var one = await backend.Next(questionFirst ? OperationKind.Answer : OperationKind.Background);
        one.Done.SetResult();
        var two = await backend.Next(questionFirst ? OperationKind.Background : OperationKind.Answer);
        var question = questionFirst ? one : two;
        Require(question.Request.BoundaryMs <= cutoff && question.Request.Segments.All(s => s.Text != "after click"));
        two.Done.SetResult(); await engine.WhenIdleAsync();
        Console.WriteLine($"PASS preparation then {one.Request.Kind} then {two.Request.Kind}; click cutoff preserved");
    }

    private static async Task CancelRecovered()
    {
        string dir = Directory.CreateTempSubdirectory("sa-reopen-cancel-").FullName;
        var journal = new SessionJournal(dir);
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock);
        var backend = new Backend();
        var versions = new ModelOperationVersions("", "", "", null);
        var prep = new ProcessingRequest(Guid.NewGuid(), OperationKind.SourcePreparation, 0,
            ConversationState.Empty, [], "", "", """{"name":"test","project":false}""");
        var question = prep with { OperationId = Guid.NewGuid(), Kind = OperationKind.Answer, UserInstruction = "follow up" };
        foreach (var request in new[] { prep, question })
            journal.PrepareModelOperation(new(request.OperationId, request, versions, ModelOperationPhase.Accepted, null, null, clock.UtcNow));
        await using (var paused = new ConversationEngine(clock, source, backend, journal, deferRecoveredOperations: true))
            Require(paused.CancelPreparation(prep.OperationId));
        var reopened = new SessionJournal(dir);
        await using var resumed = new ConversationEngine(clock, source, backend, reopened, deferRecoveredOperations: true);
        resumed.Retry();
        var call = await backend.Next(OperationKind.Answer);
        Require(call.Request.OperationId == question.OperationId);
        call.Done.SetResult();
        await resumed.WhenIdleAsync();
        Require(reopened.Read().Messages.Single().OperationId == question.OperationId &&
            reopened.FindModelOperation(prep.OperationId)?.Phase == ModelOperationPhase.Abandoned);
        Console.WriteLine("PASS reopen between cancellation and dispatch preserves original waiting question");
    }

    private static async Task Recovery()
    {
        var path = Directory.CreateTempSubdirectory("sa-source-replay-").FullName;
        var journal = new SessionJournal(path);
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock) { DemoSpeechEnabled = false };
        var backend = new Backend();
        var prep = new ProcessingRequest(Guid.NewGuid(), OperationKind.SourcePreparation, 0, ConversationState.Empty,
            [], "", "", """{"name":"example","project":true}""");
        var question = new ProcessingRequest(Guid.NewGuid(), OperationKind.Answer, 0, ConversationState.Empty,
            [], "follow up", "", "");
        var versions = new ModelOperationVersions("", "", "", null);
        journal.PrepareModelOperation(new(prep.OperationId, prep, versions, ModelOperationPhase.Prepared, null, null, clock.UtcNow));
        journal.PrepareModelOperation(new(question.OperationId, question, versions, ModelOperationPhase.Accepted, null, null, clock.UtcNow));
        var partial = CodexModelBackend.ParseResult(prep, """{"coverage":"partial","summary":"A result file was unavailable."}""");
        journal.AdvanceModelOperation(prep.OperationId, ModelOperationPhase.ResultReceived, result: partial);
        journal = new SessionJournal(path);
        await using var engine = new ConversationEngine(clock, source, backend, journal, deferRecoveredOperations: true);
        Require(journal.Read().Messages.Count == 0 && !engine.Snapshot().IsBusy);
        await using var host = NotebookSourceHost.OpenConversation(path);
        Require(engine.PrepareSelectedSource(host, Path.Combine(path, "rejected.md"), false) is null);
        Require(!File.Exists(Path.Combine(path, "selected-sources.json")) && journal.ModelOperations.Count == 2);
        engine.Retry();
        var next = await backend.Next(OperationKind.Answer);
        Require(journal.Read().Messages.Single().Text.Contains("частично") && next.Request.OperationId == question.OperationId);
        next.Done.SetResult();
        await engine.WhenIdleAsync();
        var final = new SessionJournal(path);
        Require(final.Read().Messages.Select(m => m.OperationId).SequenceEqual(new[] { prep.OperationId, question.OperationId }));
        Require(final.ModelOperations.All(item => item.Phase == ModelOperationPhase.Completed));
        Console.WriteLine("PASS recovery after saved partial preparation, exactly one publication, waiting question dispatched once");
    }
    private static async Task TwoBackgrounds()
    {
        var clock = new ManualClock();
        var source = new SimulatedTranscriptSource(clock) { DemoSpeechEnabled = false, FinalizationDelay = TimeSpan.Zero };
        var backend = new Backend();
        await using var engine = new ConversationEngine(clock, source, backend, new MemoryConversationStore());
        engine.Start();
        engine.PrepareSource(Guid.NewGuid(), "source", true);
        var prep = await backend.Next(OperationKind.SourcePreparation);
        foreach (var text in new[] { "one", "two" })
        {
            source.Inject(text, AudioChannel.Other);
            clock.Advance(60); engine.Pulse();
            for (int i = 0; i < 20; i++) engine.Pulse();
        }
        Require(engine.Snapshot().PendingOperations == 2);
        clock.Advance(10); prep.Done.SetResult();
        var first = await backend.Next(OperationKind.Background);
        Require(first.Request.Segments.Single().Text == "one");
        first.Done.SetResult();
        var second = await backend.Next(OperationKind.Background);
        Require(second.Request.Segments.Single().Text == "two");
        second.Done.SetResult(); await engine.WhenIdleAsync();
        Console.WriteLine("PASS 02:10 Background 1 before Background 2; repeated ticks bounded");
    }
}
