using System;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost.Services
{
    /// <summary>
    /// Wrapper around the received RemoteExecutionContext: also exposes IPluginExecutionContext2 to 7
    /// (the deserialized context only implements IPluginExecutionContext).
    /// </summary>
    internal sealed class LocalExecutionContext : IPluginExecutionContext7
    {
        private readonly RemoteExecutionContext _inner;
        private readonly string _environmentId;
        private readonly Guid _tenantId;
        private IPluginExecutionContext _parent;
        private readonly Action<string> _missingProperty;
        private readonly System.Collections.Generic.HashSet<string> _reported = new System.Collections.Generic.HashSet<string>();

        public LocalExecutionContext(RemoteExecutionContext inner, string environmentId, Guid tenantId, Action<string> missingProperty = null)
        {
            _missingProperty = missingProperty;
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _environmentId = environmentId;
            _tenantId = tenantId;
        }

        public RemoteExecutionContext Inner => _inner;

        // IPluginExecutionContext
        public int Stage => _inner.Stage;

        public IPluginExecutionContext ParentContext =>
            _parent ?? (_inner.ParentContext == null ? null : _parent = new LocalExecutionContext(_inner.ParentContext, _environmentId, _tenantId, _missingProperty));

        // IExecutionContext
        public int Mode => _inner.Mode;
        public int IsolationMode => _inner.IsolationMode;
        public int Depth => _inner.Depth;
        public string MessageName => _inner.MessageName;
        public string PrimaryEntityName => _inner.PrimaryEntityName;
        public Guid? RequestId => _inner.RequestId;
        public string SecondaryEntityName => _inner.SecondaryEntityName;
        public ParameterCollection InputParameters => _inner.InputParameters;
        public ParameterCollection OutputParameters => _inner.OutputParameters;
        public ParameterCollection SharedVariables => _inner.SharedVariables;
        public Guid UserId => _inner.UserId;
        public Guid InitiatingUserId => _inner.InitiatingUserId;
        public Guid BusinessUnitId => _inner.BusinessUnitId;
        public Guid OrganizationId => _inner.OrganizationId;
        public string OrganizationName => _inner.OrganizationName;
        public Guid PrimaryEntityId => _inner.PrimaryEntityId;
        public EntityImageCollection PreEntityImages => _inner.PreEntityImages;
        public EntityImageCollection PostEntityImages => _inner.PostEntityImages;
        public EntityReference OwningExtension => _inner.OwningExtension;
        public Guid CorrelationId => _inner.CorrelationId;
        public bool IsExecutingOffline => _inner.IsExecutingOffline;
        public bool IsOfflinePlayback => _inner.IsOfflinePlayback;
        public bool IsInTransaction => _inner.IsInTransaction;
        public Guid OperationId => _inner.OperationId;
        public DateTime OperationCreatedOn => _inner.OperationCreatedOn;

        // IPluginExecutionContext2
        public Guid UserAzureActiveDirectoryObjectId => _inner.UserAzureActiveDirectoryObjectId;
        public Guid InitiatingUserAzureActiveDirectoryObjectId => _inner.InitiatingUserAzureActiveDirectoryObjectId;
        public Guid InitiatingUserApplicationId => Missing(nameof(InitiatingUserApplicationId), Guid.Empty);
        public Guid PortalsContactId => Missing(nameof(PortalsContactId), Guid.Empty);
        public bool IsPortalsClientCall => Missing(nameof(IsPortalsClientCall), false);

        // IPluginExecutionContext3
        public Guid AuthenticatedUserId => _inner.InitiatingUserId;

        // IPluginExecutionContext4
        public EntityImageCollection[] PreEntityImagesCollection => new[] { _inner.PreEntityImages };
        public EntityImageCollection[] PostEntityImagesCollection => new[] { _inner.PostEntityImages };

        // IPluginExecutionContext5
        public string InitiatingUserAgent => _inner.InitiatingUserAgent;

        // IPluginExecutionContext6
        public string EnvironmentId => _environmentId;
        public Guid TenantId => _tenantId;

        // IPluginExecutionContext7
        public bool IsApplicationUser => Missing(nameof(IsApplicationUser), false);

        /// <summary>Property the webhook context does not carry: default value, reported once in the log.</summary>
        private T Missing<T>(string property, T value)
        {
            lock (_reported)
            {
                if (_reported.Add(property)) _missingProperty?.Invoke(property);
            }
            return value;
        }
    }
}
