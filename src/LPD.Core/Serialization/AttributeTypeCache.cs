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
    /// Column types, read once per table from the metadata: restores the type of simple values
    /// in the webhook JSON (see <see cref="ContextSerializer"/>).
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
                // Metadata unreadable: convert based on the value format.
                return new Dictionary<string, AttributeTypeCode>();
            }
        }
    }
}
