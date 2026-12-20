using System;
using System.Runtime.CompilerServices;
using LPD.Core.Localization;
using LPD.Core.Pipe;

namespace LPD.PluginHost
{
    /// <summary>
    /// PluginHost.exe : processus dédié qui charge la DLL du développeur et exécute le plugin.
    /// Visual Studio s'y attache ; un plantage ou une boucle infinie ne fait pas tomber XrmToolBox.
    ///
    /// Arguments : --pipe &lt;nom&gt; --parent &lt;pid&gt; [--sdk-dir &lt;dossier XrmToolBox&gt;]
    /// Variable d'environnement : LPD_LANGUAGE = fr | en (langue de XrmToolBox ; à défaut, celle de Windows).
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            HostOptions options;
            try
            {
                options = HostOptions.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine("Usage: LPD.PluginHost.exe --pipe <name> --parent <pid> [--sdk-dir <folder>]");
                return 2;
            }

            // Le résolveur doit être en place avant le premier usage d'un type du SDK Dataverse.
            HostAssemblyResolver.Install(options.SdkDirectory);
            ApplyLanguage();
            return RunHost(options);
        }

        /// <summary>Langue de XrmToolBox, transmise par PluginHostClient (variable d'environnement LPD_LANGUAGE = fr | en).</summary>
        /// <remarks>
        /// Les messages .NET (exceptions, « à … dans … ligne ») suivent aussi cette langue : culture d'interface seulement,
        /// la mise en forme des nombres et des dates reste celle de Windows.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyLanguage()
        {
            var language = ParseLanguage(Environment.GetEnvironmentVariable(PluginHostClient.LanguageVariable));
            Tr.SetLanguage(language);
            if (language == UiLanguage.Auto) return;

            var culture = System.Globalization.CultureInfo.GetCultureInfo(language == UiLanguage.French ? "fr-FR" : "en-US");
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
            System.Threading.Thread.CurrentThread.CurrentUICulture = culture;
        }

        internal static UiLanguage ParseLanguage(string value)
        {
            switch ((value ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "fr": return UiLanguage.French;
                case "en": return UiLanguage.English;
                default: return UiLanguage.Auto;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunHost(HostOptions options) => new HostProgram(options).Run();
    }

    internal sealed class HostOptions
    {
        public string PipeName { get; private set; }
        public int ParentProcessId { get; private set; }
        public string SdkDirectory { get; private set; }

        public static HostOptions Parse(string[] args)
        {
            var options = new HostOptions();
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {args[i]}.");

                switch (args[i])
                {
                    case "--pipe":
                        options.PipeName = Next();
                        break;
                    case "--parent":
                        options.ParentProcessId = int.Parse(Next());
                        break;
                    case "--sdk-dir":
                        options.SdkDirectory = Next();
                        break;
                    default:
                        throw new ArgumentException($"Unknown argument: {args[i]}.");
                }
            }

            if (string.IsNullOrEmpty(options.PipeName)) throw new ArgumentException("--pipe is required.");
            return options;
        }
    }
}
