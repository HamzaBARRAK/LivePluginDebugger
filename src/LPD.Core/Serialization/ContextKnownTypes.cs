using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// Types that may appear as attribute or parameter values of an execution context. Shared with the relay plugin
    /// (linked source), so a context it writes is read back by the tool with the same list.
    /// </summary>
    public static class ContextKnownTypes
    {
        public static readonly Type[] All =
        {
            typeof(Entity),
            typeof(EntityCollection),
            typeof(EntityReference),
            typeof(EntityReferenceCollection),
            typeof(OptionSetValue),
            typeof(OptionSetValueCollection),
            typeof(Money),
            typeof(AliasedValue),
            typeof(BooleanManagedProperty),
            typeof(ColumnSet),
            typeof(QueryExpression),
            typeof(QueryByAttribute),
            typeof(FetchExpression),
            typeof(Relationship),
            typeof(RelatedEntityCollection),
            typeof(EntityImageCollection),
            typeof(ParameterCollection),
            typeof(ConditionExpression),
            typeof(FilterExpression),
            typeof(LinkEntity),
            typeof(OrderExpression),
            typeof(PagingInfo),
            typeof(Guid[]),
            typeof(string[]),
            typeof(int[]),
            typeof(object[]),
            // SharedVariables "ChangedEntityTypes" from a real context
            typeof(KeyValuePair<string, string>),
            typeof(KeyValuePair<string, string>[])
        };
    }
}
