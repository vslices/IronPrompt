using IronPrompt.Services;
using System.Net;
using System.Text;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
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
