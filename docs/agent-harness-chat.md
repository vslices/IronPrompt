# Agent Harness Chat — experimental native client

This branch adapts IronPrompt without making Agent Harness a requirement for the upstream client. Ordinary launch retains Ollama mode. The explicit PowerShell launcher selects Harness mode, fixes the three role tags and budgets, and starts one local persistent JSONL child process on the first send. No HTTP listener, no WebView, no JIT production build, no provider fallback. The process is closed at app exit; killing the client does not guarantee remote inference stops. No automatic retry.

## Windows local smoke

Use **separate** checkouts from research campaigns. Agent Harness branch `feat/chat-stdio-bridge` (PR #5) and its pinned TSdantic dependency; prepare first with `pwsh -File scripts/harness.ps1 -Action Prepare` and verify installed exact tags with Doctor. The server must be local and cloud-disabled. Do not compete with a running benchmark.

From this checkout:

```powershell
dotnet publish IronPrompt/IronPrompt.csproj -c Release -r win-x64 --self-contained true -o publish
pwsh -File scripts/Start-HarnessChat.ps1 -HarnessRoot 'C:\path\to\agent-harness' -Principal '<installed principal tag>' -Research '<installed research tag>' -Extract '<installed extract tag>'
```

Windows NativeAOT publication requires .NET 10 SDK and native C++ build tools. A published UI does not require the .NET runtime, but the separate Harness process needs its prepared Python/uv environment and Ollama. Model configuration and budgets are explicit launcher parameters. The UI shows the principal, completion metrics, per-role usage, runtime outcomes and opt-in trace reference. A succeeded event is a runtime result, not proof of semantic integration. The transcript stays text-only; image attachment and model download/delete controls are disabled in Harness mode. No simulated streaming: final output arrives once a turn completes. No remote cancellation claim.

Visible sessions are stored separately under local application data, partitioned by configuration, and only completed turns are persisted. A failed turn is not recorded as an assistant message. Native SDK history is kept for the most recently successful session in the child process; switching or reopening is explicitly shown as visible_projection, not exact native-history restoration. A process fault requires deliberate restart, never silent fallback. Detailed behavioral capture is off by default and stays local.

The existing view/persistence architecture has not been optimized yet. No claims of measured RAM, latency or inference interference; virtualized history, incremental Markdown, live events, editable composition UI and exact native history persistence remain later work. Upstream contribution is isolated in the provider-boundary PR. Preserve the Apache-2.0 attribution.

Cross-repository CI pins Harness `916585b1d53ecf33c6936a0496b113c185e2015c` and tests the published NativeAOT provider through the actual PowerShell/uv/Python bridge, using a scripted loopback provider. The optional `-Endpoint` still has to pass Harness's literal loopback validation. No actual model or graphical UI execution is asserted by this test.

The experimental CI artifact, when its checks pass, includes the published UI, launcher, instructions and upstream license (not the Harness runtime or model weights). The unused reflection-based ViewLocator registration was removed in favor of the existing explicit compiled data templates. Session switching is disabled during Harness execution so failed turns can restore the input without crossing sessions.

Composition E2E support: explicitly supplied test storage and window settings paths keep the actual Avalonia view and ViewModel isolated from user data; the default production construction remains unchanged. The prompt and send controls have stable automation identifiers. No test transport in the production application.
