using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using LPD.Core.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;

namespace LPD.Core.Relay
{
    /// <summary>
    /// What the relay plugin does in Dataverse (linked source, so the tests run it as is): checks the call scope,
    /// copies the execution context, serializes it in the tool's format, seals it and writes one row of the relay
    /// table as the session user. The context keeps the identity of the original call: the step is never impersonated,
    /// only the row is written as the session user. Never makes the operation fail.
    /// </summary>
    public static class RelayCapture
    {
        private const int UploadBlockSize = 4 * 1024 * 1024;

        /// <returns>Id of the row written, null when the call is out of scope or nothing could be written.</returns>
        public static Guid? Run(IServiceProvider serviceProvider, RelayStepConfiguration configuration)
        {
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            try
            {
                var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                if (configuration == null || !configuration.IsComplete)
                {
                    tracing?.Trace("LPD relay: incomplete step configuration, nothing written.");
                    return null;
                }
                if (!configuration.IsInScope(context.InitiatingUserId)) return null;

                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                var service = factory.CreateOrganizationService(configuration.SessionUserId);

                var xml = Serialize(Copy(context));
                var sealedData = RelayEnvelope.Seal(Encoding.UTF8.GetBytes(xml), configuration.PublicKey);
                var payload = Convert.ToBase64String(sealedData);

                var row = new Entity(RelayContract.Table)
                {
                    [RelayContract.ColumnName] = Truncate($"{context.MessageName} {context.PrimaryEntityName} (depth {context.Depth})", 400),
                    [RelayContract.ColumnSession] = configuration.SessionId.ToString(),
                    [RelayContract.ColumnStep] = configuration.OriginalStepId.ToString(),
                    [RelayContract.ColumnPayloadLength] = sealedData.Length,
                    [RelayContract.ColumnProtocol] = RelayContract.ProtocolVersion
                };
                var inline = payload.Length <= RelayContract.PayloadMaxLength;
                if (inline) row[RelayContract.ColumnPayload] = payload;
                if (!inline && sealedData.Length > RelayContract.PayloadFileMaxSizeKb * 1024L)
                {
                    // Too large even for the file column: the row tells the tool, without the content.
                    tracing?.Trace($"LPD relay: context of {sealedData.Length} bytes, over the {RelayContract.PayloadFileMaxSizeKb} KB limit.");
                    return Write(service, row, configuration, tracing);
                }

                var id = Write(service, row, configuration, tracing);
                if (!inline) Upload(service, new EntityReference(RelayContract.Table, id), sealedData);
                return id;
            }
            catch (Exception ex)
            {
                tracing?.Trace("LPD relay: context not relayed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Plain Create, or with option B an ExecuteMultiple that keeps the row even if the operation fails. If that
        /// write is refused (Microsoft may change it), a plain Create is used and the row name says so: the tool warns
        /// that failures are no longer captured.
        /// </summary>
        private static Guid Write(IOrganizationService service, Entity row, RelayStepConfiguration configuration, ITracingService tracing)
        {
            if (configuration.Write != RelayContract.WriteOutsideTransaction) return service.Create(row);

            var id = Guid.NewGuid();
            row.Id = id;
            try
            {
                var response = (ExecuteMultipleResponse)service.Execute(new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = false },
                    Requests = new OrganizationRequestCollection { new CreateRequest { Target = row } }
                });
                if (response?.IsFaulted == true) throw new InvalidOperationException(response.Responses.FirstOrDefault()?.Fault?.Message ?? "ExecuteMultiple fault");
                return id;
            }
            catch (Exception ex)
            {
                tracing?.Trace("LPD relay: write outside the transaction refused, plain Create used: " + ex.Message);
                row[RelayContract.ColumnName] = Truncate(RelayContract.FallbackMarker + " " + row.GetAttributeValue<string>(RelayContract.ColumnName), 400);
                return service.Create(row);
            }
        }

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

        /// <summary>DataContract XML: the tool's internal format, which keeps the type of simple values.</summary>
        public static string Serialize(RemoteExecutionContext context)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = XmlDictionaryWriter.CreateTextWriter(stream, Encoding.UTF8, false))
                {
                    new DataContractSerializer(typeof(RemoteExecutionContext), ContextKnownTypes.All).WriteObject(writer, context);
                }
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static void Upload(IOrganizationService service, EntityReference row, byte[] data)
        {
            var init = (InitializeFileBlocksUploadResponse)service.Execute(new InitializeFileBlocksUploadRequest
            {
                Target = row,
                FileAttributeName = RelayContract.ColumnPayloadFile,
                FileName = "context.bin"
            });
            var blocks = new List<string>();
            for (var offset = 0; offset < data.Length; offset += UploadBlockSize)
            {
                var length = Math.Min(UploadBlockSize, data.Length - offset);
                var block = new byte[length];
                Buffer.BlockCopy(data, offset, block, 0, length);
                var id = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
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

        private static string Truncate(string value, int max) => value.Length <= max ? value : value.Substring(0, max);
    }
}
