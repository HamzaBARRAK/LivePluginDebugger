using System;
using System.Activities;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LPD.Core.Pipe;

namespace LPD.PluginHost.Activities
{
    /// <summary>
    /// Custom workflow activities of the DLL: public, non-abstract classes deriving from CodeActivity at any depth,
    /// with a public parameterless constructor (as Dataverse requires), and their InArgument / OutArgument properties.
    /// </summary>
    internal static class ActivityDetector
    {
        public static List<ActivityTypeInfo> Detect(IEnumerable<Type> types)
        {
            var activities = new List<ActivityTypeInfo>();
            foreach (var type in types)
            {
                if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters || !type.IsPublic && !type.IsNestedPublic) continue;
                if (!typeof(CodeActivity).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) == null) continue;

                activities.Add(new ActivityTypeInfo { FullName = type.FullName, Arguments = Arguments(type) });
            }
            return activities.OrderBy(a => a.FullName, StringComparer.Ordinal).ToList();
        }

        internal static List<ActivityArgumentInfo> Arguments(Type type)
        {
            var arguments = new List<ActivityArgumentInfo>();
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var direction = DirectionOf(property.PropertyType);
                if (direction == null) continue;

                var argument = new ActivityArgumentInfo
                {
                    Name = property.Name,
                    Direction = direction,
                    TypeName = property.PropertyType.GetGenericArguments()[0].FullName
                };

                // Attributes of Microsoft.Xrm.Sdk.Workflow, read by name: they come from the SDK the host provides.
                foreach (var data in CustomAttributeData.GetCustomAttributes(property))
                {
                    var args = data.ConstructorArguments.Select(a => a.Value as string).ToList();
                    switch (data.AttributeType.FullName)
                    {
                        case "Microsoft.Xrm.Sdk.Workflow.InputAttribute":
                        case "Microsoft.Xrm.Sdk.Workflow.OutputAttribute":
                            if (argument.Label == null) argument.Label = args.FirstOrDefault();
                            break;
                        case "Microsoft.Xrm.Sdk.Workflow.ReferenceTargetAttribute":
                            argument.ReferenceTarget = args.FirstOrDefault();
                            break;
                        case "Microsoft.Xrm.Sdk.Workflow.AttributeTargetAttribute":
                            argument.AttributeTargetEntity = args.ElementAtOrDefault(0);
                            argument.AttributeTargetAttribute = args.ElementAtOrDefault(1);
                            break;
                        case "Microsoft.Xrm.Sdk.Workflow.DefaultAttribute":
                            argument.DefaultValue = args.FirstOrDefault();
                            break;
                        case "System.Activities.RequiredArgumentAttribute":
                            argument.IsRequired = true;
                            break;
                    }
                }
                arguments.Add(argument);
            }
            return arguments;
        }

        private static string DirectionOf(Type propertyType)
        {
            if (!propertyType.IsGenericType) return null;
            var definition = propertyType.GetGenericTypeDefinition();
            if (definition == typeof(InArgument<>)) return ActivityArgumentInfo.In;
            if (definition == typeof(OutArgument<>)) return ActivityArgumentInfo.Out;
            if (definition == typeof(InOutArgument<>)) return ActivityArgumentInfo.InOut;
            return null;
        }
    }
}
