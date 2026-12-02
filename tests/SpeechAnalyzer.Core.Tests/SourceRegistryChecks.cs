using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SpeechAnalyzer.Core;

internal static class SourceRegistryChecks
{
    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("sa-registry-");
        var project = root.CreateSubdirectory("project");
        var conversation = root.CreateSubdirectory("conversation");
        var file = Path.Combine(project.FullName, "notes.md");
        await File.WriteAllTextAsync(file, "first");
        await File.WriteAllTextAsync(Path.Combine(project.FullName, ".env.json"), "dummy");
        Guid fileId, projectId;
        await using (var host = NotebookSourceHost.OpenConversation(conversation.FullName))
        {
            fileId = host.Register(file);
            projectId = host.RegisterProject(project.FullName);
        }
        await File.WriteAllTextAsync(file, "current");
        await using var reopened = NotebookSourceHost.OpenConversation(conversation.FullName);
        await reopened.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        async Task<JsonElement> Call(string method, Guid id, string? path = null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeClientStream(".", reopened.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(deadline.Token);
            var request = JsonSerializer.Serialize(new { method, @params = new { sourceId = id, relativePath = path } });
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), deadline.Token);
            using var reader = new StreamReader(pipe);
            using var response = JsonDocument.Parse(await reader.ReadLineAsync(deadline.Token) ?? throw new EndOfStreamException());
            return response.RootElement.Clone();
        }
        var text = await Call("browse_project", fileId);
        if (text.GetProperty("result").GetProperty("rows")[0].GetProperty("text").GetString() != "current")
            throw new Exception("Current file was not read.");
        if ((await Call("browse_project", fileId, "other.md")).GetProperty("ok").GetBoolean() ||
            (await Call("count_project_files", fileId)).GetProperty("ok").GetBoolean())
            throw new Exception("Single-file scope expanded.");
        if ((await Call("count_project_files", projectId)).GetProperty("result").GetProperty("count").GetInt32() != 1 ||
            (await Call("browse_project", projectId, ".env.json")).GetProperty("ok").GetBoolean())
            throw new Exception("Project scope changed.");
        File.Move(file, Path.Combine(project.FullName, "moved.md"));
        var missing = await Call("browse_project", fileId);
        if (missing.GetProperty("ok").GetBoolean() ||
            missing.GetProperty("error").GetString() != "Файл «notes.md» недоступен: он отсутствует по выбранному пути.")
            throw new Exception("Missing file was reported as available.");
        Console.WriteLine("PASS stable IDs, current direct Markdown, bounded selection, secret exclusion and unavailable file on reopen");
    }
}
