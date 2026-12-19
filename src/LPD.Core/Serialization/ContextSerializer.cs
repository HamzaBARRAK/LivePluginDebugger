using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// Lecture et écriture du RemoteExecutionContext envoyé par le webhook (format JSON de Dataverse).
    /// </summary>
    public static class ContextSerializer
    {
        // Types susceptibles d'apparaître comme valeurs d'attributs ou de paramètres.
        private static readonly Type[] KnownTypes =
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
            typeof(object[])
        };

        public static RemoteExecutionContext Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("Empty body.", nameof(json));

            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return Deserialize(stream);
            }
        }

        public static RemoteExecutionContext Deserialize(Stream stream)
        {
            var serializer = new DataContractJsonSerializer(typeof(RemoteExecutionContext), KnownTypes);
            return (RemoteExecutionContext)serializer.ReadObject(stream);
        }

        public static string Serialize(RemoteExecutionContext context)
        {
            var serializer = new DataContractJsonSerializer(typeof(RemoteExecutionContext), KnownTypes);
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, context);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        /// <summary>Copie profonde par sérialisation.</summary>
        public static RemoteExecutionContext Clone(RemoteExecutionContext context) => Deserialize(Serialize(context));
    }
}
