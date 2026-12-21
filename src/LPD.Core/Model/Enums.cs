namespace LPD.Core.Model
{
    /// <summary>Fidelity setting of a twin step (specification, section 6).</summary>
    public enum FidelityMode
    {
        /// <summary>Asynchronous twin in PostOperation: no time limit.</summary>
        Comfortable = 0,

        /// <summary>Synchronous twin at the same stage, ranked just before the original: 60 seconds.</summary>
        Faithful = 1
    }

    /// <summary>Scope of captured calls (specification, section 7).</summary>
    public enum CallerScopeMode
    {
        Mine = 0,
        Users = 1,
        All = 2
    }

    /// <summary>Dataverse pipeline stages (values of sdkmessageprocessingstep.stage).</summary>
    public enum PipelineStage
    {
        PreValidation = 10,
        PreOperation = 20,
        MainOperation = 30,
        PostOperation = 40
    }

    /// <summary>Execution mode of a step (values of sdkmessageprocessingstep.mode).</summary>
    public enum StepMode
    {
        Synchronous = 0,
        Asynchronous = 1
    }

    /// <summary>Image type (values of sdkmessageprocessingstepimage.imagetype).</summary>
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
        Replay = 1,

        /// <summary>Local execution: custom workflow activity or Custom API main plugin, run on demand or captured.</summary>
        Local = 2
    }

    public enum ReplayMode
    {
        /// <summary>Recorded responses replayed in order.</summary>
        Faithful = 0,

        /// <summary>Calls executed against the environment.</summary>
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
