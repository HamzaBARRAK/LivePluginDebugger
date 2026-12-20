using System;
using LPD.Core.Model;

namespace LPD.Core.Registration
{
    /// <summary>Registration settings of a twin step.</summary>
    public sealed class TwinStepPlan
    {
        public FidelityMode Fidelity { get; set; }
        public int Stage { get; set; }
        public int Mode { get; set; }
        public int Rank { get; set; }

        /// <summary>The original rank is 1: the twin cannot run before it (specification, section 6).</summary>
        public bool RankOrderNotGuaranteed { get; set; }

        /// <summary>The twin is not at the same stage or in the same mode as the original.</summary>
        public bool DiffersFromOriginal { get; set; }

        public bool IsSynchronous => Mode == (int)StepMode.Synchronous;
    }

    /// <summary>Computes the twin step according to the fidelity setting (specification, sections 6 and 15.2).</summary>
    public static class TwinStepCalculator
    {
        public static TwinStepPlan Compute(StepDefinition original, FidelityMode fidelity)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));

            var plan = new TwinStepPlan { Fidelity = fidelity };

            if (fidelity == FidelityMode.Faithful)
            {
                // Same stage, same mode, just before the original step.
                plan.Stage = original.Stage;
                plan.Mode = original.Mode;
                // Original rank 1 (Plugin Registration Tool default): at equal rank, the twin ran after the original
                // (POC of 2026-12-19). The twin takes 0; StepRegistrar falls back to 1 if Dataverse rejects it.
                plan.Rank = Math.Max(0, original.Rank - 1);
                plan.RankOrderNotGuaranteed = original.Rank <= 0;
            }
            else
            {
                // Asynchronous in PostOperation: no time limit, no impact on the user.
                plan.Stage = (int)PipelineStage.PostOperation;
                plan.Mode = (int)StepMode.Asynchronous;
                plan.Rank = Math.Max(1, original.Rank);
            }

            plan.DiffersFromOriginal = plan.Stage != original.Stage || plan.Mode != original.Mode;
            return plan;
        }

        /// <summary>An asynchronous PostOperation step is already faithful under the comfortable setting.</summary>
        public static bool IsNaturallyFaithful(StepDefinition original) =>
            original.Stage == (int)PipelineStage.PostOperation && original.Mode == (int)StepMode.Asynchronous;

        /// <summary>
        /// Tells whether an image of the original step can be copied to the twin
        /// (no PostImage before PostOperation).
        /// </summary>
        public static int? TwinImageType(StepImageDefinition image, TwinStepPlan plan)
        {
            if (plan.Stage >= (int)PipelineStage.PostOperation) return image.ImageType;

            if (image.ImageType == (int)ImageType.PostImage) return null;
            if (image.ImageType == (int)ImageType.Both) return (int)ImageType.PreImage;
            return image.ImageType;
        }
    }
}
