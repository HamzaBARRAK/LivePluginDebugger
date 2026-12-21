using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost
{
    /// <summary>
    /// Instantiates the plugin class as Dataverse does: (unsecure, secure), else (unsecure), else the default constructor.
    /// "Reuse instance" option to reproduce the sandbox instance cache.
    /// </summary>
    internal sealed class PluginActivator
    {
        /// <summary>No public constructor Dataverse can use: the class is not a plugin class.</summary>
        public const string NoConstructor = "none";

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
            object instance;
            try
            {
                var twoStrings = type.GetConstructor(new[] { typeof(string), typeof(string) });
                var oneString = twoStrings == null ? type.GetConstructor(new[] { typeof(string) }) : null;
                var none = twoStrings == null && oneString == null ? type.GetConstructor(Type.EmptyTypes) : null;

                if (twoStrings != null) instance = twoStrings.Invoke(new object[] { unsecureConfig, secureConfig });
                else if (oneString != null) instance = oneString.Invoke(new object[] { unsecureConfig });
                else if (none != null) instance = none.Invoke(new object[0]);
                else throw new InvalidOperationException(Tr.F("Host_NoUsableConstructor", type.FullName, DescribeAllConstructors(type)));
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                // Exception thrown by the plugin constructor: rethrow it as is.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            if (instance is IPlugin plugin) return plugin;
            throw new InvalidOperationException(Tr.F("Host_NotAPlugin", type.FullName, typeof(IPlugin).Assembly.Location));
        }

        public static string DescribeConstructor(Type type)
        {
            if (type.GetConstructor(new[] { typeof(string), typeof(string) }) != null) return "unsecure,secure";
            if (type.GetConstructor(new[] { typeof(string) }) != null) return "unsecure";
            return type.GetConstructor(Type.EmptyTypes) != null ? "default" : NoConstructor;
        }

        /// <summary>Every declared constructor with its visibility, for the "no usable constructor" message.</summary>
        internal static string DescribeAllConstructors(Type type)
        {
            var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (constructors.Length == 0) return "-";
            return string.Join("; ", constructors.Select(c =>
                (c.IsPublic ? "public" : c.IsAssembly ? "internal" : c.IsFamily ? "protected" : c.IsFamilyOrAssembly ? "protected internal" : "private") +
                " (" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name)) + ")"));
        }
    }
}
