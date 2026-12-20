using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Xml;
using Microsoft.Xrm.Sdk;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// DataContract (XML) serialization of organization service requests and responses,
    /// for the PluginHost.exe ↔ XrmToolBox relay and for captures.
    /// </summary>
    public static class XrmSerializer
    {
        public static string Serialize<T>(T value)
        {
            var serializer = CreateSerializer(typeof(T));
            var builder = new System.Text.StringBuilder();
            using (var writer = XmlWriter.Create(builder, new XmlWriterSettings { OmitXmlDeclaration = true }))
            {
                serializer.WriteObject(writer, value);
            }
            return builder.ToString();
        }

        public static T Deserialize<T>(string xml)
        {
            var serializer = CreateSerializer(typeof(T));
            using (var reader = XmlReader.Create(new StringReader(xml)))
            {
                return (T)serializer.ReadObject(reader);
            }
        }

        public static string SerializeRequest(OrganizationRequest request) => Serialize(ToGeneric(request));

        public static OrganizationRequest DeserializeRequest(string xml) => Deserialize<OrganizationRequest>(xml);

        public static string SerializeResponse(OrganizationResponse response) => Serialize(ToGeneric(response));

        public static OrganizationResponse DeserializeResponse(string xml) => Deserialize<OrganizationResponse>(xml);

        /// <summary>
        /// Converts a typed request (CreateRequest, early-bound request…) into a generic OrganizationRequest:
        /// only RequestName and Parameters are transferred, which avoids declaring every derived type.
        /// </summary>
        public static OrganizationRequest ToGeneric(OrganizationRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var generic = new OrganizationRequest(request.RequestName) { RequestId = request.RequestId };
            foreach (var parameter in request.Parameters)
            {
                generic.Parameters[parameter.Key] = ToPlain(parameter.Value);
            }
            return generic;
        }

        public static OrganizationResponse ToGeneric(OrganizationResponse response)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));

            var generic = new OrganizationResponse { ResponseName = response.ResponseName };
            foreach (var result in response.Results)
            {
                generic.Results[result.Key] = ToPlain(result.Value);
            }
            return generic;
        }

        /// <summary>
        /// Replaces early-bound entities (generated classes, unknown to the other process) with plain Entity objects.
        /// </summary>
        public static object ToPlain(object value)
        {
            switch (value)
            {
                case null:
                    return null;
                case Entity entity:
                    return ToPlainEntity(entity);
                case EntityCollection collection:
                    if (collection.Entities.All(e => e == null || e.GetType() == typeof(Entity))) return collection;
                    var plain = new EntityCollection(collection.Entities.Select(ToPlainEntity).ToList())
                    {
                        EntityName = collection.EntityName,
                        MoreRecords = collection.MoreRecords,
                        PagingCookie = collection.PagingCookie,
                        TotalRecordCount = collection.TotalRecordCount,
                        TotalRecordCountLimitExceeded = collection.TotalRecordCountLimitExceeded,
                        MinActiveRowVersion = collection.MinActiveRowVersion
                    };
                    return plain;
                default:
                    return value;
            }
        }

        private static Entity ToPlainEntity(Entity entity)
        {
            if (entity == null) return null;

            var plain = entity.GetType() == typeof(Entity) ? entity : entity.ToEntity<Entity>();

            foreach (var key in plain.Attributes.Keys.ToList())
            {
                var value = plain.Attributes[key];
                if (value is Entity || value is EntityCollection)
                {
                    plain.Attributes[key] = ToPlain(value);
                }
            }

            foreach (var related in plain.RelatedEntities.ToList())
            {
                plain.RelatedEntities[related.Key] = (EntityCollection)ToPlain(related.Value);
            }

            return plain;
        }

        private static DataContractSerializer CreateSerializer(Type type)
        {
            return new DataContractSerializer(type, new DataContractSerializerSettings
            {
                DataContractResolver = new KnownTypesResolver(),
                MaxItemsInObjectGraph = int.MaxValue
            });
        }
    }
}
