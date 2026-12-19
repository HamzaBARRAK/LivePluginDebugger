using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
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
            var context = (RemoteExecutionContext)serializer.ReadObject(stream);
            Normalize(context);
            return context;
        }

        private static readonly Regex JsonDate = new Regex(@"^/Date\((-?\d+)(?:[+-]\d{4})?\)/$", RegexOptions.Compiled);
        private static readonly Regex GuidText = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

        /// <summary>
        /// Le JSON du webhook ne porte pas le type des valeurs simples : un Guid ou une date d'attribut arrive en chaîne
        /// (relevé sur un environnement réel). Les attributs d'entité au format Guid ou /Date(…)/ et OutputParameters["id"]
        /// retrouvent leur type. Limite : une colonne texte contenant exactement un Guid devient un Guid.
        /// </summary>
        private static void Normalize(IExecutionContext context)
        {
            for (var current = context as RemoteExecutionContext; current != null; current = current.ParentContext)
            {
                foreach (var value in current.InputParameters.Values) NormalizeValue(value);
                foreach (var value in current.OutputParameters.Values) NormalizeValue(value);
                foreach (var image in current.PreEntityImages.Values) NormalizeEntity(image);
                foreach (var image in current.PostEntityImages.Values) NormalizeEntity(image);

                if (current.OutputParameters.TryGetValue("id", out var id) && id is string text && GuidText.IsMatch(text))
                {
                    current.OutputParameters["id"] = new Guid(text);
                }
            }
        }

        private static void NormalizeValue(object value)
        {
            if (value is Entity entity) NormalizeEntity(entity);
            else if (value is EntityCollection collection) foreach (var item in collection.Entities) NormalizeEntity(item);
        }

        private static void NormalizeEntity(Entity entity)
        {
            if (entity == null) return;

            foreach (var key in entity.Attributes.Keys.ToList())
            {
                if (!(entity.Attributes[key] is string text)) continue;

                var date = JsonDate.Match(text);
                if (date.Success)
                {
                    entity.Attributes[key] = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(long.Parse(date.Groups[1].Value));
                }
                else if (GuidText.IsMatch(text))
                {
                    entity.Attributes[key] = new Guid(text);
                }
            }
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
