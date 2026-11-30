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

using IronPrompt.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace IronPrompt.Services;

public sealed class OllamaChatProvider(HttpClient client) : IChatProvider
{
    public async IAsyncEnumerable<ChatUpdate> StreamAsync(ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var data = new OllamaChatRequest { Model = request.Model, Stream = true };
        foreach (var message in request.Messages)
        {
            var content = message.Content;
            // Preserve the original IronPrompt Ollama transcript projection.
            if (message.Role == "assistant" && !string.IsNullOrEmpty(message.Thinking))
                content = $"<think>\n{message.Thinking}\n</think>\n{content}";
            var wire = new OllamaChatMessage { Role = message.Role, Content = content };
            if (message.ImagePaths.Count > 0)
            {
                wire.Images = new List<string>();
                foreach (var path in message.ImagePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(path))
                        wire.Images.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(path, cancellationToken)));
                }
            }
            data.Messages.Add(wire);
        }

        using var body = new StringContent(JsonSerializer.Serialize(data, OllamaJsonContext.Default.OllamaChatRequest),
            Encoding.UTF8, "application/json");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/api/chat") { Content = body };
        using var response = await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var chunk = JsonSerializer.Deserialize(line, OllamaJsonContext.Default.OllamaChatResponseChunk)
                ?? throw new InvalidDataException("Empty Ollama response.");
            if (!string.IsNullOrEmpty(chunk.Error))
                throw new InvalidDataException(chunk.Error);
            if (chunk.Message is { } message)
                yield return new ChatUpdate(message.Content, message.Thinking, chunk.Done);
            else if (chunk.Done)
                yield return new ChatUpdate("", "", true);
            if (chunk.Done) yield break;
        }
        throw new EndOfStreamException("Ollama response ended without a completion marker.");
    }
}
