using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.XTB.Local
{
    /// <summary>AllowedCustomProcessingStepType of a Custom API: which steps other code may register on its message.</summary>
    internal enum CustomApiStepType
    {
        None = 0,
        AsyncOnly = 1,
        SyncAndAsync = 2
    }

    /// <summary>Request parameter or response property of a Custom API.</summary>
    internal sealed class CustomApiParameter
    {
        public string UniqueName { get; set; }

        /// <summary>customapifieldtype: 0 Boolean … 12 Guid.</summary>
        public int Type { get; set; }

        public bool IsOptional { get; set; }
        public string EntityName { get; set; }

        /// <summary>Full name of the CLR value type; null for Entity and EntityCollection (not typed by hand).</summary>
        public string TypeName => TypeNameOf(Type);

        internal static string TypeNameOf(int type)
        {
            switch (type)
            {
                case 0: return ArgumentValues.BoolType;
                case 1: return ArgumentValues.DateTimeType;
                case 2: return ArgumentValues.DecimalType;
                case 5: return ArgumentValues.ReferenceType;
                case 6: return ArgumentValues.DoubleType;
                case 7: return ArgumentValues.IntType;
                case 8: return ArgumentValues.MoneyType;
                case 9: return ArgumentValues.OptionSetType;
                case 10: return ArgumentValues.StringType;
                case 11: return ArgumentValues.StringArrayType;
                case 12: return ArgumentValues.GuidType;
                case 3: return typeof(Entity).FullName;
                case 4: return typeof(EntityCollection).FullName;
                default: return null;
            }
        }

        public bool CanBeTyped => ArgumentValues.IsSupported(TypeName);
    }

    /// <summary>Custom API whose main plugin is a class of the loaded DLL.</summary>
    internal sealed class CustomApiDefinition
    {
        public Guid Id { get; set; }
        public string UniqueName { get; set; }
        public string PluginTypeName { get; set; }
        public Guid MessageId { get; set; }

        /// <summary>0 = global, 1 = table, 2 = table collection.</summary>
        public int BindingType { get; set; }

        public string BoundEntity { get; set; }
        public CustomApiStepType StepType { get; set; }
        public bool IsFunction { get; set; }
        public List<CustomApiParameter> Requests { get; } = new List<CustomApiParameter>();
        public List<CustomApiParameter> Responses { get; } = new List<CustomApiParameter>();

        public bool IsBound => BindingType == 1 && !string.IsNullOrEmpty(BoundEntity);

        public override string ToString() =>
            UniqueName + (IsBound ? " (" + BoundEntity + ")" : string.Empty) + " · " + PluginTypeName.Split('.').Last();
    }

    /// <summary>Custom API definitions whose main plugin (customapi.plugintypeid) is a class of the DLL.</summary>
    internal sealed class CustomApiCatalog
    {
        private readonly IOrganizationService _service;

        public CustomApiCatalog(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public List<CustomApiDefinition> FindFor(IEnumerable<string> pluginTypeNames)
        {
            var names = pluginTypeNames.Distinct(StringComparer.Ordinal).ToArray();
            if (names.Length == 0) return new List<CustomApiDefinition>();

            var query = new QueryExpression("customapi")
            {
                ColumnSet = new ColumnSet("uniquename", "bindingtype", "boundentitylogicalname", "allowedcustomprocessingsteptype", "isfunction", "sdkmessageid"),
                Orders = { new OrderExpression("uniquename", OrderType.Ascending) }
            };
            var type = query.AddLink("plugintype", "plugintypeid", "plugintypeid");
            type.EntityAlias = "pt";
            type.Columns = new ColumnSet("typename");
            type.LinkCriteria.AddCondition("typename", ConditionOperator.In, names.Cast<object>().ToArray());

            var apis = _service.RetrieveMultiple(query).Entities.Select(Map).ToList();
            if (apis.Count == 0) return apis;

            foreach (var api in apis)
            {
                api.Requests.AddRange(Parameters("customapirequestparameter", api.Id, true));
                api.Responses.AddRange(Parameters("customapiresponseproperty", api.Id, false));
            }
            return apis;
        }

        internal static CustomApiDefinition Map(Entity e) => new CustomApiDefinition
        {
            Id = e.Id,
            UniqueName = e.GetAttributeValue<string>("uniquename"),
            PluginTypeName = e.GetAttributeValue<AliasedValue>("pt.typename")?.Value as string,
            MessageId = e.GetAttributeValue<EntityReference>("sdkmessageid")?.Id ?? Guid.Empty,
            BindingType = e.GetAttributeValue<OptionSetValue>("bindingtype")?.Value ?? 0,
            BoundEntity = e.GetAttributeValue<string>("boundentitylogicalname"),
            StepType = (CustomApiStepType)(e.GetAttributeValue<OptionSetValue>("allowedcustomprocessingsteptype")?.Value ?? 0),
            IsFunction = e.GetAttributeValue<bool>("isfunction")
        };

        private IEnumerable<CustomApiParameter> Parameters(string table, Guid apiId, bool request)
        {
            var query = new QueryExpression(table)
            {
                ColumnSet = request ? new ColumnSet("uniquename", "type", "isoptional", "logicalentityname") : new ColumnSet("uniquename", "type", "logicalentityname"),
                Criteria = { Conditions = { new ConditionExpression("customapiid", ConditionOperator.Equal, apiId) } },
                Orders = { new OrderExpression("uniquename", OrderType.Ascending) }
            };
            return _service.RetrieveMultiple(query).Entities.Select(p => new CustomApiParameter
            {
                UniqueName = p.GetAttributeValue<string>("uniquename"),
                Type = p.GetAttributeValue<OptionSetValue>("type")?.Value ?? -1,
                IsOptional = p.GetAttributeValue<bool>("isoptional"),
                EntityName = p.GetAttributeValue<string>("logicalentityname")
            }).ToList();
        }
    }

    /// <summary>Preparation and checks of a Custom API main plugin run.</summary>
    internal static class CustomApiPreparation
    {
        /// <summary>
        /// Context of the main operation (stage 30, synchronous) for typed request parameters; for a bound API the
        /// Target is the chosen record. <see cref="FormatException"/> naming the parameter if a value is invalid or missing.
        /// </summary>
        public static RemoteExecutionContext CreateContext(CustomApiDefinition api, IDictionary<string, string> values, EntityReference target,
            Guid userId, Guid organizationId, string organizationName)
        {
            var context = new RemoteExecutionContext
            {
                MessageName = api.UniqueName,
                PrimaryEntityName = api.IsBound ? api.BoundEntity : "none",
                PrimaryEntityId = api.IsBound && target != null ? target.Id : Guid.Empty,
                SecondaryEntityName = "none",
                Stage = (int)PipelineStage.MainOperation,
                Mode = (int)StepMode.Synchronous,
                Depth = 1,
                UserId = userId,
                InitiatingUserId = userId,
                OrganizationId = organizationId,
                OrganizationName = organizationName,
                CorrelationId = Guid.NewGuid(),
                OperationId = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                OperationCreatedOn = DateTime.UtcNow,
                IsolationMode = 2,
                IsInTransaction = true
            };

            if (api.IsBound)
            {
                context.InputParameters["Target"] = target ?? throw new FormatException(Tr.F("Local_ApiTargetRequired", api.BoundEntity));
            }

            foreach (var parameter in api.Requests)
            {
                values.TryGetValue(parameter.UniqueName, out var text);
                object value;
                try
                {
                    value = parameter.CanBeTyped ? ArgumentValues.Parse(text, parameter.TypeName, parameter.EntityName) : null;
                }
                catch (FormatException ex)
                {
                    throw new FormatException(parameter.UniqueName + ": " + ex.Message, ex);
                }
                if (value == null)
                {
                    if (!parameter.IsOptional) throw new FormatException(Tr.F("Local_RequiredArgument", parameter.UniqueName));
                    continue;
                }
                context.InputParameters[parameter.UniqueName] = value;
            }
            return context;
        }

        /// <summary>
        /// Capture step on the Custom API message: synchronous PreOperation when the API allows it (same input
        /// parameters as the main operation), otherwise asynchronous PostOperation; none when no step is allowed.
        /// </summary>
        public static StepDefinition CaptureStep(IOrganizationService service, CustomApiDefinition api, LocalRunPlan plan, out FidelityMode fidelity)
        {
            if (api.StepType == CustomApiStepType.None) throw new InvalidOperationException(Tr.F("Local_ApiNoSteps", api.UniqueName));

            var (messageId, filterId) = MessageLookup.Find(service, api.UniqueName, api.IsBound ? api.BoundEntity : null);
            var synchronous = api.StepType == CustomApiStepType.SyncAndAsync;
            fidelity = synchronous ? FidelityMode.Faithful : FidelityMode.Comfortable;
            return new StepDefinition
            {
                Id = Guid.NewGuid(),
                Name = Tr.F("Local_CaptureStepName", api.UniqueName, synchronous ? "PreOperation" : "PostOperation"),
                PluginTypeName = plan.TypeName,
                MessageId = messageId,
                MessageName = api.UniqueName,
                MessageFilterId = filterId,
                PrimaryEntity = api.IsBound ? api.BoundEntity : "none",
                Stage = synchronous ? (int)PipelineStage.PreOperation : (int)PipelineStage.PostOperation,
                Mode = synchronous ? (int)StepMode.Synchronous : (int)StepMode.Asynchronous,
                Rank = 1,
                LocalRun = plan
            };
        }

        /// <summary>
        /// Captured request: the context becomes the main operation's (stage 30, synchronous). After an asynchronous
        /// capture the real outputs are already there: they are listed in a warning and removed before the local run.
        /// </summary>
        public static void PrepareCaptured(ExecutionRecord record, RemoteExecutionContext context)
        {
            if (context.OutputParameters.Count > 0)
            {
                record.Warnings.Add(Tr.F("Local_RealOutputs", string.Join(", ", context.OutputParameters.Select(o => o.Key + " = " + ArgumentValues.Format(o.Value)))));
                context.OutputParameters.Clear();
            }
            context.Stage = (int)PipelineStage.MainOperation;
            context.Mode = (int)StepMode.Synchronous;
            context.OwningExtension = null;
            record.Warnings.Add(Tr.T("Local_RunInAddition"));
            record.ExecutedContextJson = ContextSerializer.Serialize(context);
        }

        /// <summary>Outputs of the run compared with the response properties: missing ones and wrong types.</summary>
        public static List<string> CheckOutputs(LocalRunPlan plan, RemoteExecutionContext after)
        {
            var problems = new List<string>();
            if (plan?.ExpectedOutputs == null || after == null) return problems;

            foreach (var expected in plan.ExpectedOutputs)
            {
                if (!after.OutputParameters.TryGetValue(expected.Name, out var value) || value == null)
                {
                    problems.Add(Tr.F("Local_OutputMissing", expected.Name));
                    continue;
                }
                var actual = value.GetType().FullName;
                if (expected.TypeName != null && actual != expected.TypeName)
                {
                    problems.Add(Tr.F("Local_OutputWrongType", expected.Name, ArgumentValues.Describe(actual), ArgumentValues.Describe(expected.TypeName)));
                }
            }
            foreach (var extra in after.OutputParameters.Keys.Where(k => plan.ExpectedOutputs.All(o => o.Name != k)))
            {
                problems.Add(Tr.F("Local_OutputUndeclared", extra));
            }
            return problems;
        }
    }
}
