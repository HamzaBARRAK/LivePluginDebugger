using System;
using System.Linq;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    internal static partial class Program
    {
        /// <summary>Security roles of the root business unit (read only), to choose a limited role for a test user.</summary>
        private static void Roles()
        {
            var query = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
            query.AddLink("businessunit", "businessunitid", "businessunitid").LinkCriteria.AddCondition("parentbusinessunitid", ConditionOperator.Null);
            foreach (var name in _service.RetrieveMultiple(query).Entities.Select(r => r.GetAttributeValue<string>("name")).OrderBy(n => n)) Console.WriteLine("- " + name);
        }
    }
}
