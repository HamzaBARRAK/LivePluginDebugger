using System;
using LPD.Core.Localization;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;

namespace LPD.PluginHost.Services
{
    /// <summary>IServiceProvider passed to IPlugin.Execute (specification, section 9.3).</summary>
    internal sealed class LocalServiceProvider : IServiceProvider
    {
        private readonly LocalExecutionContext _context;
        private readonly TracingRelay _tracing;
        private readonly IOrganizationServiceFactory _factory;
        private readonly IServiceEndpointNotificationService _notifications;
        private readonly ILogger _logger;

        public LocalServiceProvider(LocalExecutionContext context, TracingRelay tracing, IOrganizationServiceFactory factory)
        {
            _context = context;
            _tracing = tracing;
            _factory = factory;
            _notifications = new SimulatedNotificationService(tracing);
            _logger = new RelayLogger(tracing);
        }

        public object GetService(Type serviceType)
        {
            if (serviceType == null) return null;

            if (serviceType.IsInstanceOfType(_context)) return _context;
            if (serviceType == typeof(ITracingService)) return _tracing;
            if (serviceType == typeof(IOrganizationServiceFactory)) return _factory;
            if (serviceType == typeof(IServiceEndpointNotificationService)) return _notifications;
            if (serviceType == typeof(ILogger)) return _logger;

            _tracing.Send(TraceEntry.KindSystem, Tr.F("Host_ServiceNotSimulated", serviceType.FullName));
            return null;
        }
    }
}
