using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;

namespace LPD.RelayStudy.Plugin
{
    /// <summary>
    /// Study of the Dataverse relay (step 2): copies the execution context, serializes it (DataContract XML, the tool's
    /// internal format), compresses it, encrypts it (AES-256-CBC + HMAC-SHA256, keys wrapped with the session RSA
    /// public key) and writes one row as the session user. Configuration (unsecure, no secret):
    /// label=…;table=…;user=&lt;guid&gt;;key=&lt;RSA public key XML, base64&gt;;write=direct|multiple|elastic;elastic=&lt;table&gt;
    /// Only acts on accounts named "LPD STUDY…".
    /// </summary>
    public sealed class RelayStudyPlugin : IPlugin
    {
        private readonly Dictionary<string, string> _config;

        public RelayStudyPlugin(string unsecure, string secure)
        {
            _config = Study.ParseConfig(unsecure);
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var name = Study.TargetName(context);
            if (name == null || !name.StartsWith("LPD STUDY", StringComparison.Ordinal) || name.StartsWith("LPD STUDY SIZE", StringComparison.Ordinal)) return;

            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var clock = Stopwatch.StartNew();
            var xml = Study.Serialize(Study.Copy(context));
            var serializeMs = clock.ElapsedMilliseconds;
            var compressed = Study.Gzip(Encoding.UTF8.GetBytes(xml));
            var gzipMs = clock.ElapsedMilliseconds - serializeMs;
            var encrypted = Study.Encrypt(compressed, _config["key"]);
            var encryptMs = clock.ElapsedMilliseconds - serializeMs - gzipMs;
            var payload = Convert.ToBase64String(encrypted);

            var write = _config.TryGetValue("write", out var w) ? w : "direct";
            var row = new Entity(write == "elastic" ? _config["elastic"] : _config["table"])
            {
                ["new_name"] = _config["label"] + " | " + name,
                ["new_payload"] = payload,
                ["new_info"] = $"label={_config["label"]};write={write};stage={context.Stage};mode={context.Mode};depth={context.Depth};" +
                               $"intransaction={context.IsInTransaction};userid={context.UserId};initiatinguserid={context.InitiatingUserId};" +
                               $"xml={xml.Length};gzip={compressed.Length};cipher={encrypted.Length};base64={payload.Length};" +
                               $"serializeMs={serializeMs};gzipMs={gzipMs};encryptMs={encryptMs};crypto={Study.CryptoApis()}"
            };

            // The row belongs to the session user; the context itself keeps the identity of the original call.
            var service = factory.CreateOrganizationService(Guid.Parse(_config["user"]));
            switch (write)
            {
                case "multiple":
                    service.Execute(new ExecuteMultipleRequest
                    {
                        Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = false },
                        Requests = new OrganizationRequestCollection { new CreateRequest { Target = row } }
                    });
                    break;
                default:
                    service.Create(row);
                    break;
            }
        }
    }

    /// <summary>
    /// Synchronous round trip (option C, study only): on Update of an account "LPD STUDY RT…", writes a request row
    /// with ExecuteMultiple (committed outside the operation's transaction), then waits up to "wait" seconds for a
    /// response row written by the tool. If it comes, the response is applied to the target (description); otherwise
    /// the operation continues unchanged. An outcome row records what happened.
    /// </summary>
    public sealed class RoundTripPlugin : IPlugin
    {
        private readonly Dictionary<string, string> _config;

        public RoundTripPlugin(string unsecure, string secure)
        {
            _config = Study.ParseConfig(unsecure);
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var name = Study.TargetName(context);
            if (name == null || !name.StartsWith(_config["match"], StringComparison.Ordinal)) return;

            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(Guid.Parse(_config["user"]));
            var table = _config["table"];
            var requestId = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();

            Committed(service, new Entity(table) { ["new_name"] = "rt-request | " + requestId, ["new_info"] = "target=" + name });
            var writtenMs = clock.ElapsedMilliseconds;

            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression(table) { ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("new_info"), TopCount = 1 };
            query.Criteria.AddCondition("new_name", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, "rt-response | " + requestId);
            var waitMs = int.Parse(_config["wait"]) * 1000;
            string response = null;
            var polls = 0;
            while (clock.ElapsedMilliseconds < waitMs)
            {
                polls++;
                var found = service.RetrieveMultiple(query).Entities.FirstOrDefault();
                if (found != null)
                {
                    response = found.GetAttributeValue<string>("new_info");
                    break;
                }
                System.Threading.Thread.Sleep(250);
            }

            if (response != null) ((Entity)context.InputParameters["Target"])["description"] = response;
            Committed(service, new Entity(table)
            {
                ["new_name"] = "rt-outcome | " + requestId,
                ["new_info"] = $"target={name};requestWrittenMs={writtenMs};response={(response != null ? "received" : "none")};" +
                               $"waitedMs={clock.ElapsedMilliseconds};polls={polls};intransaction={context.IsInTransaction}"
            });
        }

        private static void Committed(IOrganizationService service, Entity row) =>
            service.Execute(new ExecuteMultipleRequest
            {
                Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = false },
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = row } }
            });
    }

    /// <summary>Planned failure in PostOperation for accounts whose name contains "FAIL", or whose telephone1 is "LPD FAIL".</summary>
    public sealed class FailPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var name = Study.TargetName(context);
            var phone = context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target ? target.GetAttributeValue<string>("telephone1") : null;
            if ((name != null && name.StartsWith("LPD STUDY", StringComparison.Ordinal) && name.Contains("FAIL")) || phone == "LPD FAIL")
            {
                throw new InvalidPluginExecutionException("LPD study: planned failure in PostOperation");
            }
        }
    }

    /// <summary>Nested call: a task "LPD STUDY NEST…" creates a failing account from a plugin.</summary>
    public sealed class NestedCreatePlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            if (!(context.InputParameters["Target"] is Entity task) || !(task.GetAttributeValue<string>("subject") ?? "").StartsWith("LPD STUDY NEST", StringComparison.Ordinal)) return;

            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            factory.CreateOrganizationService(context.UserId).Create(new Entity("account") { ["name"] = "LPD STUDY FAIL nested" });
        }
    }

    /// <summary>
    /// Context size: for accounts "LPD STUDY SIZE", builds contexts of growing size (compressible text and incompressible
    /// data), then tries a multiline text column and a file column, and writes one result row per case.
    /// </summary>
    public sealed class SizeProbePlugin : IPlugin
    {
        private readonly Dictionary<string, string> _config;

        public SizeProbePlugin(string unsecure, string secure)
        {
            _config = Study.ParseConfig(unsecure);
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var name = Study.TargetName(context);
            if (name == null || !name.StartsWith("LPD STUDY SIZE", StringComparison.Ordinal)) return;

            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(Guid.Parse(_config["user"]));
            var random = new Random(42);

            foreach (var kb in new[] { 256, 1024, 4096 })
            {
                foreach (var compressible in new[] { true, false })
                {
                    var info = new StringBuilder($"label=size;kb={kb};compressible={compressible};");
                    try
                    {
                        var copy = Study.Copy(context);
                        var padding = new Entity("account");
                        var each = 2000;
                        for (var i = 0; i * each < kb * 1024; i++)
                        {
                            padding["new_text" + i] = compressible ? Study.Sentence(i, each) : Study.Noise(random, each);
                        }
                        copy.InputParameters["LpdStudyPadding"] = padding;

                        var clock = Stopwatch.StartNew();
                        var xml = Study.Serialize(copy);
                        var compressed = Study.Gzip(Encoding.UTF8.GetBytes(xml));
                        var encrypted = Study.Encrypt(compressed, _config["key"]);
                        var payload = Convert.ToBase64String(encrypted);
                        info.Append($"xml={xml.Length};gzip={compressed.Length};base64={payload.Length};prepareMs={clock.ElapsedMilliseconds};");

                        var row = new Entity(_config["table"]) { ["new_name"] = $"size {kb} KB {(compressible ? "text" : "noise")}" };
                        clock.Restart();
                        try
                        {
                            row["new_payload"] = payload;
                            row.Id = service.Create(row);
                            info.Append($"memo=OK;memoMs={clock.ElapsedMilliseconds};");
                        }
                        catch (Exception ex)
                        {
                            row.Attributes.Remove("new_payload");
                            row.Id = service.Create(row);
                            info.Append($"memo=FAILED {Study.Flat(ex.Message)};");
                        }

                        clock.Restart();
                        try
                        {
                            Study.Upload(service, row.ToEntityReference(), "new_payloadfile", encrypted);
                            info.Append($"file=OK;fileMs={clock.ElapsedMilliseconds};");
                        }
                        catch (Exception ex)
                        {
                            info.Append($"file=FAILED {Study.Flat(ex.Message)};");
                        }
                        service.Update(new Entity(_config["table"], row.Id) { ["new_info"] = info.ToString() });
                    }
                    catch (Exception ex)
                    {
                        service.Create(new Entity(_config["table"]) { ["new_name"] = $"size {kb} KB error", ["new_info"] = info + "error=" + Study.Flat(ex.ToString()) });
                    }
                }
            }
        }
    }

    internal static class Study
    {
        private static readonly Type[] KnownTypes =
        {
            typeof(Entity), typeof(EntityCollection), typeof(EntityReference), typeof(EntityReferenceCollection), typeof(OptionSetValue),
            typeof(OptionSetValueCollection), typeof(Money), typeof(AliasedValue), typeof(BooleanManagedProperty), typeof(ParameterCollection),
            typeof(EntityImageCollection), typeof(Guid[]), typeof(string[]), typeof(int[]), typeof(object[]),
            typeof(KeyValuePair<string, string>), typeof(KeyValuePair<string, string>[])
        };

        public static Dictionary<string, string> ParseConfig(string text) =>
            (text ?? string.Empty).Split(';').Select(p => p.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].Trim(), p => p[1].Trim());

        public static string TargetName(IPluginExecutionContext context) =>
            context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity target ? target.GetAttributeValue<string>("name") : null;

        public static RemoteExecutionContext Copy(IPluginExecutionContext source)
        {
            if (source == null) return null;
            var copy = new RemoteExecutionContext
            {
                Stage = source.Stage,
                Mode = source.Mode,
                MessageName = source.MessageName,
                PrimaryEntityName = source.PrimaryEntityName,
                SecondaryEntityName = source.SecondaryEntityName,
                RequestId = source.RequestId,
                UserId = source.UserId,
                InitiatingUserId = source.InitiatingUserId,
                BusinessUnitId = source.BusinessUnitId,
                OrganizationId = source.OrganizationId,
                OrganizationName = source.OrganizationName,
                CorrelationId = source.CorrelationId,
                Depth = source.Depth,
                IsExecutingOffline = source.IsExecutingOffline,
                IsOfflinePlayback = source.IsOfflinePlayback,
                IsolationMode = source.IsolationMode,
                IsInTransaction = source.IsInTransaction,
                OperationId = source.OperationId,
                OwningExtension = source.OwningExtension,
                PrimaryEntityId = source.PrimaryEntityId,
                OperationCreatedOn = source.OperationCreatedOn,
                ParentContext = Copy(source.ParentContext)
            };
            foreach (var p in source.InputParameters) copy.InputParameters[p.Key] = p.Value;
            foreach (var p in source.OutputParameters) copy.OutputParameters[p.Key] = p.Value;
            foreach (var p in source.SharedVariables) copy.SharedVariables[p.Key] = p.Value;
            foreach (var p in source.PreEntityImages) copy.PreEntityImages[p.Key] = p.Value;
            foreach (var p in source.PostEntityImages) copy.PostEntityImages[p.Key] = p.Value;
            return copy;
        }

        public static string Serialize(RemoteExecutionContext context)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = XmlDictionaryWriter.CreateTextWriter(stream, Encoding.UTF8, false))
                {
                    new DataContractSerializer(typeof(RemoteExecutionContext), KnownTypes).WriteObject(writer, context);
                }
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        public static byte[] Gzip(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(data, 0, data.Length);
                return output.ToArray();
            }
        }

        /// <summary>
        /// [2 bytes wrapped key length][RSA-OAEP(aesKey 32 + hmacKey 32)][IV 16][AES-256-CBC ciphertext][HMAC-SHA256 of IV + ciphertext].
        /// </summary>
        public static byte[] Encrypt(byte[] data, string publicKeyBase64)
        {
            var aesKey = new byte[32];
            var hmacKey = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(aesKey);
                rng.GetBytes(hmacKey);
            }

            byte[] wrapped;
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(Encoding.UTF8.GetString(Convert.FromBase64String(publicKeyBase64)));
                wrapped = rsa.Encrypt(aesKey.Concat(hmacKey).ToArray(), true);
            }

            byte[] iv, cipher;
            using (var aes = new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, Key = aesKey })
            {
                aes.GenerateIV();
                iv = aes.IV;
                using (var encryptor = aes.CreateEncryptor()) cipher = encryptor.TransformFinalBlock(data, 0, data.Length);
            }

            byte[] mac;
            using (var hmac = new HMACSHA256(hmacKey)) mac = hmac.ComputeHash(iv.Concat(cipher).ToArray());

            using (var output = new MemoryStream())
            {
                output.WriteByte((byte)(wrapped.Length >> 8));
                output.WriteByte((byte)wrapped.Length);
                output.Write(wrapped, 0, wrapped.Length);
                output.Write(iv, 0, iv.Length);
                output.Write(cipher, 0, cipher.Length);
                output.Write(mac, 0, mac.Length);
                return output.ToArray();
            }
        }

        /// <summary>Which cryptography classes can be created in this process (RSACng as a fallback candidate).</summary>
        public static string CryptoApis()
        {
            var results = new List<string>();
            void Try(string id, Action action)
            {
                try
                {
                    action();
                    results.Add(id + ":OK");
                }
                catch (Exception ex)
                {
                    results.Add(id + ":" + ex.GetType().Name);
                }
            }
            Try("rsacsp", () => { using (var r = new RSACryptoServiceProvider(2048)) r.Encrypt(new byte[16], true); });
            Try("rsacng", () => { using (var r = new RSACng(2048)) r.Encrypt(new byte[16], RSAEncryptionPadding.OaepSHA256); });
            Try("aescsp", () => { using (var a = new AesCryptoServiceProvider()) a.GenerateKey(); });
            Try("aesmanaged", () => { using (var a = new AesManaged()) a.GenerateKey(); });
            Try("hmacsha256", () => { using (var h = new HMACSHA256(new byte[32])) h.ComputeHash(new byte[1]); });
            return string.Join(",", results);
        }

        public static void Upload(IOrganizationService service, EntityReference target, string column, byte[] data)
        {
            var init = (InitializeFileBlocksUploadResponse)service.Execute(new InitializeFileBlocksUploadRequest
            {
                Target = target,
                FileAttributeName = column,
                FileName = "context.bin"
            });
            var blocks = new List<string>();
            const int blockSize = 4 * 1024 * 1024;
            for (var offset = 0; offset < data.Length; offset += blockSize)
            {
                var id = Convert.ToBase64String(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()));
                var length = Math.Min(blockSize, data.Length - offset);
                var block = new byte[length];
                Buffer.BlockCopy(data, offset, block, 0, length);
                service.Execute(new UploadBlockRequest { BlockId = id, BlockData = block, FileContinuationToken = init.FileContinuationToken });
                blocks.Add(id);
            }
            service.Execute(new CommitFileBlocksUploadRequest
            {
                FileName = "context.bin",
                MimeType = "application/octet-stream",
                BlockList = blocks.ToArray(),
                FileContinuationToken = init.FileContinuationToken
            });
        }

        /// <summary>Realistic, compressible text (words and numbers that change from one attribute to the next).</summary>
        public static string Sentence(int seed, int length)
        {
            var text = new StringBuilder(length + 80);
            for (var i = 0; text.Length < length; i++)
            {
                text.Append($"Order {seed * 1000 + i} for customer {(seed * 7 + i) % 997}: {i % 13} items, total {(seed + i) * 17 % 10000}.{i % 100:00} EUR. ");
            }
            return text.ToString(0, length);
        }

        /// <summary>Incompressible data (like a document or an image in base64).</summary>
        public static string Noise(Random random, int length)
        {
            var bytes = new byte[length * 3 / 4];
            random.NextBytes(bytes);
            return Convert.ToBase64String(bytes).Substring(0, length);
        }

        public static string Flat(string text)
        {
            var flat = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Replace(';', ',');
            return flat.Length > 300 ? flat.Substring(0, 300) : flat;
        }
    }
}
