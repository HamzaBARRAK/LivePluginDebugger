using System;
using System.Runtime.CompilerServices;

namespace LPD.PluginHost
{
    /// <summary>
    /// PluginHost.exe : processus dédié qui charge la DLL du développeur et exécute le plugin.
    /// Visual Studio s'y attache ; un plantage ou une boucle infinie ne fait pas tomber XrmToolBox.
    ///
    /// Arguments : --pipe &lt;nom&gt; --parent &lt;pid&gt; [--sdk-dir &lt;dossier XrmToolBox&gt;]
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
                Console.Error.WriteLine("Usage : LPD.PluginHost.exe --pipe <nom> --parent <pid> [--sdk-dir <dossier>]");
                return 2;
            }

            // Le résolveur doit être en place avant le premier usage d'un type du SDK Dataverse.
            HostAssemblyResolver.Install(options.SdkDirectory);
            return RunHost(options);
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
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Valeur manquante pour {args[i]}.");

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
                        throw new ArgumentException($"Argument inconnu : {args[i]}.");
                }
            }

            if (string.IsNullOrEmpty(options.PipeName)) throw new ArgumentException("--pipe est obligatoire.");
            return options;
        }
    }
}
