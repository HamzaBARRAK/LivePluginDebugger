using System;
using System.Globalization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost.Services
{
    /// <summary>ITracingService relayé en direct vers l'interface de l'outil.</summary>
    internal sealed class TracingRelay : ITracingService
    {
        private readonly PipeChannel _channel;
        private readonly Guid _runId;

        public TracingRelay(PipeChannel channel, Guid runId)
        {
            _channel = channel;
            _runId = runId;
        }

        public void Trace(string format, params object[] args)
        {
            string text;
            try
            {
                text = args == null || args.Length == 0 ? format : string.Format(CultureInfo.InvariantCulture, format ?? string.Empty, args);
            }
            catch (FormatException)
            {
                text = format;
            }
            Send(TraceEntry.KindTrace, text);
        }

        public void Send(string kind, string text)
        {
            try
            {
                _channel.Send(MessageKinds.Trace, new TraceMessage
                {
                    RunId = _runId,
                    Kind = kind,
                    Text = text,
                    TimestampUtc = DateTime.UtcNow
                });
            }
            catch (Exception)
            {
                // Le traçage ne doit jamais faire échouer le plugin.
            }
        }
    }
}
