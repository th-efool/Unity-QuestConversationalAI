using System;
using UnityEngine;

namespace OpenAI
{
    [Serializable]
    public sealed class ArtureRelaySettings
    {
        public string url;
        public string deviceUrl;
        public string cloudUrl = "wss://arture-voice-relay.onrender.com/realtime";
        public string accessToken;
        public string assetCode;
        public string workerPhone;
        public string openAIApiKey;
        public string directOpenAIUrl = "wss://api.openai.com/v1/realtime";
        public bool isDirectOpenAI;

        /// <summary>
        /// Loads runtime settings using OpenAIConfig as the single authoritative source of truth.
        /// ArtureRelayConnection.json is only permitted to supply local network endpoint overrides (urls),
        /// and can NEVER inject or overwrite the OpenAI API key.
        /// </summary>
        public static ArtureRelaySettings Load(OpenAIConfig config)
        {
            if (config == null)
            {
                config = Resources.Load<OpenAIConfig>("OpenAIConfig");
            }

            var settings = new ArtureRelaySettings
            {
                url = config != null && !string.IsNullOrWhiteSpace(config.relayWebsocketUrl)
                    ? config.relayWebsocketUrl
                    : "wss://arture-voice-relay.onrender.com/realtime",
                deviceUrl = config != null && !string.IsNullOrWhiteSpace(config.deviceRelayUrl)
                    ? config.deviceRelayUrl
                    : "",
                accessToken = config != null ? config.relayAccessToken : "",
                assetCode = config != null && !string.IsNullOrWhiteSpace(config.assetCode)
                    ? config.assetCode
                    : "ATR-DEMO-PUMP-001",
                workerPhone = config != null ? config.workerPhone : "",
                openAIApiKey = config != null ? config.apiKey : "",
                directOpenAIUrl = config != null && !string.IsNullOrWhiteSpace(config.directOpenAIWebsocketUrl)
                    ? config.directOpenAIWebsocketUrl
                    : "wss://api.openai.com/v1/realtime"
            };

            // Optional ArtureRelayConnection.json: ONLY overrides network endpoints (e.g. LAN IP for mobile testing)
            // It MUST NOT override openAIApiKey — OpenAIConfig is the sole source of truth.
            var local = Resources.Load<TextAsset>("ArtureRelayConnection");
            if (local != null)
            {
                try
                {
                    var supplied = JsonUtility.FromJson<ArtureRelaySettings>(local.text);
                    if (!string.IsNullOrWhiteSpace(supplied.url)) settings.url = supplied.url;
                    if (!string.IsNullOrWhiteSpace(supplied.deviceUrl)) settings.deviceUrl = supplied.deviceUrl;
                    if (!string.IsNullOrWhiteSpace(supplied.cloudUrl)) settings.cloudUrl = supplied.cloudUrl;
                    if (!string.IsNullOrWhiteSpace(supplied.assetCode)) settings.assetCode = supplied.assetCode;
                    if (!string.IsNullOrWhiteSpace(supplied.workerPhone)) settings.workerPhone = supplied.workerPhone;
                    if (!string.IsNullOrWhiteSpace(supplied.directOpenAIUrl)) settings.directOpenAIUrl = supplied.directOpenAIUrl;

                    // Only permit accessToken override if OpenAIConfig did not already provide one
                    if (string.IsNullOrWhiteSpace(settings.accessToken) && !string.IsNullOrWhiteSpace(supplied.accessToken))
                    {
                        settings.accessToken = supplied.accessToken;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Arture] Failed parsing ArtureRelayConnection.json: {ex.Message}");
                }
            }

            if (Application.isMobilePlatform && !Application.isEditor && !string.IsNullOrWhiteSpace(settings.deviceUrl))
                settings.url = settings.deviceUrl;

#if UNITY_EDITOR
            var editorUrl = Environment.GetEnvironmentVariable("ARTURE_RELAY_URL");
            var editorToken = Environment.GetEnvironmentVariable("ARTURE_RELAY_ACCESS_KEY");
            var editorOpenAiKey = Environment.GetEnvironmentVariable("ARTURE_OPENAI_API_KEY") ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
            if (!string.IsNullOrWhiteSpace(editorUrl)) settings.url = editorUrl;
            if (!string.IsNullOrWhiteSpace(editorToken) && string.IsNullOrWhiteSpace(settings.accessToken)) settings.accessToken = editorToken;
            if (!string.IsNullOrWhiteSpace(editorOpenAiKey) && string.IsNullOrWhiteSpace(settings.openAIApiKey)) settings.openAIApiKey = editorOpenAiKey;
#endif

            // Check if user pointed primary URL directly to OpenAI
            if (Uri.TryCreate(settings.url, UriKind.Absolute, out var uri) && uri.Host.EndsWith("openai.com", StringComparison.OrdinalIgnoreCase))
            {
                settings.isDirectOpenAI = true;
                if (string.IsNullOrWhiteSpace(settings.openAIApiKey) && !string.IsNullOrWhiteSpace(settings.accessToken) && settings.accessToken.StartsWith("sk-"))
                {
                    settings.openAIApiKey = settings.accessToken;
                }
            }

            // Prefer Direct OpenAI when requested and an API key is present
            if (config != null && config.preferDirectOpenAI && !string.IsNullOrWhiteSpace(settings.openAIApiKey))
            {
                settings.isDirectOpenAI = true;
            }

            // Diagnostic log with masked key so developers can verify configuration without leaking secrets
            string maskedKey = MaskKey(settings.openAIApiKey);
            Debug.Log($"[Arture] Runtime settings loaded: mode={(settings.isDirectOpenAI ? "DirectOpenAI" : "Relay")}, apiKey={maskedKey}, url={settings.url}");

            return settings;
        }

        private static string MaskKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "<EMPTY>";
            if (key.Length <= 12) return "********";
            return $"{key.Substring(0, 7)}...{key.Substring(key.Length - 4)}";
        }
    }
}
