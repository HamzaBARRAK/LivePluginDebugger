using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    internal static partial class Program
    {
        /// <summary>Replaces the roles of an application user with one role of the root business unit (asked by the user).</summary>
        private static void SetRole(Guid applicationId, string roleName)
        {
            var users = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "businessunitid") };
            users.Criteria.AddCondition("applicationid", ConditionOperator.Equal, applicationId);
            var user = _service.RetrieveMultiple(users).Entities.Single();
            var unit = user.GetAttributeValue<EntityReference>("businessunitid").Id;

            var roles = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
            roles.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, user.Id);
            var current = _service.RetrieveMultiple(roles).Entities;

            var target = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
            target.Criteria.AddCondition("name", ConditionOperator.Equal, roleName);
            target.Criteria.AddCondition("businessunitid", ConditionOperator.Equal, unit);
            var role = _service.RetrieveMultiple(target).Entities.Single();

            if (current.All(r => r.Id != role.Id))
            {
                _service.Associate("systemuser", user.Id, new Relationship("systemuserroles_association"), new EntityReferenceCollection { role.ToEntityReference() });
            }
            var others = current.Where(r => r.Id != role.Id).ToList();
            if (others.Count > 0)
            {
                _service.Disassociate("systemuser", user.Id, new Relationship("systemuserroles_association"),
                    new EntityReferenceCollection(others.Select(r => r.ToEntityReference()).ToList()));
            }
            Console.WriteLine($"{user.GetAttributeValue<string>("fullname")}: roles were {string.Join(", ", current.Select(r => r.GetAttributeValue<string>("name")))}; now {roleName}");
        }
    }
}
