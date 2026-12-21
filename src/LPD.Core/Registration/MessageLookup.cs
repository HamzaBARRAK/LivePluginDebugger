using System;
using System.Linq;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Registration
{
    /// <summary>Message and message filter of a capture step (workflow trigger, Custom API message).</summary>
    public static class MessageLookup
    {
        /// <summary>sdkmessage id and, for a table, its sdkmessagefilter id. <see cref="InvalidOperationException"/> if none.</summary>
        public static (Guid MessageId, Guid? FilterId) Find(IOrganizationService service, string messageName, string entity)
        {
            var message = service.RetrieveMultiple(new QueryExpression("sdkmessage")
            {
                ColumnSet = new ColumnSet("name"),
                Criteria = { Conditions = { new ConditionExpression("name", ConditionOperator.Equal, messageName) } }
            }).Entities.FirstOrDefault() ?? throw new InvalidOperationException(Tr.F("Registration_MessageNotFound", messageName));

            if (string.IsNullOrEmpty(entity) || entity == "none") return (message.Id, null);

            var filter = service.RetrieveMultiple(new QueryExpression("sdkmessagefilter")
            {
                ColumnSet = new ColumnSet("primaryobjecttypecode"),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression("sdkmessageid", ConditionOperator.Equal, message.Id),
                        new ConditionExpression("primaryobjecttypecode", ConditionOperator.Equal, entity)
                    }
                }
            }).Entities.FirstOrDefault() ?? throw new InvalidOperationException(Tr.F("Registration_FilterNotFound", messageName, entity));

            return (message.Id, filter.Id);
        }
    }
}
