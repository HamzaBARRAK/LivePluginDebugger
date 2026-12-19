using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Registration
{
    /// <summary>Recherche des steps enregistrés pour les classes de la DLL (spécification, section 5.2).</summary>
    public sealed class StepDiscovery
    {
        private const int BatchSize = 100;
        private readonly IOrganizationService _service;

        public StepDiscovery(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public List<StepDefinition> Discover(IEnumerable<string> pluginTypeNames)
        {
            var names = pluginTypeNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
            var steps = new List<StepDefinition>();

            for (var i = 0; i < names.Count; i += BatchSize)
            {
                var batch = names.Skip(i).Take(BatchSize).ToList();
                foreach (var entity in RetrieveAll(BuildStepQuery(batch)))
                {
                    steps.Add(MapStep(entity));
                }
            }

            LoadImages(steps);
            LoadSecureConfigurations(steps);

            return steps
                .OrderBy(s => s.PluginTypeName, StringComparer.Ordinal)
                .ThenBy(s => s.MessageName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.PrimaryEntity, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Stage)
                .ThenBy(s => s.Rank)
                .ToList();
        }

        internal static string BuildStepQuery(IList<string> typeNames)
        {
            var values = string.Concat(typeNames.Select(n => $"<value>{SecurityElement.Escape(n)}</value>"));
            return $@"<fetch>
  <entity name='sdkmessageprocessingstep'>
    <attribute name='sdkmessageprocessingstepid' />
    <attribute name='name' />
    <attribute name='stage' />
    <attribute name='mode' />
    <attribute name='rank' />
    <attribute name='filteringattributes' />
    <attribute name='statecode' />
    <attribute name='impersonatinguserid' />
    <attribute name='configuration' />
    <attribute name='sdkmessageid' />
    <attribute name='sdkmessagefilterid' />
    <attribute name='eventhandler' />
    <attribute name='sdkmessageprocessingstepsecureconfigid' />
    <link-entity name='plugintype' from='plugintypeid' to='eventhandler' alias='pt'>
      <attribute name='typename' />
      <filter>
        <condition attribute='typename' operator='in'>{values}</condition>
      </filter>
      <link-entity name='pluginassembly' from='pluginassemblyid' to='pluginassemblyid' link-type='outer' alias='pa'>
        <attribute name='name' />
        <attribute name='version' />
      </link-entity>
    </link-entity>
    <link-entity name='sdkmessage' from='sdkmessageid' to='sdkmessageid' alias='msg'>
      <attribute name='name' />
    </link-entity>
    <link-entity name='sdkmessagefilter' from='sdkmessagefilterid' to='sdkmessagefilterid' link-type='outer' alias='flt'>
      <attribute name='primaryobjecttypecode' />
    </link-entity>
  </entity>
</fetch>";
        }

        internal static StepDefinition MapStep(Entity e)
        {
            return new StepDefinition
            {
                Id = e.Id,
                Name = e.GetAttributeValue<string>("name"),
                Stage = e.GetAttributeValue<OptionSetValue>("stage")?.Value ?? 0,
                Mode = e.GetAttributeValue<OptionSetValue>("mode")?.Value ?? 0,
                Rank = e.GetAttributeValue<int>("rank"),
                FilteringAttributes = e.GetAttributeValue<string>("filteringattributes"),
                IsDisabled = e.GetAttributeValue<OptionSetValue>("statecode")?.Value == DataverseConstants.StepStateDisabled,
                ImpersonatingUserId = e.GetAttributeValue<EntityReference>("impersonatinguserid")?.Id,
                UnsecureConfiguration = e.GetAttributeValue<string>("configuration"),
                MessageId = e.GetAttributeValue<EntityReference>("sdkmessageid")?.Id ?? Guid.Empty,
                MessageFilterId = e.GetAttributeValue<EntityReference>("sdkmessagefilterid")?.Id,
                PluginTypeId = e.GetAttributeValue<EntityReference>("eventhandler")?.Id ?? Guid.Empty,
                SecureConfigurationId = e.GetAttributeValue<EntityReference>("sdkmessageprocessingstepsecureconfigid")?.Id,
                PluginTypeName = Aliased<string>(e, "pt.typename"),
                MessageName = Aliased<string>(e, "msg.name"),
                PrimaryEntity = Aliased<object>(e, "flt.primaryobjecttypecode")?.ToString(),
                RegisteredAssemblyName = Aliased<string>(e, "pa.name"),
                RegisteredAssemblyVersion = Aliased<string>(e, "pa.version")
            };
        }

        private void LoadImages(List<StepDefinition> steps)
        {
            if (steps.Count == 0) return;

            var byId = steps.ToDictionary(s => s.Id);
            foreach (var batch in Batches(byId.Keys))
            {
                var query = new QueryExpression("sdkmessageprocessingstepimage")
                {
                    ColumnSet = new ColumnSet("name", "entityalias", "imagetype", "attributes", "messagepropertyname", "sdkmessageprocessingstepid")
                };
                query.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.In, batch.Cast<object>().ToArray());

                foreach (var image in RetrieveAll(query))
                {
                    var stepId = image.GetAttributeValue<EntityReference>("sdkmessageprocessingstepid")?.Id ?? Guid.Empty;
                    if (!byId.TryGetValue(stepId, out var step)) continue;

                    step.Images.Add(new StepImageDefinition
                    {
                        Id = image.Id,
                        Name = image.GetAttributeValue<string>("name"),
                        EntityAlias = image.GetAttributeValue<string>("entityalias"),
                        ImageType = image.GetAttributeValue<OptionSetValue>("imagetype")?.Value ?? 0,
                        Attributes = image.GetAttributeValue<string>("attributes"),
                        MessagePropertyName = image.GetAttributeValue<string>("messagepropertyname")
                    });
                }
            }
        }

        private void LoadSecureConfigurations(List<StepDefinition> steps)
        {
            var withSecure = steps.Where(s => s.SecureConfigurationId.HasValue).ToList();
            if (withSecure.Count == 0) return;

            try
            {
                var byConfigId = withSecure.GroupBy(s => s.SecureConfigurationId.Value).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var batch in Batches(byConfigId.Keys))
                {
                    var query = new QueryExpression("sdkmessageprocessingstepsecureconfig") { ColumnSet = new ColumnSet("secureconfig") };
                    query.Criteria.AddCondition("sdkmessageprocessingstepsecureconfigid", ConditionOperator.In, batch.Cast<object>().ToArray());

                    foreach (var config in RetrieveAll(query))
                    {
                        foreach (var step in byConfigId[config.Id])
                        {
                            step.SecureConfiguration = config.GetAttributeValue<string>("secureconfig");
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Lecture souvent réservée aux administrateurs : saisie manuelle proposée dans l'interface.
                foreach (var step in withSecure) step.SecureConfigurationUnreadable = true;
            }
        }

        private IEnumerable<Entity> RetrieveAll(string fetchXml)
        {
            var page = 1;
            string cookie = null;
            while (true)
            {
                var xml = System.Xml.Linq.XDocument.Parse(fetchXml);
                xml.Root.SetAttributeValue("page", page);
                xml.Root.SetAttributeValue("count", 5000);
                if (cookie != null) xml.Root.SetAttributeValue("paging-cookie", cookie);

                var result = _service.RetrieveMultiple(new FetchExpression(xml.ToString()));
                foreach (var entity in result.Entities) yield return entity;

                if (!result.MoreRecords) yield break;
                page++;
                cookie = result.PagingCookie;
            }
        }

        private IEnumerable<Entity> RetrieveAll(QueryExpression query)
        {
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            while (true)
            {
                var result = _service.RetrieveMultiple(query);
                foreach (var entity in result.Entities) yield return entity;

                if (!result.MoreRecords) yield break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = result.PagingCookie;
            }
        }

        private static IEnumerable<List<Guid>> Batches(IEnumerable<Guid> ids)
        {
            var list = ids.ToList();
            for (var i = 0; i < list.Count; i += BatchSize) yield return list.Skip(i).Take(BatchSize).ToList();
        }

        private static T Aliased<T>(Entity e, string name)
        {
            var value = e.GetAttributeValue<AliasedValue>(name)?.Value;
            return value is T typed ? typed : default;
        }
    }
}
