using IronPrompt.Services;
using System.Net;
using System.Text;

if (args.Length == 1 && args[0] == "--fake-bridge")
{
    Console.WriteLine("{\"v\":1,\"type\":\"ready\",\"principal\":\"p\",\"research\":\"r\",\"extract\":\"e\"}");
    int count = 0;
    while (Console.ReadLine() is { } line)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        var row = doc.RootElement;
        var id = row.GetProperty("id").GetString();
        var session = row.GetProperty("session_id").GetString();
        var mode = ++count == 1 ? "fresh" : "native_continuation";
        Console.WriteLine("{\"v\":1,\"type\":\"result\",\"id\":\"" + id + "\",\"session_id\":\"" + session + "\",\"history_mode\":\"" + mode + "\",\"output\":\"answer\",\"error\":null,\"drained\":true,\"elapsed_seconds\":1.0,\"counts\":{\"requests\":1,\"input_tokens\":10,\"output_tokens\":2},\"model_usage\":[],\"events\":[],\"behavior_trace\":null}");
    }
    return;
}

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
if (args.Length == 3 && args[0] == "--real-bridge")
{
    using var real = new HarnessChatProvider(new HarnessConfiguration(args[1], "principal", "research", "extract",
        Seconds: 15, Endpoint: args[2]));
    var request = new ChatRequest("integration-session", "principal", [new("user", "Extract: Name must be unique", "", [])]);
    await foreach (var update in real.StreamAsync(request))
        Check(update.Content == "Integrated" && update.ExecutionSummary!.Contains("extract: succeeded") &&
            update.ExecutionSummary.Contains("fresh"), "real first turn and delegation");
    var next = new ChatRequest("integration-session", "principal",
        [new("user", "Extract: Name must be unique", "", []), new("assistant", "Integrated", "", []), new("user", "Continue.", "", [])]);
    await foreach (var update in real.StreamAsync(next))
        Check(update.Content == "Integrated" && update.ExecutionSummary!.Contains("native_continuation"), "real continuation");
    Console.WriteLine("Real local bridge passed (scripted provider, no model inference).");
    return;
}

var path = Path.GetTempFileName();
try
{
    await File.WriteAllBytesAsync(path, [1,2,3]);
    var handler = new Handler("{\"message\":{\"content\":\"answer\",\"thinking\":\"reason\"},\"done\":false}\n{\"done\":true}\n");
    using var client = new HttpClient(handler);
    var provider = new OllamaChatProvider(client);
    var request = new ChatRequest("session-1", "test:model",
        [new("assistant", "previous", "old reason", []), new("user", "question", "", [path])]);
    var updates = new List<ChatUpdate>();
    await foreach (var update in provider.StreamAsync(request)) updates.Add(update);
    Check(updates.Count == 2 && updates[0].Content == "answer" && updates[0].Thinking == "reason" && updates[1].Done, "chunk projection");
    using var json = System.Text.Json.JsonDocument.Parse(handler.Body!);
    Check(handler.Uri == "http://localhost:11434/api/chat" && json.RootElement.GetProperty("stream").GetBoolean(), "endpoint");
    var messages = json.RootElement.GetProperty("messages");
    Check(messages[0].GetProperty("content").GetString() == "<think>\nold reason\n</think>\nprevious", "history projection");
    Check(messages[1].GetProperty("images")[0].GetString() == "AQID", "image projection");

    handler.Response = "{\"message\":{\"content\":\"partial\"},\"done\":false}\n";
    try { await foreach (var _ in provider.StreamAsync(request)) {} throw new Exception("missing EOF check"); }
    catch (EndOfStreamException) {}
    handler.Response = "{\"error\":\"model unavailable\"}\n";
    try { await foreach (var _ in provider.StreamAsync(request)) {} throw new Exception("missing error check"); }
    catch (InvalidDataException) {}
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await foreach (var _ in provider.StreamAsync(request, cancelled.Token)) {} throw new Exception("missing cancellation"); }
    catch (OperationCanceledException) {}
    using var harness = new HarnessChatProvider(new HarnessConfiguration(".", "p", "r", "e"), () =>
    {
        var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!);
        info.ArgumentList.Add("--fake-bridge");
        return info;
    });
    var a = new ChatRequest("s", "p", [new("user", "hello", "", [])]);
    var b = new ChatRequest("s", "p", [new("user", "hello", "", []), new("assistant", "answer", "", []), new("user", "again", "", [])]);
    await foreach (var update in harness.StreamAsync(a))
        Check(update.Done && update.Content == "answer" && update.ExecutionSummary!.Contains("fresh"), "first bridge result");
    await foreach (var update in harness.StreamAsync(b))
        Check(update.Done && update.ExecutionSummary!.Contains("native_continuation"), "persistent bridge result");
    Console.WriteLine("Provider smoke checks passed.");
}
finally { File.Delete(path); }

sealed class Handler(string response) : HttpMessageHandler
{
    public string Response { get; set; } = response;
    public string? Body { get; private set; }
    public string? Uri { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri = request.RequestUri?.ToString();
        Body = await request.Content!.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response, Encoding.UTF8, "application/x-ndjson") };
    }
}
