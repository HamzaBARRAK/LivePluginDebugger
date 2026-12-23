namespace LPD.Core.Relay
{
    /// <summary>
    /// Names shared by the tool and the relay plugin (linked source): publisher, infrastructure solution, relay table,
    /// columns and step configuration keys. Changing a column or its size means a new <see cref="SchemaVersion"/>.
    /// </summary>
    public static class RelayContract
    {
        public const int SchemaVersion = 1;

        /// <summary>
        /// Protocol of the relay plugin: message format, encryption, columns it writes. Every row carries it. The relay
        /// assembly version is 1.0.        public const int SchemaVersion = 1;lt;protocol        public const int SchemaVersion = 1;gt;.        public const int SchemaVersion = 1;lt;revision        public const int SchemaVersion = 1;gt; (major and minor never change: Dataverse refuses to update
        /// an assembly whose major or minor version changes); the revision grows with any change of the plugin code.
        /// </summary>
        public const int ProtocolVersion = 1;
        public const int RelayRevision = 1;
        public const string AssemblyVersion = "1.0.1.1";

        // Publisher shared by all the author's tools.
        public const string PublisherUniqueName = "HamzaBarrakTools";
        public const string PublisherDisplayName = "Hamza BARRAK Tools";
        public const string Prefix = "hbtools";
        public const int OptionValuePrefix = 61734;

        // Infrastructure installed once per environment, after confirmation.
        public const string InfraSolution = "hbtools_LpdRelayInfra";
        public const string InfraSolutionDisplayName = "LPD-relay-infra";
        public const string AssemblyName = "LPD.RelayPlugin";
        public const string PluginTypeName = "LPD.Relay.RelayPlugin";

        // One solution per session for its steps (a unique name allows letters, digits and _ only).
        public const string SessionSolutionPrefix = "hbtools_LpdRelay_";
        public const string SessionSolutionDisplayPrefix = "LPD-relay-";

        public const string Table = "hbtools_relaymessage";
        public const string TableSchemaName = "hbtools_RelayMessage";
        public const string TableMarker = "Live Plugin Debugger relay infrastructure";
        public const string ColumnName = "hbtools_name";
        public const string ColumnSession = "hbtools_sessionid";
        public const string ColumnStep = "hbtools_stepid";
        public const string ColumnPayload = "hbtools_payload";
        public const string ColumnPayloadFile = "hbtools_payloadfile";
        public const string ColumnPayloadLength = "hbtools_payloadlength";
        public const string ColumnProtocol = "hbtools_protocol";

        /// <summary>Maximum length of a multiline text column; a longer payload goes to the file column.</summary>
        public const int PayloadMaxLength = 1048576;

        /// <summary>Size of the file column (32 MB).</summary>
        public const int PayloadFileMaxSizeKb = 32768;

        // Configuration of a relay step: key=value pairs separated by ';'. No secret: the key is a public key.
        public const string KeyVersion = "v";
        public const string KeySession = "session";
        public const string KeyUser = "user";
        public const string KeyPublicKey = "key";
        public const string KeyScope = "scope";
        public const string KeyUsers = "users";
        public const string KeyStep = "step";
        public const string KeyWrite = "write";

        /// <summary>Default write: a plain Create, part of the operation's transaction.</summary>
        public const string WriteDirect = "direct";

        /// <summary>
        /// Option B: the row is written with ExecuteMultiple, which the study of 2026-12-23 found committed outside the
        /// operation's transaction (it survives a failure). Not documented by Microsoft, and discouraged in synchronous
        /// plugins (page "avoid-batch-requests-plugin"): it may change.
        /// </summary>
        public const string WriteOutsideTransaction = "multiple";

        /// <summary>Marker in the row name: the ExecuteMultiple write failed and a plain Create was used instead.</summary>
        public const string FallbackMarker = "[direct write]";

        public const string ScopeMine = "mine";
        public const string ScopeUsers = "users";
        public const string ScopeAll = "all";

        public static string TableDescription => TableMarker + "; schema=" + SchemaVersion;
    }
}
