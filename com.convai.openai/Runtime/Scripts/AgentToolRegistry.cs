using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace OpenAI
{
    /// <summary>
    /// Generic registry for agent tools used by GPT Realtime. Other systems can register tools at runtime.
    /// Registering the same name again replaces both the handler and the spec, so the tool list sent in
    /// session.update never contains duplicate names (which the Realtime API rejects).
    /// </summary>
    public static class AgentToolRegistry
    {
        public delegate Task<JObject> ToolHandler(JObject args);

        private static readonly Dictionary<string, ToolHandler> NameToHandler = new (StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, JObject> NameToSpec = new (StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> SpecOrder = new ();

        /// <summary>Raised after any register/unregister so callers can resend session.update.</summary>
        public static event Action ToolsChanged;

        public static void Register(string name, ToolHandler handler, JObject toolSpec = null)
        {
            if (string.IsNullOrWhiteSpace(name) || handler == null) return;
            NameToHandler[name] = handler;
            if (toolSpec != null)
            {
                // Expecting a JSON schema per OpenAI Realtime/Responses tools format
                if (!NameToSpec.ContainsKey(name)) SpecOrder.Add(name);
                NameToSpec[name] = toolSpec;
            }
            ToolsChanged?.Invoke();
        }

        /// <summary>Removes a tool's handler and spec. Returns false when it was not registered.</summary>
        public static bool Unregister(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            bool removed = NameToHandler.Remove(name);
            if (NameToSpec.Remove(name))
            {
                SpecOrder.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                removed = true;
            }
            if (removed) ToolsChanged?.Invoke();
            return removed;
        }

        public static bool TryGetHandler(string name, out ToolHandler handler) => NameToHandler.TryGetValue(name, out handler);

        public static bool IsRegistered(string name) => !string.IsNullOrWhiteSpace(name) && NameToHandler.ContainsKey(name);

        public static JArray GetToolsSpec()
        {
            var array = new JArray();
            foreach (var name in SpecOrder)
            {
                if (NameToSpec.TryGetValue(name, out var spec)) array.Add(spec.DeepClone());
            }
            return array;
        }
    }
}
