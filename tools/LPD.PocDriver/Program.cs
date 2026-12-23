using System;
using System.IO;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;

namespace LPD.PocDriver
{
    /// <summary>
    /// Proof-of-concept driver: triggers, from the command line, the operations a Live Plugin Debugger session
    /// must intercept (end-to-end test scenarios). Use only on a development environment: it creates test
    /// columns, records, steps and a Custom API.
    /// The demo plugins (samples/LPD.DemoPlugins) must be registered beforehand.
    /// </summary>
    internal static class Program
    {
        private const string Usage = @"Usage: LPD.PocDriver <environment url> <command>

  setup         Test columns on account (long text, decimal) and the ""LPD POC"" test account
  update-name   Update of the test account: name only
  update-big    Update: name + 300,000-character text (context of about 600 KB)
  update-max    Update: name + 1,048,576-character text (about 2 MB)
  update-crash  Update: name containing ""CRASH"" (AccountPreUpdatePlugin throws a NullReferenceException)
  update-types  Update: name + integer, double, decimal, money, boolean, choice, date
  register      Delete account step (SharedVariablesPlugin, PreOperation, PreImage) and Custom API
                <prefix>_LpdEcho with a CustomApiPlugin step (PostOperation);
                Update account InfiniteLoopPlugin step (PostOperation) if the class is registered
  delete        Creates a temporary account, then deletes it
  update-assembly <dll>
                Updates the registered assembly and creates the missing plugin types
  burst <n>     Sends n Updates of the test account (batches of 100)
  soak <hours>  One Update per minute, recording XrmToolBox and host memory / handles (CSV)
  call-api      Calls the <prefix>_LpdEcho Custom API
  create-flow   ""LPD POC flow"" cloud flow (created turned off): when a contact named ""LPD POC"" is created,
                renames the test account. Turn it on in Power Automate (pick the Dataverse connection)
  flow-trigger [user]
                Creates the ""LPD POC"" contact that triggers the flow, on behalf of the user if given
                (full name, domain or email; impersonation)
  remove-flow   Deletes the flow, its connection reference and the trigger contacts
  check-privileges <name or domain>
                Missing session privileges for a user (the tool's PrivilegeChecker)
  inspect       Connection references, active users and their roles
  cleanup       Deletes everything setup, register and create-flow created
  list-temp     Lists the [DEBUG-TMP] webhooks and steps left in the environment
  register-demo <dll>
                Fresh environment: registers LPD.DemoPlugins and the ""LPD POC: Update account"" step
  remove-demo   Deletes the ""LPD POC:"" steps and the LPD.DemoPlugins assembly
  register-main-api <0|1|2>
                Custom API <prefix>_LpdMain whose main plugin is CustomApiPlugin, with this AllowedCustomProcessingStepType
  call-main-api <text>
                Calls <prefix>_LpdMain with Input = text
  remove-main-api
                Deletes <prefix>_LpdMain
  register-assembly <dll>
                Registers (or updates) a signed plugin assembly, its plugin types and workflow activities
  register-package <nupkg>
                Registers (or updates) a plugin package as <prefix>_<package id>
  add-step <class> <message> <table|none> <stage> <mode 0|1> [filtering|-] [unsecure|-] [secure|-]
                Step ""LPD POC: <class> <message> <table>"" (recreated if it exists)
  remove-assembly <name>
                Deletes a registered assembly and its plugin types
  remove-samples
                Deletes the sample assemblies and packages and the ""LPD POC:"" steps
  custom-apis <class | *>
                Custom APIs whose main plugin is the class (read only)
  workflows-using <class>
                Classic workflows whose XAML names a custom activity class (read only)
  main-api-steps
                Steps on the <prefix>_LpdMain message (temporary capture steps, main operation)
  discount-workflow-trigger <columns>
                Draft ""LPD Discount"" workflow (made in the designer) starts on change of these columns
  discount-workflow-on-demand <true|false>
                ""LPD Discount"" available on demand or not (deactivated, changed, activated again)
  update-phone <phone> [application id]
                Main phone of the test account, as the connected user or as an application user; ""LPD FAIL"" makes the
                study FailPlugin fail the operation in PostOperation
  update-revenue <amount>
                Revenue of the test account (starts ""LPD Discount"")
  run-discount-workflow
                Runs ""LPD Discount"" on demand on the test account
  activate-discount-workflow
                Activates the ""LPD Discount"" definition
  remove-discount-workflow
                Deletes the ""LPD Discount"" workflow
  create-parallel-workflow <designer xaml>
                ""LPD Parallel wait"" workflow on account (on demand): a wait whose parallel branch calls the custom
                activity of the designer XAML, and the ""LPD PARALLEL"" test account
  remove-parallel-workflow
                Deletes the ""LPD Parallel wait"" workflow and the ""LPD PARALLEL"" test account
  dump-workflows <text> <folder>
                Writes the XAML of the classic workflows containing the text (read only)
  discover-steps <class>
                Steps registered for a plugin class, with their plugin package (the tool's StepDiscovery, read only)
  app-user <application id> <role>
                Application user (second developer) with this single role, created if missing
  remove-app-user <application id>
                Removes its roles and disables it

Sign-in: Microsoft sign-in window (OAuth), token cached in %LOCALAPPDATA%\LPD.PocDriver.";

        private const string TestAccountName = "LPD POC";
        private const string StepPrefix = "LPD POC: ";
        private const string LongTextSuffix = "_lpdtextelong";
        private const string DecimalSuffix = "_lpddecimal";
        private const string ApiSuffix = "_LpdEcho";
        private const string FlowName = "LPD POC flow";
        private const string FlowReferenceSuffix = "_lpdpocdataverse";

        private static int Main(string[] args)
        {
            if (args.Length < 2 || args.Length > 10)
            {
                Console.WriteLine(Usage);
                return 2;
            }

            try
            {
                var service = Connect(args[0]);
                var driver = new Driver(service);
                switch (args[1].ToLowerInvariant())
                {
                    case "setup": driver.Setup(); break;
                    case "update-name": driver.Update(null, args.Length == 3 ? args[2] : null); break;
                    case "update-crash": driver.UpdateCrash(); break;
                    case "update-big": driver.Update(300000); break;
                    case "update-max": driver.Update(1048576); break;
                    case "update-types": driver.UpdateTypes(); break;
                    case "register": driver.Register(); break;
                    case "delete": driver.CreateAndDelete(); break;
                    case "update-assembly" when args.Length == 3: driver.UpdateAssembly(args[2]); break;
                    case "burst" when args.Length == 3: driver.Burst(int.Parse(args[2])); break;
                    case "soak" when args.Length == 3: driver.Soak(double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "call-api": driver.CallApi(); break;
                    case "cleanup": driver.Cleanup(); break;
                    case "list-temp": driver.ListTemporary(); break;
                    case "inspect": driver.Inspect(); break;
                    case "create-flow": driver.CreateFlow(); break;
                    case "remove-flow": driver.RemoveFlow(); break;
                    case "flow-info": driver.FlowInfo(); break;
                    case "remove-reference" when args.Length == 3: driver.RemoveReference(args[2]); break;
                    case "flow-trigger": driver.TriggerFlow(args.Length == 3 ? args[2] : null); break;
                    case "check-privileges" when args.Length == 3: driver.CheckPrivileges(args[2]); break;
                    case "register-demo" when args.Length == 3: driver.RegisterDemo(args[2]); break;
                    case "remove-demo": driver.RemoveDemo(); break;
                    case "register-main-api" when args.Length == 3: driver.RegisterMainApi(int.Parse(args[2])); break;
                    case "call-main-api" when args.Length == 3: driver.CallMainApi(args[2]); break;
                    case "remove-main-api": driver.RemoveMainApi(); break;
                    case "main-api-steps": driver.MainApiSteps(); break;
                    case "remove-discount-workflow": driver.RemoveDiscountWorkflow(); break;
                    case "create-parallel-workflow" when args.Length == 3: driver.CreateParallelWorkflow(args[2]); break;
                    case "remove-parallel-workflow": driver.RemoveParallelWorkflow(); break;
                    case "update-phone" when args.Length >= 3: driver.UpdatePhone(args[2], args.Length == 4 ? Guid.Parse(args[3]) : (Guid?)null); break;
                    case "update-revenue" when args.Length == 3: driver.UpdateRevenue(decimal.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)); break;
                    case "run-discount-workflow": driver.RunDiscountWorkflow(); break;
                    case "activate-discount-workflow": driver.ActivateDiscountWorkflow(); break;
                    case "discount-workflow-on-demand" when args.Length == 3: driver.SetDiscountWorkflowOnDemand(bool.Parse(args[2])); break;
                    case "discount-workflow-trigger" when args.Length == 3: driver.SetDiscountWorkflowTrigger(args[2]); break;
                    case "dump-workflows" when args.Length == 4: driver.DumpWorkflows(args[2], args[3]); break;
                    case "register-assembly" when args.Length == 3: driver.RegisterAssembly(args[2]); break;
                    case "register-package" when args.Length == 3: driver.RegisterPackage(args[2]); break;
                    case "add-step" when args.Length >= 7: driver.AddStep(args[2], args[3], args[4], int.Parse(args[5]), int.Parse(args[6]), args.ElementAtOrDefault(7), args.ElementAtOrDefault(8), args.ElementAtOrDefault(9)); break;
                    case "remove-samples": driver.RemoveSamples(); break;
                    case "remove-assembly" when args.Length == 3: driver.RemoveAssembly(args[2]); break;
                    case "custom-apis" when args.Length == 3: driver.CustomApisFor(args[2]); break;
                    case "workflows-using" when args.Length == 3: driver.WorkflowsUsing(args[2]); break;
                    case "discover-steps" when args.Length == 3: driver.DiscoverSteps(args[2]); break;
                    case "app-user" when args.Length == 4: driver.AppUser(Guid.Parse(args[2]), args[3]); break;
                    case "remove-app-user" when args.Length == 3: driver.RemoveAppUser(Guid.Parse(args[2])); break;
                    default:
                        Console.WriteLine(Usage);
                        return 2;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed: " + ex.Message);
                return 1;
            }
        }

        private static CrmServiceClient Connect(string url)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LPD.PocDriver");
            Directory.CreateDirectory(folder);

            // Client application and redirect URI published by Microsoft for the SDK samples.
            var connection = $"AuthType=OAuth;Url={url};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;" +
                             "RedirectUri=app://58145B91-0C36-4500-8554-080854F2AC97;LoginPrompt=Auto;" +
                             $"TokenCacheStorePath={Path.Combine(folder, "token.cache")}";
            var service = new CrmServiceClient(connection);
            if (!service.IsReady) throw new InvalidOperationException("unable to connect: " + service.LastCrmError);

            Console.WriteLine($"Connected to {service.ConnectedOrgFriendlyName}: {service.OAuthUserId}");
            return service;
        }

        private sealed class Driver
        {
            private readonly CrmServiceClient _service;
            private string _prefix;

            public Driver(CrmServiceClient service)
            {
                _service = service;
            }

            private string Prefix => _prefix ?? (_prefix = DefaultPublisherPrefix());

            public void Setup()
            {
                Console.WriteLine("Long text column: " + EnsureColumn(LongTextSuffix, "LpdTexteLong", "LPD long text",
                    new MemoAttributeMetadata { Format = StringFormat.TextArea, MaxLength = 1048576 }));
                Console.WriteLine("Decimal column: " + EnsureColumn(DecimalSuffix, "LpdDecimal", "LPD decimal",
                    new DecimalAttributeMetadata { Precision = 2, MinValue = -1000000m, MaxValue = 1000000m }));
                Console.WriteLine("Test account: " + TestAccountId());
            }

            /// <summary>Update of the test account; on behalf of <paramref name="user"/> if given (impersonation, like an integration).</summary>
            public void Update(int? textLength, string user = null)
            {
                var account = TestAccount("update " + (textLength?.ToString() ?? "name"));
                if (textLength.HasValue) account[RequireColumn(LongTextSuffix)] = FillerText(textLength.Value);
                if (user != null) _service.CallerId = FindUser(user).Id;
                try
                {
                    _service.Update(account);
                }
                finally
                {
                    _service.CallerId = Guid.Empty;
                }
                Console.WriteLine($"Update sent: {account["name"]}" + (user != null ? " on behalf of " + user : ""));
            }

            /// <summary>Name containing "CRASH": AccountPreUpdatePlugin throws a NullReferenceException (in the local host only if the server has the old version).</summary>
            public void UpdateCrash()
            {
                var account = TestAccount("CRASH");
                try
                {
                    _service.Update(account);
                    Console.WriteLine($"Update sent: {account["name"]}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Update rejected by the server (plugin up to date on the server): {ex.Message}");
                }
            }

            public void UpdateTypes()
            {
                var account = TestAccount("update types");
                account[RequireColumn(LongTextSuffix)] = null;
                account[RequireColumn(DecimalSuffix)] = 12.34m;
                account["numberofemployees"] = 42;
                account["address1_latitude"] = 48.8566;
                account["address1_longitude"] = 2.0;
                account["creditlimit"] = new Money(1234.5m);
                account["donotemail"] = true;
                account["industrycode"] = new OptionSetValue(FirstOption("account", "industrycode"));
                account["lastusedincampaign"] = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                _service.Update(account);
                Console.WriteLine($"Update sent: {account["name"]}");
            }

            public void Register()
            {
                // Delete account, synchronous PreOperation, with a PreImage.
                var deleteStep = EnsureStep(StepPrefix + "Delete account", "LPD.DemoPlugins.SharedVariablesPlugin", "Delete", "account", 20);
                if (!_service.RetrieveMultiple(Query("sdkmessageprocessingstepimage", "sdkmessageprocessingstepid", deleteStep)).Entities.Any())
                {
                    _service.Create(new Entity("sdkmessageprocessingstepimage")
                    {
                        ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", deleteStep),
                        ["imagetype"] = new OptionSetValue(0),
                        ["entityalias"] = "PreImage",
                        ["name"] = "PreImage",
                        ["messagepropertyname"] = "Target",
                        ["attributes"] = "name"
                    });
                }
                Console.WriteLine("Delete account step: " + deleteStep);

                // Global Custom API, Input request parameter and Output response property (strings), steps allowed (synchronous and asynchronous).
                var api = ApiName;
                if (!_service.RetrieveMultiple(Query("customapi", "uniquename", api)).Entities.Any())
                {
                    var apiId = _service.Create(new Entity("customapi")
                    {
                        ["uniquename"] = api,
                        ["name"] = api,
                        ["displayname"] = "LPD Echo",
                        ["description"] = "Live Plugin Debugger test Custom API",
                        ["bindingtype"] = new OptionSetValue(0),
                        ["isfunction"] = false,
                        ["allowedcustomprocessingsteptype"] = new OptionSetValue(2)
                    });
                    _service.Create(new Entity("customapirequestparameter")
                    {
                        ["customapiid"] = new EntityReference("customapi", apiId),
                        ["uniquename"] = "Input",
                        ["name"] = api + ".Input",
                        ["displayname"] = "Input",
                        ["description"] = "Text echoed back in Output",
                        ["type"] = new OptionSetValue(10),
                        ["isoptional"] = true
                    });
                    _service.Create(new Entity("customapiresponseproperty")
                    {
                        ["customapiid"] = new EntityReference("customapi", apiId),
                        ["uniquename"] = "Output",
                        ["name"] = api + ".Output",
                        ["displayname"] = "Output",
                        ["description"] = "Plugin response",
                        ["type"] = new OptionSetValue(10)
                    });
                }
                Console.WriteLine("Custom API: " + api);
                Console.WriteLine("Custom API step: " + EnsureStep(StepPrefix + api, "LPD.DemoPlugins.CustomApiPlugin", api, null, 40));

                // Repeated retrieves and ColumnSet(true): Calls and Timeline tabs.
                Console.WriteLine("Retrieve step: " + EnsureStep(StepPrefix + "Update account retrieve loop", "LPD.DemoPlugins.RetrieveLoopPlugin", "Update", "account", 40));

                // Infinite loop in the local host (section 20.4); only if the registered assembly contains the class.
                if (_service.RetrieveMultiple(Query("plugintype", "typename", "LPD.DemoPlugins.InfiniteLoopPlugin")).Entities.Any())
                {
                    Console.WriteLine("Loop step: " + EnsureStep(StepPrefix + "Update account loop", "LPD.DemoPlugins.InfiniteLoopPlugin", "Update", "account", 40));
                }
                else
                {
                    Console.WriteLine("InfiniteLoopPlugin is missing from the registered assembly: run \"update-assembly\", then \"register\".");
                }
            }

            /// <summary>
            /// Fresh environment: registers the demo assembly (sandbox, database) and the
            /// "LPD POC: Update account" step (AccountPreUpdatePlugin, PreOperation, PreImage name), like the Plugin Registration Tool.
            /// </summary>
            public void RegisterDemo(string path)
            {
                var file = Path.GetFullPath(path);
                var name = System.Reflection.AssemblyName.GetAssemblyName(file);
                if (!_service.RetrieveMultiple(Query("pluginassembly", "name", name.Name)).Entities.Any())
                {
                    _service.Create(new Entity("pluginassembly")
                    {
                        ["name"] = name.Name,
                        ["content"] = Convert.ToBase64String(File.ReadAllBytes(file)),
                        ["version"] = name.Version.ToString(),
                        ["culture"] = "neutral",
                        ["publickeytoken"] = BitConverter.ToString(name.GetPublicKeyToken()).Replace("-", "").ToLowerInvariant(),
                        ["isolationmode"] = new OptionSetValue(2), // sandbox
                        ["sourcetype"] = new OptionSetValue(0)     // database
                    });
                    Console.WriteLine($"Assembly {name.Name} {name.Version} registered.");
                }
                UpdateAssembly(file);

                var step = EnsureStep(StepPrefix + "Update account", "LPD.DemoPlugins.AccountPreUpdatePlugin", "Update", "account", 20);
                if (!_service.RetrieveMultiple(Query("sdkmessageprocessingstepimage", "sdkmessageprocessingstepid", step)).Entities.Any())
                {
                    _service.Create(new Entity("sdkmessageprocessingstepimage")
                    {
                        ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", step),
                        ["imagetype"] = new OptionSetValue(0),
                        ["entityalias"] = "PreImage",
                        ["name"] = "PreImage",
                        ["messagepropertyname"] = "Target",
                        ["attributes"] = "name"
                    });
                }
                Console.WriteLine("Update account step: " + step);
            }

            private const string DiscountWorkflowName = "LPD Discount";

            /// <summary>
            /// Draft definition of "LPD Discount" (made in the designer): starts on change of the given columns.
            /// Only a draft can be changed; the user activates it afterwards.
            /// </summary>
            public void SetDiscountWorkflowTrigger(string columns)
            {
                var drafts = _service.RetrieveMultiple(Query("workflow", "name", DiscountWorkflowName, columns: "statecode,type,triggeronupdateattributelist,ondemand,primaryentity")).Entities
                    .Where(w => w.GetAttributeValue<OptionSetValue>("type")?.Value == 1).ToList();
                if (drafts.Count == 0) { Console.WriteLine("No \"" + DiscountWorkflowName + "\" definition: save it in the designer first."); return; }
                foreach (var workflow in drafts)
                {
                    Console.WriteLine($"{workflow.Id}: state {workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value}, table {workflow.GetAttributeValue<string>("primaryentity")}, " +
                                      $"on demand {workflow.GetAttributeValue<bool>("ondemand")}, update columns \"{workflow.GetAttributeValue<string>("triggeronupdateattributelist")}\"");
                    if (workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value != 0) { Console.WriteLine("  activated: deactivate it first"); continue; }
                    _service.Update(new Entity("workflow", workflow.Id) { ["triggeronupdateattributelist"] = columns });
                    Console.WriteLine("  start on change of: " + columns);
                }
            }

            /// <summary>"LPD Discount" available on demand or not (deactivated, changed, activated again).</summary>
            public void SetDiscountWorkflowOnDemand(bool onDemand)
            {
                var workflow = _service.RetrieveMultiple(Query("workflow", "name", DiscountWorkflowName, columns: "type,statecode")).Entities
                    .First(w => w.GetAttributeValue<OptionSetValue>("type")?.Value == 1);
                var active = workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1;
                if (active) _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = workflow.ToEntityReference(), State = new OptionSetValue(0), Status = new OptionSetValue(1) });
                _service.Update(new Entity("workflow", workflow.Id) { ["ondemand"] = onDemand });
                var saved = _service.Retrieve("workflow", workflow.Id, new ColumnSet("ondemand", "statecode"));
                Console.WriteLine($"  after update (draft): on demand {saved.GetAttributeValue<bool>("ondemand")}");
                if (active) _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = workflow.ToEntityReference(), State = new OptionSetValue(1), Status = new OptionSetValue(2) });
                Console.WriteLine($"\"{DiscountWorkflowName}\" on demand: {onDemand}" + (active ? " (activated again)" : ""));
            }

            /// <summary>Activates the "LPD Discount" definition (made in the designer).</summary>
            public void ActivateDiscountWorkflow()
            {
                var workflow = _service.RetrieveMultiple(Query("workflow", "name", DiscountWorkflowName, columns: "type,statecode")).Entities
                    .First(w => w.GetAttributeValue<OptionSetValue>("type")?.Value == 1);
                if (workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value != 1)
                {
                    _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = workflow.ToEntityReference(), State = new OptionSetValue(1), Status = new OptionSetValue(2) });
                }
                Console.WriteLine($"\"{DiscountWorkflowName}\" activated");
            }

            /// <summary>Changes the revenue of the test account: starts "LPD Discount" (triggered on revenue).</summary>
            /// <summary>
            /// Changes the main phone of the test account, as the connected user or as an application user (impersonation,
            /// no secret). "LPD FAIL" makes the study FailPlugin fail the operation in PostOperation.
            /// </summary>
            public void UpdatePhone(string phone, Guid? applicationId)
            {
                var accountId = TestAccountId();
                if (applicationId.HasValue)
                {
                    var users = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname") };
                    users.Criteria.AddCondition("applicationid", ConditionOperator.Equal, applicationId.Value);
                    var caller = _service.RetrieveMultiple(users).Entities.Single();
                    // The application user must be able to write the account: it is shared with it once.
                    _service.Execute(new Microsoft.Crm.Sdk.Messages.GrantAccessRequest
                    {
                        Target = new EntityReference("account", accountId),
                        PrincipalAccess = new Microsoft.Crm.Sdk.Messages.PrincipalAccess
                        {
                            Principal = caller.ToEntityReference(),
                            AccessMask = Microsoft.Crm.Sdk.Messages.AccessRights.ReadAccess | Microsoft.Crm.Sdk.Messages.AccessRights.WriteAccess
                        }
                    });
                    _service.CallerId = caller.Id;
                    Console.Write($"As {caller.GetAttributeValue<string>("fullname")}: ");
                }
                try
                {
                    _service.Update(new Entity("account", accountId) { ["telephone1"] = phone });
                    Console.WriteLine($"Phone of the test account {accountId} set to {phone}");
                }
                catch (System.ServiceModel.FaultException<OrganizationServiceFault> ex)
                {
                    Console.WriteLine("Operation failed (as expected for LPD FAIL): " + ex.Detail.Message);
                }
                finally
                {
                    _service.CallerId = Guid.Empty;
                }
            }

            public void UpdateRevenue(decimal revenue)
            {
                var id = TestAccountId();
                _service.Update(new Entity("account", id) { ["revenue"] = new Money(revenue) });
                Console.WriteLine($"Revenue of the test account {id} set to {revenue}");
            }

            /// <summary>Runs "LPD Discount" on demand on the test account (ExecuteWorkflow).</summary>
            public void RunDiscountWorkflow()
            {
                var workflow = _service.RetrieveMultiple(Query("workflow", "name", DiscountWorkflowName, columns: "type,statecode")).Entities
                    .First(w => w.GetAttributeValue<OptionSetValue>("type")?.Value == 1);
                var id = TestAccountId();
                _service.Execute(new Microsoft.Crm.Sdk.Messages.ExecuteWorkflowRequest { WorkflowId = workflow.Id, EntityId = id });
                Console.WriteLine($"\"{DiscountWorkflowName}\" started on demand on the test account {id}");
            }

            private const string ParallelWorkflowName = "LPD Parallel wait";
            private const string ParallelAccountName = "LPD PARALLEL";

            /// <summary>
            /// "LPD Parallel wait": the activity step of a workflow made in the designer, moved into the parallel branch of
            /// a wait (first branch: credit on hold; parallel branch: do not phone). The parallel branch is a sibling of the first one
            /// in the wait (nested in its Else, Dataverse refuses the definition: "not supported by the Workflow Runtime Engine").
            /// </summary>
            public void CreateParallelWorkflow(string designerXaml)
            {
                RemoveParallelWorkflow();
                var xaml = File.ReadAllText(designerXaml);
                var className = System.Text.RegularExpressions.Regex.Match(xaml, "x:Class=\"(XrmWorkflow[0-9a-f]{32})\"").Groups[1].Value;
                var start = xaml.IndexOf("<mxswa:ActivityReference AssemblyQualifiedName=\"Microsoft.Crm.Workflow.Activities.Composite", StringComparison.Ordinal);
                var end = xaml.LastIndexOf("</mxswa:Workflow>", StringComparison.Ordinal);
                if (className.Length == 0 || start < 0 || end < start) throw new InvalidOperationException("not a designer XAML with one activity step");

                const string version = ", Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35";
                string Crm(string kind) => "Microsoft.Crm.Workflow.Activities." + kind + version;
                string Condition(string step, string column) =>
                    $"<mxswa:GetEntityProperty Attribute=\"{column}\" Entity=\"[InputEntities(&quot;primaryEntity&quot;)]\" EntityName=\"account\" Value=\"[{step}_1]\">" +
                    "<mxswa:GetEntityProperty.TargetType><InArgument x:TypeArguments=\"s:Type\"><mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\"><x:Null /></mxswa:ReferenceLiteral></InArgument></mxswa:GetEntityProperty.TargetType></mxswa:GetEntityProperty>" +
                    $"<mxswa:ActivityReference AssemblyQualifiedName=\"{Crm("EvaluateExpression")}\" DisplayName=\"EvaluateExpression\"><mxswa:ActivityReference.Arguments>" +
                    "<InArgument x:TypeArguments=\"x:String\" x:Key=\"ExpressionOperator\">CreateCrmType</InArgument>" +
                    "<InArgument x:TypeArguments=\"s:Object[]\" x:Key=\"Parameters\">[New Object() { Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.Boolean, &quot;1&quot; }]</InArgument>" +
                    "<InArgument x:TypeArguments=\"s:Type\" x:Key=\"TargetType\"><mxswa:ReferenceLiteral x:TypeArguments=\"s:Type\" Value=\"x:Boolean\" /></InArgument>" +
                    $"<OutArgument x:TypeArguments=\"x:Object\" x:Key=\"Result\">[{step}_2]</OutArgument></mxswa:ActivityReference.Arguments></mxswa:ActivityReference>" +
                    $"<mxswa:ActivityReference AssemblyQualifiedName=\"{Crm("EvaluateCondition")}\" DisplayName=\"EvaluateCondition\"><mxswa:ActivityReference.Arguments>" +
                    "<InArgument x:TypeArguments=\"mxsq:ConditionOperator\" x:Key=\"ConditionOperator\">Equal</InArgument>" +
                    $"<InArgument x:TypeArguments=\"s:Object[]\" x:Key=\"Parameters\">[New Object() {{ {step}_2 }}]</InArgument>" +
                    $"<InArgument x:TypeArguments=\"x:Object\" x:Key=\"Operand\">[{step}_1]</InArgument>" +
                    $"<OutArgument x:TypeArguments=\"x:Boolean\" x:Key=\"Result\">[{step}_condition]</OutArgument></mxswa:ActivityReference.Arguments></mxswa:ActivityReference>";
                string Variables(string step) =>
                    $"<Variable x:TypeArguments=\"x:Boolean\" Default=\"False\" Name=\"{step}_condition\" /><Variable x:TypeArguments=\"x:Object\" Name=\"{step}_1\" /><Variable x:TypeArguments=\"x:Object\" Name=\"{step}_2\" />";
                string Branch(string step, string conditionStep, string then, string @else) =>
                    $"<mxswa:ActivityReference AssemblyQualifiedName=\"{Crm("ConditionBranch")}\" DisplayName=\"{step}\"><mxswa:ActivityReference.Arguments>" +
                    $"<InArgument x:TypeArguments=\"x:Boolean\" x:Key=\"Condition\">[{conditionStep}_condition]</InArgument></mxswa:ActivityReference.Arguments><mxswa:ActivityReference.Properties>" +
                    $"<mxswa:ActivityReference x:Key=\"Then\" AssemblyQualifiedName=\"{Crm("Composite")}\" DisplayName=\"{step}\"><mxswa:ActivityReference.Properties>" +
                    $"<sco:Collection x:TypeArguments=\"Variable\" x:Key=\"Variables\" /><sco:Collection x:TypeArguments=\"Activity\" x:Key=\"Activities\">{then}</sco:Collection></mxswa:ActivityReference.Properties></mxswa:ActivityReference>" +
                    (@else == null ? "<x:Null x:Key=\"Else\" />"
                        : $"<mxswa:ActivityReference x:Key=\"Else\" AssemblyQualifiedName=\"{Crm("Composite")}\" DisplayName=\"{step}\"><mxswa:ActivityReference.Properties>" +
                          $"<sco:Collection x:TypeArguments=\"Variable\" x:Key=\"Variables\" /><sco:Collection x:TypeArguments=\"Activity\" x:Key=\"Activities\">{@else}</sco:Collection></mxswa:ActivityReference.Properties></mxswa:ActivityReference>") +
                    "<x:Null x:Key=\"Description\" /></mxswa:ActivityReference.Properties></mxswa:ActivityReference>";

                var activity = xaml.Substring(start, end - start);
                var parallel = Condition("ParallelWaitBranchStep3", "donotphone") + Branch("ParallelWaitBranchStep3", "ParallelWaitBranchStep3", activity, null);
                var wait = $"<mxswa:ActivityReference AssemblyQualifiedName=\"{Crm("ConditionSequence")}\" DisplayName=\"WaitStep1: Until credit on hold, or do not phone\">" +
                           "<mxswa:ActivityReference.Arguments><InArgument x:TypeArguments=\"x:Boolean\" x:Key=\"Wait\">True</InArgument></mxswa:ActivityReference.Arguments><mxswa:ActivityReference.Properties>" +
                           $"<sco:Collection x:TypeArguments=\"Variable\" x:Key=\"Variables\">{Variables("WaitStep1")}{Variables("ParallelWaitBranchStep3")}</sco:Collection>" +
                           $"<sco:Collection x:TypeArguments=\"Activity\" x:Key=\"Activities\">{Condition("WaitStep1", "creditonhold")}{Branch("WaitBranchStep2", "WaitStep1", "", null)}{parallel}</sco:Collection><x:Null x:Key=\"ContainsElseBranch\" />" +
                           "</mxswa:ActivityReference.Properties></mxswa:ActivityReference>";

                var id = Guid.NewGuid();
                xaml = (xaml.Substring(0, start) + wait + xaml.Substring(end)).Replace(className, "XrmWorkflow" + id.ToString("N"));
                if (!xaml.Contains("xmlns:mxsq="))
                {
                    xaml = xaml.Replace(" xmlns:mxswa=", " xmlns:mxsq=\"clr-namespace:Microsoft.Xrm.Sdk.Query;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35\" xmlns:mxswa=");
                }


                _service.Create(new Entity("workflow", id)
                {
                    ["name"] = ParallelWorkflowName, ["type"] = new OptionSetValue(1), ["category"] = new OptionSetValue(0),
                    ["primaryentity"] = "account", ["xaml"] = xaml, ["scope"] = new OptionSetValue(1), ["mode"] = new OptionSetValue(0),
                    ["ondemand"] = true, ["subprocess"] = false, ["triggeroncreate"] = false
                });
                Console.WriteLine($"\"{ParallelWorkflowName}\" created (draft): {id}");
                try
                {
                    _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = new EntityReference("workflow", id), State = new OptionSetValue(1), Status = new OptionSetValue(2) });
                    Console.WriteLine("  activated: Dataverse accepted the definition");
                }
                catch (System.ServiceModel.FaultException<OrganizationServiceFault> ex)
                {
                    Console.WriteLine("  left as a draft, activation refused: " + ex.Detail.Message);
                }

                var account = _service.Create(new Entity("account") { ["name"] = ParallelAccountName, ["revenue"] = new Money(2500000m), ["numberofemployees"] = 12 });
                Console.WriteLine($"Test account \"{ParallelAccountName}\": {account}");
            }

            public void RemoveParallelWorkflow()
            {
                foreach (var workflow in _service.RetrieveMultiple(Query("workflow", "name", ParallelWorkflowName, columns: "statecode,type")).Entities)
                {
                    if (workflow.GetAttributeValue<OptionSetValue>("type")?.Value != 1) continue;
                    if (workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1)
                    {
                        _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = workflow.ToEntityReference(), State = new OptionSetValue(0), Status = new OptionSetValue(1) });
                    }
                    _service.Delete("workflow", workflow.Id);
                    Console.WriteLine("Workflow deleted: " + workflow.Id);
                }
                foreach (var account in _service.RetrieveMultiple(Query("account", "name", ParallelAccountName)).Entities)
                {
                    _service.Delete("account", account.Id);
                    Console.WriteLine("Test account deleted: " + account.Id);
                }
            }

            public void RemoveDiscountWorkflow()
            {
                foreach (var workflow in _service.RetrieveMultiple(Query("workflow", "name", DiscountWorkflowName, columns: "statecode,type")).Entities)
                {
                    if (workflow.GetAttributeValue<OptionSetValue>("type")?.Value != 1) continue;
                    if (workflow.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1)
                    {
                        _service.Execute(new Microsoft.Crm.Sdk.Messages.SetStateRequest { EntityMoniker = workflow.ToEntityReference(), State = new OptionSetValue(0), Status = new OptionSetValue(1) });
                    }
                    _service.Delete("workflow", workflow.Id);
                    Console.WriteLine("Workflow deleted: " + workflow.Id);
                }
            }

            /// <summary>Writes the XAML of the classic workflow definitions whose XAML contains the text to a folder (read only).</summary>
            public void DumpWorkflows(string text, string folder)
            {
                var query = new QueryExpression("workflow") { ColumnSet = new ColumnSet("name", "primaryentity", "xaml") };
                query.Criteria.AddCondition("type", ConditionOperator.Equal, 1);
                query.Criteria.AddCondition("category", ConditionOperator.Equal, 0);
                query.Criteria.AddCondition("xaml", ConditionOperator.Like, "%" + text + "%");
                Directory.CreateDirectory(folder);
                foreach (var workflow in _service.RetrieveMultiple(query).Entities.Take(20))
                {
                    var file = Path.Combine(folder, workflow.Id + ".xaml");
                    File.WriteAllText(file, workflow.GetAttributeValue<string>("xaml"));
                    Console.WriteLine($"{workflow.GetAttributeValue<string>("name")} ({workflow.GetAttributeValue<string>("primaryentity")}) -> {file}");
                }
            }

            /// <summary>Custom APIs whose main plugin is the class, with the columns the tool reads (read only).</summary>
            public void CustomApisFor(string typeName)
            {
                var query = new QueryExpression("customapi")
                {
                    ColumnSet = new ColumnSet("uniquename", "bindingtype", "boundentitylogicalname", "allowedcustomprocessingsteptype", "isfunction", "sdkmessageid")
                };
                var type = query.AddLink("plugintype", "plugintypeid", "plugintypeid");
                type.EntityAlias = "pt";
                type.Columns = new ColumnSet("typename");
                if (typeName != "*") type.LinkCriteria.AddCondition("typename", ConditionOperator.Equal, typeName);
                var found = _service.RetrieveMultiple(query).Entities;
                Console.WriteLine($"{found.Count} Custom API(s) for {typeName}");
                foreach (var api in found.Take(10))
                {
                    var parameters = _service.RetrieveMultiple(Query("customapirequestparameter", "customapiid", api.Id)).Entities.Count;
                    var outputs = _service.RetrieveMultiple(Query("customapiresponseproperty", "customapiid", api.Id)).Entities.Count;
                    Console.WriteLine($"  {api.GetAttributeValue<string>("uniquename")} ({(api.GetAttributeValue<AliasedValue>("pt.typename")?.Value)}) " +
                                      $"steps {api.GetAttributeValue<OptionSetValue>("allowedcustomprocessingsteptype")?.Value}, {parameters} in, {outputs} out");
                }
            }

            /// <summary>Workflow definitions whose XAML names the class, with the tool's xaml filter (read only).</summary>
            public void WorkflowsUsing(string typeName)
            {
                var query = new QueryExpression("workflow") { ColumnSet = new ColumnSet("name", "primaryentity", "statecode") };
                query.Criteria.AddCondition("type", ConditionOperator.Equal, 1);
                query.Criteria.AddCondition("category", ConditionOperator.Equal, 0);
                query.Criteria.AddCondition("xaml", ConditionOperator.Like, "%" + typeName + "%");
                var found = _service.RetrieveMultiple(query).Entities;
                Console.WriteLine($"{found.Count} workflow(s) using {typeName} (xaml filter accepted)");
                foreach (var workflow in found)
                {
                    Console.WriteLine($"  {workflow.GetAttributeValue<string>("name")} ({workflow.GetAttributeValue<string>("primaryentity")})");
                }
            }

            /// <summary>Steps of a plugin class as the tool finds them, plugin package included (read only).</summary>
            public void DiscoverSteps(string typeName)
            {
                var discovery = new LPD.Core.Registration.StepDiscovery(_service);
                var steps = discovery.Discover(new[] { typeName });
                Console.WriteLine($"{steps.Count} step(s) for {typeName} (plugin packages supported: {discovery.PackagesSupported})");
                foreach (var step in steps)
                {
                    Console.WriteLine($"  {step.DisplayLabel} | assembly {step.RegisteredAssemblyName} {step.RegisteredAssemblyVersion}" +
                                      $" | package {step.RegisteredPackageName ?? "-"} {step.RegisteredPackageVersion}");
                }
            }

            /// <summary>Deletes the "LPD POC:" steps, the plugin types and the LPD.DemoPlugins assembly.</summary>
            public void RemoveDemo()
            {
                RemoveMainApi(); // references a plugin type of the assembly
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                    Console.WriteLine("Step deleted: " + step.Id);
                }
                foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "name", "LPD.DemoPlugins")).Entities)
                {
                    foreach (var type in _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id)).Entities)
                    {
                        // Steps registered by hand (Plugin Registration Tool) on the demo classes; their images go with them.
                        foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "eventhandler", type.Id, columns: "name")).Entities)
                        {
                            _service.Delete("sdkmessageprocessingstep", step.Id);
                            Console.WriteLine("Step deleted: " + step.GetAttributeValue<string>("name"));
                        }
                        _service.Delete("plugintype", type.Id);
                    }
                    _service.Delete("pluginassembly", assembly.Id);
                    Console.WriteLine("LPD.DemoPlugins assembly deleted.");
                }

                // Tasks created on the server by ContactPostCreatePlugin (old French subject and current English one).
                foreach (var subject in new[] { "Appeler le nouveau contact", "Call the new contact" })
                {
                    foreach (var task in _service.RetrieveMultiple(Query("task", "subject", subject)).Entities)
                    {
                        _service.Delete("task", task.Id);
                        Console.WriteLine("Task deleted: " + task.Id);
                    }
                }
            }

            /// <summary>
            /// Application user (second developer without a license): created if missing, roles replaced by
            /// <paramref name="roleName"/> ("System Administrator", "Basic User", etc., the name shown in the environment).
            /// </summary>
            public void AppUser(Guid applicationId, string roleName)
            {
                var rootQuery = new QueryExpression("businessunit") { ColumnSet = new ColumnSet(false) };
                rootQuery.Criteria.AddCondition("parentbusinessunitid", ConditionOperator.Null);
                var root = _service.RetrieveMultiple(rootQuery).Entities.Single();
                var user = _service.RetrieveMultiple(Query("systemuser", "applicationid", applicationId)).Entities.FirstOrDefault();
                var userId = user?.Id ?? _service.Create(new Entity("systemuser")
                {
                    ["applicationid"] = applicationId,
                    ["businessunitid"] = root.ToEntityReference(),
                    ["firstname"] = "LPD POC",
                    ["lastname"] = "App user"
                });
                Console.WriteLine((user == null ? "Application user created: " : "Application user: ") + userId);

                var current = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
                current.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);
                var currentRoles = _service.RetrieveMultiple(current).Entities;
                if (currentRoles.Count > 0)
                {
                    _service.Disassociate("systemuser", userId, new Relationship("systemuserroles_association"),
                        new EntityReferenceCollection(currentRoles.Select(r => r.ToEntityReference()).ToList()));
                }

                var roleQuery = Query("role", "name", roleName);
                roleQuery.Criteria.AddCondition("businessunitid", ConditionOperator.Equal, root.Id);
                var role = _service.RetrieveMultiple(roleQuery).Entities.SingleOrDefault()
                           ?? throw new InvalidOperationException("role not found: " + roleName);
                _service.Associate("systemuser", userId, new Relationship("systemuserroles_association"),
                    new EntityReferenceCollection { role.ToEntityReference() });
                Console.WriteLine("Role: " + roleName);
            }

            /// <summary>Removes the application user's roles and disables it (users cannot be deleted).</summary>
            public void RemoveAppUser(Guid applicationId)
            {
                foreach (var user in _service.RetrieveMultiple(Query("systemuser", "applicationid", applicationId)).Entities)
                {
                    var roles = new QueryExpression("role") { ColumnSet = new ColumnSet(false) };
                    roles.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, user.Id);
                    var current = _service.RetrieveMultiple(roles).Entities;
                    if (current.Count > 0)
                    {
                        _service.Disassociate("systemuser", user.Id, new Relationship("systemuserroles_association"),
                            new EntityReferenceCollection(current.Select(r => r.ToEntityReference()).ToList()));
                    }
                    _service.Update(new Entity("systemuser", user.Id) { ["isdisabled"] = true });
                    Console.WriteLine("Application user disabled, with no roles: " + user.Id);
                }
            }

            /// <summary>
            /// Updates the content of the registered assembly (same name, same key) and creates the missing
            /// plugin types, like the Plugin Registration Tool.
            /// </summary>
            public void UpdateAssembly(string path)
            {
                var file = Path.GetFullPath(path);
                var name = System.Reflection.AssemblyName.GetAssemblyName(file);
                var registered = _service.RetrieveMultiple(Query("pluginassembly", "name", name.Name)).Entities.SingleOrDefault()
                                 ?? throw new InvalidOperationException($"assembly {name.Name} is not registered: register it first with the Plugin Registration Tool.");

                _service.Update(new Entity("pluginassembly", registered.Id)
                {
                    ["content"] = Convert.ToBase64String(File.ReadAllBytes(file)),
                    ["version"] = name.Version.ToString()
                });
                Console.WriteLine($"Assembly {name.Name} {name.Version} updated.");

                System.Type[] loaded;
                try
                {
                    loaded = System.Reflection.Assembly.LoadFrom(file).GetTypes();
                }
                catch (System.Reflection.ReflectionTypeLoadException ex)
                {
                    loaded = ex.Types.Where(t => t != null).ToArray();
                }

                foreach (var type in loaded.Where(t => t.IsClass && !t.IsAbstract && t.IsPublic))
                {
                    var activity = IsCodeActivity(type);
                    // By interface name: an assembly built against another SDK (copied next to it) has its own IPlugin type.
                    if (!activity && !ImplementsIPlugin(type)) continue;
                    if (_service.RetrieveMultiple(Query("plugintype", "typename", type.FullName)).Entities.Any()) continue;

                    var pluginType = new Entity("plugintype")
                    {
                        ["pluginassemblyid"] = registered.ToEntityReference(),
                        ["typename"] = type.FullName,
                        ["name"] = type.FullName,
                        ["friendlyname"] = Guid.NewGuid().ToString()
                    };
                    // Custom workflow activity: shown in the workflow designer under this group.
                    if (activity) pluginType["workflowactivitygroupname"] = $"{name.Name} ({name.Version})";
                    try
                    {
                        _service.Create(pluginType);
                        Console.WriteLine((activity ? "Workflow activity created: " : "Plugin type created: ") + type.FullName);
                    }
                    catch (System.ServiceModel.FaultException<OrganizationServiceFault> ex)
                    {
                        // Dataverse analyses the assembly itself: report the classes it refuses and go on.
                        Console.WriteLine("Refused by Dataverse: " + type.FullName + " - " + ex.Detail.Message);
                    }
                }
            }

            private static bool ImplementsIPlugin(System.Type type)
            {
                try
                {
                    return type.GetInterfaces().Any(i => i.FullName == "Microsoft.Xrm.Sdk.IPlugin");
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private static bool IsCodeActivity(System.Type type)
            {
                for (var current = type.BaseType; current != null; current = current.BaseType)
                {
                    if (current.FullName == "System.Activities.CodeActivity") return true;
                }
                return false;
            }

            /// <summary>
            /// Long session (specification, section 20.4): one Update per minute for <paramref name="hours"/> hours,
            /// recording XrmToolBox and host resource usage in a CSV file.
            /// </summary>
            public void Soak(double hours)
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LPD.PocDriver");
                var csv = Path.Combine(folder, $"soak-{DateTime.Now:yyyyMMdd-HHmm}.csv");
                var captures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "MscrmTools", "XrmToolBox", "Settings", "LivePluginDebugger", "Captures");
                File.WriteAllText(csv, "time;xtb_ws_mb;xtb_private_mb;xtb_handles;xtb_threads;host_ws_mb;host_private_mb;host_handles;captures;devtunnel;update" + Environment.NewLine);
                Console.WriteLine("Measurements: " + csv);

                var end = DateTime.Now.AddHours(hours);
                for (var turn = 1; DateTime.Now < end; turn++)
                {
                    string update;
                    try
                    {
                        _service.Update(new Entity("account", TestAccountId()) { ["name"] = $"{TestAccountName} soak {turn}" });
                        update = "ok";
                    }
                    catch (Exception ex)
                    {
                        update = "failed: " + ex.Message.Replace(';', ',').Replace(Environment.NewLine, " ");
                    }

                    var xtb = Sample("XrmToolBox");
                    var host = Sample("LPD.PluginHost");
                    var captureCount = Directory.Exists(captures) ? Directory.GetFiles(captures, "*.lpdcapture").Length : 0;
                    var tunnels = System.Diagnostics.Process.GetProcessesByName("devtunnel").Length;
                    var line = $"{DateTime.Now:HH:mm:ss};{xtb};{host};{captureCount};{tunnels};{update}";
                    File.AppendAllText(csv, line + Environment.NewLine);
                    Console.WriteLine(line);

                    System.Threading.Thread.Sleep(TimeSpan.FromSeconds(60));
                }
            }

            private static string Sample(string processName)
            {
                var process = System.Diagnostics.Process.GetProcessesByName(processName).OrderBy(p => p.StartTime).LastOrDefault();
                if (process == null) return processName == "XrmToolBox" ? ";;;" : ";;";
                using (process)
                {
                    var ws = process.WorkingSet64 / 1048576;
                    var priv = process.PrivateMemorySize64 / 1048576;
                    return processName == "XrmToolBox"
                        ? $"{ws};{priv};{process.HandleCount};{process.Threads.Count}"
                        : $"{ws};{priv};{process.HandleCount}";
                }
            }

            /// <summary>Sends <paramref name="count"/> Updates of the test account, in batches (ExecuteMultiple).</summary>
            public void Burst(int count)
            {
                var id = TestAccountId();
                var started = DateTime.Now;
                for (var done = 0; done < count;)
                {
                    var batch = new ExecuteMultipleRequest
                    {
                        Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = false },
                        Requests = new OrganizationRequestCollection()
                    };
                    for (var i = 0; i < 100 && done < count; i++, done++)
                    {
                        batch.Requests.Add(new UpdateRequest { Target = new Entity("account", id) { ["name"] = $"{TestAccountName} burst {done + 1}/{count}" } });
                    }
                    var response = (ExecuteMultipleResponse)_service.Execute(batch);
                    if (response.IsFaulted) throw new InvalidOperationException("batch failed: " + response.Responses.First(r => r.Fault != null).Fault.Message);
                    Console.WriteLine($"{done}/{count}");
                }
                Console.WriteLine($"{count} Updates sent in {(DateTime.Now - started).TotalSeconds:N0} s.");
            }

            public void CreateAndDelete()
            {
                var id = _service.Create(new Entity("account") { ["name"] = $"{TestAccountName} delete {DateTime.Now:HH:mm:ss}" });
                _service.Delete("account", id);
                Console.WriteLine("Account created, then deleted: " + id);
            }

            private string MainApiName => Prefix + "_LpdMain";

            /// <summary>
            /// Custom API whose main plugin is LPD.DemoPlugins.CustomApiPlugin (local execution tests), with the given
            /// AllowedCustomProcessingStepType (0 None, 1 AsyncOnly, 2 SyncAndAsync). Recreated if it exists.
            /// </summary>
            public void RegisterMainApi(int stepType)
            {
                RemoveMainApi();
                var pluginType = _service.RetrieveMultiple(Query("plugintype", "typename", "LPD.DemoPlugins.CustomApiPlugin")).Entities.FirstOrDefault()
                                 ?? throw new InvalidOperationException("LPD.DemoPlugins.CustomApiPlugin is not registered: run register-demo first.");
                var apiId = _service.Create(new Entity("customapi")
                {
                    ["uniquename"] = MainApiName,
                    ["name"] = MainApiName,
                    ["displayname"] = "LPD Main",
                    ["description"] = "Live Plugin Debugger test Custom API (main plugin)",
                    ["bindingtype"] = new OptionSetValue(0),
                    ["isfunction"] = false,
                    ["allowedcustomprocessingsteptype"] = new OptionSetValue(stepType),
                    ["plugintypeid"] = pluginType.ToEntityReference()
                });
                _service.Create(new Entity("customapirequestparameter")
                {
                    ["customapiid"] = new EntityReference("customapi", apiId),
                    ["uniquename"] = "Input",
                    ["name"] = MainApiName + ".Input",
                    ["displayname"] = "Input",
                    ["type"] = new OptionSetValue(10),
                    ["isoptional"] = false
                });
                _service.Create(new Entity("customapiresponseproperty")
                {
                    ["customapiid"] = new EntityReference("customapi", apiId),
                    ["uniquename"] = "Output",
                    ["name"] = MainApiName + ".Output",
                    ["displayname"] = "Output",
                    ["type"] = new OptionSetValue(10)
                });
                Console.WriteLine($"Custom API {MainApiName}, main plugin LPD.DemoPlugins.CustomApiPlugin, AllowedCustomProcessingStepType {stepType}");
            }

            public void CallMainApi(string input)
            {
                var response = _service.Execute(new OrganizationRequest(MainApiName) { ["Input"] = input });
                Console.WriteLine("Response: " + (response.Results.TryGetValue("Output", out var output) ? output : "(no Output)"));
            }

            /// <summary>Steps registered on the <prefix>_LpdMain message (temporary capture steps, the main operation's own step).</summary>
            public void MainApiSteps()
            {
                var message = _service.RetrieveMultiple(Query("sdkmessage", "name", MainApiName)).Entities.FirstOrDefault();
                if (message == null) { Console.WriteLine("No message " + MainApiName); return; }
                var stepQuery = Query("sdkmessageprocessingstep", "sdkmessageid", message.Id); stepQuery.ColumnSet = new ColumnSet("name", "stage", "mode", "eventhandler", "ishidden", "customizationlevel", "statecode"); var steps = _service.RetrieveMultiple(stepQuery);
                foreach (var step in steps.Entities)
                {
                    Console.WriteLine($"  {step.Id} \"{step.GetAttributeValue<string>("name")}\" stage {step.GetAttributeValue<OptionSetValue>("stage")?.Value} mode {step.GetAttributeValue<OptionSetValue>("mode")?.Value} " +
                                      $"handler {step.GetAttributeValue<EntityReference>("eventhandler")?.LogicalName} hidden {step.GetAttributeValue<BooleanManagedProperty>("ishidden")?.Value} level {step.GetAttributeValue<int>("customizationlevel")}");
                }
            }

            public void RemoveMainApi()
            {
                foreach (var api in _service.RetrieveMultiple(Query("customapi", "uniquename", MainApiName)).Entities)
                {
                    _service.Delete("customapi", api.Id);
                    Console.WriteLine("Deleted Custom API " + MainApiName);
                }
            }

            public void CallApi()
            {
                var request = new OrganizationRequest(ApiName) { ["Input"] = $"Hello {DateTime.Now:HH:mm:ss}" };
                var response = _service.Execute(request);
                Console.WriteLine("Response: " + (response.Results.TryGetValue("Output", out var output) ? output : "(no Output)"));
            }

            public void CreateFlow()
            {
                var referenceName = (Prefix + FlowReferenceSuffix).ToLowerInvariant();
                if (!_service.RetrieveMultiple(Query("connectionreference", "connectionreferencelogicalname", referenceName)).Entities.Any())
                {
                    _service.Create(new Entity("connectionreference")
                    {
                        ["connectionreferencelogicalname"] = referenceName,
                        ["connectionreferencedisplayname"] = "LPD POC Dataverse",
                        ["connectorid"] = "/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps"
                    });
                }
                Console.WriteLine("Connection reference: " + referenceName);

                var existing = _service.RetrieveMultiple(FlowQuery()).Entities.FirstOrDefault();
                if (existing != null)
                {
                    Console.WriteLine("Flow already exists: " + existing.Id);
                    return;
                }

                var id = _service.Create(new Entity("workflow")
                {
                    ["name"] = FlowName,
                    ["category"] = new OptionSetValue(5),     // modern flow (cloud flow)
                    ["type"] = new OptionSetValue(1),         // definition
                    ["primaryentity"] = "none",
                    ["description"] = "Live Plugin Debugger test flow (cloud flow scenario).",
                    ["clientdata"] = FlowDefinition(referenceName, TestAccountId())
                });
                Console.WriteLine($"Flow created (turned off): {id}");
                Console.WriteLine("To turn it on: Power Automate > Solutions > Default Solution > Cloud flows > \"" + FlowName +
                                  "\" > Edit, pick the Dataverse connection, Save, then Turn on.");
            }

            /// <summary>
            /// Creates the trigger contact, on behalf of <paramref name="user"/> if given (impersonation, CallerId):
            /// with "Run as: Modifying user", the flow then runs in that user's context.
            /// </summary>
            public void TriggerFlow(string user = null)
            {
                if (user != null)
                {
                    var found = FindUser(user);
                    _service.CallerId = found.Id;
                    Console.WriteLine($"On behalf of {found.GetAttributeValue<string>("fullname")} ({found.Id})");
                }
                try
                {
                    var id = _service.Create(new Entity("contact") { ["firstname"] = DateTime.Now.ToString("HH:mm:ss"), ["lastname"] = TestAccountName });
                    Console.WriteLine("Contact created: " + id);
                }
                finally
                {
                    _service.CallerId = Guid.Empty;
                }
            }

            /// <summary>Flow state, trigger settings and latest runs (flowrun table, if the environment has it).</summary>
            public void FlowInfo()
            {
                var query = FlowQuery();
                query.ColumnSet = new ColumnSet("statecode", "clientdata", "modifiedon");
                var flowId = Guid.Empty;
                foreach (var flow in _service.RetrieveMultiple(query).Entities)
                {
                    flowId = flow.Id;
                    Console.WriteLine($"Flow {flow.Id} statecode={flow.GetAttributeValue<OptionSetValue>("statecode")?.Value} modified on {flow.GetAttributeValue<DateTime>("modifiedon"):u}");
                    var data = flow.GetAttributeValue<string>("clientdata") ?? string.Empty;
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(data, "\"subscriptionRequest/[^\"]+\"\\s*:\\s*[^,}]+|\"connectionReferenceLogicalName\"\\s*:\\s*\"[^\"]+\"|\"runtimeSource\"\\s*:\\s*\"[^\"]+\""))
                    {
                        Console.WriteLine("  " + m.Value);
                    }
                }

                try
                {
                    var runs = new QueryExpression("flowrun") { ColumnSet = new ColumnSet(true), TopCount = 10 };
                    runs.Criteria.AddCondition("workflow", ConditionOperator.Equal, flowId);
                    runs.AddOrder("createdon", OrderType.Descending);
                    foreach (var run in _service.RetrieveMultiple(runs).Entities)
                    {
                        Console.WriteLine($"  run {run.GetAttributeValue<DateTime?>("starttime"):HH:mm:ss} {run.GetAttributeValue<string>("status")} " +
                                          $"{run.GetAttributeValue<string>("triggertype")} {run.GetAttributeValue<EntityReference>("workflow")?.Name}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  flowrun unreadable: " + ex.Message);
                }
            }

            /// <summary>
            /// Deletes a connection reference created today (by the Power Automate designer for the test flow),
            /// only if no flow still references it.
            /// </summary>
            public void RemoveReference(string logicalName)
            {
                var query = Query("connectionreference", "connectionreferencelogicalname", logicalName, columns: "createdon");
                foreach (var reference in _service.RetrieveMultiple(query).Entities)
                {
                    var created = reference.GetAttributeValue<DateTime>("createdon").ToLocalTime();
                    var users = _service.RetrieveMultiple(Query("workflow", "clientdata", "%" + logicalName + "%", ConditionOperator.Like, "name")).Entities;
                    Console.WriteLine($"{logicalName} created on {created:g}, referenced by {users.Count} flow(s)" +
                                      (users.Count > 0 ? ": " + string.Join(", ", users.Select(w => w.GetAttributeValue<string>("name"))) : ""));
                    if (created.Date != DateTime.Today || users.Count > 0)
                    {
                        Console.WriteLine("Not deleted.");
                        continue;
                    }
                    _service.Delete("connectionreference", reference.Id);
                    Console.WriteLine("Connection reference deleted: " + reference.Id);
                }
            }

            private Entity FindUser(string user)
            {
                var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "domainname") };
                query.Criteria.FilterOperator = LogicalOperator.Or;
                query.Criteria.AddCondition("fullname", ConditionOperator.Equal, user);
                query.Criteria.AddCondition("domainname", ConditionOperator.Equal, user);
                query.Criteria.AddCondition("internalemailaddress", ConditionOperator.Equal, user);
                var local = user.Split('@')[0];
                query.Criteria.AddCondition("domainname", ConditionOperator.Like, "%" + local + "%");
                query.Criteria.AddCondition("internalemailaddress", ConditionOperator.Like, "%" + local + "%");
                query.Criteria.AddCondition("fullname", ConditionOperator.Like, "%" + local + "%");
                var found = _service.RetrieveMultiple(query).Entities;
                if (found.Count > 1)
                {
                    throw new InvalidOperationException("several matching users: " + string.Join(", ",
                        found.Select(u => $"{u.GetAttributeValue<string>("fullname")} <{u.GetAttributeValue<string>("domainname")}>")));
                }
                return found.FirstOrDefault() ?? throw new InvalidOperationException("user not found: " + user);
            }

            public void CheckPrivileges(string user)
            {
                var found = FindUser(user);
                var missing = LPD.Core.Registration.PrivilegeChecker.FindMissing(_service, found.Id);
                Console.WriteLine($"{found.GetAttributeValue<string>("fullname")}: " + (missing == null
                    ? "unable to check"
                    : missing.Count == 0 ? "all session privileges" : "missing " + string.Join(", ", missing)));
            }

            private static QueryExpression FlowQuery()
            {
                var query = Query("workflow", "name", FlowName, columns: "statecode");
                query.Criteria.AddCondition("category", ConditionOperator.Equal, 5);
                return query;
            }

            /// <summary>
            /// Dataverse "row added" trigger on contact (filtered on the name "LPD POC"), "update a row" action
            /// on the test account. Clientdata format of a solution cloud flow.
            /// </summary>
            private static string FlowDefinition(string referenceName, Guid accountId)
            {
                const string api = "/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps";
                return @"{
  ""properties"": {
    ""connectionReferences"": {
      ""shared_commondataserviceforapps"": {
        ""runtimeSource"": ""embedded"",
        ""connection"": { ""connectionReferenceLogicalName"": """ + referenceName + @""" },
        ""api"": { ""name"": ""shared_commondataserviceforapps"" }
      }
    },
    ""definition"": {
      ""$schema"": ""https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#"",
      ""contentVersion"": ""1.0.0.0"",
      ""parameters"": {
        ""$connections"": { ""defaultValue"": {}, ""type"": ""Object"" },
        ""$authentication"": { ""defaultValue"": {}, ""type"": ""SecureObject"" }
      },
      ""triggers"": {
        ""Contact_LPD_POC_ajoute"": {
          ""type"": ""OpenApiConnectionWebhook"",
          ""inputs"": {
            ""host"": { ""connectionName"": ""shared_commondataserviceforapps"", ""operationId"": ""SubscribeWebhookTrigger"", ""apiId"": """ + api + @""" },
            ""parameters"": {
              ""subscriptionRequest/message"": 1,
              ""subscriptionRequest/entityname"": ""contact"",
              ""subscriptionRequest/scope"": 4,
              ""subscriptionRequest/filterexpression"": ""lastname eq '" + TestAccountName + @"'""
            },
            ""authentication"": ""@parameters('$authentication')""
          }
        }
      },
      ""actions"": {
        ""Renommer_le_compte_de_test"": {
          ""runAfter"": {},
          ""type"": ""OpenApiConnection"",
          ""inputs"": {
            ""host"": { ""connectionName"": ""shared_commondataserviceforapps"", ""operationId"": ""UpdateRecord"", ""apiId"": """ + api + @""" },
            ""parameters"": {
              ""entityName"": ""accounts"",
              ""recordId"": """ + accountId + @""",
              ""item/name"": """ + TestAccountName + @" flow @{formatDateTime(utcNow(), 'HH:mm:ss')}""
            },
            ""authentication"": ""@parameters('$authentication')""
          }
        }
      }
    }
  },
  ""schemaVersion"": ""1.0.0.0""
}";
            }

            /// <summary>Dataverse connection references, users and their roles: scenario preparation.</summary>
            public void Inspect()
            {
                var references = new QueryExpression("connectionreference") { ColumnSet = new ColumnSet("connectionreferencelogicalname", "connectorid", "connectionid") };
                foreach (var reference in _service.RetrieveMultiple(references).Entities)
                {
                    Console.WriteLine($"connectionreference {reference.GetAttributeValue<string>("connectionreferencelogicalname")} " +
                                      $"{reference.GetAttributeValue<string>("connectorid")} connection={reference.GetAttributeValue<string>("connectionid") ?? "(none)"}");
                }

                var users = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "domainname", "isdisabled", "accessmode", "applicationid") };
                users.Criteria.AddCondition("isdisabled", ConditionOperator.Equal, false);
                foreach (var user in _service.RetrieveMultiple(users).Entities)
                {
                    var roles = new QueryExpression("role") { ColumnSet = new ColumnSet("name") };
                    roles.AddLink("systemuserroles", "roleid", "roleid").LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, user.Id);
                    var names = string.Join(", ", _service.RetrieveMultiple(roles).Entities.Select(r => r.GetAttributeValue<string>("name")));
                    Console.WriteLine($"user {user.GetAttributeValue<string>("fullname")} <{user.GetAttributeValue<string>("domainname")}> " +
                                      $"accessmode={user.GetAttributeValue<OptionSetValue>("accessmode")?.Value} " +
                                      $"app={(user.GetAttributeValue<Guid?>("applicationid")?.ToString() ?? "-")} roles=[{names}]");
                }
            }

            public void ListTemporary()
            {
                var count = 0;
                foreach (var entity in new[] { "serviceendpoint", "sdkmessageprocessingstep" })
                {
                    var query = Query(entity, "name", "[[]DEBUG-TMP]%", ConditionOperator.Like, "name");
                    foreach (var item in _service.RetrieveMultiple(query).Entities)
                    {
                        Console.WriteLine($"{entity} {item.Id} {item.GetAttributeValue<string>("name")}");
                        count++;
                    }
                }
                Console.WriteLine(count == 0 ? "No [DEBUG-TMP] items." : $"{count} [DEBUG-TMP] item(s).");
            }

            public void Cleanup()
            {
                RemoveFlow();
                RemoveMainApi();
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                    Console.WriteLine("Step deleted: " + step.Id);
                }
                CleanupRest();
            }

            /// <summary>Flow, connection reference and trigger contacts.</summary>
            public void RemoveFlow()
            {
                foreach (var flow in _service.RetrieveMultiple(FlowQuery()).Entities)
                {
                    if (flow.GetAttributeValue<OptionSetValue>("statecode")?.Value != 0)
                    {
                        _service.Update(new Entity("workflow", flow.Id) { ["statecode"] = new OptionSetValue(0), ["statuscode"] = new OptionSetValue(1) });
                    }
                    _service.Delete("workflow", flow.Id);
                    Console.WriteLine("Flow deleted: " + flow.Id);
                }
                foreach (var reference in _service.RetrieveMultiple(Query("connectionreference", "connectionreferencelogicalname", "%" + FlowReferenceSuffix, ConditionOperator.Like)).Entities)
                {
                    _service.Delete("connectionreference", reference.Id);
                    Console.WriteLine("Connection reference deleted: " + reference.Id);
                }
                foreach (var contact in _service.RetrieveMultiple(Query("contact", "lastname", TestAccountName)).Entities)
                {
                    _service.Delete("contact", contact.Id);
                    Console.WriteLine("Contact deleted: " + contact.Id);
                }
            }

            private void CleanupRest()
            {
                foreach (var api in _service.RetrieveMultiple(Query("customapi", "uniquename", ApiName)).Entities)
                {
                    _service.Delete("customapi", api.Id);
                    Console.WriteLine("Custom API deleted: " + ApiName);
                }
                foreach (var account in _service.RetrieveMultiple(Query("account", "name", TestAccountName + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("account", account.Id);
                    Console.WriteLine("Account deleted: " + account.Id);
                }
                foreach (var suffix in new[] { LongTextSuffix, DecimalSuffix })
                {
                    var column = FindColumn(suffix);
                    if (column == null) continue;
                    _service.Execute(new DeleteAttributeRequest { EntityLogicalName = "account", LogicalName = column });
                    Console.WriteLine("Column deleted: " + column);
                }
            }

            private string ApiName => Prefix + ApiSuffix;

            private Entity TestAccount(string label) =>
                new Entity("account", TestAccountId()) { ["name"] = $"{TestAccountName} {label} {DateTime.Now:HH:mm:ss}" };

            private Guid TestAccountId()
            {
                var existing = _service.RetrieveMultiple(Query("account", "name", TestAccountName + "%", ConditionOperator.Like)).Entities.FirstOrDefault();
                return existing?.Id ?? _service.Create(new Entity("account") { ["name"] = TestAccountName });
            }

            private Guid EnsureStep(string name, string pluginTypeName, string messageName, string entity, int stage)
            {
                var existing = _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", name)).Entities.FirstOrDefault();
                if (existing != null) return existing.Id;

                var pluginType = _service.RetrieveMultiple(Query("plugintype", "typename", pluginTypeName)).Entities.FirstOrDefault()
                                 ?? throw new InvalidOperationException($"{pluginTypeName} not found: register LPD.DemoPlugins first.");
                var message = _service.RetrieveMultiple(Query("sdkmessage", "name", messageName)).Entities.Single();

                var step = new Entity("sdkmessageprocessingstep")
                {
                    ["name"] = name,
                    ["eventhandler"] = pluginType.ToEntityReference(),
                    ["sdkmessageid"] = message.ToEntityReference(),
                    ["stage"] = new OptionSetValue(stage),
                    ["mode"] = new OptionSetValue(0),
                    ["rank"] = 1,
                    ["supporteddeployment"] = new OptionSetValue(0)
                };
                if (entity != null)
                {
                    var filter = new QueryExpression("sdkmessagefilter");
                    filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
                    filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, entity);
                    step["sdkmessagefilterid"] = _service.RetrieveMultiple(filter).Entities.Single().ToEntityReference();
                }
                return _service.Create(step);
            }

            private string EnsureColumn(string suffix, string schemaSuffix, string label, AttributeMetadata attribute)
            {
                var existing = FindColumn(suffix);
                if (existing != null) return existing;

                attribute.SchemaName = Prefix + "_" + schemaSuffix;
                attribute.DisplayName = new Label(label, 1036);
                attribute.RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None);
                _service.Execute(new CreateAttributeRequest { EntityName = "account", Attribute = attribute });
                return attribute.SchemaName.ToLowerInvariant();
            }

            private string RequireColumn(string suffix) =>
                FindColumn(suffix) ?? throw new InvalidOperationException("test columns missing: run \"setup\" first.");

            private string FindColumn(string suffix) =>
                Attributes("account").Select(a => a.LogicalName).FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

            private int FirstOption(string entity, string column) =>
                Attributes(entity).OfType<PicklistAttributeMetadata>().Single(a => a.LogicalName == column).OptionSet.Options.First().Value.Value;

            private AttributeMetadata[] Attributes(string entity) =>
                ((RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest { LogicalName = entity, EntityFilters = EntityFilters.Attributes }))
                .EntityMetadata.Attributes;

            /// <summary>Registers (or updates) a signed plugin assembly and creates its plugin types and workflow activities.</summary>
            public void RegisterAssembly(string path)
            {
                var file = Path.GetFullPath(path);
                var name = System.Reflection.AssemblyName.GetAssemblyName(file);
                if (!_service.RetrieveMultiple(Query("pluginassembly", "name", name.Name)).Entities.Any())
                {
                    _service.Create(new Entity("pluginassembly")
                    {
                        ["name"] = name.Name,
                        ["content"] = Convert.ToBase64String(File.ReadAllBytes(file)),
                        ["version"] = name.Version.ToString(),
                        ["culture"] = "neutral",
                        ["publickeytoken"] = BitConverter.ToString(name.GetPublicKeyToken()).Replace("-", "").ToLowerInvariant(),
                        ["isolationmode"] = new OptionSetValue(2), // sandbox
                        ["sourcetype"] = new OptionSetValue(0)     // database
                    });
                    Console.WriteLine($"Assembly {name.Name} {name.Version} registered.");
                }
                UpdateAssembly(file);
            }

            /// <summary>
            /// Registers (or updates) a plugin package: Dataverse extracts its assemblies and creates their plugin types.
            /// The unique name is the publisher prefix of the default solution followed by the package id.
            /// </summary>
            public void RegisterPackage(string path)
            {
                var file = Path.GetFullPath(path);
                string id, version;
                using (var zip = System.IO.Compression.ZipFile.OpenRead(file))
                using (var stream = zip.Entries.First(e => !e.FullName.Contains("/") && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).Open())
                {
                    var metadata = System.Xml.Linq.XDocument.Load(stream).Root.Elements().First(e => e.Name.LocalName == "metadata");
                    id = metadata.Elements().First(e => e.Name.LocalName == "id").Value;
                    version = metadata.Elements().First(e => e.Name.LocalName == "version").Value;
                }

                var uniqueName = Prefix + "_" + id;
                var content = Convert.ToBase64String(File.ReadAllBytes(file));
                var existing = _service.RetrieveMultiple(Query("pluginpackage", "uniquename", uniqueName)).Entities.FirstOrDefault();
                if (existing == null)
                {
                    _service.Create(new Entity("pluginpackage") { ["name"] = uniqueName, ["uniquename"] = uniqueName, ["version"] = version, ["content"] = content });
                    Console.WriteLine($"Plugin package {uniqueName} {version} registered.");
                }
                else
                {
                    _service.Update(new Entity("pluginpackage", existing.Id) { ["version"] = version, ["content"] = content });
                    Console.WriteLine($"Plugin package {uniqueName} {version} updated.");
                }

                var package = _service.RetrieveMultiple(Query("pluginpackage", "uniquename", uniqueName)).Entities.Single();
                foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "packageid", package.Id, columns: "name")).Entities)
                {
                    var types = _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id, columns: "typename")).Entities;
                    Console.WriteLine($"  assembly {assembly.GetAttributeValue<string>("name")}: {string.Join(", ", types.Select(t => t.GetAttributeValue<string>("typename")))}");
                }
            }

            /// <summary>
            /// Step "LPD POC: <class> <message> <table>" (removed by remove-demo and cleanup): stage 20 / 40, mode 0 sync / 1 async,
            /// optional filtering attributes and configurations (the secure one in its own table).
            /// </summary>
            public void AddStep(string typeName, string messageName, string entity, int stage, int mode, string filtering, string unsecure, string secure)
            {
                var name = $"{StepPrefix}{typeName.Split('.').Last()} {messageName} {entity}";
                foreach (var old in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", name)).Entities) _service.Delete("sdkmessageprocessingstep", old.Id);

                var pluginType = _service.RetrieveMultiple(Query("plugintype", "typename", typeName)).Entities.FirstOrDefault()
                                 ?? throw new InvalidOperationException($"{typeName} is not registered.");
                var message = _service.RetrieveMultiple(Query("sdkmessage", "name", messageName)).Entities.Single();
                var step = new Entity("sdkmessageprocessingstep")
                {
                    ["name"] = name,
                    ["eventhandler"] = pluginType.ToEntityReference(),
                    ["sdkmessageid"] = message.ToEntityReference(),
                    ["stage"] = new OptionSetValue(stage),
                    ["mode"] = new OptionSetValue(mode),
                    ["rank"] = 1,
                    ["supporteddeployment"] = new OptionSetValue(0),
                    ["asyncautodelete"] = mode == 1
                };
                if (entity != "none")
                {
                    var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
                    filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
                    filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, entity);
                    step["sdkmessagefilterid"] = _service.RetrieveMultiple(filter).Entities.Single().ToEntityReference();
                }
                if (!string.IsNullOrEmpty(filtering) && filtering != "-") step["filteringattributes"] = filtering;
                if (!string.IsNullOrEmpty(unsecure) && unsecure != "-") step["configuration"] = unsecure;
                if (!string.IsNullOrEmpty(secure) && secure != "-")
                {
                    var secureId = _service.Create(new Entity("sdkmessageprocessingstepsecureconfig") { ["secureconfig"] = secure });
                    step["sdkmessageprocessingstepsecureconfigid"] = new EntityReference("sdkmessageprocessingstepsecureconfig", secureId);
                }
                Console.WriteLine($"Step \"{name}\": {_service.Create(step)}");
            }

            /// <summary>Deletes the sample assemblies and plugin packages (their "LPD POC:" steps first).</summary>
            public void RemoveSamples()
            {
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                }
                foreach (var assemblyName in new[] { "DevToolkitPlugin", "LPD.PluginSamples", "MergedPlugin" }) RemoveAssembly(assemblyName);
                foreach (var id in new[] { "PacTemplatePlugin", "PackagePlugin" })
                {
                    foreach (var package in _service.RetrieveMultiple(Query("pluginpackage", "uniquename", Prefix + "_" + id)).Entities)
                    {
                        _service.Delete("pluginpackage", package.Id);
                        Console.WriteLine("Deleted plugin package " + Prefix + "_" + id);
                    }
                }
            }

            /// <summary>Deletes a registered assembly and its plugin types (their steps must be deleted first).</summary>
            public void RemoveAssembly(string assemblyName)
            {
                foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "name", assemblyName)).Entities)
                {
                    foreach (var type in _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id)).Entities) _service.Delete("plugintype", type.Id);
                    _service.Delete("pluginassembly", assembly.Id);
                    Console.WriteLine("Deleted assembly " + assemblyName);
                }
            }

            private string DefaultPublisherPrefix()
            {
                var solution = _service.RetrieveMultiple(Query("solution", "uniquename", "Default", columns: "publisherid")).Entities.Single();
                var publisher = solution.GetAttributeValue<EntityReference>("publisherid");
                return _service.Retrieve("publisher", publisher.Id, new ColumnSet("customizationprefix")).GetAttributeValue<string>("customizationprefix");
            }

            private static QueryExpression Query(string entity, string attribute, object value,
                ConditionOperator op = ConditionOperator.Equal, string columns = null)
            {
                var query = new QueryExpression(entity) { ColumnSet = columns == null ? new ColumnSet(false) : new ColumnSet(columns.Split(',')) };
                query.Criteria.AddCondition(attribute, op, value);
                return query;
            }

            private static string FillerText(int length)
            {
                var text = new System.Text.StringBuilder(length + 100);
                for (var line = 1; text.Length < length; line++)
                {
                    text.Append($"Line {line:D6} - Live Plugin Debugger filler text. ");
                }
                return text.ToString(0, length);
            }
        }
    }
}
