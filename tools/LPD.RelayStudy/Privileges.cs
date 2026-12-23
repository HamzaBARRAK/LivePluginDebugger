using System;
using System.Linq;
using LPD.Core.Registration;
using LPD.Core.Relay;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    internal static partial class Program
    {
        /// <summary>
        /// What the tool's privilege checks find for a user, here an application user with a business role only: read only,
        /// no role is changed. Proves that a user without the privileges is stopped before anything is created.
        /// </summary>
        private static void Privileges(Guid applicationId)
        {
            var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname") };
            query.Criteria.AddCondition("applicationid", ConditionOperator.Equal, applicationId);
            var user = _service.RetrieveMultiple(query).Entities.Single();
            var installed = new RelayInfrastructure(_service).TableExists();
            Console.WriteLine($"User: {user.GetAttributeValue<string>("fullname")}; relay installed: {installed}");
            var roles = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
            roles.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, user.Id);
            Console.WriteLine("Roles: " + string.Join(", ", _service.RetrieveMultiple(roles).Entities.Select(r => r.GetAttributeValue<string>("name"))));
            foreach (var (label, list) in new[]
                     {
                         ("Tunnel session", PrivilegeChecker.SessionPrivileges),
                         ("Relay (as installed now)", PrivilegeChecker.RelayRequiredPrivileges(installed)),
                         ("Relay (not installed: installation)", PrivilegeChecker.RelayRequiredPrivileges(false))
                     })
            {
                var missing = PrivilegeChecker.FindMissing(_service, user.Id, list);
                Console.WriteLine($"- {label}: {(missing == null ? "cannot be checked" : missing.Count == 0 ? "nothing missing" : "missing " + string.Join(", ", missing))}");
            }
            var me = PrivilegeChecker.FindMissing(_service, _me, PrivilegeChecker.RelayRequiredPrivileges(installed));
            Console.WriteLine($"- Session user (administrator), relay: {(me == null ? "cannot be checked" : me.Count == 0 ? "nothing missing" : string.Join(", ", me))}");
        }
    }
}
