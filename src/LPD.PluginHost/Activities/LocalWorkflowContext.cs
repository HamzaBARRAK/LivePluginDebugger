using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Workflow;

namespace LPD.PluginHost.Activities
{
    /// <summary>IWorkflowContext given to the activity: the execution context plus the workflow's stage, category and mode.</summary>
    internal sealed class LocalWorkflowContext : IWorkflowContext
    {
        private readonly RemoteExecutionContext _inner;

        public LocalWorkflowContext(RemoteExecutionContext inner, string stageName, int workflowCategory, int workflowMode)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            StageName = stageName;
            WorkflowCategory = workflowCategory;
            WorkflowMode = workflowMode;
        }

        public RemoteExecutionContext Inner => _inner;

        // IWorkflowContext
        public string StageName { get; }
        public int WorkflowCategory { get; }
        public int WorkflowMode { get; }
        public IWorkflowContext ParentContext => null;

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
    }
}
