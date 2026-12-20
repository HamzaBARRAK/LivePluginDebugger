using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// Reads the RemoteExecutionContext sent by the webhook (Dataverse JSON), and the tool's internal format
    /// (pipe to the host, executed context, context after execution): DataContract XML, which preserves the type of
    /// simple values (xsi:type), unlike JSON.
    /// </summary>
    public static class ContextSerializer
    {
        // Types that may appear as attribute or parameter values.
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
            typeof(object[]),
            // SharedVariables "ChangedEntityTypes" from a real context
            typeof(KeyValuePair<string, string>),
            typeof(KeyValuePair<string, string>[])
        };

        /// <summary>
        /// Reads a context: internal format (XML) or webhook JSON. For JSON, <paramref name="attributeType"/>
        /// (table, column → type, or null if unknown) restores the type of simple values.
        /// </summary>
        public static RemoteExecutionContext Deserialize(string text, Func<string, string, AttributeTypeCode?> attributeType = null)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Empty body.", nameof(text));

            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                if (text.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    return (RemoteExecutionContext)new DataContractSerializer(typeof(RemoteExecutionContext), KnownTypes).ReadObject(stream);
                }

                var context = (RemoteExecutionContext)new DataContractJsonSerializer(typeof(RemoteExecutionContext), KnownTypes).ReadObject(stream);
                Normalize(context, attributeType);
                return context;
            }
        }

        /// <summary>
        /// Internal format: DataContract XML. If a value of an unexpected type prevents it, JSON (the type of integer
        /// numbers is then no longer guaranteed).
        /// </summary>
        public static string Serialize(RemoteExecutionContext context)
        {
            using (var stream = new MemoryStream())
            {
                try
                {
                    using (var writer = XmlDictionaryWriter.CreateTextWriter(stream, Encoding.UTF8, false))
                    {
                        new DataContractSerializer(typeof(RemoteExecutionContext), KnownTypes).WriteObject(writer, context);
                    }
                }
                catch (SerializationException)
                {
                    stream.SetLength(0);
                    new DataContractJsonSerializer(typeof(RemoteExecutionContext), KnownTypes).WriteObject(stream, context);
                }
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        /// <summary>Deep copy through serialization.</summary>
        public static RemoteExecutionContext Clone(RemoteExecutionContext context) => Deserialize(Serialize(context));

        private static readonly Regex JsonDate = new Regex(@"^/Date\((-?\d+)(?:[+-]\d{4})?\)/$", RegexOptions.Compiled);
        private static readonly Regex GuidText = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

        /// <summary>
        /// The webhook JSON does not carry the type of simple values (observed on a real environment): a Guid or a
        /// date arrives as a string, a whole-valued double or decimal (2) as an int. With the metadata, each column gets
        /// its type back; without it, strings in Guid or /Date(…)/ format are converted and numbers are left as is.
        /// </summary>
        private static void Normalize(RemoteExecutionContext context, Func<string, string, AttributeTypeCode?> attributeType)
        {
            for (var current = context; current != null; current = current.ParentContext)
            {
                foreach (var value in current.InputParameters.Values) NormalizeValue(value, attributeType);
                foreach (var value in current.OutputParameters.Values) NormalizeValue(value, attributeType);
                foreach (var image in current.PreEntityImages.Values) NormalizeEntity(image, attributeType);
                foreach (var image in current.PostEntityImages.Values) NormalizeEntity(image, attributeType);

                if (current.OutputParameters.TryGetValue("id", out var id) && id is string text && GuidText.IsMatch(text))
                {
                    current.OutputParameters["id"] = new Guid(text);
                }
            }
        }

        private static void NormalizeValue(object value, Func<string, string, AttributeTypeCode?> attributeType)
        {
            if (value is Entity entity) NormalizeEntity(entity, attributeType);
            else if (value is EntityCollection collection) foreach (var item in collection.Entities) NormalizeEntity(item, attributeType);
        }

        private static void NormalizeEntity(Entity entity, Func<string, string, AttributeTypeCode?> attributeType)
        {
            if (entity == null) return;

            foreach (var key in entity.Attributes.Keys.ToList())
            {
                var value = entity.Attributes[key];
                if (value == null) continue;

                var type = attributeType?.Invoke(entity.LogicalName, key);
                entity.Attributes[key] = type.HasValue ? Convert(value, type.Value) : Guess(value);
            }
        }

        private static object Convert(object value, AttributeTypeCode type)
        {
            var text = value as string;
            switch (type)
            {
                case AttributeTypeCode.Integer when IsNumber(value):
                    return System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
                case AttributeTypeCode.BigInt when IsNumber(value):
                    return System.Convert.ToInt64(value, CultureInfo.InvariantCulture);
                case AttributeTypeCode.Double when IsNumber(value):
                    return System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
                case AttributeTypeCode.Decimal when IsNumber(value):
                    return System.Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                case AttributeTypeCode.Uniqueidentifier when text != null && GuidText.IsMatch(text):
                    return new Guid(text);
                case AttributeTypeCode.DateTime when text != null:
                    return ParseDate(text) ?? value;
                case AttributeTypeCode.String:
                case AttributeTypeCode.Memo:
                    return value;
                default:
                    return Guess(value);
            }
        }

        private static object Guess(object value)
        {
            if (!(value is string text)) return value;
            if (GuidText.IsMatch(text)) return new Guid(text);
            return (object)ParseDate(text) ?? text;
        }

        private static DateTime? ParseDate(string text)
        {
            var date = JsonDate.Match(text);
            if (!date.Success) return null;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(long.Parse(date.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        private static bool IsNumber(object value) =>
            value is int || value is long || value is decimal || value is double || value is float || value is short;
    }
}
