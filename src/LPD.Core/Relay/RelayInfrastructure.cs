using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.ServiceModel;
using LPD.Core.Localization;
using LPD.Core.Registration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Relay
{
    /// <summary>Kind of a column of the relay table.</summary>
    public enum RelayColumnKind
    {
        Text,
        MultilineText,
        File,
        WholeNumber
    }

    /// <summary>A column the relay table must have, with its minimum size.</summary>
    public sealed class RelayColumn
    {
        public RelayColumn(string logicalName, RelayColumnKind kind, int size = 0)
        {
            LogicalName = logicalName;
            Kind = kind;
            Size = size;
        }

        public string LogicalName { get; }
        public RelayColumnKind Kind { get; }

        /// <summary>Maximum length (texts) or maximum size in KB (file); 0 if not relevant.</summary>
        public int Size { get; }
    }

    /// <summary>A publisher found with the relay unique name or prefix.</summary>
    public sealed class PublisherSnapshot
    {
        public Guid Id { get; set; }
        public string UniqueName { get; set; }
        public string Prefix { get; set; }
    }

    /// <summary>What exists in the environment, read once before deciding anything.</summary>
    public sealed class RelayInfraState
    {
        public List<PublisherSnapshot> Publishers { get; set; } = new List<PublisherSnapshot>();
        public bool SolutionExists { get; set; }
        public bool TableExists { get; set; }
        public string TableDescription { get; set; }
        public bool TableUserOwned { get; set; }
        public bool TableAuditEnabled { get; set; }
        public bool TableChangeTracking { get; set; }

        /// <summary>Columns of the table: logical name → kind and size (null kind: a type the relay does not use).</summary>
        public Dictionary<string, (RelayColumnKind? Kind, int Size)> Columns { get; set; } = new Dictionary<string, (RelayColumnKind?, int)>(StringComparer.OrdinalIgnoreCase);

        public bool AssemblyRegistered { get; set; }
        /// <summary>Version of the registered relay assembly (1.0.protocol.revision), null if not registered.</summary>
        public Version AssemblyVersion { get; set; }

        /// <summary>Relay steps already in the environment: sessions of other developers (or orphans of a crash).</summary>
        public int OtherRelaySteps { get; set; }
        public bool PluginTypeRegistered { get; set; }
    }

    public enum RelayInfraStatus
    {
        /// <summary>Everything is in place.</summary>
        Ready,

        /// <summary>Nothing or part of it is installed: creation needs the user's confirmation.</summary>
        NeedsInstall,

        /// <summary>Ours, but columns are missing or the relay plugin is older: they can be added or updated.</summary>
        NeedsRepair,

        /// <summary>Something that is not ours is in the way, or our table is incompatible: nothing is touched.</summary>
        Blocked
    }

    /// <summary>Decision about the relay infrastructure.</summary>
    public sealed class RelayInfraPlan
    {
        public RelayInfraStatus Status { get; set; }
        public bool CreatePublisher { get; set; }
        public Guid? PublisherId { get; set; }
        public bool CreateSolution { get; set; }
        public bool CreateTable { get; set; }
        public List<RelayColumn> MissingColumns { get; set; } = new List<RelayColumn>();
        public bool RegisterAssembly { get; set; }
        public bool UpdateAssembly { get; set; }

        /// <summary>Information to show without stopping (newer relay kept, update postponed).</summary>
        public string Notice { get; set; }

        /// <summary>Why nothing can be done (Blocked).</summary>
        public string Reason { get; set; }

        /// <summary>Blocked by our own incompatible table: "Clean up the environment" then a new creation fixes it.</summary>
        public bool SuggestCleanup { get; set; }

        public static RelayInfraPlan Blocked(string reason, bool suggestCleanup = false) =>
            new RelayInfraPlan { Status = RelayInfraStatus.Blocked, Reason = reason, SuggestCleanup = suggestCleanup };
    }

    /// <summary>
    /// Relay infrastructure, installed once per environment after the user's confirmation: publisher HamzaBarrakTools
    /// (prefix hbtools), solution hbtools_LpdRelayInfra, user-owned table hbtools_relaymessage without audit or change
    /// tracking, and the relay plugin. Creating a table takes 20 to 50 seconds and deleting it 70 to 110 seconds
    /// (study of 2026-12-23), hence one table per environment rather than per session. Nothing that is not ours is
    /// ever modified: the checks stop before creating anything.
    /// </summary>
    public sealed class RelayInfrastructure
    {
        public static readonly RelayColumn[] Columns =
        {
            new RelayColumn(RelayContract.ColumnName, RelayColumnKind.Text, 400),
            new RelayColumn(RelayContract.ColumnSession, RelayColumnKind.Text, 100),
            new RelayColumn(RelayContract.ColumnStep, RelayColumnKind.Text, 100),
            new RelayColumn(RelayContract.ColumnPayload, RelayColumnKind.MultilineText, RelayContract.PayloadMaxLength),
            new RelayColumn(RelayContract.ColumnPayloadFile, RelayColumnKind.File, RelayContract.PayloadFileMaxSizeKb),
            new RelayColumn(RelayContract.ColumnPayloadLength, RelayColumnKind.WholeNumber),
            new RelayColumn(RelayContract.ColumnProtocol, RelayColumnKind.WholeNumber)
        };

        private readonly IOrganizationService _service;

        public RelayInfrastructure(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        /// <summary>The relay plugin assembly embedded in LPD.Core.dll.</summary>
        public static byte[] RelayAssemblyContent()
        {
            using (var stream = typeof(RelayInfrastructure).Assembly.GetManifestResourceStream("LPD.Core.Relay." + RelayContract.AssemblyName + ".dll"))
            using (var memory = new MemoryStream())
            {
                if (stream == null) throw new InvalidOperationException("The relay plugin is missing from LPD.Core.dll.");
                stream.CopyTo(memory);
                return memory.ToArray();
            }
        }

        // ------------------------------------------------------------------ decision (no service call: tested alone)

        public static RelayInfraPlan Evaluate(RelayInfraState state)
        {
            var plan = new RelayInfraPlan();

            var ours = state.Publishers.FirstOrDefault(p => string.Equals(p.UniqueName, RelayContract.PublisherUniqueName, StringComparison.OrdinalIgnoreCase));
            var prefixOwner = state.Publishers.FirstOrDefault(p => string.Equals(p.Prefix, RelayContract.Prefix, StringComparison.OrdinalIgnoreCase));
            if (prefixOwner != null && !string.Equals(prefixOwner.UniqueName, RelayContract.PublisherUniqueName, StringComparison.OrdinalIgnoreCase))
            {
                return RelayInfraPlan.Blocked(Tr.F("Relay_PrefixTaken", RelayContract.Prefix, prefixOwner.UniqueName));
            }
            if (ours != null && !string.Equals(ours.Prefix, RelayContract.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                return RelayInfraPlan.Blocked(Tr.F("Relay_PublisherOtherPrefix", RelayContract.PublisherUniqueName, ours.Prefix, RelayContract.Prefix));
            }
            plan.CreatePublisher = ours == null;
            plan.PublisherId = ours?.Id;
            plan.CreateSolution = !state.SolutionExists;

            if (!state.TableExists)
            {
                plan.CreateTable = true;
                plan.MissingColumns.AddRange(Columns.Where(c => c.LogicalName != RelayContract.ColumnName));
            }
            else
            {
                // A table with our name that is not ours (no marker): never touched.
                if (string.IsNullOrEmpty(state.TableDescription) || state.TableDescription.IndexOf(RelayContract.TableMarker, StringComparison.Ordinal) < 0)
                {
                    return RelayInfraPlan.Blocked(Tr.F("Relay_TableNotOurs", RelayContract.Table));
                }
                var version = SchemaVersionOf(state.TableDescription);
                if (version != RelayContract.SchemaVersion)
                {
                    return RelayInfraPlan.Blocked(Tr.F("Relay_SchemaIncompatible", RelayContract.Table, version?.ToString() ?? "?", RelayContract.SchemaVersion), true);
                }
                if (!state.TableUserOwned || state.TableAuditEnabled || state.TableChangeTracking)
                {
                    return RelayInfraPlan.Blocked(Tr.F("Relay_TableSettings", RelayContract.Table), true);
                }
                foreach (var column in Columns)
                {
                    if (!state.Columns.TryGetValue(column.LogicalName, out var actual))
                    {
                        plan.MissingColumns.Add(column);
                        continue;
                    }
                    if (actual.Kind != column.Kind || actual.Size < column.Size)
                    {
                        return RelayInfraPlan.Blocked(Tr.F("Relay_ColumnIncompatible", column.LogicalName, RelayContract.Table), true);
                    }
                }
            }

            plan.RegisterAssembly = !state.AssemblyRegistered || !state.PluginTypeRegistered;
            if (state.AssemblyRegistered)
            {
                var blocked = EvaluateAssemblyVersion(state, plan);
                if (blocked != null) return blocked;
            }

            if (plan.CreatePublisher || plan.CreateSolution || plan.CreateTable)
            {
                plan.Status = RelayInfraStatus.NeedsInstall;
            }
            else if (plan.MissingColumns.Count > 0 || plan.RegisterAssembly || plan.UpdateAssembly)
            {
                plan.Status = RelayInfraStatus.NeedsRepair;
            }
            else
            {
                plan.Status = RelayInfraStatus.Ready;
            }
            return plan;
        }

        /// <summary>
        /// Version rules of the shared relay assembly: never replaced by an older one; replaced by a newer one only when
        /// no other relay session is active; otherwise the one in place is used if its protocol is the same, and the
        /// session stops with a clear reason if it is not.
        /// </summary>
        private static RelayInfraPlan EvaluateAssemblyVersion(RelayInfraState state, RelayInfraPlan plan)
        {
            var shipped = Version.Parse(RelayContract.AssemblyVersion);
            var registered = state.AssemblyVersion ?? new Version(0, 0, 0, 0);
            var sameProtocol = registered.Build == RelayContract.ProtocolVersion;
            if (registered == shipped) return null;

            if (registered > shipped)
            {
                // Installed by a newer version of the tool: kept as is.
                if (!sameProtocol) return RelayInfraPlan.Blocked(Tr.F("Relay_ProtocolNewer", registered, RelayContract.ProtocolVersion));
                plan.Notice = Tr.F("Relay_NewerKept", registered, shipped);
                return null;
            }

            if (state.OtherRelaySteps == 0)
            {
                plan.UpdateAssembly = true;
                return null;
            }
            if (!sameProtocol) return RelayInfraPlan.Blocked(Tr.F("Relay_ProtocolOlderBusy", registered, RelayContract.ProtocolVersion));
            plan.Notice = Tr.T("Relay_UpdatePostponed");
            return null;
        }

        public static int? SchemaVersionOf(string description)
        {
            var index = description?.IndexOf("schema=", StringComparison.Ordinal) ?? -1;
            if (index < 0) return null;
            var digits = new string(description.Substring(index + "schema=".Length).TakeWhile(char.IsDigit).ToArray());
            return int.TryParse(digits, out var version) ? version : (int?)null;
        }

        // ------------------------------------------------------------------ reading the environment

        public RelayInfraState ReadState()
        {
            var state = new RelayInfraState();

            var publishers = new QueryExpression("publisher") { ColumnSet = new ColumnSet("uniquename", "customizationprefix") };
            publishers.Criteria.FilterOperator = LogicalOperator.Or;
            publishers.Criteria.AddCondition("uniquename", ConditionOperator.Equal, RelayContract.PublisherUniqueName);
            publishers.Criteria.AddCondition("customizationprefix", ConditionOperator.Equal, RelayContract.Prefix);
            state.Publishers = _service.RetrieveMultiple(publishers).Entities
                .Select(p => new PublisherSnapshot { Id = p.Id, UniqueName = p.GetAttributeValue<string>("uniquename"), Prefix = p.GetAttributeValue<string>("customizationprefix") })
                .ToList();

            state.SolutionExists = FindSolution(RelayContract.InfraSolution) != null;

            var table = RetrieveTable();
            if (table != null)
            {
                state.TableExists = true;
                state.TableDescription = table.Description?.UserLocalizedLabel?.Label ?? table.Description?.LocalizedLabels.FirstOrDefault()?.Label;
                state.TableUserOwned = table.OwnershipType == OwnershipTypes.UserOwned;
                state.TableAuditEnabled = table.IsAuditEnabled?.Value == true;
                state.TableChangeTracking = table.ChangeTrackingEnabled == true;
                foreach (var attribute in table.Attributes ?? new AttributeMetadata[0])
                {
                    state.Columns[attribute.LogicalName] = Describe(attribute);
                }
            }

            var assembly = FindAssembly(new ColumnSet("version"));
            if (assembly != null)
            {
                state.AssemblyRegistered = true;
                state.AssemblyVersion = Version.TryParse(assembly.GetAttributeValue<string>("version"), out var version) ? version : null;
                var type = FindPluginType();
                state.PluginTypeRegistered = type != null;
                if (type != null)
                {
                    var steps = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet(false), TopCount = 50 };
                    steps.Criteria.AddCondition("eventhandler", ConditionOperator.Equal, type.Id);
                    state.OtherRelaySteps = _service.RetrieveMultiple(steps).Entities.Count;
                }
            }
            return state;
        }

        private static (RelayColumnKind? Kind, int Size) Describe(AttributeMetadata attribute)
        {
            switch (attribute)
            {
                case StringAttributeMetadata text: return (RelayColumnKind.Text, text.MaxLength ?? 0);
                case MemoAttributeMetadata memo: return (RelayColumnKind.MultilineText, memo.MaxLength ?? 0);
                case FileAttributeMetadata file: return (RelayColumnKind.File, file.MaxSizeInKB ?? 0);
                case IntegerAttributeMetadata _: return (RelayColumnKind.WholeNumber, 0);
                default: return (null, 0);
            }
        }

        // ------------------------------------------------------------------ installation and repair

        /// <summary>Applies a plan (NeedsInstall or NeedsRepair), in order; never called for a blocked plan.</summary>
        public void Apply(RelayInfraPlan plan, Action<string> progress)
        {
            if (plan.Status == RelayInfraStatus.Blocked) throw new InvalidOperationException(plan.Reason);
            var language = BaseLanguage();

            var publisherId = plan.PublisherId;
            if (plan.CreatePublisher)
            {
                progress?.Invoke(Tr.F("Relay_CreatingPublisher", RelayContract.PublisherDisplayName));
                publisherId = _service.Create(new Entity("publisher")
                {
                    ["uniquename"] = RelayContract.PublisherUniqueName,
                    ["friendlyname"] = RelayContract.PublisherDisplayName,
                    ["customizationprefix"] = RelayContract.Prefix,
                    ["customizationoptionvalueprefix"] = RelayContract.OptionValuePrefix,
                    ["supportingwebsiteurl"] = "https://github.com/HamzaBARRAK"
                });
            }
            if (plan.CreateSolution)
            {
                progress?.Invoke(Tr.F("Relay_CreatingSolution", RelayContract.InfraSolutionDisplayName));
                _service.Create(new Entity("solution")
                {
                    ["uniquename"] = RelayContract.InfraSolution,
                    ["friendlyname"] = RelayContract.InfraSolutionDisplayName,
                    ["publisherid"] = new EntityReference("publisher", publisherId ?? FindPublisherId()),
                    ["version"] = "1.0.0.0",
                    ["description"] = Tr.T("Relay_SolutionDescription")
                });
            }
            if (plan.CreateTable)
            {
                progress?.Invoke(Tr.T("Relay_CreatingTable"));
                _service.Execute(new CreateEntityRequest
                {
                    SolutionUniqueName = RelayContract.InfraSolution,
                    Entity = new EntityMetadata
                    {
                        SchemaName = RelayContract.TableSchemaName,
                        DisplayName = new Label("LPD relay message", language),
                        DisplayCollectionName = new Label("LPD relay messages", language),
                        Description = new Label(RelayContract.TableDescription, language),
                        OwnershipType = OwnershipTypes.UserOwned,
                        IsAuditEnabled = new BooleanManagedProperty(false),
                        ChangeTrackingEnabled = false,
                        IsActivity = false
                    },
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        SchemaName = "hbtools_Name",
                        DisplayName = new Label("Name", language),
                        MaxLength = 400,
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None)
                    }
                });
            }
            foreach (var column in plan.MissingColumns)
            {
                progress?.Invoke(Tr.F("Relay_CreatingColumn", column.LogicalName));
                _service.Execute(new CreateAttributeRequest { EntityName = RelayContract.Table, Attribute = NewAttribute(column, language), SolutionUniqueName = RelayContract.InfraSolution });
            }
            if (plan.RegisterAssembly || plan.UpdateAssembly)
            {
                progress?.Invoke(Tr.T("Relay_RegisteringPlugin"));
                RegisterRelayAssembly(plan.UpdateAssembly);
            }
        }

        private static AttributeMetadata NewAttribute(RelayColumn column, int language)
        {
            AttributeMetadata attribute;
            switch (column.Kind)
            {
                case RelayColumnKind.MultilineText: attribute = new MemoAttributeMetadata { MaxLength = column.Size }; break;
                case RelayColumnKind.File: attribute = new FileAttributeMetadata { MaxSizeInKB = column.Size }; break;
                case RelayColumnKind.WholeNumber: attribute = new IntegerAttributeMetadata { MinValue = 0, MaxValue = int.MaxValue }; break;
                default: attribute = new StringAttributeMetadata { MaxLength = column.Size }; break;
            }
            // hbtools_sessionid → hbtools_SessionId (the logical name is the schema name in lower case).
            attribute.SchemaName = RelayContract.Prefix + "_" + column.LogicalName.Substring(RelayContract.Prefix.Length + 1);
            attribute.DisplayName = new Label(column.LogicalName, language);
            attribute.RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None);
            return attribute;
        }

        /// <summary>Registers the relay plugin, or replaces its content when the tool ships a newer one.</summary>
        private void RegisterRelayAssembly(bool update)
        {
            var content = RelayAssemblyContent();
            var name = System.Reflection.AssemblyName.GetAssemblyName(WriteTemp(content));
            var existing = FindAssembly(new ColumnSet(false));
            Guid assemblyId;
            if (existing == null)
            {
                var create = new CreateRequest
                {
                    Target = new Entity("pluginassembly")
                    {
                        ["name"] = name.Name,
                        ["content"] = Convert.ToBase64String(content),
                        ["version"] = name.Version.ToString(),
                        ["culture"] = "neutral",
                        ["publickeytoken"] = BitConverter.ToString(name.GetPublicKeyToken()).Replace("-", "").ToLowerInvariant(),
                        ["isolationmode"] = new OptionSetValue(2), // sandbox
                        ["sourcetype"] = new OptionSetValue(0)     // database
                    }
                };
                create.Parameters["SolutionUniqueName"] = RelayContract.InfraSolution;
                assemblyId = ((CreateResponse)_service.Execute(create)).id;
            }
            else
            {
                assemblyId = existing.Id;
                // Only a newer version replaces the one in place (Evaluate decides; never a downgrade).
                if (update) _service.Update(new Entity("pluginassembly", assemblyId) { ["content"] = Convert.ToBase64String(content), ["version"] = name.Version.ToString() });
            }

            if (FindPluginType() == null)
            {
                _service.Create(new Entity("plugintype")
                {
                    ["pluginassemblyid"] = new EntityReference("pluginassembly", assemblyId),
                    ["typename"] = RelayContract.PluginTypeName,
                    ["name"] = RelayContract.PluginTypeName,
                    ["friendlyname"] = "LPD relay"
                });
            }
        }

        private static string WriteTemp(byte[] content)
        {
            var path = Path.Combine(Path.GetTempPath(), "LPD.RelayPlugin." + Guid.NewGuid().ToString("N") + ".dll");
            File.WriteAllBytes(path, content);
            AppDomain.CurrentDomain.ProcessExit += (s, e) => TryDelete(path);
            return path;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // ------------------------------------------------------------------ removal ("Clean up the environment")

        /// <summary>
        /// Removes the relay infrastructure: plugin type and assembly, table (with its rows), solution, and the publisher
        /// when no other solution uses it. Relay steps must have been deleted first (sessions stopped or orphans cleaned).
        /// </summary>
        public List<DeletedArtifact> Remove(Action<string> progress)
        {
            var registrar = new StepRegistrar(_service);
            var results = new List<DeletedArtifact>();
            void Delete(string logicalName, Guid id)
            {
                progress?.Invoke(Tr.F("Core_DeletingArtifact", logicalName, id));
                var result = new DeletedArtifact { LogicalName = logicalName, Id = id };
                try
                {
                    result.Outcome = registrar.Delete(logicalName, id);
                }
                catch (Exception ex)
                {
                    result.Outcome = DeleteOutcome.Failed;
                    result.Error = ex.Message;
                }
                results.Add(result);
            }

            var type = FindPluginType();
            if (type != null) Delete("plugintype", type.Id);
            var assembly = FindAssembly(new ColumnSet(false));
            if (assembly != null) Delete("pluginassembly", assembly.Id);

            if (RetrieveTable(false) != null)
            {
                progress?.Invoke(Tr.T("Relay_DeletingTable"));
                var result = new DeletedArtifact { LogicalName = "entity", Id = Guid.Empty };
                try
                {
                    _service.Execute(new DeleteEntityRequest { LogicalName = RelayContract.Table });
                    result.Outcome = DeleteOutcome.Deleted;
                }
                catch (Exception ex)
                {
                    result.Outcome = DeleteOutcome.Failed;
                    result.Error = ex.Message;
                }
                results.Add(result);
            }

            var solution = FindSolution(RelayContract.InfraSolution);
            if (solution != null) Delete("solution", solution.Id);

            var publisher = _service.RetrieveMultiple(new QueryExpression("publisher")
            {
                ColumnSet = new ColumnSet(false),
                Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, RelayContract.PublisherUniqueName) } }
            }).Entities.FirstOrDefault();
            if (publisher != null && !PublisherInUse(publisher.Id)) Delete("publisher", publisher.Id);
            return results;
        }

        /// <summary>The publisher is shared by all the author's tools: it stays as long as a solution uses it.</summary>
        private bool PublisherInUse(Guid publisherId)
        {
            var query = new QueryExpression("solution") { ColumnSet = new ColumnSet(false), TopCount = 1 };
            query.Criteria.AddCondition("publisherid", ConditionOperator.Equal, publisherId);
            return _service.RetrieveMultiple(query).Entities.Count > 0;
        }

        // ------------------------------------------------------------------ helpers

        public Entity FindSolution(string uniqueName)
        {
            var query = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "createdon"), TopCount = 1 };
            query.Criteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName);
            return _service.RetrieveMultiple(query).Entities.FirstOrDefault();
        }

        public Entity FindPluginType()
        {
            var query = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename"), TopCount = 1 };
            query.Criteria.AddCondition("typename", ConditionOperator.Equal, RelayContract.PluginTypeName);
            return _service.RetrieveMultiple(query).Entities.FirstOrDefault();
        }

        private Entity FindAssembly(ColumnSet columns)
        {
            var query = new QueryExpression("pluginassembly") { ColumnSet = columns, TopCount = 1 };
            query.Criteria.AddCondition("name", ConditionOperator.Equal, RelayContract.AssemblyName);
            return _service.RetrieveMultiple(query).Entities.FirstOrDefault();
        }

        private Guid FindPublisherId() =>
            _service.RetrieveMultiple(new QueryExpression("publisher")
            {
                ColumnSet = new ColumnSet(false),
                Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, RelayContract.PublisherUniqueName) } }
            }).Entities.Single().Id;

        public bool TableExists() => RetrieveTable(false) != null;

        private EntityMetadata RetrieveTable(bool withAttributes = true)
        {
            try
            {
                return ((RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest
                {
                    LogicalName = RelayContract.Table,
                    EntityFilters = withAttributes ? EntityFilters.Entity | EntityFilters.Attributes : EntityFilters.Entity
                })).EntityMetadata;
            }
            catch (FaultException<OrganizationServiceFault>)
            {
                return null;
            }
        }

        private int BaseLanguage() =>
            _service.RetrieveMultiple(new QueryExpression("organization") { ColumnSet = new ColumnSet("languagecode") })
                .Entities.Single().GetAttributeValue<int>("languagecode");
    }
}
