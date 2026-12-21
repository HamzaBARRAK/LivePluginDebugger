using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.ServiceModel;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xrm.Workflow.Core.Evaluation;
using Xrm.Workflow.Core.Model;
using Xrm.Workflow.Core.Parsing;

namespace LPD.XTB.Local
{
    /// <summary>Classic workflow definition that uses a custom workflow activity.</summary>
    internal sealed class WorkflowDefinition
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string PrimaryEntity { get; set; }

        /// <summary>0 = background, 1 = real-time.</summary>
        public int Mode { get; set; }

        public bool IsActivated { get; set; }
        public string Xaml { get; set; }
        public WorkflowTrigger Trigger { get; set; }

        public override string ToString() =>
            $"{Name} ({PrimaryEntity}) · {(Mode == 1 ? Tr.T("Local_RealTime") : Tr.T("Local_Background"))} · {(IsActivated ? Tr.T("Local_Activated") : Tr.T("Local_Draft"))}";

        /// <summary>Steps of the workflow that call the activity, nested steps included.</summary>
        public List<CustomActivityStep> StepsCalling(string activityTypeName)
        {
            var parsed = WorkflowXamlParser.Parse(Xaml, PrimaryEntity);
            return Flatten(parsed.Steps).OfType<CustomActivityStep>()
                .Where(s => string.Equals(s.TypeName, activityTypeName, StringComparison.Ordinal))
                .ToList();
        }

        private static IEnumerable<Step> Flatten(IEnumerable<Step> steps)
        {
            foreach (var step in steps)
            {
                yield return step;
                foreach (var child in Flatten(step.Children)) yield return child;
            }
        }

        /// <summary>Message that starts the workflow: what the context of a local run says (on demand = ExecuteWorkflow).</summary>
        public string TriggerMessage =>
            Trigger == null || Trigger.OnDemand && !Trigger.OnCreate && !Trigger.OnUpdate && !Trigger.OnDelete ? "ExecuteWorkflow"
            : Trigger.OnUpdate ? "Update" : Trigger.OnCreate ? "Create" : Trigger.OnDelete ? "Delete" : "ExecuteWorkflow";
    }

    /// <summary>Finds the workflows that use an activity (definitions only, drafts included).</summary>
    internal sealed class WorkflowCatalog
    {
        private readonly IOrganizationService _service;

        public WorkflowCatalog(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public List<WorkflowDefinition> FindUsing(string activityTypeName)
        {
            var query = new QueryExpression("workflow")
            {
                ColumnSet = new ColumnSet("name", "primaryentity", "mode", "statecode", "xaml", "triggeroncreate", "triggerondelete",
                    "triggeronupdateattributelist", "ondemand", "subprocess", "createstage", "updatestage", "deletestage"),
                Criteria =
                {
                    Conditions =
                    {
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression("type", ConditionOperator.Equal, 1), // definition
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression("category", ConditionOperator.Equal, 0) // classic workflow
                    }
                },
                Orders = { new OrderExpression("name", OrderType.Ascending) }
            };

            // The XAML names the activity by its full class name. A filter on xaml is used when the environment accepts it.
            var filtered = new QueryExpression(query.EntityName) { ColumnSet = query.ColumnSet, Criteria = new FilterExpression() };
            filtered.Criteria.AddFilter(query.Criteria);
            filtered.Criteria.AddCondition("xaml", ConditionOperator.Like, "%" + activityTypeName + "%");
            filtered.Orders.AddRange(query.Orders);

            List<Entity> entities;
            try
            {
                entities = RetrieveAll(filtered);
            }
            catch (FaultException<OrganizationServiceFault>)
            {
                entities = RetrieveAll(query);
            }

            return entities
                .Select(Map)
                .Where(w => w.Xaml != null && w.Xaml.IndexOf(activityTypeName, StringComparison.Ordinal) >= 0)
                .ToList();
        }

        internal static WorkflowDefinition Map(Entity e) => new WorkflowDefinition
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>("name"),
            PrimaryEntity = e.GetAttributeValue<string>("primaryentity"),
            Mode = e.GetAttributeValue<OptionSetValue>("mode")?.Value ?? 0,
            IsActivated = e.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1,
            Xaml = e.GetAttributeValue<string>("xaml"),
            Trigger = WorkflowTrigger.FromColumns(
                e.GetAttributeValue<bool>("triggeroncreate"),
                e.GetAttributeValue<bool>("triggerondelete"),
                e.GetAttributeValue<string>("triggeronupdateattributelist"),
                e.GetAttributeValue<bool>("ondemand"),
                e.GetAttributeValue<bool>("subprocess"),
                e.GetAttributeValue<OptionSetValue>("createstage")?.Value,
                e.GetAttributeValue<OptionSetValue>("updatestage")?.Value,
                e.GetAttributeValue<OptionSetValue>("deletestage")?.Value)
        };

        private List<Entity> RetrieveAll(QueryExpression query)
        {
            var all = new List<Entity>();
            query.PageInfo = new PagingInfo { Count = 500, PageNumber = 1 };
            while (true)
            {
                var page = _service.RetrieveMultiple(query);
                all.AddRange(page.Entities);
                if (!page.MoreRecords) return all;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
        }
    }

    /// <summary>
    /// Columns of the record the workflow runs on (and of the records its lookups point to), read once from Dataverse,
    /// for the value evaluator. Labels of choices and names of lookups give the text joined into a text value.
    /// </summary>
    internal sealed class RecordValueSource : IRecordValueSource
    {
        private readonly IOrganizationService _service;
        private readonly EntityReference _primary;
        private readonly Dictionary<string, Entity> _records = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);

        public RecordValueSource(IOrganizationService service, EntityReference primary)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        }

        public EntityReference Primary => _primary;

        public EvaluatedValue GetValue(RecordReference record, string attribute)
        {
            try
            {
                var entity = Load(_primary);
                if (entity == null) return null;

                if (record.Kind == RecordKind.Related)
                {
                    var lookup = entity.GetAttributeValue<EntityReference>(record.LookupAttribute);
                    if (lookup == null) return EvaluatedValue.Null; // empty lookup: the related value is null
                    entity = Load(lookup);
                    if (entity == null) return null;
                }
                else if (record.Kind != RecordKind.Primary)
                {
                    return null;
                }

                return Convert(entity, attribute);
            }
            catch (FaultException<OrganizationServiceFault>)
            {
                return null;
            }
        }

        private Entity Load(EntityReference reference)
        {
            var key = reference.LogicalName + ":" + reference.Id;
            if (!_records.TryGetValue(key, out var entity))
            {
                entity = _service.Retrieve(reference.LogicalName, reference.Id, new ColumnSet(true));
                _records[key] = entity;
            }
            return entity;
        }

        /// <summary>SDK value of a column as an evaluated value; an absent column is null, as Retrieve omits empty ones.</summary>
        internal static EvaluatedValue Convert(Entity entity, string attribute)
        {
            if (!entity.Attributes.TryGetValue(attribute, out var value) || value == null) return EvaluatedValue.Null;
            entity.FormattedValues.TryGetValue(attribute, out var label);

            switch (value)
            {
                case string s: return EvaluatedValue.FromString(s);
                case int i: return EvaluatedValue.FromInteger(i);
                case decimal d: return EvaluatedValue.FromDecimal(d);
                case double f: return EvaluatedValue.FromDouble(f);
                case bool b: return EvaluatedValue.FromBoolean(b);
                case DateTime t: return EvaluatedValue.FromDateTime(t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc));
                case Money m: return EvaluatedValue.FromMoney(m.Value);
                case OptionSetValue o: return EvaluatedValue.FromOptionSet(o.Value, label);
                case EntityReference r: return EvaluatedValue.FromEntityReference(r.LogicalName, r.Id, r.Name ?? label);
                case Guid g when attribute == entity.LogicalName + "id": return EvaluatedValue.FromEntityReference(entity.LogicalName, g, null);
                default: return EvaluatedValue.FromString(label ?? value.ToString());
            }
        }
    }

    internal enum ArgumentOrigin
    {
        /// <summary>Constant typed in the designer.</summary>
        Fixed,

        /// <summary>Computed from the record (columns, related records, execution time…).</summary>
        Dynamic,

        /// <summary>Cannot be computed locally: to be typed.</summary>
        InputRequired,

        /// <summary>Left empty in the workflow: [Default] of the activity, or nothing.</summary>
        NotSet,

        /// <summary>Typed or changed by the user.</summary>
        Manual
    }

    /// <summary>One input argument of the activity, as shown in the grid.</summary>
    internal sealed class ArgumentRow
    {
        public ActivityArgumentInfo Argument { get; set; }

        /// <summary>Value expression of the workflow, as text (empty if the argument is not set).</summary>
        public string Expression { get; set; }

        public ArgumentOrigin Origin { get; set; }

        /// <summary>Why the value could not be computed (InputRequired), in English from the evaluator.</summary>
        public string Message { get; set; }

        /// <summary>Text of the value in the grid (<see cref="ArgumentValues"/> format).</summary>
        public string Text { get; set; }
    }

    /// <summary>Activity inputs: computed from the workflow and the record, overridable, serialized for the host.</summary>
    internal static class ActivityInputs
    {
        public static List<ArgumentRow> Compute(ActivityTypeInfo activity, CustomActivityStep step, IRecordValueSource source,
            IDictionary<string, string> manualValues, DateTime? now = null)
        {
            var rows = new List<ArgumentRow>();
            foreach (var argument in activity.Arguments.Where(a => a.IsInput))
            {
                var expression = step?.Inputs.FirstOrDefault(i => i.Key == argument.Name).Value;
                var row = new ArgumentRow { Argument = argument, Expression = expression?.ToString() ?? string.Empty };

                if (manualValues != null && manualValues.TryGetValue(argument.Name, out var manual))
                {
                    row.Origin = ArgumentOrigin.Manual;
                    row.Text = manual;
                    rows.Add(row);
                    continue;
                }

                var result = step == null || source == null
                    ? null
                    : ValueEvaluator.EvaluateInput(step, argument.Name, source, new EvaluationOptions { Now = now ?? DateTime.UtcNow });

                if (result == null || result.Status == EvaluationStatus.NotSet)
                {
                    row.Origin = ArgumentOrigin.NotSet;
                    row.Text = argument.DefaultValue ?? string.Empty;
                }
                else if (result.Status == EvaluationStatus.InputRequired)
                {
                    row.Origin = ArgumentOrigin.InputRequired;
                    row.Message = result.Message;
                    row.Text = string.Empty;
                }
                else
                {
                    row.Origin = expression != null && expression.Fields.Any() || IsCurrentTime(expression) ? ArgumentOrigin.Dynamic : ArgumentOrigin.Fixed;
                    try
                    {
                        row.Text = ArgumentValues.Format(ToSdk(result.Value, argument));
                    }
                    catch (FormatException ex)
                    {
                        row.Origin = ArgumentOrigin.InputRequired;
                        row.Message = ex.Message;
                        row.Text = string.Empty;
                    }
                }
                rows.Add(row);
            }
            return rows;
        }

        private static bool IsCurrentTime(ValueExpression expression) =>
            expression is CurrentTimeValue || expression is OperationValue operation && operation.Operands.Any(IsCurrentTime);

        /// <summary>SDK value of the argument's type; <see cref="FormatException"/> if the value cannot be converted.</summary>
        internal static object ToSdk(EvaluatedValue value, ActivityArgumentInfo argument)
        {
            if (value == null || value.IsNull) return null;
            switch (argument.TypeName)
            {
                case ArgumentValues.StringType:
                    return value.Kind == ValueKind.String ? (string)value.Value : value.DisplayText ?? value.ToString();
                case ArgumentValues.IntType: return (int)Converted(value, ValueKind.Integer, argument).Value;
                case ArgumentValues.DecimalType: return (decimal)Converted(value, ValueKind.Decimal, argument).Value;
                case ArgumentValues.DoubleType: return (double)Converted(value, ValueKind.Double, argument).Value;
                case ArgumentValues.MoneyType: return new Money((decimal)Converted(value, ValueKind.Money, argument).Value);
                case ArgumentValues.BoolType: return (bool)Converted(value, ValueKind.Boolean, argument).Value;
                case ArgumentValues.DateTimeType: return (DateTime)Converted(value, ValueKind.DateTime, argument).Value;
                case ArgumentValues.OptionSetType: return new OptionSetValue((int)Converted(value, ValueKind.OptionSet, argument).Value);
                case ArgumentValues.ReferenceType:
                    var record = (RecordId)Converted(value, ValueKind.EntityReference, argument).Value;
                    return new EntityReference(record.Entity, record.Id) { Name = record.Name };
                default:
                    throw new FormatException(Tr.F("Args_Unsupported", ArgumentValues.Describe(argument.TypeName)));
            }
        }

        private static EvaluatedValue Converted(EvaluatedValue value, ValueKind kind, ActivityArgumentInfo argument)
        {
            if (value.Kind == kind) return value;
            if (value.TryConvert(kind, out var converted) && converted != null) return converted;
            throw new FormatException(Tr.F("Local_CannotConvert", value.Kind, ArgumentValues.Describe(argument.TypeName)));
        }

        /// <summary>
        /// Typed values of the grid, serialized for the host. <see cref="FormatException"/> naming the argument
        /// if a text is invalid, or if a required argument is empty.
        /// </summary>
        public static string Serialize(IEnumerable<ArgumentRow> rows)
        {
            var request = new OrganizationRequest("ActivityInputs");
            foreach (var row in rows)
            {
                object value;
                try
                {
                    value = ArgumentValues.Parse(row.Text, row.Argument.TypeName, row.Argument.ReferenceTarget);
                }
                catch (FormatException ex)
                {
                    throw new FormatException(row.Argument.Name + ": " + ex.Message, ex);
                }
                if (value == null)
                {
                    if (row.Argument.IsRequired) throw new FormatException(Tr.F("Local_RequiredArgument", row.Argument.Name));
                    continue;
                }
                request.Parameters[row.Argument.Name] = value;
            }
            return XrmSerializer.SerializeRequest(request);
        }
    }

    /// <summary>Execution context of a workflow run on a record, as the workflow engine would build it.</summary>
    internal static class WorkflowContextFactory
    {
        public static RemoteExecutionContext Create(WorkflowDefinition workflow, EntityReference record, Guid userId, Guid organizationId, string organizationName)
        {
            var context = new RemoteExecutionContext
            {
                MessageName = workflow.TriggerMessage,
                PrimaryEntityName = record.LogicalName,
                PrimaryEntityId = record.Id,
                SecondaryEntityName = "none",
                Stage = (int)PipelineStage.PostOperation,
                Mode = workflow.Mode == 1 ? (int)StepMode.Synchronous : (int)StepMode.Asynchronous,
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
                OwningExtension = new EntityReference("workflow", workflow.Id) { Name = workflow.Name }
            };
            context.InputParameters["Target"] = record;
            return context;
        }
    }
}
