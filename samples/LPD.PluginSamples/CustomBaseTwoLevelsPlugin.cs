using System;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginSamples
{
    /// <summary>First level of a company base class: resolves the services, then calls the derived class.</summary>
    public abstract class MyCompanyCore : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            tracing.Trace("{0}: {1} {2}", GetType().Name, context.MessageName, context.PrimaryEntityName);
            Run(context, factory.CreateOrganizationService(context.UserId), tracing);
        }

        protected abstract void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing);
    }

    /// <summary>
    /// Second level: gives the derived class the Target. Not generic on purpose: Dataverse refuses to register a plugin class
    /// with a generic type anywhere in its inheritance chain ("PluginType not found in PluginAssembly", checked on 2026-12-21).
    /// </summary>
    public abstract class MyCompanyBase : MyCompanyCore
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)) return;
            Handle(target, context, tracing);
        }

        protected abstract void Handle(Entity target, IPluginExecutionContext context, ITracingService tracing);
    }

    /// <summary>
    /// Derived from MyCompanyBase : MyCompanyCore : IPlugin. Register on Update of account,
    /// PreOperation, synchronous: it writes a short text into the description.
    /// </summary>
    public sealed class CustomBaseTwoLevelsPlugin : MyCompanyBase
    {
        protected override void Handle(Entity target, IPluginExecutionContext context, ITracingService tracing)
        {
            // Breakpoint here: business code of the derived class.
            target["description"] = "CustomBaseTwoLevelsPlugin at " + DateTime.UtcNow.ToString("u");
            tracing.Trace("Description set by the derived class");
        }
    }
}
