namespace LPD.Core.Registration
{
    /// <summary>
    /// Dataverse values used to register the webhook and the twin steps (specification, section 15).
    /// Confirmed on 2026-12-19 on a real environment: contract 8, authtype 5 with authvalue
    /// &lt;settings&gt;&lt;setting name="…" value="…" /&gt;&lt;/settings&gt;, messageformat 2, userclaim 1, x-ms-dynamics-* headers.
    /// </summary>
    public static class DataverseConstants
    {
        // serviceendpoint.contract
        public const int ContractWebhook = 8;

        // serviceendpoint.authtype
        public const int AuthTypeWebhookKey = 4;
        public const int AuthTypeHttpHeader = 5;
        public const int AuthTypeHttpQueryString = 6;

        // serviceendpoint.messageformat
        public const int MessageFormatJson = 2;

        // serviceendpoint.userclaim
        public const int UserClaimNone = 1;

        // sdkmessageprocessingstep.supporteddeployment
        public const int SupportedDeploymentServer = 0;

        // sdkmessageprocessingstep.statecode
        public const int StepStateDisabled = 1;

        /// <summary>HTTP header carrying the session secret key (authtype HttpHeader).</summary>
        public const string KeyHeaderName = "x-lpd-key";

        /// <summary>PostImage added by Dataverse to every asynchronous step (primary name of the record).</summary>
        public const string AsyncPrimaryNameImage = "AsynchronousStepPrimaryName";

        // Headers sent by Dataverse to the webhook (observed on a real environment; the last one only appears above 256 KB).
        public const string HeaderOrganization = "x-ms-dynamics-organization";
        public const string HeaderEntityName = "x-ms-dynamics-entity-name";
        public const string HeaderRequestName = "x-ms-dynamics-request-name";
        public const string HeaderCorrelationId = "x-ms-correlation-request-id";
        public const string HeaderSizeExceeded = "x-ms-dynamics-msg-size-exceeded";

        /// <summary>Maximum duration of a synchronous webhook before the originating operation fails.</summary>
        public const int SyncWebhookTimeoutSeconds = 60;

        /// <summary>Maximum size of the message sent to the webhook.</summary>
        public const int MaxMessageSizeBytes = 256 * 1024;

        /// <summary>Maximum length of sdkmessageprocessingstep.name.</summary>
        public const int StepNameMaxLength = 256;

        /// <summary>Maximum length of description columns.</summary>
        public const int DescriptionMaxLength = 2000;

        /// <summary>
        /// Dataverse error code "the record does not exist" (ObjectDoesNotExist).
        /// </summary>
        public const int ErrorObjectDoesNotExist = unchecked((int)0x80040217);
    }
}
