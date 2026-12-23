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
        /// <summary>Dataverse relay session: its steps and images, its own solution (no service endpoint).</summary>
        public static readonly string[] RelaySessionPrivileges =
        {
            "prvCreateSdkMessageProcessingStep",
            "prvDeleteSdkMessageProcessingStep",
            "prvCreateSdkMessageProcessingStepImage",
            "prvDeleteSdkMessageProcessingStepImage",
            "prvCreateSolution",
            "prvDeleteSolution"
        };

        /// <summary>Installation of the relay infrastructure: publisher, table and columns, plugin.</summary>
        public static readonly string[] RelayInstallPrivileges =
        {
            "prvCreatePublisher",
            "prvCreateEntity",
            "prvCreateAttribute",
            "prvCreatePluginAssembly",
            "prvCreatePluginType",
            "prvWritePluginAssembly"
        };

        /// <summary>The relay table itself: the relay plugin writes the rows as the session user, the tool reads and deletes them.</summary>
        public static readonly string[] RelayTablePrivileges =
        {
            "prvCreate" + Relay.RelayContract.TableSchemaName,
            "prvRead" + Relay.RelayContract.TableSchemaName,
            "prvWrite" + Relay.RelayContract.TableSchemaName,
            "prvDelete" + Relay.RelayContract.TableSchemaName
        };

        /// <summary>
        /// Everything a relay session needs, checked before anything is created: its own items, and the installation
        /// when the relay is not installed yet, or the relay table when it is (without it, no row could be written).
        /// </summary>
        public static string[] RelayRequiredPrivileges(bool installed) =>
            RelaySessionPrivileges.Concat(installed ? RelayTablePrivileges : RelayInstallPrivileges).ToArray();

        public static List<string> FindMissing(IOrganizationService service, Guid userId) => FindMissing(service, userId, SessionPrivileges);

        public static List<string> FindMissing(IOrganizationService service, Guid userId, string[] privileges)
        {
            try
            {
                var query = new QueryExpression("privilege") { ColumnSet = new ColumnSet("name") };
                query.Criteria.AddCondition("name", ConditionOperator.In, privileges.Cast<object>().ToArray());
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
