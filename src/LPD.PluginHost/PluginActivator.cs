using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost
{
    /// <summary>
    /// Instanciation de la classe du plugin : (unsecure, secure), sinon (unsecure), sinon constructeur par défaut.
    /// Option « réutiliser l'instance » pour reproduire le cache du sandbox.
    /// </summary>
    internal sealed class PluginActivator
    {
        private readonly Dictionary<string, IPlugin> _instances = new Dictionary<string, IPlugin>(StringComparer.Ordinal);

        public IPlugin GetInstance(Type type, string unsecureConfig, string secureConfig, bool reuse)
        {
            var key = type.FullName + "\u0001" + unsecureConfig + "\u0001" + secureConfig;
            if (reuse && _instances.TryGetValue(key, out var cached)) return cached;

            var instance = Create(type, unsecureConfig, secureConfig);
            if (reuse) _instances[key] = instance;
            return instance;
        }

        public void Clear() => _instances.Clear();

        public static IPlugin Create(Type type, string unsecureConfig, string secureConfig)
        {
            try
            {
                var twoStrings = type.GetConstructor(new[] { typeof(string), typeof(string) });
                if (twoStrings != null) return (IPlugin)twoStrings.Invoke(new object[] { unsecureConfig, secureConfig });

                var oneString = type.GetConstructor(new[] { typeof(string) });
                if (oneString != null) return (IPlugin)oneString.Invoke(new object[] { unsecureConfig });

                return (IPlugin)Activator.CreateInstance(type);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                // Exception levée par le constructeur du plugin : on la remonte telle quelle.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static string DescribeConstructor(Type type)
        {
            if (type.GetConstructor(new[] { typeof(string), typeof(string) }) != null) return "unsecure,secure";
            if (type.GetConstructor(new[] { typeof(string) }) != null) return "unsecure";
            return type.GetConstructor(Type.EmptyTypes) != null ? "default" : "none";
        }
    }
}
