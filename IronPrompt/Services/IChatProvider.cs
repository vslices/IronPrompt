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

using System.Collections.Generic;
using System.Threading;

namespace IronPrompt.Services;

// A presentation-neutral request. The provider owns the transport and wire format.
public sealed record ChatInputMessage(string Role, string Content, string Thinking, IReadOnlyList<string> ImagePaths);
public sealed record ChatRequest(string SessionId, string Model, IReadOnlyList<ChatInputMessage> Messages);
public sealed record ChatUpdate(string Content, string Thinking, bool Done, string? ExecutionSummary = null);

public interface IChatProvider
{
    IAsyncEnumerable<ChatUpdate> StreamAsync(ChatRequest request, CancellationToken cancellationToken = default);
}
