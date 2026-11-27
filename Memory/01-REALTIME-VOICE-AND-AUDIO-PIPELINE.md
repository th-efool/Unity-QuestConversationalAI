# 01 — Realtime Voice, WebSocket Transport, Tools & 24kHz Audio Playback

> **Scope**: `com.convai.openai/Runtime/Scripts/**`, `com.convai.openai/Runtime/Common/**`.
> **Update Rule**: If you modify WebSocket connection logic, event handlers, tool execution, `PcmAudioPlayer`, `MicrophoneStreamer`, `OpenAIConfig`, `ArtureRelaySettings`, or voice speed, update this file before completing your turn.

---

## 1. Architectural Flow (`RealtimeConversationManager`)

```text
RealtimeConversationManager.Awake()
   ├── PrewarmCloudRelay() (skipped when ArtureRelaySettings.isDirectOpenAI == true)
   └── EnsureRagBridge() -> attaches & registers RagConversationBridge + starts RagLocalCache

RealtimeConversationManager.StartAgent()
   ├── Resolves connection mode via ArtureRelaySettings.LoadOrDefault():
   │    ├── Mode A (Direct OpenAI): wss://api.openai.com/v1/realtime?model=<model>
   │    │   Headers: Authorization: Bearer <openAIApiKey>
   │    └── Mode B (WebSocket Relay): wss://<relay-host>/realtime?assetCode=<assetCode>
   │        Headers: Authorization: Bearer <relayAccessToken>
   │        (Auto-falls back to Mode A after 5 relay connection failures if openAIApiKey is present)
   │
   ├── WebSocket Open -> OpenAI sends `session.created`
   ├── SendSessionUpdate() -> sends GA Realtime `session.update`:
   │    ├── type: "realtime", output_modalities: ["audio"]
   │    ├── audio.input: 24kHz PCM16, gpt-4o-mini-transcribe, near_field noise reduction, server_vad (350ms silence)
   │    ├── audio.output: 24kHz PCM16, voice, speed: voiceSpeed (default 1.15f)
   │    └── tools: merged Inspector ToolBindings + AgentToolRegistry (RAG `search_knowledge_base`, etc.)
   │
   └── Runtime Loop (Update -> websocket.DispatchMessageQueue()):
        ├── Incoming Audio (`response.output_audio.delta`) -> PcmAudioPlayer.EnqueueBase64Audio()
        ├── Incoming Tool Call (`response.function_call_arguments.done` / `response.output_item.done`) ->
        │     ExecuteToolCallIfReady() -> sends `conversation.item.create` (function_call_output) + `response.create`
        └── Incoming Transcript (`conversation.item.input_audio_transcription.completed`) -> fires `onUserTranscript`
```

---

## 2. Core Files & Exact Responsibilities

| File Path (under `com.convai.openai/`) | Class | Key Responsibilities & Invariants |
| :--- | :--- | :--- |
| `Runtime/Scripts/RealtimeConversationManager.cs` | `RealtimeConversationManager` | Central WebSocket client (`NativeWebSocket`), event router (`OnSocketMessage`), tool execution coordinator (`ExecuteToolCallIfReady`), text message sender (`SendUserTextMessage`), barge-in canceller (`InterruptNow` / `TryCancelAssistantResponse`), `voiceSpeed = 1.15f`, and `[Latency]` first-audio telemetry logger. |
| `Runtime/Scripts/ArtureRelaySettings.cs` | `ArtureRelaySettings` | Resolves runtime connection config with `OpenAIConfig.asset` as the single authoritative source of truth. Does not allow `ArtureRelayConnection.json` to override `openAIApiKey`. Exposes `isDirectOpenAI` (`true` by default when `preferDirectOpenAI` is enabled on `OpenAIConfig`), `directOpenAIUrl` (`wss://api.openai.com/v1/realtime`), and masked diagnostic logging on load. |
| `Runtime/Scripts/OpenAIConfig.cs` | `OpenAIConfig : ScriptableObject` | Stores `relayWebsocketUrl`, `deviceRelayUrl`, `relayAccessToken`, `assetCode`, multi-tenant & worker identity (`corporationCode`, `corporationName`, `factoryCode`, `factoryName`, `workerName`, `workerPhone`, `defaultTaskType`), serverless transcript sync (`websiteApiBaseUrl`, `websiteIngestKey`, `transcriptSyncIntervalSeconds`), `directOpenAIWebsocketUrl`, `fallbackOpenAIApiKey` (with `apiKey` property accessor), `preferDirectOpenAI`, and `vectorDbConfig`. |
| `Runtime/Scripts/ConversationTranscriptUploader.cs` | `ConversationTranscriptUploader` | Buffers conversation transcripts, tool executions, and RAG lookups in Direct OpenAI mode and uploads them periodically (`transcriptSyncIntervalSeconds`, min 15s, default 120s) and on disable/quit to the configured `websiteApiBaseUrl` ingest endpoint (`x-arture-ingest-key`). Spools failed/offline payloads to `Application.persistentDataPath/pending_transcripts` and retries on startup. |
| `Runtime/Scripts/AgentToolRegistry.cs` | `AgentToolRegistry` | Static registry mapping tool names to async `Func<JObject, Task<object>>` handlers and `JArray` tool schemas for `session.update`. Used by `RagConversationBridge` (`search_knowledge_base`) and custom runtime tools. |
| `Runtime/Scripts/ToolBindings.cs` | `ToolBindings`, `ToolSpec` | Inspector-configurable UnityEvent tool bindings merged with `AgentToolRegistry` during `BuildAllToolsSpec()`. |
| `Runtime/Scripts/ToolCallState.cs` | `ToolCallState` | Tracks in-flight function calls (`callId`, `name`, streamed `arguments` buffer) and prevents duplicate execution across `arguments.done` and `output_item.done`. |
| `Runtime/Scripts/OpenAIWebSocketEvents.cs` | `OpenAIWebSocketEvents` | Strongly-typed JSON payload builders for OpenAI Realtime API client events (`session.update`, `input_audio_buffer.append`, `conversation.item.create`, `response.create`). |
| `Runtime/Scripts/RealtimeTextChatProp.cs` | `RealtimeTextChatProp` | World-space / Canvas text chat UI helper bound to `RealtimeConversationManager`. |
| `Runtime/Common/PcmAudioPlayer.cs` | `PcmAudioPlayer` | Decodes base64 24kHz PCM16 chunks into `AudioClip`s, queues them, plays sequentially, `Destroy()`s finished clips to prevent native memory leaks, and exposes **`IsPlaying`** (`audioSource.isPlaying \|\| _clipQueue.Count > 0`). |
| `Runtime/Common/MicrophoneStreamer.cs` | `MicrophoneStreamer` | Basic microphone capture component for standalone sample scenes. |
| `Runtime/Common/ImageEncodingUtil.cs` | `ImageEncodingUtil` | Texture2D / RenderTexture to base64 JPEG/PNG encoding helper for multimodal vision turns. |

---

## 3. Hard Audio, Latency & Anti-Spam Invariants (DO NOT BREAK)

1. **Queue-Aware Playback State (`PcmAudioPlayer.IsPlaying`)**:
   - OpenAI sends `response.output_audio.done` as soon as the last audio packet finishes *downloading*, which is 1–4 seconds before `PcmAudioPlayer` finishes playing queued clips.
   - `audioSource.isPlaying` briefly turns `false` on the 1-frame boundary between two queued `AudioClip`s.
   - Therefore, `PcmAudioPlayer.IsPlaying` MUST return `(audioSource != null && audioSource.isPlaying) || _clipQueue.Count > 0` so downstream echo gates never open between clips.
2. **Native `AudioClip` Memory Cleanup**:
   - `PcmAudioPlayer.Update()` must call `Destroy(_activeClip)` once a dynamically created `AudioClip.Create(...)` finishes playing, and `StopImmediately()` must `Destroy()` all queued clips before clearing `_clipQueue`.
3. **No Per-Delta `onUserTranscript` or Per-Item `Debug.Log` Spam**:
   - `HandleInputTranscriptDelta` in `RealtimeConversationManager.cs` is intentionally a no-op; only `HandleInputTranscriptCompleted` invokes `onUserTranscript` once per finished user utterance (prevents triggering RAG proactive search on every syllable).
   - `conversation.item.added` and `conversation.item.done` route to `HandleNoop()`. Never place `Debug.Log` inside high-frequency WebSocket message handlers.
4. **Guarded `response.cancel`**:
   - `TryCancelAssistantResponse()` only sends `{"type":"response.cancel"}` when `_responseActive == true`, and `HandleError` suppresses benign `response_cancel_not_active` and `input_audio_buffer_commit_empty` messages.
5. **Voice Output Speed (`1.15x`)**:
   - `RealtimeConversationManager.voiceSpeed` defaults to `1.15f` (`[Range(0.5f, 1.5f)]`) and is sent in `session.audio.output.speed` inside `SendSessionUpdate()`.

---

## 4. Where to Butt In (Extension Points for Agents)

- **Registering a New Async C# Function Tool at Runtime**:
  - Call `AgentToolRegistry.Register(new AgentTool { Name = "my_tool", Description = "...", ParametersSchema = JObject.Parse(...), ExecuteAsync = async args => { ... } })` before or during a session, then call `RealtimeConversationManager.SendSessionUpdate()` if the socket is already open.
- **Handling Custom Relay WebSocket Events**:
  - Add a new `case "your.custom.event":` inside `RealtimeConversationManager.OnSocketMessage(byte[] bytes)` (around lines 450–480 where `arture.knowledge` and `arture.worker` are handled).
- **Adjusting Voice Speed or Turn Detection**:
  - Modify `voiceSpeed`, `vadThreshold`, or `silenceDurationMs` on `RealtimeConversationManager` and call `SendSessionUpdate()`.


### Assistant item events

RealtimeConversationManager publishes AgentItemDelta(itemId, text) and AgentItemFinished(itemId, text, interrupted). Consumers own subscription lifecycle. Input transcription deltas do not publish onUserTranscript.

### Robustness Invariants (audit fixes, v1.4.0)

- **Event isolation**: `OnSocketMessage` wraps routing (`RouteSocketEvent`) in try/catch; NativeWebSocket clears its queue before dispatch, so one throwing handler must never drop later events (e.g. `response.done`).
- **Relay fallback counter**: `_relayFailures` resets only in `HandleSessionUpdated`, not `OnOpen`, so a relay that opens then drops still reaches the 5-failure direct-OpenAI fallback.
- **Cancelled responses**: `response.created` records `_activeResponseId`; `TryCancelAssistantResponse` marks it cancelled and only sends `response.cancel` when `_responseActive || _responseCreateSent`. Audio/transcript deltas and function calls from cancelled responses are dropped. Function calls with `status:"incomplete"` are never executed. `HandleError` ignores `response_cancel_not_active`.
- **Shutdown**: detaches `_ws` before closing, calls `CancelConnection()` when still connecting (no orphan sockets), and `OnEnable` resumes after a disable-triggered shutdown. `OnOpen` ignores non-current sockets.
- **Per-turn knowledge**: `MarkTurnStart` resets `KnowledgeStatus`/`KnowledgeSourcesSummary` so stale sources are never appended to later `Machine_ShowAnswer` calls.
- **Voice lock**: `HasReceivedAssistantAudio` (reset on socket open) — `SendEnhancedSessionUpdate` includes `audio.output.voice` only before the first assistant audio delta.
- **Gapless playback**: `PcmAudioPlayer` merges pending chunks and `PlayScheduled`s them back-to-back across the serialized `audioSource` plus an auto-added sibling AudioSource (settings copied once at startup). `IsPlaying` = any source playing || queue non-empty || DSP time before the scheduled end, so the echo gate stays correct.
- **IL2CPP**: event DTOs in `OpenAIWebSocketEvents.cs` carry `[Preserve]` (Newtonsoft populates them via reflection). `ToolBindings` awaits any `Task`/`Task<T>` return and unwraps `TargetInvocationException`.
- **Tool registry**: `AgentToolRegistry.Register` replaces both the handler and the spec when a name is registered again. Never append duplicate specs, because the Realtime API rejects `session.update` when tool names repeat. Use `Unregister` when tearing down: `RagConversationBridge.Unregister` removes its own tool.
- **Transcript uploader**: `ConversationTranscriptUploader` keeps each batch at or below 400 events (the server cap is 500). It clears its `_flushing`/`_retrying` flags in `OnEnable`, writes at most one "completed" record per conversation, retries the spool every 60 s, and moves payloads rejected with a permanent 4xx to `pending_transcripts/rejected/` so they never block the queue. Do not use `??` on `UnityEngine.Object`.
- **App-driven conversation items** (`RealtimeConversationManager`):
  - `SendUserImageAsync(dataUrl, highDetail)` adds an `input_image` user item without requesting a response. Call it inside a tool handler so the image is in the conversation before the tool output.
  - `SendContextAsync(text, requestResponse, interruptSpeech)` adds an `input_text` user item and can optionally request a response. Never call it with a response while `HasToolsInFlight` is true.
  - `SessionReady` fires on each (re)connect.
