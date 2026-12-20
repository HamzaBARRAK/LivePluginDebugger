using System;
using System.ServiceModel;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Tooling.Connector;

namespace LPD.XTB.Session
{
    /// <summary>
    /// Executes the plugin's calls with the XrmToolBox connection. Impersonation: a dedicated clone of the client
    /// (CallerId set for the duration of the call) so as not to disturb XrmToolBox's shared connection.
    /// </summary>
    internal sealed class OrganizationExecutor : IDisposable
    {
        private readonly IOrganizationService _service;
        private readonly CrmServiceClient _client;
        private readonly Guid _connectedUserId;
        private readonly object _impersonationLock = new object();
        private CrmServiceClient _impersonationClient;
        private bool _impersonationUnavailable;

        public OrganizationExecutor(IOrganizationService service, CrmServiceClient client, Guid connectedUserId)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _client = client;
            _connectedUserId = connectedUserId;
        }

        /// <param name="callerId">User requested by the plugin; null = SYSTEM (run under the connected account).</param>
        /// <param name="note">Explanation when the call could not be made on behalf of the requested user.</param>
        public OrganizationResponse Execute(OrganizationRequest request, Guid? callerId, out string note)
        {
            note = null;
            if (!callerId.HasValue)
            {
                note = Tr.T("Executor_SystemContext");
                return _service.Execute(request);
            }
            if (callerId.Value == Guid.Empty || callerId.Value == _connectedUserId) return _service.Execute(request);

            var client = GetImpersonationClient();
            if (client == null)
            {
                note = Tr.T("Executor_ImpersonationUnavailable");
                return _service.Execute(request);
            }

            lock (_impersonationLock)
            {
                try
                {
                    client.CallerId = callerId.Value;
                    return client.Execute(request);
                }
                catch (FaultException<OrganizationServiceFault> ex) when (IsMissingImpersonationPrivilege(ex.Detail))
                {
                    note = Tr.T("Executor_NoImpersonationPrivilege");
                }
                finally
                {
                    client.CallerId = Guid.Empty;
                }
            }

            return _service.Execute(request);
        }

        private CrmServiceClient GetImpersonationClient()
        {
            if (_impersonationUnavailable || _client == null) return null;
            lock (_impersonationLock)
            {
                if (_impersonationClient != null) return _impersonationClient;
                try
                {
                    _impersonationClient = _client.Clone();
                }
                catch (Exception)
                {
                    _impersonationClient = null;
                }
                if (_impersonationClient == null || !_impersonationClient.IsReady) _impersonationUnavailable = true;
                return _impersonationUnavailable ? null : _impersonationClient;
            }
        }

        private static bool IsMissingImpersonationPrivilege(OrganizationServiceFault fault)
        {
            var message = fault?.Message ?? string.Empty;
            return message.IndexOf("prvActOnBehalfOfAnotherUser", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("impersonat", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void Dispose()
        {
            _impersonationClient?.Dispose();
            _impersonationClient = null;
        }
    }
}
