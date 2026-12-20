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
    /// Pilote de la preuve de concept : déclenche, depuis la ligne de commande, les opérations qu'une session du
    /// Live Plugin Debugger doit intercepter (scénarios de test de bout en bout). À n'utiliser que sur un environnement
    /// de développement : il crée des colonnes, des enregistrements, des steps et une Custom API de test.
    /// Les plugins de démonstration (samples/LPD.DemoPlugins) doivent être enregistrés au préalable.
    /// </summary>
    internal static class Program
    {
        private const string Usage = @"Usage : LPD.PocDriver <url de l'environnement> <commande>

  setup         Colonnes de test sur account (texte long, décimal) et compte de test « LPD POC »
  update-name   Update du compte de test : nom seul
  update-big    Update : nom + texte de 300 000 caractères (contexte d'environ 600 Ko)
  update-max    Update : nom + texte de 1 048 576 caractères (environ 2 Mo)
  update-crash  Update : nom contenant « CRASH » (AccountPreUpdatePlugin lève une NullReferenceException)
  update-types  Update : nom + entier, double, décimal, montant, booléen, choix, date
  register      Step Delete account (SharedVariablesPlugin, PreOperation, PreImage) et Custom API
                <préfixe>_LpdEcho avec un step CustomApiPlugin (PostOperation) ;
                step Update account InfiniteLoopPlugin (PostOperation) si la classe est enregistrée
  delete        Crée un compte temporaire puis le supprime
  update-assembly <dll>
                Met à jour l'assembly enregistrée et crée les types de plugin manquants
  burst <n>     Envoie n Update du compte de test (lots de 100)
  soak <heures> Un Update par minute et relevé mémoire / handles de XrmToolBox et de l'hôte (CSV)
  call-api      Appelle la Custom API <préfixe>_LpdEcho
  create-flow   Cloud flow « LPD POC flow » (créé désactivé) : à la création d'un contact nommé « LPD POC »,
                renomme le compte de test. À activer dans Power Automate (connexion Dataverse à choisir)
  flow-trigger [utilisateur]
                Crée le contact « LPD POC » qui déclenche le flow, au nom de l'utilisateur si précisé
                (nom complet, domaine ou e-mail ; emprunt d'identité)
  remove-flow   Supprime le flow, sa référence de connexion et les contacts déclencheurs
  check-privileges <nom ou domaine>
                Privilèges de session manquants pour un utilisateur (PrivilegeChecker de l'outil)
  inspect       Références de connexion, utilisateurs actifs et leurs rôles
  cleanup       Supprime tout ce que setup, register et create-flow ont créé
  list-temp     Liste les webhooks et steps [DEBUG-TMP] laissés dans l'environnement
  register-demo <dll>
                Environnement neuf : enregistre LPD.DemoPlugins et le step « LPD POC: Update account »
  remove-demo   Supprime les steps « LPD POC: » et l'assembly LPD.DemoPlugins
  app-user <application id> <rôle>
                Utilisateur d'application (deuxième développeur) avec ce seul rôle, créé s'il manque
  remove-app-user <application id>
                Retire ses rôles et le désactive

Connexion : fenêtre de connexion Microsoft (OAuth), jeton gardé dans %LOCALAPPDATA%\LPD.PocDriver.";

        private const string TestAccountName = "LPD POC";
        private const string StepPrefix = "LPD POC: ";
        private const string LongTextSuffix = "_lpdtextelong";
        private const string DecimalSuffix = "_lpddecimal";
        private const string ApiSuffix = "_LpdEcho";
        private const string FlowName = "LPD POC flow";
        private const string FlowReferenceSuffix = "_lpdpocdataverse";

        private static int Main(string[] args)
        {
            if (args.Length < 2 || args.Length > 4)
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
                Console.WriteLine("Échec : " + ex.Message);
                return 1;
            }
        }

        private static CrmServiceClient Connect(string url)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LPD.PocDriver");
            Directory.CreateDirectory(folder);

            // Application cliente et URI de redirection publiés par Microsoft pour les exemples du SDK.
            var connection = $"AuthType=OAuth;Url={url};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;" +
                             "RedirectUri=app://58145B91-0C36-4500-8554-080854F2AC97;LoginPrompt=Auto;" +
                             $"TokenCacheStorePath={Path.Combine(folder, "token.cache")}";
            var service = new CrmServiceClient(connection);
            if (!service.IsReady) throw new InvalidOperationException("connexion impossible : " + service.LastCrmError);

            Console.WriteLine($"Connecté à {service.ConnectedOrgFriendlyName} : {service.OAuthUserId}");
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
                Console.WriteLine("Colonne texte long : " + EnsureColumn(LongTextSuffix, "LpdTexteLong", "Texte long LPD",
                    new MemoAttributeMetadata { Format = StringFormat.TextArea, MaxLength = 1048576 }));
                Console.WriteLine("Colonne décimale : " + EnsureColumn(DecimalSuffix, "LpdDecimal", "Décimal LPD",
                    new DecimalAttributeMetadata { Precision = 2, MinValue = -1000000m, MaxValue = 1000000m }));
                Console.WriteLine("Compte de test : " + TestAccountId());
            }

            /// <summary>Update du compte de test ; au nom de <paramref name="user"/> si précisé (emprunt d'identité, comme une intégration).</summary>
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
                Console.WriteLine($"Update envoyé : {account["name"]}" + (user != null ? " au nom de " + user : ""));
            }

            /// <summary>Nom contenant « CRASH » : AccountPreUpdatePlugin lève une NullReferenceException (dans l'hôte local seulement si le serveur a l'ancienne version).</summary>
            public void UpdateCrash()
            {
                var account = TestAccount("CRASH");
                try
                {
                    _service.Update(account);
                    Console.WriteLine($"Update envoyé : {account["name"]}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Update refusé par le serveur (plugin à jour sur le serveur) : {ex.Message}");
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
                Console.WriteLine($"Update envoyé : {account["name"]}");
            }

            public void Register()
            {
                // Delete account, PreOperation synchrone, avec PreImage.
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
                Console.WriteLine("Step Delete account : " + deleteStep);

                // Custom API globale, entrée Input et sortie Output (chaînes), steps autorisés (synchrones et asynchrones).
                var api = ApiName;
                if (!_service.RetrieveMultiple(Query("customapi", "uniquename", api)).Entities.Any())
                {
                    var apiId = _service.Create(new Entity("customapi")
                    {
                        ["uniquename"] = api,
                        ["name"] = api,
                        ["displayname"] = "LPD Echo",
                        ["description"] = "Custom API de test du Live Plugin Debugger",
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
                        ["description"] = "Texte renvoyé dans Output",
                        ["type"] = new OptionSetValue(10),
                        ["isoptional"] = true
                    });
                    _service.Create(new Entity("customapiresponseproperty")
                    {
                        ["customapiid"] = new EntityReference("customapi", apiId),
                        ["uniquename"] = "Output",
                        ["name"] = api + ".Output",
                        ["displayname"] = "Output",
                        ["description"] = "Réponse du plugin",
                        ["type"] = new OptionSetValue(10)
                    });
                }
                Console.WriteLine("Custom API : " + api);
                Console.WriteLine("Step Custom API : " + EnsureStep(StepPrefix + api, "LPD.DemoPlugins.CustomApiPlugin", api, null, 40));

                // Lectures répétées et ColumnSet(true) : onglets Appels et Frise.
                Console.WriteLine("Step lectures : " + EnsureStep(StepPrefix + "Update account retrieve loop", "LPD.DemoPlugins.RetrieveLoopPlugin", "Update", "account", 40));

                // Boucle sans fin dans l'hôte local (§ 20.4) ; seulement si l'assembly enregistrée contient la classe.
                if (_service.RetrieveMultiple(Query("plugintype", "typename", "LPD.DemoPlugins.InfiniteLoopPlugin")).Entities.Any())
                {
                    Console.WriteLine("Step boucle : " + EnsureStep(StepPrefix + "Update account loop", "LPD.DemoPlugins.InfiniteLoopPlugin", "Update", "account", 40));
                }
                else
                {
                    Console.WriteLine("InfiniteLoopPlugin absent de l'assembly enregistrée : lancer « update-assembly » puis « register ».");
                }
            }

            /// <summary>
            /// Environnement neuf : enregistre l'assembly de démo (sandbox, base de données) et le step
            /// « LPD POC: Update account » (AccountPreUpdatePlugin, PreOperation, PreImage name), comme le Plugin Registration Tool.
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
                        ["sourcetype"] = new OptionSetValue(0)     // base de données
                    });
                    Console.WriteLine($"Assembly {name.Name} {name.Version} enregistrée.");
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
                Console.WriteLine("Step Update account : " + step);
            }

            /// <summary>Supprime les steps « LPD POC: », les types de plugin et l'assembly LPD.DemoPlugins.</summary>
            public void RemoveDemo()
            {
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                    Console.WriteLine("Step supprimé : " + step.Id);
                }
                foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "name", "LPD.DemoPlugins")).Entities)
                {
                    foreach (var type in _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id)).Entities)
                    {
                        _service.Delete("plugintype", type.Id);
                    }
                    _service.Delete("pluginassembly", assembly.Id);
                    Console.WriteLine("Assembly LPD.DemoPlugins supprimée.");
                }
            }

            /// <summary>
            /// Utilisateur d'application (deuxième développeur sans licence) : créé s'il manque, rôles remplacés par
            /// <paramref name="roleName"/> (« System Administrator », « Basic User »…, nom affiché dans l'environnement).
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
                Console.WriteLine((user == null ? "Utilisateur d'application créé : " : "Utilisateur d'application : ") + userId);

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
                           ?? throw new InvalidOperationException("rôle introuvable : " + roleName);
                _service.Associate("systemuser", userId, new Relationship("systemuserroles_association"),
                    new EntityReferenceCollection { role.ToEntityReference() });
                Console.WriteLine("Rôle : " + roleName);
            }

            /// <summary>Retire les rôles de l'utilisateur d'application et le désactive (un utilisateur ne se supprime pas).</summary>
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
                    Console.WriteLine("Utilisateur d'application désactivé, sans rôle : " + user.Id);
                }
            }

            /// <summary>
            /// Met à jour le contenu de l'assembly enregistrée (même nom, même clé) et crée les types de plugin
            /// qui manquent, comme le Plugin Registration Tool.
            /// </summary>
            public void UpdateAssembly(string path)
            {
                var file = Path.GetFullPath(path);
                var name = System.Reflection.AssemblyName.GetAssemblyName(file);
                var registered = _service.RetrieveMultiple(Query("pluginassembly", "name", name.Name)).Entities.SingleOrDefault()
                                 ?? throw new InvalidOperationException($"assembly {name.Name} non enregistrée : l'enregistrer d'abord avec le Plugin Registration Tool.");

                _service.Update(new Entity("pluginassembly", registered.Id)
                {
                    ["content"] = Convert.ToBase64String(File.ReadAllBytes(file)),
                    ["version"] = name.Version.ToString()
                });
                Console.WriteLine($"Assembly {name.Name} {name.Version} mise à jour.");

                var types = System.Reflection.Assembly.LoadFrom(file).GetTypes()
                    .Where(t => t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
                foreach (var type in types)
                {
                    if (_service.RetrieveMultiple(Query("plugintype", "typename", type.FullName)).Entities.Any()) continue;
                    _service.Create(new Entity("plugintype")
                    {
                        ["pluginassemblyid"] = registered.ToEntityReference(),
                        ["typename"] = type.FullName,
                        ["name"] = type.FullName,
                        ["friendlyname"] = Guid.NewGuid().ToString()
                    });
                    Console.WriteLine("Type de plugin créé : " + type.FullName);
                }
            }

            /// <summary>
            /// Session longue (spécification, section 20.4) : un Update par minute pendant <paramref name="hours"/> heures,
            /// et relevé des ressources de XrmToolBox et de l'hôte dans un fichier CSV.
            /// </summary>
            public void Soak(double hours)
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LPD.PocDriver");
                var csv = Path.Combine(folder, $"soak-{DateTime.Now:yyyyMMdd-HHmm}.csv");
                var captures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "MscrmTools", "XrmToolBox", "Settings", "LivePluginDebugger", "Captures");
                File.WriteAllText(csv, "time;xtb_ws_mb;xtb_private_mb;xtb_handles;xtb_threads;host_ws_mb;host_private_mb;host_handles;captures;devtunnel;update" + Environment.NewLine);
                Console.WriteLine("Relevés : " + csv);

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
                        update = "échec : " + ex.Message.Replace(';', ',').Replace(Environment.NewLine, " ");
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

            /// <summary>Envoie <paramref name="count"/> Update du compte de test, par lots (ExecuteMultiple).</summary>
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
                    if (response.IsFaulted) throw new InvalidOperationException("lot en échec : " + response.Responses.First(r => r.Fault != null).Fault.Message);
                    Console.WriteLine($"{done}/{count}");
                }
                Console.WriteLine($"{count} Update envoyés en {(DateTime.Now - started).TotalSeconds:N0} s.");
            }

            public void CreateAndDelete()
            {
                var id = _service.Create(new Entity("account") { ["name"] = $"{TestAccountName} delete {DateTime.Now:HH:mm:ss}" });
                _service.Delete("account", id);
                Console.WriteLine("Compte créé puis supprimé : " + id);
            }

            public void CallApi()
            {
                var request = new OrganizationRequest(ApiName) { ["Input"] = $"Bonjour {DateTime.Now:HH:mm:ss}" };
                var response = _service.Execute(request);
                Console.WriteLine("Réponse : " + (response.Results.TryGetValue("Output", out var output) ? output : "(pas de Output)"));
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
                Console.WriteLine("Référence de connexion : " + referenceName);

                var existing = _service.RetrieveMultiple(FlowQuery()).Entities.FirstOrDefault();
                if (existing != null)
                {
                    Console.WriteLine("Flow déjà présent : " + existing.Id);
                    return;
                }

                var id = _service.Create(new Entity("workflow")
                {
                    ["name"] = FlowName,
                    ["category"] = new OptionSetValue(5),     // flow moderne (cloud flow)
                    ["type"] = new OptionSetValue(1),         // définition
                    ["primaryentity"] = "none",
                    ["description"] = "Flow de test du Live Plugin Debugger (scénario cloud flow).",
                    ["clientdata"] = FlowDefinition(referenceName, TestAccountId())
                });
                Console.WriteLine($"Flow créé (désactivé) : {id}");
                Console.WriteLine("À activer : Power Automate > Solutions > Solution par défaut > Flux de cloud > « " + FlowName +
                                  " » > Modifier, choisir la connexion Dataverse, Enregistrer, puis Activer.");
            }

            /// <summary>
            /// Crée le contact déclencheur, au nom de <paramref name="user"/> si précisé (emprunt d'identité, CallerId) :
            /// avec « Exécuter en tant que : utilisateur qui modifie », le flow agit alors dans le contexte de cet utilisateur.
            /// </summary>
            public void TriggerFlow(string user = null)
            {
                if (user != null)
                {
                    var found = FindUser(user);
                    _service.CallerId = found.Id;
                    Console.WriteLine($"Au nom de {found.GetAttributeValue<string>("fullname")} ({found.Id})");
                }
                try
                {
                    var id = _service.Create(new Entity("contact") { ["firstname"] = DateTime.Now.ToString("HH:mm:ss"), ["lastname"] = TestAccountName });
                    Console.WriteLine("Contact créé : " + id);
                }
                finally
                {
                    _service.CallerId = Guid.Empty;
                }
            }

            /// <summary>État du flow, réglages du déclencheur et dernières exécutions (table flowrun, si l'environnement l'a).</summary>
            public void FlowInfo()
            {
                var query = FlowQuery();
                query.ColumnSet = new ColumnSet("statecode", "clientdata", "modifiedon");
                var flowId = Guid.Empty;
                foreach (var flow in _service.RetrieveMultiple(query).Entities)
                {
                    flowId = flow.Id;
                    Console.WriteLine($"Flow {flow.Id} statecode={flow.GetAttributeValue<OptionSetValue>("statecode")?.Value} modifié le {flow.GetAttributeValue<DateTime>("modifiedon"):u}");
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
                    Console.WriteLine("  flowrun illisible : " + ex.Message);
                }
            }

            /// <summary>
            /// Supprime une référence de connexion créée aujourd'hui (par le concepteur Power Automate pour le flow de test),
            /// seulement si aucun flow ne la cite encore.
            /// </summary>
            public void RemoveReference(string logicalName)
            {
                var query = Query("connectionreference", "connectionreferencelogicalname", logicalName, columns: "createdon");
                foreach (var reference in _service.RetrieveMultiple(query).Entities)
                {
                    var created = reference.GetAttributeValue<DateTime>("createdon").ToLocalTime();
                    var users = _service.RetrieveMultiple(Query("workflow", "clientdata", "%" + logicalName + "%", ConditionOperator.Like, "name")).Entities;
                    Console.WriteLine($"{logicalName} créée le {created:g}, citée par {users.Count} flow(s)" +
                                      (users.Count > 0 ? " : " + string.Join(", ", users.Select(w => w.GetAttributeValue<string>("name"))) : ""));
                    if (created.Date != DateTime.Today || users.Count > 0)
                    {
                        Console.WriteLine("Non supprimée.");
                        continue;
                    }
                    _service.Delete("connectionreference", reference.Id);
                    Console.WriteLine("Référence de connexion supprimée : " + reference.Id);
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
                    throw new InvalidOperationException("plusieurs utilisateurs : " + string.Join(", ",
                        found.Select(u => $"{u.GetAttributeValue<string>("fullname")} <{u.GetAttributeValue<string>("domainname")}>")));
                }
                return found.FirstOrDefault() ?? throw new InvalidOperationException("utilisateur introuvable : " + user);
            }

            public void CheckPrivileges(string user)
            {
                var found = FindUser(user);
                var missing = LPD.Core.Registration.PrivilegeChecker.FindMissing(_service, found.Id);
                Console.WriteLine($"{found.GetAttributeValue<string>("fullname")} : " + (missing == null
                    ? "vérification impossible"
                    : missing.Count == 0 ? "tous les privilèges de session" : "manquent " + string.Join(", ", missing)));
            }

            private static QueryExpression FlowQuery()
            {
                var query = Query("workflow", "name", FlowName, columns: "statecode");
                query.Criteria.AddCondition("category", ConditionOperator.Equal, 5);
                return query;
            }

            /// <summary>
            /// Déclencheur Dataverse « ligne ajoutée » sur contact (filtré sur le nom « LPD POC »), action « mettre à jour
            /// une ligne » sur le compte de test. Format clientdata d'un cloud flow de solution.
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

            /// <summary>Références de connexion Dataverse, utilisateurs et leurs rôles : préparation des scénarios.</summary>
            public void Inspect()
            {
                var references = new QueryExpression("connectionreference") { ColumnSet = new ColumnSet("connectionreferencelogicalname", "connectorid", "connectionid") };
                foreach (var reference in _service.RetrieveMultiple(references).Entities)
                {
                    Console.WriteLine($"connectionreference {reference.GetAttributeValue<string>("connectionreferencelogicalname")} " +
                                      $"{reference.GetAttributeValue<string>("connectorid")} connection={reference.GetAttributeValue<string>("connectionid") ?? "(aucune)"}");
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
                Console.WriteLine(count == 0 ? "Aucun élément [DEBUG-TMP]." : $"{count} élément(s) [DEBUG-TMP].");
            }

            public void Cleanup()
            {
                RemoveFlow();
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                    Console.WriteLine("Step supprimé : " + step.Id);
                }
                CleanupRest();
            }

            /// <summary>Flow, référence de connexion et contacts déclencheurs.</summary>
            public void RemoveFlow()
            {
                foreach (var flow in _service.RetrieveMultiple(FlowQuery()).Entities)
                {
                    if (flow.GetAttributeValue<OptionSetValue>("statecode")?.Value != 0)
                    {
                        _service.Update(new Entity("workflow", flow.Id) { ["statecode"] = new OptionSetValue(0), ["statuscode"] = new OptionSetValue(1) });
                    }
                    _service.Delete("workflow", flow.Id);
                    Console.WriteLine("Flow supprimé : " + flow.Id);
                }
                foreach (var reference in _service.RetrieveMultiple(Query("connectionreference", "connectionreferencelogicalname", "%" + FlowReferenceSuffix, ConditionOperator.Like)).Entities)
                {
                    _service.Delete("connectionreference", reference.Id);
                    Console.WriteLine("Référence de connexion supprimée : " + reference.Id);
                }
                foreach (var contact in _service.RetrieveMultiple(Query("contact", "lastname", TestAccountName)).Entities)
                {
                    _service.Delete("contact", contact.Id);
                    Console.WriteLine("Contact supprimé : " + contact.Id);
                }
            }

            private void CleanupRest()
            {
                foreach (var api in _service.RetrieveMultiple(Query("customapi", "uniquename", ApiName)).Entities)
                {
                    _service.Delete("customapi", api.Id);
                    Console.WriteLine("Custom API supprimée : " + ApiName);
                }
                foreach (var account in _service.RetrieveMultiple(Query("account", "name", TestAccountName + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("account", account.Id);
                    Console.WriteLine("Compte supprimé : " + account.Id);
                }
                foreach (var suffix in new[] { LongTextSuffix, DecimalSuffix })
                {
                    var column = FindColumn(suffix);
                    if (column == null) continue;
                    _service.Execute(new DeleteAttributeRequest { EntityLogicalName = "account", LogicalName = column });
                    Console.WriteLine("Colonne supprimée : " + column);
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
                                 ?? throw new InvalidOperationException($"{pluginTypeName} introuvable : enregistrer d'abord LPD.DemoPlugins.");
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
                FindColumn(suffix) ?? throw new InvalidOperationException("colonnes de test absentes : lancer d'abord « setup ».");

            private string FindColumn(string suffix) =>
                Attributes("account").Select(a => a.LogicalName).FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

            private int FirstOption(string entity, string column) =>
                Attributes(entity).OfType<PicklistAttributeMetadata>().Single(a => a.LogicalName == column).OptionSet.Options.First().Value.Value;

            private AttributeMetadata[] Attributes(string entity) =>
                ((RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest { LogicalName = entity, EntityFilters = EntityFilters.Attributes }))
                .EntityMetadata.Attributes;

            private string DefaultPublisherPrefix()
            {
                var solution = _service.RetrieveMultiple(Query("solution", "uniquename", "Default", columns: "publisherid")).Entities.Single();
                var publisher = solution.GetAttributeValue<EntityReference>("publisherid");
                return _service.Retrieve("publisher", publisher.Id, new ColumnSet("customizationprefix")).GetAttributeValue<string>("customizationprefix");
            }

            private static QueryExpression Query(string entity, string attribute, object value,
                ConditionOperator op = ConditionOperator.Equal, string columns = null)
            {
                var query = new QueryExpression(entity) { ColumnSet = columns == null ? new ColumnSet(false) : new ColumnSet(columns) };
                query.Criteria.AddCondition(attribute, op, value);
                return query;
            }

            private static string FillerText(int length)
            {
                var text = new System.Text.StringBuilder(length + 100);
                for (var line = 1; text.Length < length; line++)
                {
                    text.Append($"Ligne {line:D6} - texte de remplissage du Live Plugin Debugger. ");
                }
                return text.ToString(0, length);
            }
        }
    }
}
