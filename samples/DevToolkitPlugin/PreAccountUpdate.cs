using System;
using Microsoft.Xrm.Sdk;

namespace DevToolkitPlugin
{
    /// <summary>
    /// Developer Toolkit style plugin. Register on Update of account, PreOperation (stage 20), synchronous:
    /// it writes a short text into the account's description.
    /// </summary>
    public class PreAccountUpdate : PluginBase
    {
        public PreAccountUpdate() : base(typeof(PreAccountUpdate))
        {
            RegisteredEvents.Add(new Tuple<int, string, string, Action<LocalPluginContext>>(20, "Update", "account", ExecutePreAccountUpdate));
        }

        protected void ExecutePreAccountUpdate(LocalPluginContext localContext)
        {
            if (localContext == null) throw new ArgumentNullException(nameof(localContext));

            var context = localContext.PluginExecutionContext;
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)) return;

            // Breakpoint here: business code of the derived class.
            target["description"] = "DevToolkitPlugin: SDK " + typeof(IPlugin).Assembly.GetName().Version + " at " + DateTime.UtcNow.ToString("u");
            localContext.Trace("Description set");
        }
    }
}
