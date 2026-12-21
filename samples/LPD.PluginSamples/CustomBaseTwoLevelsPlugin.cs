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

    /// <summary>Second level, generic: gives the derived class a typed Target.</summary>
    public abstract class MyCompanyBase<T> : MyCompanyCore where T : Entity, new()
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target)) return;
            var typed = new T { LogicalName = target.LogicalName, Id = target.Id };
            typed.Attributes.AddRange(target.Attributes);
            Handle(typed, context, tracing);
            foreach (var attribute in typed.Attributes) target[attribute.Key] = attribute.Value;
        }

        protected abstract void Handle(T target, IPluginExecutionContext context, ITracingService tracing);
    }

    /// <summary>
    /// Derived from MyCompanyBase&lt;Entity&gt; : MyCompanyCore : IPlugin. Register on Update of account,
    /// PreOperation, synchronous: it writes a short text into the description.
    /// </summary>
    public sealed class CustomBaseTwoLevelsPlugin : MyCompanyBase<Entity>
    {
        protected override void Handle(Entity target, IPluginExecutionContext context, ITracingService tracing)
        {
            // Breakpoint here: business code of the derived class.
            target["description"] = "CustomBaseTwoLevelsPlugin at " + DateTime.UtcNow.ToString("u");
            tracing.Trace("Description set by the derived class");
        }
    }
}
