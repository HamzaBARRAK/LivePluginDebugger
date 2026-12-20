using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;

namespace LPD.Core.Filtering
{
    public interface IScopeFilter
    {
        bool IsInScope(IExecutionContext context);
    }

    /// <summary>
    /// Call scope (specification, section 7). Immutable: the instance is replaced to change
    /// the setting during a session, without any lock on the listener side.
    /// </summary>
    public sealed class CallerScope : IScopeFilter
    {
        public CallerScope(CallerScopeMode mode, Guid currentUserId, IEnumerable<Guid> users = null)
        {
            Mode = mode;
            CurrentUserId = currentUserId;
            Users = new HashSet<Guid>(users ?? Enumerable.Empty<Guid>());
        }

        public CallerScopeMode Mode { get; }
        public Guid CurrentUserId { get; }
        public IReadOnlyCollection<Guid> Users { get; }

        /// <summary>
        /// The filter applies to the user who triggered the operation (InitiatingUserId),
        /// not to the step's execution user (impersonation is possible).
        /// </summary>
        public bool IsInScope(IExecutionContext context) => IsInScope(context?.InitiatingUserId ?? Guid.Empty);

        public bool IsInScope(Guid initiatingUserId)
        {
            switch (Mode)
            {
                case CallerScopeMode.All:
                    return true;
                case CallerScopeMode.Users:
                    return ((HashSet<Guid>)Users).Contains(initiatingUserId);
                default:
                    return initiatingUserId == CurrentUserId;
            }
        }

        public string Describe()
        {
            switch (Mode)
            {
                case CallerScopeMode.All: return Tr.T("Scope_AllCalls");
                case CallerScopeMode.Users: return Tr.F("Scope_SelectedUsers", Users.Count);
                default: return Tr.T("Scope_MyCalls");
            }
        }
    }
}
