using System;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginSamples
{
    /// <summary>
    /// Uses both step configurations. Register on Update of account, PreOperation, synchronous, with an unsecure
    /// configuration (a prefix, for example "Checked") and a secure configuration (any secret).
    /// The secret itself is never written anywhere: only its length.
    /// </summary>
    public sealed class ConfigPlugin : IPlugin
    {
        private readonly string _prefix;
        private readonly string _secret;

        public ConfigPlugin(string unsecureConfiguration, string secureConfiguration)
        {
            _prefix = string.IsNullOrWhiteSpace(unsecureConfiguration) ? "(no unsecure configuration)" : unsecureConfiguration.Trim();
            _secret = secureConfiguration;
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)) return;

            // Breakpoint here: both configurations are in the fields.
            var secure = _secret == null ? "no secure configuration" : "secure configuration of " + _secret.Length + " characters";
            target["description"] = _prefix + " · " + secure;
            tracing.Trace("ConfigPlugin: {0}", target["description"]);
        }
    }
}
