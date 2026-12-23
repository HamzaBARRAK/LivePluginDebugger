using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Relay
{
    /// <summary>
    /// RSA key pair of a relay session: generated at the start of the session and kept in memory only. The public key
    /// goes into the step configuration; the private key never leaves this process.
    /// </summary>
    public sealed class RelaySessionKey : IDisposable
    {
        private readonly RSA _rsa = new RSACng(2048);

        public string PublicKey => RelayEnvelope.ExportPublicKey(_rsa);

        public byte[] Open(byte[] sealedData) => RelayEnvelope.Open(sealedData, _rsa);

        public void Dispose() => _rsa.Dispose();
    }

    /// <summary>A row of the relay table, as read by the tool.</summary>
    public sealed class RelayMessage
    {
        public Guid Id { get; set; }
        public Guid OriginalStepId { get; set; }
        public DateTime CreatedOnUtc { get; set; }

        public string Name { get; set; }

        /// <summary>Option B: the write outside the transaction was refused and a plain Create was used.</summary>
        public bool DirectWriteFallback => Name != null && Name.StartsWith(RelayContract.FallbackMarker, StringComparison.Ordinal);

        /// <summary>Protocol of the relay plugin that wrote the row.</summary>
        public int Protocol { get; set; }

        /// <summary>Size of the sealed context in bytes.</summary>
        public int Length { get; set; }

        /// <summary>Sealed context; null when it was too large for the relay (<see cref="TooLarge"/>).</summary>
        public byte[] SealedData { get; set; }

        public bool TooLarge => SealedData == null;
    }

    /// <summary>Rows of the relay table left by a session (orphan search).</summary>
    public sealed class RelaySessionRows
    {
        public Guid SessionId { get; set; }
        public int Count { get; set; }
        public DateTime? OldestUtc { get; set; }
        public string Owner { get; set; }
    }

    /// <summary>
    /// The relay table seen from one session: only the rows of this session owned by its user are ever read, and
    /// each row is deleted as soon as it is handed over.
    /// </summary>
    public sealed class RelayMailbox
    {
        private const int DownloadBlockSize = 4 * 1024 * 1024;
        private readonly IOrganizationService _service;

        public RelayMailbox(IOrganizationService service, Guid sessionId, Guid userId)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            SessionId = sessionId;
            UserId = userId;
        }

        public Guid SessionId { get; }
        public Guid UserId { get; }

        /// <summary>Query of the session's rows: session id and owner both checked by Dataverse.</summary>
        internal QueryExpression SessionQuery(int top)
        {
            var query = new QueryExpression(RelayContract.Table)
            {
                ColumnSet = new ColumnSet(RelayContract.ColumnName, RelayContract.ColumnStep, RelayContract.ColumnPayload, RelayContract.ColumnPayloadLength, RelayContract.ColumnProtocol, "createdon"),
                TopCount = top
            };
            query.Criteria.AddCondition(RelayContract.ColumnSession, ConditionOperator.Equal, SessionId.ToString());
            query.Criteria.AddCondition("ownerid", ConditionOperator.Equal, UserId);
            query.AddOrder("createdon", OrderType.Ascending);
            return query;
        }

        /// <summary>The oldest rows of the session (at most <paramref name="top"/>), with their content.</summary>
        public List<RelayMessage> Fetch(int top = 20)
        {
            var messages = new List<RelayMessage>();
            foreach (var row in _service.RetrieveMultiple(SessionQuery(top)).Entities)
            {
                var message = new RelayMessage
                {
                    Id = row.Id,
                    OriginalStepId = Guid.TryParse(row.GetAttributeValue<string>(RelayContract.ColumnStep), out var step) ? step : Guid.Empty,
                    CreatedOnUtc = row.GetAttributeValue<DateTime?>("createdon")?.ToUniversalTime() ?? DateTime.UtcNow,
                    Length = row.GetAttributeValue<int?>(RelayContract.ColumnPayloadLength) ?? 0,
                    Protocol = row.GetAttributeValue<int?>(RelayContract.ColumnProtocol) ?? 0,
                    Name = row.GetAttributeValue<string>(RelayContract.ColumnName)
                };
                var inline = row.GetAttributeValue<string>(RelayContract.ColumnPayload);
                if (message.Protocol != RelayContract.ProtocolVersion)
                {
                    // Written by a relay of another protocol: not opened.
                }
                else if (!string.IsNullOrEmpty(inline))
                {
                    message.SealedData = Convert.FromBase64String(inline);
                }
                else if (message.Length > 0 && message.Length <= RelayContract.PayloadFileMaxSizeKb * 1024L)
                {
                    message.SealedData = Download(new EntityReference(RelayContract.Table, row.Id));
                }
                messages.Add(message);
            }
            return messages;
        }

        public void Delete(Guid id)
        {
            try
            {
                _service.Delete(RelayContract.Table, id);
            }
            catch (System.ServiceModel.FaultException<OrganizationServiceFault> ex) when (Registration.StepRegistrar.IsNotFound(ex.Detail))
            {
                // Already deleted.
            }
        }

        /// <summary>Deletes every row of the session (end of session); returns how many.</summary>
        public int DeleteAll()
        {
            var count = 0;
            List<Entity> rows;
            do
            {
                var query = SessionQuery(250);
                query.ColumnSet = new ColumnSet(false);
                rows = _service.RetrieveMultiple(query).Entities.ToList();
                foreach (var row in rows)
                {
                    Delete(row.Id);
                    count++;
                }
            } while (rows.Count == 250);
            return count;
        }

        private byte[] Download(EntityReference row)
        {
            var init = (InitializeFileBlocksDownloadResponse)_service.Execute(new InitializeFileBlocksDownloadRequest
            {
                Target = row,
                FileAttributeName = RelayContract.ColumnPayloadFile
            });
            using (var output = new MemoryStream())
            {
                for (long offset = 0; offset < init.FileSizeInBytes; offset += DownloadBlockSize)
                {
                    var block = (DownloadBlockResponse)_service.Execute(new DownloadBlockRequest
                    {
                        FileContinuationToken = init.FileContinuationToken,
                        Offset = offset,
                        BlockLength = (long)Math.Min(DownloadBlockSize, init.FileSizeInBytes - offset)
                    });
                    output.Write(block.Data, 0, block.Data.Length);
                }
                return output.ToArray();
            }
        }

        /// <summary>Sessions that still have rows in the relay table (all users the caller can read).</summary>
        public static List<RelaySessionRows> FindSessions(IOrganizationService service)
        {
            var query = new QueryExpression(RelayContract.Table) { ColumnSet = new ColumnSet(RelayContract.ColumnSession, "createdon", "ownerid") };
            var rows = new List<Entity>();
            query.PageInfo = new PagingInfo { Count = 500, PageNumber = 1 };
            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                rows.AddRange(page.Entities);
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            } while (page.MoreRecords);

            return rows.GroupBy(r => Guid.TryParse(r.GetAttributeValue<string>(RelayContract.ColumnSession), out var id) ? id : Guid.Empty)
                .Select(g => new RelaySessionRows
                {
                    SessionId = g.Key,
                    Count = g.Count(),
                    OldestUtc = g.Min(r => r.GetAttributeValue<DateTime?>("createdon")),
                    Owner = g.First().GetAttributeValue<EntityReference>("ownerid")?.Name
                })
                .ToList();
        }

        /// <summary>Deletes the rows of another session (orphans); the caller must be allowed to delete them.</summary>
        public static int DeleteSessionRows(IOrganizationService service, Guid sessionId)
        {
            var count = 0;
            List<Entity> rows;
            do
            {
                var query = new QueryExpression(RelayContract.Table) { ColumnSet = new ColumnSet(false), TopCount = 250 };
                query.Criteria.AddCondition(RelayContract.ColumnSession, ConditionOperator.Equal, sessionId.ToString());
                rows = service.RetrieveMultiple(query).Entities.ToList();
                foreach (var row in rows)
                {
                    service.Delete(RelayContract.Table, row.Id);
                    count++;
                }
            } while (rows.Count == 250);
            return count;
        }
    }
}
