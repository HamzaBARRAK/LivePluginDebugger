using System;
using Microsoft.Xrm.Sdk;
using PackagePlugin.Greetings;

namespace PackagePlugin
{
    /// <summary>
    /// Uses a dependent assembly of its plugin package. Register on Create of contact, PreOperation, synchronous:
    /// it fills the description with a greeting.
    /// </summary>
    public sealed class ContactGreetingPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)) return;

            // Breakpoint here: then step into Greeting.For (dependent assembly).
            target["description"] = Greeting.For(target.GetAttributeValue<string>("firstname"), target.GetAttributeValue<string>("lastname"));
            tracing.Trace("Greeting set: {0}", target["description"]);
        }
    }
}
