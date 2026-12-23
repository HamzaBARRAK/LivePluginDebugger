using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    internal static partial class Program
    {
        /// <summary>Custom steps on Update of account and their handler, to explain values or locks seen in a test.</summary>
        private static void AccountUpdateSteps()
        {
            var query = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet("name", "stage", "mode", "eventhandler", "filteringattributes", "customizationlevel") };
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
            query.Criteria.AddCondition("customizationlevel", ConditionOperator.Equal, 1);
            query.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid").LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            query.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid").LinkCriteria.AddCondition("name", ConditionOperator.Equal, "Update");
            foreach (var step in _service.RetrieveMultiple(query).Entities)
            {
                var handler = step.GetAttributeValue<EntityReference>("eventhandler");
                Console.WriteLine($"- \"{step.GetAttributeValue<string>("name")}\" stage {step.GetAttributeValue<OptionSetValue>("stage")?.Value} " +
                                  $"mode {step.GetAttributeValue<OptionSetValue>("mode")?.Value}, handler {handler?.LogicalName} \"{handler?.Name}\", filtering \"{step.GetAttributeValue<string>("filteringattributes")}\"");
            }
        }
    }
}
