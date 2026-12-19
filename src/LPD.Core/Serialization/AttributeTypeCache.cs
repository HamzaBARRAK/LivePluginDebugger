using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// Type des colonnes, lu une fois par table dans les métadonnées : redonne leur type aux valeurs simples
    /// du JSON du webhook (voir <see cref="ContextSerializer"/>).
    /// </summary>
    public sealed class AttributeTypeCache
    {
        private readonly IOrganizationService _service;
        private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, AttributeTypeCode>> _tables =
            new ConcurrentDictionary<string, IReadOnlyDictionary<string, AttributeTypeCode>>(StringComparer.OrdinalIgnoreCase);

        public AttributeTypeCache(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public AttributeTypeCode? TypeOf(string table, string column)
        {
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(column)) return null;
            return _tables.GetOrAdd(table, Load).TryGetValue(column, out var type) ? type : (AttributeTypeCode?)null;
        }

        private IReadOnlyDictionary<string, AttributeTypeCode> Load(string table)
        {
            try
            {
                var response = (RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest
                {
                    LogicalName = table,
                    EntityFilters = EntityFilters.Attributes
                });
                return response.EntityMetadata.Attributes
                    .Where(a => a.AttributeType.HasValue)
                    .ToDictionary(a => a.LogicalName, a => a.AttributeType.Value, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                // Métadonnées illisibles : conversion par le format des valeurs.
                return new Dictionary<string, AttributeTypeCode>();
            }
        }
    }
}
