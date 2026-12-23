using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.DemoPlugins
{
    /// <summary>
    /// Demo plugins covering the test scenarios of the specification (section 20.2).
    /// Register them in a development environment with the Plugin Registration Tool.
    /// </summary>
    public abstract class PluginBase : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            tracing.Trace("{0}: {1} {2} (stage {3}, depth {4})", GetType().Name, context.MessageName, context.PrimaryEntityName, context.Stage, context.Depth);
            Run(context, service, tracing);
        }

        protected abstract void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing);

        protected static Entity Target(IPluginExecutionContext context) =>
            context.InputParameters.TryGetValue("Target", out var target) ? target as Entity : null;
    }

    /// <summary>Update account, PreOperation: modifies the Target.</summary>
    public sealed class AccountPreUpdatePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var target = Target(context);
            if (target == null) return;

            if (target.Contains("name"))
            {
                var name = target.GetAttributeValue<string>("name") ?? string.Empty;
                if (name.IndexOf("CRASH", StringComparison.OrdinalIgnoreCase) >= 0) ThrowUnexpected(context);
                target["description"] = $"Name changed on {DateTime.UtcNow:u}: {name}";
                tracing.Trace("Description set from the name \"{0}\".", name);
            }

            if (target.Contains("telephone1"))
            {
                var phone = target.GetAttributeValue<string>("telephone1") ?? string.Empty;
                target["fax"] = phone;
                tracing.Trace("Fax copied from the main phone \"{0}\".", phone);
            }
        }

        /// <summary>Deliberate technical (non-business) error, to exercise the tool's call stack (section 9.5).</summary>
        private static void ThrowUnexpected(IPluginExecutionContext context)
        {
            Entity missing = context.PostEntityImages.Contains("missing") ? context.PostEntityImages["missing"] : null;
            missing.Attributes.Clear();
        }
    }

    /// <summary>Business exception: blocks the operation when the name contains "BLOCK".</summary>
    public sealed class BusinessRulePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var name = Target(context)?.GetAttributeValue<string>("name");
            if (name != null && name.IndexOf("BLOCK", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidPluginExecutionException("The name cannot contain \"BLOCK\".");
            }
        }
    }

    /// <summary>Create contact, PostOperation: creates a related task.</summary>
    public sealed class ContactPostCreatePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var task = new Entity("task")
            {
                ["subject"] = "Call the new contact",
                ["regardingobjectid"] = new EntityReference("contact", context.PrimaryEntityId)
            };
            var id = service.Create(task);
            tracing.Trace("Task created: {0}", id);
        }
    }

    /// <summary>Retrieve in a loop, with all columns: flagged by the timeline.</summary>
    public sealed class RetrieveLoopPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            for (var i = 0; i < 3; i++)
            {
                var record = service.Retrieve(context.PrimaryEntityName, context.PrimaryEntityId, new ColumnSet(true));
                tracing.Trace("Read {0}: {1} columns", i + 1, record.Attributes.Count);
            }

            var query = new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname"), TopCount = 5 };
            query.Criteria.AddCondition("parentcustomerid", ConditionOperator.Equal, context.PrimaryEntityId);
            tracing.Trace("Related contacts: {0}", service.RetrieveMultiple(query).Entities.Count);
        }
    }

    /// <summary>Shared variables: reads the value set by a previous step and sets a new one.</summary>
    public sealed class SharedVariablesPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var source = context.SharedVariables.Contains("lpd.demo") ? context : context.ParentContext;
            if (source != null && source.SharedVariables.TryGetValue("lpd.demo", out var value))
            {
                tracing.Trace("Shared variable received: {0}", value);
            }
            context.SharedVariables["lpd.demo"] = $"set by {GetType().Name} at {DateTime.UtcNow:O}";
        }
    }

    /// <summary>Custom API: input and output parameters.</summary>
    public sealed class CustomApiPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var input = context.InputParameters.Contains("Input") ? context.InputParameters["Input"] as string : null;
            context.OutputParameters["Output"] = $"Received: {input ?? "(nothing)"}";
        }
    }

    /// <summary>Unsecure and secure configurations.</summary>
    public sealed class ConfigurationPlugin : PluginBase
    {
        private readonly string _unsecure;
        private readonly string _secure;

        public ConfigurationPlugin(string unsecure, string secure)
        {
            _unsecure = unsecure;
            _secure = secure;
        }

        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            tracing.Trace("Unsecure configuration: {0}", _unsecure ?? "(empty)");
            tracing.Trace("Secure configuration: {0}", string.IsNullOrEmpty(_secure) ? "(empty)" : $"{_secure.Length} characters");
        }
    }

    /// <summary>
    /// Infinite loop (specification, section 20.4), only in the Live Plugin Debugger local host:
    /// the same class also runs on the server and must not block the operation there.
    /// </summary>
    public sealed class InfiniteLoopPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            if (!RunsInLocalHost())
            {
                tracing.Trace("Outside the local host: no loop.");
                return;
            }

            tracing.Trace("Infinite loop: stop it with ⟳ Reload.");
            var turns = 0L;
            while (true) turns++;
        }

        private static bool RunsInLocalHost()
        {
            try
            {
                return System.Diagnostics.Process.GetCurrentProcess().ProcessName == "LPD.PluginHost";
            }
            catch (Exception)
            {
                return false; // sandbox: access to processes denied
            }
        }
    }
}
