using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Scripting;

namespace OpenAI
{
    // These DTOs are only constructed/populated by Newtonsoft via reflection. [Preserve] keeps their
    // constructors and property setters from being stripped by UnityLinker in IL2CPP builds.

    [Preserve]
    public class BaseEvent
    {
        [Preserve] public BaseEvent() { }
        [Preserve] [JsonProperty("type")] public string Type { get; set; }
    }

    [Preserve]
    public class SessionCreatedEvent : BaseEvent
    {
        [Preserve] public SessionCreatedEvent() { }
        [Preserve] [JsonProperty("session_id")] public string SessionId { get; set; }
    }

    [Preserve]
    public class SessionUpdatedEvent : BaseEvent
    {
        [Preserve] public SessionUpdatedEvent() { }
        [Preserve] [JsonProperty("session")] public object Session { get; set; }
    }

    [Preserve]
    public class ErrorEvent : BaseEvent
    {
        [Preserve] public ErrorEvent() { }
        [Preserve] [JsonProperty("error")] public ErrorBody Error { get; set; }
    }

    [Preserve]
    public class ErrorBody
    {
        [Preserve] public ErrorBody() { }
        [Preserve] [JsonProperty("code")]    public string Code    { get; set; }
        [Preserve] [JsonProperty("message")] public string Message { get; set; }
        [Preserve] [JsonProperty("type")]    public string ErrType { get; set; }
        [Preserve] [JsonProperty("param")]   public string Param   { get; set; }
    }

    [Preserve]
    public class InputAudioTranscriptDone : BaseEvent
    {
        [Preserve] public InputAudioTranscriptDone() { }
        [Preserve] [JsonProperty("transcript")] public string Transcript { get; set; }
        [Preserve] [JsonProperty("text")] public string Text { get; set; }
    }

    [Preserve]
    public class ResponseAudioDelta : BaseEvent
    {
        [Preserve] public ResponseAudioDelta() { }
        [Preserve] [JsonProperty("delta")] public string DeltaBase64 { get; set; }
        [Preserve] [JsonProperty("response_id")] public string ResponseId { get; set; }
    }

    [Preserve]
    public class ResponseAudioTranscriptDelta : BaseEvent
    {
        [Preserve] public ResponseAudioTranscriptDelta() { }
        [Preserve] [JsonProperty("delta")] public string DeltaText { get; set; }
    }

    [Preserve]
    public class ResponseToolCall : BaseEvent
    {
        [Preserve] public ResponseToolCall() { }
        [Preserve] [JsonProperty("name")]           public string  Name          { get; set; }
        [Preserve] [JsonProperty("arguments")]      public string  ArgumentsJson { get; set; }
        [Preserve] [JsonProperty("arguments_json")] public JObject ArgumentsObj  { get; set; }
        [Preserve] [JsonProperty("call_id")]        public string  CallId        { get; set; }

        public string GetArgsJson()
        {
            if (!string.IsNullOrEmpty(ArgumentsJson)) return ArgumentsJson;
            return ArgumentsObj != null ? ArgumentsObj.ToString(Formatting.None) : "{}";
        }
    }
}
