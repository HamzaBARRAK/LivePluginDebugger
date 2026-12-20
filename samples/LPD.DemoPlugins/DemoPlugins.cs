using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.DemoPlugins
{
    /// <summary>
    /// Plugins de démonstration couvrant les scénarios de test de la spécification (section 20.2).
    /// À enregistrer dans un environnement de développement avec le Plugin Registration Tool.
    /// </summary>
    public abstract class PluginBase : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            tracing.Trace("{0} : {1} {2} (stage {3}, depth {4})", GetType().Name, context.MessageName, context.PrimaryEntityName, context.Stage, context.Depth);
            Run(context, service, tracing);
        }

        protected abstract void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing);

        protected static Entity Target(IPluginExecutionContext context) =>
            context.InputParameters.TryGetValue("Target", out var target) ? target as Entity : null;
    }

    /// <summary>Update account, PreOperation : modifie la Target.</summary>
    public sealed class AccountPreUpdatePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var target = Target(context);
            if (target == null) return;

            if (target.Contains("name"))
            {
                var name = target.GetAttributeValue<string>("name") ?? string.Empty;
                if (name.IndexOf("CRASH", StringComparison.OrdinalIgnoreCase) >= 0) ThrowUnexpected(context);
                target["description"] = $"Nom modifié le {DateTime.UtcNow:u} : {name}";
                tracing.Trace("Description renseignée à partir du nom « {0} ».", name);
            }
        }

        /// <summary>Erreur technique (non métier) volontaire, pour la pile d'appels de l'outil (section 9.5).</summary>
        private static void ThrowUnexpected(IPluginExecutionContext context)
        {
            Entity missing = context.PostEntityImages.Contains("absente") ? context.PostEntityImages["absente"] : null;
            missing.Attributes.Clear();
        }
    }

    /// <summary>Exception métier : bloque l'opération quand le nom contient « BLOCK ».</summary>
    public sealed class BusinessRulePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var name = Target(context)?.GetAttributeValue<string>("name");
            if (name != null && name.IndexOf("BLOCK", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidPluginExecutionException("Le nom ne peut pas contenir « BLOCK ».");
            }
        }
    }

    /// <summary>Create contact, PostOperation : crée une tâche liée.</summary>
    public sealed class ContactPostCreatePlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var task = new Entity("task")
            {
                ["subject"] = "Appeler le nouveau contact",
                ["regardingobjectid"] = new EntityReference("contact", context.PrimaryEntityId)
            };
            var id = service.Create(task);
            tracing.Trace("Tâche créée : {0}", id);
        }
    }

    /// <summary>Retrieve dans une boucle, avec toutes les colonnes : signalé par la frise.</summary>
    public sealed class RetrieveLoopPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            for (var i = 0; i < 3; i++)
            {
                var record = service.Retrieve(context.PrimaryEntityName, context.PrimaryEntityId, new ColumnSet(true));
                tracing.Trace("Lecture {0} : {1} colonnes", i + 1, record.Attributes.Count);
            }

            var query = new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname"), TopCount = 5 };
            query.Criteria.AddCondition("parentcustomerid", ConditionOperator.Equal, context.PrimaryEntityId);
            tracing.Trace("Contacts liés : {0}", service.RetrieveMultiple(query).Entities.Count);
        }
    }

    /// <summary>Variables partagées : lit la valeur posée par un step précédent, en pose une nouvelle.</summary>
    public sealed class SharedVariablesPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var source = context.SharedVariables.Contains("lpd.demo") ? context : context.ParentContext;
            if (source != null && source.SharedVariables.TryGetValue("lpd.demo", out var value))
            {
                tracing.Trace("Variable partagée reçue : {0}", value);
            }
            context.SharedVariables["lpd.demo"] = $"posée par {GetType().Name} à {DateTime.UtcNow:O}";
        }
    }

    /// <summary>Custom API : paramètres d'entrée et de sortie.</summary>
    public sealed class CustomApiPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            var input = context.InputParameters.Contains("Input") ? context.InputParameters["Input"] as string : null;
            context.OutputParameters["Output"] = $"Reçu : {input ?? "(rien)"}";
        }
    }

    /// <summary>Configurations non sécurisée et sécurisée.</summary>
    public sealed class ConfigurationPlugin : PluginBase
    {
        private readonly string _unsecure;
        private readonly string _secure;

        public ConfigurationPlugin(string unsecure, string secure)
        {
            _unsecure = unsecure;
            _secure = secure;
        }

        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            tracing.Trace("Configuration non sécurisée : {0}", _unsecure ?? "(vide)");
            tracing.Trace("Configuration sécurisée : {0}", string.IsNullOrEmpty(_secure) ? "(vide)" : $"{_secure.Length} caractères");
        }
    }

    /// <summary>
    /// Boucle sans fin (spécification, section 20.4), seulement dans l'hôte local du Live Plugin Debugger :
    /// sur le serveur, la même classe s'exécute aussi et ne doit pas bloquer l'opération.
    /// </summary>
    public sealed class InfiniteLoopPlugin : PluginBase
    {
        protected override void Run(IPluginExecutionContext context, IOrganizationService service, ITracingService tracing)
        {
            if (!RunsInLocalHost())
            {
                tracing.Trace("Hors de l'hôte local : pas de boucle.");
                return;
            }

            tracing.Trace("Boucle sans fin : arrêter avec ⟳ Reload.");
            var turns = 0L;
            while (true) turns++;
        }

        private static bool RunsInLocalHost()
        {
            try
            {
                return System.Diagnostics.Process.GetCurrentProcess().ProcessName == "LPD.PluginHost";
            }
            catch (Exception)
            {
                return false; // sandbox : accès aux processus refusé
            }
        }
    }
}
