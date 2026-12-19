namespace LPD.Core.Model
{
    /// <summary>Réglage de fidélité d'un step jumeau (spécification, section 6).</summary>
    public enum FidelityMode
    {
        /// <summary>Jumeau asynchrone en PostOperation : aucune limite de temps.</summary>
        Comfortable = 0,

        /// <summary>Jumeau synchrone à la même étape, rang juste avant l'original : 60 secondes.</summary>
        Faithful = 1
    }

    /// <summary>Périmètre des appels captés (spécification, section 7).</summary>
    public enum CallerScopeMode
    {
        Mine = 0,
        Users = 1,
        All = 2
    }

    /// <summary>Étapes du pipeline Dataverse (valeurs de sdkmessageprocessingstep.stage).</summary>
    public enum PipelineStage
    {
        PreValidation = 10,
        PreOperation = 20,
        MainOperation = 30,
        PostOperation = 40
    }

    /// <summary>Mode d'exécution d'un step (valeurs de sdkmessageprocessingstep.mode).</summary>
    public enum StepMode
    {
        Synchronous = 0,
        Asynchronous = 1
    }

    /// <summary>Type d'image (valeurs de sdkmessageprocessingstepimage.imagetype).</summary>
    public enum ImageType
    {
        PreImage = 0,
        PostImage = 1,
        Both = 2
    }

    public enum ExecutionStatus
    {
        Received = 0,
        Running = 1,
        Success = 2,
        Exception = 3,
        HostError = 4
    }

    public enum ExecutionSource
    {
        Listen = 0,
        Replay = 1
    }

    public enum ReplayMode
    {
        /// <summary>Réponses enregistrées rejouées dans l'ordre.</summary>
        Faithful = 0,

        /// <summary>Appels exécutés sur l'environnement.</summary>
        CurrentData = 1
    }

    public static class EnumText
    {
        public static string Stage(int stage)
        {
            switch (stage)
            {
                case 10: return "PreValidation";
                case 20: return "PreOperation";
                case 30: return "MainOperation";
                case 40: return "PostOperation";
                default: return stage.ToString();
            }
        }

        public static string ShortStage(int stage)
        {
            switch (stage)
            {
                case 10: return "PreVal";
                case 20: return "Pre";
                case 30: return "Main";
                case 40: return "Post";
                default: return stage.ToString();
            }
        }

        public static string Mode(int mode) => mode == 1 ? "Async" : "Sync";
    }
}
