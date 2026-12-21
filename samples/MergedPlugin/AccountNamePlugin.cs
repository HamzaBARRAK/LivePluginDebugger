using System;
using Microsoft.Xrm.Sdk;
using MergedPlugin.Utility;

namespace MergedPlugin
{
    /// <summary>
    /// Normalizes the name of an account with a helper merged into the same DLL.
    /// Register merged\MergedPlugin.dll on Update of account (filtering attribute: name), PreOperation, synchronous.
    /// </summary>
    public sealed class AccountNamePlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target) || !target.Contains("name")) return;

            // Breakpoint here: then step into TextHelper.Normalize (merged code).
            var name = TextHelper.Normalize(target.GetAttributeValue<string>("name"));
            target["name"] = name;
            tracing.Trace("Name normalized: {0}", name);
        }
    }
}
