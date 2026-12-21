using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Model;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Views
{
    /// <summary>A write the plugin would have made: message, table, record and values.</summary>
    internal sealed class BlockedWrite
    {
        public int Sequence { get; set; }

        /// <summary>Message, prefixed by the batch for a nested request ("ExecuteMultiple › Create").</summary>
        public string Message { get; set; }

        public string Table { get; set; }
        public string RecordId { get; set; }
        public List<KeyValuePair<string, string>> Values { get; } = new List<KeyValuePair<string, string>>();
    }

    /// <summary>
    /// Turns the blocked calls of an execution into the list "Writes the code would have made":
    /// one line per write (requests of ExecuteMultiple / ExecuteTransaction and each record of the *Multiple
    /// messages included), with the columns and values sent.
    /// </summary>
    internal static class BlockedWrites
    {
        public static List<BlockedWrite> From(ExecutionRecord record)
        {
            List<RecordedCall> calls;
            lock (record.Calls) calls = record.Calls.Where(c => c.Blocked).ToList();

            var writes = new List<BlockedWrite>();
            foreach (var call in calls)
            {
                OrganizationRequest request;
                try
                {
                    request = XrmSerializer.DeserializeRequest(call.RequestXml);
                }
                catch (Exception)
                {
                    writes.Add(new BlockedWrite { Sequence = call.Sequence, Message = call.RequestName, Values = { new KeyValuePair<string, string>("", call.Summary) } });
                    continue;
                }
                Describe(request, call.Sequence, null, writes);
            }
            return writes;
        }

        internal static void Describe(OrganizationRequest request, int sequence, string batch, List<BlockedWrite> writes)
        {
            var name = batch == null ? request.RequestName : batch + " › " + request.RequestName;
            var p = request.Parameters;

            switch (request.RequestName)
            {
                case "ExecuteMultiple":
                case "ExecuteTransaction":
                    if (p.TryGetValue("Requests", out var nested) && nested is OrganizationRequestCollection requests)
                    {
                        foreach (var inner in requests.Where(r => r != null)) Describe(inner, sequence, name, writes);
                        return;
                    }
                    break;

                case "CreateMultiple":
                case "UpdateMultiple":
                case "UpsertMultiple":
                    if (p.TryGetValue("Targets", out var targets) && targets is EntityCollection collection)
                    {
                        foreach (var entity in collection.Entities.Where(e => e != null)) writes.Add(FromEntity(sequence, name, entity));
                        return;
                    }
                    break;

                case "Create":
                case "Update":
                case "Upsert":
                    if (p.TryGetValue("Target", out var target) && target is Entity record)
                    {
                        writes.Add(FromEntity(sequence, name, record));
                        return;
                    }
                    break;
            }

            // Delete, Associate, SetState, Assign, Custom API…: the target, then every parameter.
            var write = new BlockedWrite { Sequence = sequence, Message = name };
            var reference = FindReference(p);
            if (reference != null)
            {
                write.Table = reference.LogicalName;
                write.RecordId = reference.Id == Guid.Empty ? null : reference.Id.ToString();
            }
            foreach (var parameter in p.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                write.Values.Add(new KeyValuePair<string, string>(parameter.Key, Ui.Format(parameter.Value)));
                if (parameter.Value is EntityReferenceCollection related)
                {
                    foreach (var item in related) write.Values.Add(new KeyValuePair<string, string>("  " + parameter.Key + "[]", Ui.Format(item)));
                }
            }
            writes.Add(write);
        }

        private static BlockedWrite FromEntity(int sequence, string message, Entity entity)
        {
            var write = new BlockedWrite
            {
                Sequence = sequence,
                Message = message,
                Table = entity.LogicalName,
                RecordId = entity.Id == Guid.Empty ? null : entity.Id.ToString()
            };
            foreach (var attribute in entity.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                write.Values.Add(new KeyValuePair<string, string>(attribute.Key, Ui.Format(attribute.Value)));
            }
            return write;
        }

        private static EntityReference FindReference(ParameterCollection p)
        {
            foreach (var key in new[] { "Target", "EntityMoniker", "Record" })
            {
                if (p.TryGetValue(key, out var value) && value is EntityReference reference) return reference;
            }
            return p.Values.OfType<EntityReference>().FirstOrDefault();
        }
    }
}
