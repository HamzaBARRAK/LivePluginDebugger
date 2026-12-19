using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace LPD.Core.Serialization
{
    /// <summary>
    /// Sérialisation JSON des types de l'outil (registre, captures, messages du pipe).
    /// DataContractJsonSerializer : aucune dépendance tierce dans PluginHost.exe.
    /// </summary>
    public static class Json
    {
        private static readonly DataContractJsonSerializerSettings Settings = new DataContractJsonSerializerSettings
        {
            UseSimpleDictionaryFormat = true,
            DateTimeFormat = new DateTimeFormat("o")
        };

        public static string Serialize<T>(T value)
        {
            var serializer = new DataContractJsonSerializer(typeof(T), Settings);
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        public static void Serialize<T>(T value, Stream stream)
        {
            new DataContractJsonSerializer(typeof(T), Settings).WriteObject(stream, value);
        }

        public static T Deserialize<T>(string json)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return Deserialize<T>(stream);
            }
        }

        public static T Deserialize<T>(Stream stream)
        {
            return (T)new DataContractJsonSerializer(typeof(T), Settings).ReadObject(stream);
        }
    }
}
