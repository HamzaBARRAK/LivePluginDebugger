using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.PluginTelemetry;

namespace LPD.PluginHost.Services
{
    /// <summary>IServiceEndpointNotificationService simulé : l'appel est journalisé, pas exécuté.</summary>
    internal sealed class SimulatedNotificationService : IServiceEndpointNotificationService
    {
        private readonly TracingRelay _tracing;

        public SimulatedNotificationService(TracingRelay tracing)
        {
            _tracing = tracing;
        }

        public string Execute(EntityReference serviceEndpoint, IExecutionContext context)
        {
            _tracing.Send(TraceEntry.KindNotification,
                Tr.F("Host_NotificationSimulated", serviceEndpoint?.LogicalName, serviceEndpoint?.Id, serviceEndpoint?.Name));
            return string.Empty;
        }
    }

    /// <summary>ILogger (télémétrie des plugins) simulé : relais vers le journal de l'outil.</summary>
    internal sealed class RelayLogger : ILogger
    {
        private readonly TracingRelay _tracing;

        public RelayLogger(TracingRelay tracing)
        {
            _tracing = tracing;
        }

        private void Write(LogLevel level, Exception exception, string message, object[] args)
        {
            string text;
            try
            {
                text = args == null || args.Length == 0 ? message : string.Format(message ?? string.Empty, args);
            }
            catch (FormatException)
            {
                text = message;
            }
            if (exception != null) text += Environment.NewLine + exception;
            _tracing.Send(TraceEntry.KindLog, $"[{level}] {text}");
        }

        public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;
        public IDisposable BeginScope(string messageFormat, params object[] args) => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            Write(logLevel, exception, formatter != null ? formatter(state, exception) : state?.ToString(), null);

        public void Log(LogLevel logLevel, EventId eventId, Exception exception, string message, params object[] args) => Write(logLevel, exception, message, args);
        public void Log(LogLevel logLevel, EventId eventId, string message, params object[] args) => Write(logLevel, null, message, args);
        public void Log(LogLevel logLevel, Exception exception, string message, params object[] args) => Write(logLevel, exception, message, args);
        public void Log(LogLevel logLevel, string message, params object[] args) => Write(logLevel, null, message, args);

        public void LogCritical(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Critical, exception, message, args);
        public void LogCritical(EventId eventId, string message, params object[] args) => Write(LogLevel.Critical, null, message, args);
        public void LogCritical(Exception exception, string message, params object[] args) => Write(LogLevel.Critical, exception, message, args);
        public void LogCritical(string message, params object[] args) => Write(LogLevel.Critical, null, message, args);

        public void LogDebug(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Debug, exception, message, args);
        public void LogDebug(EventId eventId, string message, params object[] args) => Write(LogLevel.Debug, null, message, args);
        public void LogDebug(Exception exception, string message, params object[] args) => Write(LogLevel.Debug, exception, message, args);
        public void LogDebug(string message, params object[] args) => Write(LogLevel.Debug, null, message, args);

        public void LogError(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Error, exception, message, args);
        public void LogError(EventId eventId, string message, params object[] args) => Write(LogLevel.Error, null, message, args);
        public void LogError(Exception exception, string message, params object[] args) => Write(LogLevel.Error, exception, message, args);
        public void LogError(string message, params object[] args) => Write(LogLevel.Error, null, message, args);

        public void LogInformation(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Information, exception, message, args);
        public void LogInformation(EventId eventId, string message, params object[] args) => Write(LogLevel.Information, null, message, args);
        public void LogInformation(Exception exception, string message, params object[] args) => Write(LogLevel.Information, exception, message, args);
        public void LogInformation(string message, params object[] args) => Write(LogLevel.Information, null, message, args);

        public void LogTrace(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Trace, exception, message, args);
        public void LogTrace(EventId eventId, string message, params object[] args) => Write(LogLevel.Trace, null, message, args);
        public void LogTrace(Exception exception, string message, params object[] args) => Write(LogLevel.Trace, exception, message, args);
        public void LogTrace(string message, params object[] args) => Write(LogLevel.Trace, null, message, args);

        public void LogWarning(EventId eventId, Exception exception, string message, params object[] args) => Write(LogLevel.Warning, exception, message, args);
        public void LogWarning(EventId eventId, string message, params object[] args) => Write(LogLevel.Warning, null, message, args);
        public void LogWarning(Exception exception, string message, params object[] args) => Write(LogLevel.Warning, exception, message, args);
        public void LogWarning(string message, params object[] args) => Write(LogLevel.Warning, null, message, args);

        public void LogMetric(string metricName, long value) => _tracing.Send(TraceEntry.KindLog, $"[Metric] {metricName} = {value}");

        public void LogMetric(string metricName, IDictionary<string, string> metricDimensions, long value) =>
            _tracing.Send(TraceEntry.KindLog,
                $"[Metric] {metricName} = {value} ({string.Join(", ", (metricDimensions ?? new Dictionary<string, string>()).Select(d => d.Key + "=" + d.Value))})");

        public void AddCustomProperty(string propertyName, string propertyValue) =>
            _tracing.Send(TraceEntry.KindLog, $"[Property] {propertyName} = {propertyValue}");

        public void Execute(string activityName, Action action, IEnumerable<KeyValuePair<string, string>> additionalCustomProperties = null)
        {
            _tracing.Send(TraceEntry.KindLog, $"[Activity] {activityName}");
            action();
        }

        public Task ExecuteAsync(string activityName, Func<Task> action, IEnumerable<KeyValuePair<string, string>> additionalCustomProperties = null)
        {
            _tracing.Send(TraceEntry.KindLog, $"[Activity] {activityName}");
            return action();
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new NullScope();

            public void Dispose()
            {
            }
        }
    }
}
