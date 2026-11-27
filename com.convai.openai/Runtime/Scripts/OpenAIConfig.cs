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

        [Tooltip("Asset identifier sent to the relay and website logs (e.g. ATR-DEMO-PUMP-001).")]
        public string assetCode = "ATR-DEMO-PUMP-001";

        [Header("Worker, Factory & Corporation Identity")]
        [Tooltip("Corporation code scoping VectorDB pulls and session logs.")]
        public string corporationCode = "CORP-ARTURE-MFG";

        [Tooltip("Display name of the active corporation.")]
        public string corporationName = "Arture Precision Manufacturing";

        [Tooltip("Factory code scoping VectorDB pulls and session logs.")]
        public string factoryCode = "FAC-PUNE-01";

        [Tooltip("Display name of the active factory.")]
        public string factoryName = "Pune Pump Plant 01";

        [Tooltip("Active worker display name (real operator profile until login UI is added).")]
        public string workerName = "Asha Mehta";

        [Tooltip("Active worker phone number sent in arture.identify and serverless transcript logs.")]
        public string workerPhone = "+91 90000 00001";

        [Tooltip("Current work session task category (Education, Maintenance, Operation, Inspection, Troubleshooting).")]
        public string defaultTaskType = "Maintenance";

        [Header("Serverless Website Transcript Sync (MongoDB via Next.js API)")]
        [Tooltip("Base URL of arture-appsite (e.g. https://your-site.vercel.app). Leave empty to disable HTTP transcript upload.")]
        public string websiteApiBaseUrl = "";

        [Tooltip("Shared secret matching ARTURE_INGEST_KEY on arture-appsite (x-arture-ingest-key header).")]
        public string websiteIngestKey = "";

        [Tooltip("Seconds between periodic transcript flushes to arture-appsite /api/conversations/ingest.")]
        [Range(15f, 600f)]
        public float transcriptSyncIntervalSeconds = 120f;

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
