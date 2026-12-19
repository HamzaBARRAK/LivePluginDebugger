using System;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Tooling.Connector;

namespace LPD.XTB.Session
{
    /// <summary>
    /// Exécute les appels du plugin avec la connexion XrmToolBox. Impersonation : copie dédiée du client
    /// (CallerId positionné le temps de l'appel) pour ne pas perturber la connexion partagée de XrmToolBox.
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

        /// <param name="callerId">Utilisateur demandé par le plugin ; null = SYSTEM (exécuté sous le compte connecté).</param>
        /// <param name="note">Explication quand l'appel n'a pas pu être fait au nom de l'utilisateur demandé.</param>
        public OrganizationResponse Execute(OrganizationRequest request, Guid? callerId, out string note)
        {
            note = null;
            if (!callerId.HasValue)
            {
                note = "SYSTEM context: executed as the connected user.";
                return _service.Execute(request);
            }
            if (callerId.Value == Guid.Empty || callerId.Value == _connectedUserId) return _service.Execute(request);

            var client = GetImpersonationClient();
            if (client == null)
            {
                note = "Impersonation unavailable for this connection: executed as the connected user.";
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
                    note = "The connected account cannot act on behalf of another user (prvActOnBehalfOfAnotherUser): executed as the connected user.";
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
