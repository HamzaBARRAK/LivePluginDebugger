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
    /// Live Plugin Debugger doit intercepter (STATUS.md, « Prochaine étape »). À n'utiliser que sur un environnement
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
  update-types  Update : nom + entier, double, décimal, montant, booléen, choix, date
  register      Step Delete account (SharedVariablesPlugin, PreOperation, PreImage) et Custom API
                <préfixe>_LpdEcho avec un step CustomApiPlugin (PostOperation)
  delete        Crée un compte temporaire puis le supprime
  call-api      Appelle la Custom API <préfixe>_LpdEcho
  cleanup       Supprime tout ce que setup et register ont créé
  list-temp     Liste les webhooks et steps [DEBUG-TMP] laissés dans l'environnement

Connexion : fenêtre de connexion Microsoft (OAuth), jeton gardé dans %LOCALAPPDATA%\LPD.PocDriver.";

        private const string TestAccountName = "LPD POC";
        private const string StepPrefix = "LPD POC: ";
        private const string LongTextSuffix = "_lpdtextelong";
        private const string DecimalSuffix = "_lpddecimal";
        private const string ApiSuffix = "_LpdEcho";

        private static int Main(string[] args)
        {
            if (args.Length != 2)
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
                    case "update-name": driver.Update(null); break;
                    case "update-big": driver.Update(300000); break;
                    case "update-max": driver.Update(1048576); break;
                    case "update-types": driver.UpdateTypes(); break;
                    case "register": driver.Register(); break;
                    case "delete": driver.CreateAndDelete(); break;
                    case "call-api": driver.CallApi(); break;
                    case "cleanup": driver.Cleanup(); break;
                    case "list-temp": driver.ListTemporary(); break;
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

            public void Update(int? textLength)
            {
                var account = TestAccount("update " + (textLength?.ToString() ?? "name"));
                if (textLength.HasValue) account[RequireColumn(LongTextSuffix)] = FillerText(textLength.Value);
                _service.Update(account);
                Console.WriteLine($"Update envoyé : {account["name"]}");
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
                foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", ConditionOperator.Like)).Entities)
                {
                    _service.Delete("sdkmessageprocessingstep", step.Id);
                    Console.WriteLine("Step supprimé : " + step.Id);
                }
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
