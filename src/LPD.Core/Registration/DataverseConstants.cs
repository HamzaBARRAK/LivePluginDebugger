namespace LPD.Core.Registration
{
    /// <summary>
    /// Valeurs Dataverse utilisées pour l'enregistrement du webhook et des steps jumeaux (spécification, section 15).
    /// Confirmé le 19/12/2026 sur un environnement réel : contract 8, authtype 5 avec authvalue
    /// &lt;settings&gt;&lt;setting name="…" value="…" /&gt;&lt;/settings&gt;, messageformat 2, userclaim 1, en-têtes x-ms-dynamics-*.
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

        /// <summary>En-tête HTTP qui porte la clé secrète de session (authtype HttpHeader).</summary>
        public const string KeyHeaderName = "x-lpd-key";

        /// <summary>PostImage ajoutée par Dataverse à tout step asynchrone (nom principal de l'enregistrement).</summary>
        public const string AsyncPrimaryNameImage = "AsynchronousStepPrimaryName";

        // En-têtes envoyés par Dataverse au webhook (relevés sur un environnement réel ; le dernier n'apparaît qu'au-delà de 256 Ko).
        public const string HeaderOrganization = "x-ms-dynamics-organization";
        public const string HeaderEntityName = "x-ms-dynamics-entity-name";
        public const string HeaderRequestName = "x-ms-dynamics-request-name";
        public const string HeaderCorrelationId = "x-ms-correlation-request-id";
        public const string HeaderSizeExceeded = "x-ms-dynamics-msg-size-exceeded";

        /// <summary>Délai maximal d'un webhook synchrone avant l'échec de l'opération d'origine.</summary>
        public const int SyncWebhookTimeoutSeconds = 60;

        /// <summary>Taille maximale du message envoyé au webhook.</summary>
        public const int MaxMessageSizeBytes = 256 * 1024;

        /// <summary>Longueur maximale de sdkmessageprocessingstep.name.</summary>
        public const int StepNameMaxLength = 256;

        /// <summary>Longueur maximale des colonnes description.</summary>
        public const int DescriptionMaxLength = 2000;

        /// <summary>
        /// Code d'erreur Dataverse « l'enregistrement n'existe pas » (ObjectDoesNotExist).
        /// </summary>
        public const int ErrorObjectDoesNotExist = unchecked((int)0x80040217);
    }
}
