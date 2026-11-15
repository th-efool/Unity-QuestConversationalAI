using UnityEngine;

namespace OpenAI
{
    [CreateAssetMenu(menuName = "OpenAI/Config", fileName = "OpenAIConfig")]
    public class OpenAIConfig : ScriptableObject
    {
        [Header("Arture Voice Relay")]
        [Tooltip("Arture backend address. Use wss:// for a deployed relay (Render or Railway).")]
        public string relayWebsocketUrl = "wss://arture-voice-relay.onrender.com/realtime";

        [Tooltip("Arture backend address for on-device mobile testing (e.g. LAN ws://192.168.1.50:3101/realtime).")]
        public string deviceRelayUrl;

        [Tooltip("Arture relay authentication bearer token.")]
        public string relayAccessToken;

        [Tooltip("Asset identifier sent to the relay (e.g. ATR-DEMO-PUMP-001).")]
        public string assetCode = "ATR-DEMO-PUMP-001";

        [Tooltip("Technician phone number sent in arture.identify for worker identification.")]
        public string workerPhone;

        [Header("Direct OpenAI Realtime & Fallback")]
        [Tooltip("Direct OpenAI realtime endpoint (used when preferDirectOpenAI is true or relay fails).")]
        public string directOpenAIWebsocketUrl = "wss://api.openai.com/v1/realtime";

        [Tooltip("Primary OpenAI API key (sk-...) used for direct realtime voice connection and fallback.")]
        public string fallbackOpenAIApiKey;

        [Tooltip("When true and an OpenAI API key is available, audio connects straight to OpenAI Realtime and skips the Arture relay (lowest latency). Turn off to route through the relay.")]
        public bool preferDirectOpenAI = true;

        /// <summary>
        /// Canonical property accessor for the OpenAI API key.
        /// </summary>
        public string apiKey
        {
            get => fallbackOpenAIApiKey;
            set => fallbackOpenAIApiKey = value;
        }

        [Header("Vector Database (RAG)")]
        [Tooltip("Optional Vector DB / Knowledge Base configuration for semantic RAG retrieval.")]
        public OpenAI.RAG.RagConfig vectorDbConfig;
    }
}
