// Copyright 2026 Arda Ceylan
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IronPrompt.Services;

public sealed record HarnessConfiguration(string Root, string Principal, string Research, string Extract,
    int Seconds = 180, int Requests = 16, int Tokens = 16000, int Delegations = 4, string Capture = "operational",
    string Endpoint = "http://127.0.0.1:11434/v1")
{
    public static HarnessConfiguration? FromEnvironment()
    {
        var root = Environment.GetEnvironmentVariable("IRONPROMPT_HARNESS_ROOT");
        if (root is null) return null;
        string Read(string name) => Environment.GetEnvironmentVariable("IRONPROMPT_HARNESS_" + name)
            ?? throw new InvalidOperationException("Missing Harness configuration: " + name);
        int Number(string name, int fallback, int min, int max)
        {
            var raw = Environment.GetEnvironmentVariable("IRONPROMPT_HARNESS_" + name);
            if (raw is null) return fallback;
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                throw new InvalidOperationException("Invalid Harness configuration: " + name);
            return n;
        }
        var capture = Environment.GetEnvironmentVariable("IRONPROMPT_HARNESS_CAPTURE") ?? "operational";
        if (capture is not ("operational" or "behavioral" or "full"))
            throw new InvalidOperationException("Invalid Harness capture mode.");
        return new(Path.GetFullPath(root), Read("PRINCIPAL"), Read("RESEARCH"), Read("EXTRACT"),
            Number("SECONDS",180,1,3600), Number("REQUESTS",16,1,10000),
            Number("TOKENS",16000,1,10000000), Number("DELEGATIONS",4,0,10000), capture,
            Environment.GetEnvironmentVariable("IRONPROMPT_HARNESS_ENDPOINT") ?? "http://127.0.0.1:11434/v1");
    }

    public string StorageKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\n", Root, Principal, Research, Extract, Seconds.ToString(CultureInfo.InvariantCulture),
            Requests.ToString(CultureInfo.InvariantCulture), Tokens.ToString(CultureInfo.InvariantCulture),
            Delegations.ToString(CultureInfo.InvariantCulture), Capture, Endpoint))))[..24];

    internal ProcessStartInfo StartInfo()
    {
        var script = Path.Combine(Root, "scripts", "harness.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("Harness launcher missing.", script);
        var info = new ProcessStartInfo("pwsh") { WorkingDirectory = Root };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", script, "-Action", "ChatBridge",
            "-Principal", Principal, "-Research", Research, "-Extract", Extract,
            "-Seconds", Seconds.ToString(CultureInfo.InvariantCulture), "-Requests", Requests.ToString(CultureInfo.InvariantCulture),
            "-Tokens", Tokens.ToString(CultureInfo.InvariantCulture), "-Delegations", Delegations.ToString(CultureInfo.InvariantCulture),
            "-Capture", Capture, "-Endpoint", Endpoint })
            info.ArgumentList.Add(arg);
        return info;
    }
}

public sealed class HarnessTurnException(string code) : Exception("Harness turn failed: " + code);

/// <summary>One persistent local bridge. No inference transport fallback or automatic resend.</summary>
public sealed class HarnessChatProvider : IChatProvider, IDisposable
{
    private const int MaxLine = 4 * 1024 * 1024;
    private readonly Func<ProcessStartInfo> _startInfo;
    private Process? _process;
    private int _inFlight;
    private bool _disposed;
    public bool Faulted { get; private set; }
    public HarnessConfiguration Configuration { get; }

    public HarnessChatProvider(HarnessConfiguration configuration) : this(configuration, configuration.StartInfo) { }
    internal HarnessChatProvider(HarnessConfiguration configuration, Func<ProcessStartInfo> startInfo)
    {
        Configuration = configuration;
        _startInfo = startInfo;
    }

    public async IAsyncEnumerable<ChatUpdate> StreamAsync(ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return await TurnAsync(request, cancellationToken);
    }

    private static string Encode(ChatRequest request, string id)
    {
        if (request.Messages.Count is < 1 or > 513 || request.Messages.Count % 2 != 1 ||
            string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length > 128)
            throw new InvalidOperationException("Invalid or too long conversation transcript.");
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("op", "turn");
            writer.WriteString("id", id);
            writer.WriteString("session_id", request.SessionId);
            writer.WriteStartArray("messages");
            for (int i = 0; i < request.Messages.Count; i++)
            {
                var message = request.Messages[i];
                if (message.Role != (i % 2 == 0 ? "user" : "assistant") || message.ImagePaths.Count != 0 ||
                    message.Content.Length > MaxLine)
                    throw new InvalidOperationException("Harness requires an alternating text-only conversation.");
                writer.WriteStartObject();
                writer.WriteString("role", message.Role);
                writer.WriteString("content", message.Content);
                writer.WriteEndObject();
                writer.Flush();
                if (buffer.Length >= MaxLine) throw new InvalidOperationException("Harness transcript exceeds 4 MiB.");
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (buffer.Length >= MaxLine) throw new InvalidOperationException("Harness transcript exceeds 4 MiB.");
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private async Task<JsonDocument> ReadAsync(CancellationToken token)
    {
        var line = await _process!.StandardOutput.ReadLineAsync(token);
        if (line is null) throw new EndOfStreamException("Harness bridge closed.");
        if (Encoding.UTF8.GetByteCount(line) >= MaxLine) throw new InvalidDataException("Harness response too large.");
        var doc = JsonDocument.Parse(line);
        try
        {
            if (doc.RootElement.GetProperty("v").GetInt32() != 1)
                throw new InvalidDataException("Unsupported Harness protocol version.");
            return doc;
        }
        catch { doc.Dispose(); throw; }
    }

    private async Task StartAsync(CancellationToken token)
    {
        if (_process is not null)
        {
            if (_process.HasExited) throw new EndOfStreamException("Harness bridge stopped.");
            return;
        }
        var info = _startInfo();
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        info.StandardOutputEncoding = Encoding.UTF8;
        _process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Harness bridge.");
        _process.StandardInput.NewLine = "\n";
        _process.ErrorDataReceived += (_, _) => { }; // Drain diagnostics without retaining conversation data.
        _process.BeginErrorReadLine();
        using var ready = await ReadAsync(token);
        var row = ready.RootElement;
        if (row.GetProperty("type").GetString() != "ready" ||
            row.GetProperty("principal").GetString() != Configuration.Principal ||
            row.GetProperty("research").GetString() != Configuration.Research ||
            row.GetProperty("extract").GetString() != Configuration.Extract)
            throw new InvalidDataException("Unexpected Harness readiness or model roles.");
    }

    private async Task<ChatUpdate> TurnAsync(ChatRequest request, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _inFlight, 1) != 0) throw new InvalidOperationException("Harness is busy.");
        try
        {
            if (_disposed || Faulted) throw new InvalidOperationException("Harness bridge unavailable; restart deliberately.");
            if (request.Model != Configuration.Principal)
                throw new InvalidOperationException("Conversation model differs from configured principal.");
            var id = Guid.NewGuid().ToString("N");
            var json = Encode(request, id); // Validation failure before writing is not a transport failure.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(Configuration.Seconds + 90));
            try
            {
                await StartAsync(deadline.Token);
                await _process!.StandardInput.WriteLineAsync(json.AsMemory(), deadline.Token);
                await _process.StandardInput.FlushAsync(deadline.Token);
                using var result = await ReadAsync(deadline.Token);
                var row = result.RootElement;
                if (row.GetProperty("type").GetString() != "result" ||
                    row.GetProperty("id").GetString() != id || row.GetProperty("session_id").GetString() != request.SessionId)
                    throw new InvalidDataException("Unexpected Harness result identity or fatal response.");
                bool drained = row.GetProperty("drained").GetBoolean();
                var error = row.GetProperty("error").GetString();
                if (!drained || error == "worker_not_stopped")
                    throw new InvalidDataException("Harness worker did not stop; remote execution may still be active.");
                if (error is not null) throw new HarnessTurnException(error);
                var output = row.GetProperty("output").GetString() ?? throw new InvalidDataException("Missing Harness answer.");
                var mode = row.GetProperty("history_mode").GetString();
                if (mode is not ("fresh" or "native_continuation" or "visible_projection"))
                    throw new InvalidDataException("Unknown history mode.");
                var counts = row.GetProperty("counts");
                var summary = new StringBuilder();
                summary.Append(CultureInfo.InvariantCulture,
                    $"Harness · {row.GetProperty("elapsed_seconds").GetDouble():F1}s · {counts.GetProperty("requests").GetInt32()} requests · {counts.GetProperty("input_tokens").GetInt64()}/{counts.GetProperty("output_tokens").GetInt64()} input/output tokens · {mode}");
                foreach (var item in row.GetProperty("model_usage").EnumerateArray())
                {
                    var usage = item.GetProperty("counts");
                    summary.Append(CultureInfo.InvariantCulture,
                        $"\n{item.GetProperty("role").GetString()} ({item.GetProperty("model_id").GetString()}): {usage.GetProperty("input_tokens").GetInt64()}/{usage.GetProperty("output_tokens").GetInt64()} tokens");
                }
                foreach (var item in row.GetProperty("events").EnumerateArray())
                {
                    summary.Append(CultureInfo.InvariantCulture,
                        $"\n{item.GetProperty("capability_id").GetString()}: {item.GetProperty("outcome").GetString()}");
                    if (item.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                        summary.Append(" (").Append(reason.GetString()).Append(')');
                }
                if (row.TryGetProperty("behavior_trace", out var trace) && trace.ValueKind == JsonValueKind.Object)
                    summary.Append("\nLocal trace: ").Append(trace.GetProperty("file").GetString())
                        .Append(trace.GetProperty("complete").GetBoolean() ? " (complete)" : " (incomplete)");
                return new ChatUpdate(output, "", true, summary.ToString());
            }
            catch (HarnessTurnException) { throw; }
            catch (Exception ex)
            {
                Faulted = true;
                Stop();
                throw new InvalidOperationException("Harness connection failed. No retry or fallback; check the local bridge before restarting.", ex);
            }
        }
        finally { Volatile.Write(ref _inFlight, 0); }
    }

    private void Stop()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(500)) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
