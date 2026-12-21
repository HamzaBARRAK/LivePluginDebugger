using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;

namespace LPD.PluginSamples
{
    /// <summary>
    /// Uses ILogger (plugin telemetry) and ITracingService. Register on Update of account, PostOperation, asynchronous:
    /// it writes nothing, only logs.
    /// </summary>
    public sealed class LoggerPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var logger = (ILogger)serviceProvider.GetService(typeof(ILogger));

            // Breakpoint here.
            tracing.Trace("LoggerPlugin: {0} {1}", context.MessageName, context.PrimaryEntityId);
            logger?.LogInformation("LoggerPlugin ran for {0} {1}", context.PrimaryEntityName, context.PrimaryEntityId);
            logger?.LogWarning("Sample warning from LoggerPlugin");
            logger?.LogMetric("lpd.sample.depth", context.Depth);
        }
    }
}
