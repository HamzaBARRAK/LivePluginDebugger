using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.ServiceModel;
using System.Text;
using System.Threading;
using LPD.Core.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;

namespace LPD.RelayStudy
{
    /// <summary>
    /// Study of the Dataverse relay (spec step 2). "study" creates every temporary component in the solution
    /// new_LpdRelayStudy, runs the scenarios, reads and decrypts the rows, deletes everything and checks that nothing
    /// is left; "cleanup" and "verify" can be run on their own. Development environment only.
    /// </summary>
    internal static partial class Program
    {
        private const string Prefix = "new";
        private const string Solution = Prefix + "_LpdRelayStudy";
        private const string Table = Prefix + "_lpdrelaystudy";
        private const string Elastic = Prefix + "_lpdrelayelastic";
        private const string AssemblyName = "LPD.RelayStudy.Plugin";
        private const string StepPrefix = "LPD relay study: ";

        private static CrmServiceClient _service;
        private static string _url;
        private static Guid _me;
        private static readonly List<string> Report = new List<string>();
        private static readonly List<string> Created = new List<string>();
        private static RSACryptoServiceProvider _rsa;

        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.WriteLine("LPD.RelayStudy <environment url> study | roundtrip <LPD.RelayStudy.Plugin.dll> <report.md> | relay-smoke <report.md> | cleanup | verify");
                return 2;
            }
            try
            {
                _url = args[0];
                _service = Connect(args[0]);
                _me = ((WhoAmIResponse)_service.Execute(new WhoAmIRequest())).UserId;
                switch (args[1])
                {
                    case "roundtrip":
                        try
                        {
                            RoundTrip(args[2]);
                        }
                        catch (Exception ex)
                        {
                            Line("**Round trip stopped:** " + Flat(ex.ToString()));
                        }
                        finally
                        {
                            Cleanup();
                            Verify();
                            File.WriteAllText(args[3], string.Join(Environment.NewLine, Report) + Environment.NewLine);
                            Console.WriteLine("Report: " + args[3]);
                        }
                        break;
                    case "study":
                        try
                        {
                            Study(args[2]);
                        }
                        catch (Exception ex)
                        {
                            Line("**Study stopped:** " + Flat(ex.Message));
                        }
                        finally
                        {
                            Cleanup();
                            Verify();
                            File.WriteAllText(args[3], string.Join(Environment.NewLine, Report) + Environment.NewLine);
                            Console.WriteLine("Report: " + args[3]);
                        }
                        break;
                    case "relay-smoke":
                        try
                        {
                            RelaySmoke();
                        }
                        catch (Exception ex)
                        {
                            Line("**Smoke test stopped:** " + Flat(ex.ToString()));
                        }
                        finally
                        {
                            RelaySmokeCleanup();
                            File.WriteAllText(args[2], string.Join(Environment.NewLine, Report) + Environment.NewLine);
                            Console.WriteLine("Report: " + args[2]);
                        }
                        break;
                    case "relay-sync-smoke":
                        try
                        {
                            RelaySyncSmoke(args[3]);
                        }
                        catch (Exception ex)
                        {
                            Line("**Test stopped:** " + Flat(ex.ToString()));
                        }
                        finally
                        {
                            RelaySyncSmokeCheck();
                            File.WriteAllText(args[2], string.Join(Environment.NewLine, Report) + Environment.NewLine);
                            Console.WriteLine("Report: " + args[2]);
                        }
                        break;
                    case "relay-caller":
                        try
                        {
                            RelayCaller(Guid.Parse(args[3]));
                        }
                        catch (Exception ex)
                        {
                            Line("**Test stopped:** " + Flat(ex.ToString()));
                        }
                        finally
                        {
                            RelaySyncSmokeCheck();
                            File.WriteAllText(args[2], string.Join(Environment.NewLine, Report) + Environment.NewLine);
                            Console.WriteLine("Report: " + args[2]);
                        }
                        break;
                    case "privileges":
                        Privileges(Guid.Parse(args[2]));
                        break;
                    case "orphans":
                        ListOrphans();
                        break;
                    case "roles":
                        Roles();
                        break;
                    case "set-role":
                        SetRole(Guid.Parse(args[2]), args[3]);
                        break;
                    case "remove-infra":
                        RelaySmokeCleanup();
                        break;
                    case "account-update-steps":
                        AccountUpdateSteps();
                        break;
                    case "cleanup":
                        Cleanup();
                        break;
                    case "verify":
                        Verify();
                        break;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed: " + ex);
                return 1;
            }
        }

        private static CrmServiceClient Connect(string url)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LPD.PocDriver");
            Directory.CreateDirectory(folder);
            var connection = $"AuthType=OAuth;Url={url};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;" +
                             "RedirectUri=app://58145B91-0C36-4500-8554-080854F2AC97;LoginPrompt=Auto;" +
                             $"TokenCacheStorePath={Path.Combine(folder, "token.cache")}";
            var service = new CrmServiceClient(connection);
            if (!service.IsReady) throw new InvalidOperationException("unable to connect: " + service.LastCrmError);
            Console.WriteLine($"Connected to {service.ConnectedOrgFriendlyName}");
            return service;
        }

        // ---------------------------------------------------------------- study

        private static void Study(string dll)
        {
            Line($"# Relay study — {DateTime.Now:yyyy-MM-dd HH:mm}, Dataverse {_service.ConnectedOrgVersion}");
            Line("");
            if (DefaultPrefix() != Prefix) throw new InvalidOperationException("the default publisher prefix is not \"new\"");

            _rsa = new RSACryptoServiceProvider(2048) { PersistKeyInCsp = false };
            var publicKey = Convert.ToBase64String(Encoding.UTF8.GetBytes(_rsa.ToXmlString(false)));

            Line("## 1. Components and timings");
            Line("");
            Line("| Operation | Duration |");
            Line("| --- | --- |");
            var publisher = _service.RetrieveMultiple(Query("solution", "uniquename", "Default", "publisherid")).Entities.Single().GetAttributeValue<EntityReference>("publisherid");
            Timed("Create solution " + Solution, () => _service.Create(new Entity("solution")
            {
                ["uniquename"] = Solution, ["friendlyname"] = "LPD-relay-study", ["publisherid"] = publisher, ["version"] = "1.0.0.0",
                ["description"] = "Live Plugin Debugger: relay study, temporary"
            }), "solution " + Solution);

            Timed("Create table " + Table + " (user-owned, audit and change tracking off)", () => _service.Execute(new CreateEntityRequest
            {
                SolutionUniqueName = Solution,
                Entity = new EntityMetadata
                {
                    SchemaName = Table, DisplayName = L("LPD relay study"), DisplayCollectionName = L("LPD relay study"),
                    OwnershipType = OwnershipTypes.UserOwned, IsAuditEnabled = new BooleanManagedProperty(false), ChangeTrackingEnabled = false,
                    IsActivity = false
                },
                PrimaryAttribute = new StringAttributeMetadata { SchemaName = Prefix + "_name", DisplayName = L("Name"), MaxLength = 400, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None) }
            }), "table " + Table);
            Timed("Add column new_payload (multiline text, 1,048,576)", () => AddColumn(Table, new MemoAttributeMetadata { SchemaName = Prefix + "_payload", MaxLength = 1048576 }), "column " + Table + ".new_payload");
            Timed("Add column new_info (multiline text, 100,000)", () => AddColumn(Table, new MemoAttributeMetadata { SchemaName = Prefix + "_info", MaxLength = 100000 }), "column " + Table + ".new_info");
            Timed("Add column new_payloadfile (file, 32 MB)", () => AddColumn(Table, new FileAttributeMetadata { SchemaName = Prefix + "_payloadfile", MaxSizeInKB = 32768 }), "column " + Table + ".new_payloadfile");

            var elastic = true;
            try
            {
                Timed("Create elastic table " + Elastic, () => _service.Execute(new CreateEntityRequest
                {
                    SolutionUniqueName = Solution,
                    Entity = new EntityMetadata
                    {
                        SchemaName = Elastic, DisplayName = L("LPD relay elastic"), DisplayCollectionName = L("LPD relay elastic"),
                        OwnershipType = OwnershipTypes.UserOwned, TableType = "Elastic", IsActivity = false
                    },
                    PrimaryAttribute = new StringAttributeMetadata { SchemaName = Prefix + "_name", DisplayName = L("Name"), MaxLength = 400, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None) }
                }), "elastic table " + Elastic);
                Timed("Add columns new_payload, new_info to the elastic table", () =>
                {
                    AddColumn(Elastic, new MemoAttributeMetadata { SchemaName = Prefix + "_payload", MaxLength = 1048576 });
                    AddColumn(Elastic, new MemoAttributeMetadata { SchemaName = Prefix + "_info", MaxLength = 100000 });
                }, "columns " + Elastic + ".new_payload, new_info");
            }
            catch (Exception ex)
            {
                elastic = false;
                Line($"| Elastic table | **refused**: {Flat(ex.Message)} |");
            }

            Guid assemblyId = Guid.Empty;
            Timed("Register assembly " + AssemblyName + " (sandbox) and its 4 plugin types", () => assemblyId = RegisterAssembly(dll), "assembly " + AssemblyName + " + 4 plugin types");

            var config = $"table={Table};elastic={Elastic};user={_me};key={publicKey}";
            var steps = new List<(string label, string type, string message, string entity, int stage, int mode, int rank, string write)>
            {
                ("p10", "RelayStudyPlugin", "Create", "account", 10, 0, 1, "direct"),
                ("p20", "RelayStudyPlugin", "Create", "account", 20, 0, 1, "direct"),
                ("p40", "RelayStudyPlugin", "Create", "account", 40, 0, 1, "direct"),
                ("p40multiple", "RelayStudyPlugin", "Create", "account", 40, 0, 2, "multiple"),
                ("a40", "RelayStudyPlugin", "Create", "account", 40, 1, 1, "direct"),
                ("fail", "FailPlugin", "Create", "account", 40, 0, 50, null),
                ("size", "SizeProbePlugin", "Create", "account", 40, 1, 1, "direct"),
                ("nested", "NestedCreatePlugin", "Create", "task", 40, 0, 1, null)
            };
            if (elastic)
            {
                steps.Add(("p10elastic", "RelayStudyPlugin", "Create", "account", 10, 0, 2, "elastic"));
                steps.Add(("p40elastic", "RelayStudyPlugin", "Create", "account", 40, 0, 3, "elastic"));
            }
            Timed($"Create {steps.Count} steps", () =>
            {
                foreach (var s in steps)
                {
                    AddStep(s.label, "LPD.RelayStudy.Plugin." + s.type, s.message, s.entity, s.stage, s.mode, s.rank,
                        s.write == null ? null : config + $";label={s.label};write={s.write}");
                }
            }, $"{steps.Count} steps \"{StepPrefix}…\"");
            Line("");

            Scenarios(elastic);
        }

        private static void Scenarios(bool elastic)
        {
            Line("## 2. Scenarios");
            Line("");

            Run("OK direct", () => _service.Create(new Entity("account") { ["name"] = "LPD STUDY OK direct" }));
            Run("FAIL direct", () => _service.Create(new Entity("account") { ["name"] = "LPD STUDY FAIL direct" }));
            Run("FAIL in ExecuteTransaction", () => _service.Execute(new ExecuteTransactionRequest
            {
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("account") { ["name"] = "LPD STUDY FAIL transaction" } } }
            }));
            Run("FAIL nested (task → plugin → account)", () => _service.Create(new Entity("task") { ["subject"] = "LPD STUDY NEST 1" }));

            var other = OtherUser();
            if (other != null)
            {
                Run($"OK as another caller ({other.Value.label})", () =>
                {
                    var previous = _service.CallerId;
                    _service.CallerId = other.Value.id;
                    try
                    {
                        _service.Create(new Entity("account") { ["name"] = "LPD STUDY OK caller" });
                    }
                    finally
                    {
                        _service.CallerId = previous;
                    }
                });
            }
            else
            {
                Line("- Another caller: no other enabled user with a security role in this environment.");
            }

            Line("");
            Line("### Asynchronous delay (operation → row visible to the tool, polling every 250 ms)");
            Line("");
            var delays = new List<double>();
            for (var i = 1; i <= 5; i++)
            {
                var name = "LPD STUDY DELAY " + i;
                var clock = Stopwatch.StartNew();
                _service.Create(new Entity("account") { ["name"] = name });
                var created = clock.Elapsed.TotalSeconds;
                var seen = WaitForRow("a40 | " + name, TimeSpan.FromMinutes(5));
                Line(seen ? $"- {name}: operation {created:0.0} s, row visible after **{clock.Elapsed.TotalSeconds:0.0} s**" : $"- {name}: no row after 5 minutes");
                if (seen) delays.Add(clock.Elapsed.TotalSeconds);
            }
            if (delays.Count > 0) Line($"- min {delays.Min():0.0} s, average {delays.Average():0.0} s, max {delays.Max():0.0} s");

            Line("");
            Run("SIZE (asynchronous probe)", () => _service.Create(new Entity("account") { ["name"] = "LPD STUDY SIZE" }));
            WaitForRows("size ", 6, TimeSpan.FromMinutes(5));
            // Asynchronous rows of the first scenarios.
            WaitForRow("a40 | LPD STUDY OK direct", TimeSpan.FromMinutes(3));
            Thread.Sleep(5000);

            Rows(elastic);
        }

        private static void Run(string label, Action action)
        {
            try
            {
                action();
                Line($"- **{label}**: operation succeeded");
            }
            catch (FaultException<OrganizationServiceFault> ex)
            {
                Line($"- **{label}**: operation failed as planned — {Flat(ex.Detail.Message)}");
            }
        }

        private static void Rows(bool elastic)
        {
            Line("");
            Line("## 3. Rows written by the relay (read back with the tool's connection, decrypted with the session private key)");
            Line("");
            Line("| Row | Owner = session user | Decrypted, HMAC valid | Context UserId / InitiatingUserId | Details |");
            Line("| --- | --- | --- | --- | --- |");
            var tables = elastic ? new[] { Table, Elastic } : new[] { Table };
            foreach (var table in tables)
            {
                var query = new QueryExpression(table) { ColumnSet = new ColumnSet(Prefix + "_name", Prefix + "_info", Prefix + "_payload", "ownerid", "createdon") };
                query.AddOrder("createdon", OrderType.Ascending);
                foreach (var row in _service.RetrieveMultiple(query).Entities)
                {
                    var name = row.GetAttributeValue<string>(Prefix + "_name");
                    var info = row.GetAttributeValue<string>(Prefix + "_info") ?? string.Empty;
                    var owner = row.GetAttributeValue<EntityReference>("ownerid");
                    var payload = row.GetAttributeValue<string>(Prefix + "_payload");
                    var decrypted = "—";
                    var users = "—";
                    if (!string.IsNullOrEmpty(payload))
                    {
                        try
                        {
                            var xml = Encoding.UTF8.GetString(Gunzip(Decrypt(Convert.FromBase64String(payload))));
                            var context = ContextSerializer.Deserialize(xml);
                            decrypted = $"yes ({xml.Length:N0} chars XML)";
                            users = $"{Who(context.UserId)} / {Who(context.InitiatingUserId)}";
                        }
                        catch (Exception ex)
                        {
                            decrypted = "**no**: " + Flat(ex.Message);
                        }
                    }
                    Line($"| {(table == Elastic ? "[elastic] " : "")}{name} | {(owner?.Id == _me ? "yes" : "**no**")} | {decrypted} | {users} | {info.Replace("|", "/").Replace(";", "; ")} |");
                }
            }

            Line("");
            Line("Expected rows per scenario (p10, p20, p40, p40multiple, a40, p10elastic, p40elastic):");
            foreach (var scenario in new[] { "OK direct", "FAIL direct", "FAIL transaction", "FAIL nested", "OK caller" })
            {
                var present = new List<string>();
                foreach (var table in tables)
                {
                    var q = new QueryExpression(table) { ColumnSet = new ColumnSet(Prefix + "_name") };
                    q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.EndsWith, "LPD STUDY " + scenario);
                    present.AddRange(_service.RetrieveMultiple(q).Entities.Select(e => e.GetAttributeValue<string>(Prefix + "_name").Split('|')[0].Trim()));
                }
                Line($"- {scenario}: {(present.Count == 0 ? "**none**" : string.Join(", ", present))}");
            }
        }

        // ---------------------------------------------------------------- cleanup and check

        private static void Cleanup()
        {
            Line("");
            Line("## 4. Deletion");
            Line("");
            void Try(string what, Action action)
            {
                try
                {
                    var clock = Stopwatch.StartNew();
                    action();
                    Line($"- {what} ({clock.Elapsed.TotalSeconds:0.0} s)");
                }
                catch (Exception ex)
                {
                    Line($"- {what}: **failed** — {Flat(ex.Message)}");
                }
            }

            Try("Steps deleted", () =>
            {
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities) _service.Delete("sdkmessageprocessingstep", step.Id);
            });
            Try("Plugin types and assembly deleted", () =>
            {
                foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "name", AssemblyName)).Entities)
                {
                    foreach (var type in _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id)).Entities) _service.Delete("plugintype", type.Id);
                    _service.Delete("pluginassembly", assembly.Id);
                }
            });
            Try("Test accounts and tasks deleted", () =>
            {
                foreach (var account in _service.RetrieveMultiple(Query("account", "name", "LPD STUDY%", null, ConditionOperator.Like)).Entities) _service.Delete("account", account.Id);
                foreach (var task in _service.RetrieveMultiple(Query("task", "subject", "LPD STUDY%", null, ConditionOperator.Like)).Entities) _service.Delete("task", task.Id);
            });
            foreach (var table in new[] { Elastic, Table })
            {
                if (!TableExists(table)) continue;
                Try($"Table {table} deleted, with its columns and rows", () => _service.Execute(new DeleteEntityRequest { LogicalName = table }));
            }
            Try("Solution deleted", () =>
            {
                foreach (var solution in _service.RetrieveMultiple(Query("solution", "uniquename", Solution)).Entities) _service.Delete("solution", solution.Id);
            });
        }

        private static void Verify()
        {
            Line("");
            Line("## 5. Check: nothing left");
            Line("");
            Line("| Item | Remaining |");
            Line("| --- | --- |");
            Line($"| Solution {Solution} | {_service.RetrieveMultiple(Query("solution", "uniquename", Solution)).Entities.Count} |");
            Line($"| Table {Table} (and its columns, rows) | {(TableExists(Table) ? "**exists**" : "0")} |");
            Line($"| Table {Elastic} (and its columns, rows) | {(TableExists(Elastic) ? "**exists**" : "0")} |");
            Line($"| Assembly {AssemblyName} | {_service.RetrieveMultiple(Query("pluginassembly", "name", AssemblyName)).Entities.Count} |");
            Line($"| Plugin types LPD.RelayStudy.Plugin.* | {_service.RetrieveMultiple(Query("plugintype", "typename", "LPD.RelayStudy.Plugin.%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Steps \"{StepPrefix}…\" | {_service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Accounts \"LPD STUDY…\" | {_service.RetrieveMultiple(Query("account", "name", "LPD STUDY%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Tasks \"LPD STUDY…\" | {_service.RetrieveMultiple(Query("task", "subject", "LPD STUDY%", null, ConditionOperator.Like)).Entities.Count} |");
        }

        // ---------------------------------------------------------------- helpers

        private static void Timed(string what, Action action, string created)
        {
            var clock = Stopwatch.StartNew();
            action();
            Line($"| {what} | **{clock.Elapsed.TotalSeconds:0.0} s** |");
            Created.Add(created);
        }

        private static void AddColumn(string table, AttributeMetadata attribute)
        {
            attribute.DisplayName = L(attribute.SchemaName);
            attribute.RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None);
            _service.Execute(new CreateAttributeRequest { EntityName = table, Attribute = attribute, SolutionUniqueName = Solution });
        }

        private static Guid RegisterAssembly(string dll)
        {
            var file = Path.GetFullPath(dll);
            var name = System.Reflection.AssemblyName.GetAssemblyName(file);
            var create = new CreateRequest
            {
                Target = new Entity("pluginassembly")
                {
                    ["name"] = name.Name, ["content"] = Convert.ToBase64String(File.ReadAllBytes(file)), ["version"] = name.Version.ToString(),
                    ["culture"] = "neutral", ["publickeytoken"] = BitConverter.ToString(name.GetPublicKeyToken()).Replace("-", "").ToLowerInvariant(),
                    ["isolationmode"] = new OptionSetValue(2), ["sourcetype"] = new OptionSetValue(0)
                }
            };
            create.Parameters["SolutionUniqueName"] = Solution;
            var id = ((CreateResponse)_service.Execute(create)).id;
            foreach (var type in new[] { "RelayStudyPlugin", "FailPlugin", "NestedCreatePlugin", "SizeProbePlugin", "RoundTripPlugin" })
            {
                var typeName = "LPD.RelayStudy.Plugin." + type;
                if (_service.RetrieveMultiple(Query("plugintype", "typename", typeName)).Entities.Any()) continue;
                _service.Create(new Entity("plugintype")
                {
                    ["pluginassemblyid"] = new EntityReference("pluginassembly", id), ["typename"] = typeName, ["name"] = typeName, ["friendlyname"] = Guid.NewGuid().ToString()
                });
            }
            return id;
        }

        private static void AddStep(string label, string typeName, string messageName, string entity, int stage, int mode, int rank, string configuration)
        {
            var pluginType = _service.RetrieveMultiple(Query("plugintype", "typename", typeName)).Entities.Single();
            var message = _service.RetrieveMultiple(Query("sdkmessage", "name", messageName)).Entities.Single();
            var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
            filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
            filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, entity);
            var create = new CreateRequest
            {
                Target = new Entity("sdkmessageprocessingstep")
                {
                    ["name"] = StepPrefix + label, ["eventhandler"] = pluginType.ToEntityReference(), ["sdkmessageid"] = message.ToEntityReference(),
                    ["sdkmessagefilterid"] = _service.RetrieveMultiple(filter).Entities.Single().ToEntityReference(),
                    ["stage"] = new OptionSetValue(stage), ["mode"] = new OptionSetValue(mode), ["rank"] = rank,
                    ["supporteddeployment"] = new OptionSetValue(0), ["asyncautodelete"] = mode == 1, ["configuration"] = configuration
                }
            };
            create.Parameters["SolutionUniqueName"] = Solution;
            _service.Execute(create);
        }

        private static (Guid id, string label)? OtherUser()
        {
            var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "applicationid", "accessmode") };
            query.Criteria.AddCondition("isdisabled", ConditionOperator.Equal, false);
            query.Criteria.AddCondition("systemuserid", ConditionOperator.NotEqual, _me);
            var roles = query.AddLink("systemuserroles", "systemuserid", "systemuserid");
            var role = roles.AddLink("role", "roleid", "roleid");
            role.LinkCriteria.AddCondition("name", ConditionOperator.Equal, "System Administrator");
            var user = _service.RetrieveMultiple(query).Entities.FirstOrDefault(u => u.GetAttributeValue<string>("fullname")?.StartsWith("#") != true);
            return user == null ? ((Guid, string)?)null : (user.Id, user.GetAttributeValue<Guid?>("applicationid").HasValue ? "application user" : "another user");
        }

        private static string Who(Guid id) => id == _me ? "session user" : id == Guid.Empty ? "empty" : "other (" + id.ToString().Substring(0, 8) + ")";

        private static bool WaitForRow(string name, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                var q = new QueryExpression(Table) { ColumnSet = new ColumnSet(false), TopCount = 1 };
                q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.Equal, name);
                if (_service.RetrieveMultiple(q).Entities.Count > 0) return true;
                Thread.Sleep(250);
            }
            return false;
        }

        private static void WaitForRows(string prefix, int count, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                var q = new QueryExpression(Table) { ColumnSet = new ColumnSet(Prefix + "_info") };
                q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.BeginsWith, prefix);
                var rows = _service.RetrieveMultiple(q).Entities;
                if (rows.Count >= count && rows.All(r => r.GetAttributeValue<string>(Prefix + "_info") != null)) return;
                Thread.Sleep(1000);
            }
        }

        private static byte[] Decrypt(byte[] data)
        {
            var wrappedLength = (data[0] << 8) | data[1];
            var wrapped = data.Skip(2).Take(wrappedLength).ToArray();
            var keys = _rsa.Decrypt(wrapped, true);
            var iv = data.Skip(2 + wrappedLength).Take(16).ToArray();
            var cipher = data.Skip(2 + wrappedLength + 16).Take(data.Length - 2 - wrappedLength - 16 - 32).ToArray();
            var mac = data.Skip(data.Length - 32).ToArray();
            using (var hmac = new HMACSHA256(keys.Skip(32).Take(32).ToArray()))
            {
                if (!hmac.ComputeHash(iv.Concat(cipher).ToArray()).SequenceEqual(mac)) throw new CryptographicException("HMAC mismatch");
            }
            using (var aes = new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, Key = keys.Take(32).ToArray(), IV = iv })
            using (var decryptor = aes.CreateDecryptor())
            {
                return decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
            }
        }

        private static byte[] Gunzip(byte[] data)
        {
            using (var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        private static bool TableExists(string table)
        {
            try
            {
                _service.Execute(new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.Entity });
                return true;
            }
            catch (FaultException<OrganizationServiceFault>)
            {
                return false;
            }
        }

        private static string DefaultPrefix()
        {
            var publisher = _service.RetrieveMultiple(Query("solution", "uniquename", "Default", "publisherid")).Entities.Single().GetAttributeValue<EntityReference>("publisherid");
            return _service.Retrieve("publisher", publisher.Id, new ColumnSet("customizationprefix")).GetAttributeValue<string>("customizationprefix");
        }

        private static QueryExpression Query(string entity, string attribute, object value, string columns = null, ConditionOperator op = ConditionOperator.Equal)
        {
            var query = new QueryExpression(entity) { ColumnSet = columns == null ? new ColumnSet(false) : new ColumnSet(columns.Split(',')) };
            query.Criteria.AddCondition(attribute, op, value);
            return query;
        }

        private static int _language;

        /// <summary>Label in the base language of the organization (1036 on a French trial).</summary>
        private static Label L(string text)
        {
            if (_language == 0) _language = _service.RetrieveMultiple(new QueryExpression("organization") { ColumnSet = new ColumnSet("languagecode") }).Entities.Single().GetAttributeValue<int>("languagecode");
            return new Label(text, _language);
        }

        private static string Flat(string text)
        {
            var flat = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Replace("|", "/");
            return flat.Length > 300 ? flat.Substring(0, 300) + "…" : flat;
        }

        private static void Line(string text)
        {
            Report.Add(text);
            Console.WriteLine(text);
        }
    }
}
