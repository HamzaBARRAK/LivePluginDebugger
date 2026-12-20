using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Registration
{
    /// <summary>Checks, before creating anything, the privileges a session requires (specification, section 15.5).</summary>
    public static class PrivilegeChecker
    {
        public static readonly string[] SessionPrivileges =
        {
            "prvCreateServiceEndpoint",
            "prvDeleteServiceEndpoint",
            "prvCreateSdkMessageProcessingStep",
            "prvDeleteSdkMessageProcessingStep",
            "prvCreateSdkMessageProcessingStepImage",
            "prvDeleteSdkMessageProcessingStepImage"
        };

        /// <summary>
        /// Missing privileges; empty list if everything is granted. Null if the check is not possible
        /// (insufficient read permissions, old on-premises version…): creation will then report what is missing.
        /// </summary>
        public static List<string> FindMissing(IOrganizationService service, Guid userId)
        {
            try
            {
                var query = new QueryExpression("privilege") { ColumnSet = new ColumnSet("name") };
                query.Criteria.AddCondition("name", ConditionOperator.In, SessionPrivileges.Cast<object>().ToArray());
                var byId = service.RetrieveMultiple(query).Entities.ToDictionary(e => e.Id, e => e.GetAttributeValue<string>("name"));

                var response = (RetrieveUserPrivilegesResponse)service.Execute(new RetrieveUserPrivilegesRequest { UserId = userId });
                var granted = new HashSet<Guid>(response.RolePrivileges.Select(p => p.PrivilegeId));

                return byId.Where(p => !granted.Contains(p.Key)).Select(p => p.Value).OrderBy(n => n).ToList();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
