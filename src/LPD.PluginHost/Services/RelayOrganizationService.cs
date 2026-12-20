using System;
using System.ServiceModel;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.PluginHost.Services
{
    /// <summary>
    /// The plugin's IOrganizationService: each call becomes an OrganizationRequest relayed through the pipe
    /// to XrmToolBox, which executes it (or blocks it, or replays it) with its connection.
    /// </summary>
    internal sealed class RelayOrganizationService : IOrganizationService
    {
        private readonly PipeChannel _channel;
        private readonly Guid _runId;
        private readonly Guid? _callerId;

        public RelayOrganizationService(PipeChannel channel, Guid runId, Guid? callerId)
        {
            _channel = channel;
            _runId = runId;
            _callerId = callerId;
        }

        public Guid Create(Entity entity) =>
            ((CreateResponse)Execute(new CreateRequest { Target = entity })).id;

        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) =>
            ((RetrieveResponse)Execute(new RetrieveRequest { Target = new EntityReference(entityName, id), ColumnSet = columnSet })).Entity;

        public void Update(Entity entity) => Execute(new UpdateRequest { Target = entity });

        public void Delete(string entityName, Guid id) => Execute(new DeleteRequest { Target = new EntityReference(entityName, id) });

        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            Execute(new AssociateRequest
            {
                Target = new EntityReference(entityName, entityId),
                Relationship = relationship,
                RelatedEntities = relatedEntities
            });

        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) =>
            Execute(new DisassociateRequest
            {
                Target = new EntityReference(entityName, entityId),
                Relationship = relationship,
                RelatedEntities = relatedEntities
            });

        public EntityCollection RetrieveMultiple(QueryBase query) =>
            ((RetrieveMultipleResponse)Execute(new RetrieveMultipleRequest { Query = query })).EntityCollection;

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var result = _channel.Request<ServiceCallMessage, ServiceCallResult>(MessageKinds.ServiceCall, new ServiceCallMessage
            {
                RunId = _runId,
                CallerId = _callerId,
                RequestXml = XrmSerializer.SerializeRequest(request)
            });

            if (!string.IsNullOrEmpty(result.FaultMessage))
            {
                var fault = new OrganizationServiceFault { ErrorCode = result.FaultErrorCode, Message = result.FaultMessage };
                throw new FaultException<OrganizationServiceFault>(fault, new FaultReason(result.FaultMessage));
            }

            var generic = XrmSerializer.DeserializeResponse(result.ResponseXml);
            return ToTyped(request, generic);
        }

        /// <summary>
        /// Rebuilds the typed response the code expects (CreateResponse, RetrieveResponse, early-bound response…):
        /// same name as the request, Response suffix, same assembly.
        /// </summary>
        internal static OrganizationResponse ToTyped(OrganizationRequest request, OrganizationResponse generic)
        {
            var requestType = request.GetType();
            if (requestType == typeof(OrganizationRequest)) return generic;

            var name = requestType.FullName;
            if (name == null || !name.EndsWith("Request", StringComparison.Ordinal)) return generic;

            var responseType = requestType.Assembly.GetType(name.Substring(0, name.Length - "Request".Length) + "Response", false);
            if (responseType == null || !typeof(OrganizationResponse).IsAssignableFrom(responseType)) return generic;

            var typed = (OrganizationResponse)Activator.CreateInstance(responseType);
            typed.ResponseName = generic.ResponseName;
            typed.Results = generic.Results;
            return typed;
        }
    }

    internal sealed class RelayOrganizationServiceFactory : IOrganizationServiceFactory
    {
        private readonly PipeChannel _channel;
        private readonly Guid _runId;

        public RelayOrganizationServiceFactory(PipeChannel channel, Guid runId)
        {
            _channel = channel;
            _runId = runId;
        }

        /// <summary>Null userId = SYSTEM: runs under the account connected in XrmToolBox.</summary>
        public IOrganizationService CreateOrganizationService(Guid? userId) => new RelayOrganizationService(_channel, _runId, userId);
    }
}
