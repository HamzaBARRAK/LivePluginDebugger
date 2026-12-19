using System;
using LPD.Core.Model;

namespace LPD.Core.Registration
{
    /// <summary>Paramètres d'enregistrement d'un step jumeau.</summary>
    public sealed class TwinStepPlan
    {
        public FidelityMode Fidelity { get; set; }
        public int Stage { get; set; }
        public int Mode { get; set; }
        public int Rank { get; set; }

        /// <summary>Le rang d'origine vaut 1 : le jumeau ne peut pas passer avant (spécification, section 6).</summary>
        public bool RankOrderNotGuaranteed { get; set; }

        /// <summary>Le jumeau n'est pas à la même étape ou dans le même mode que l'original.</summary>
        public bool DiffersFromOriginal { get; set; }

        public bool IsSynchronous => Mode == (int)StepMode.Synchronous;
    }

    /// <summary>Calcul du step jumeau selon le réglage de fidélité (spécification, sections 6 et 15.2).</summary>
    public static class TwinStepCalculator
    {
        public static TwinStepPlan Compute(StepDefinition original, FidelityMode fidelity)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));

            var plan = new TwinStepPlan { Fidelity = fidelity };

            if (fidelity == FidelityMode.Faithful)
            {
                // Même étape, même mode, juste avant le step d'origine.
                plan.Stage = original.Stage;
                plan.Mode = original.Mode;
                // Rang d'origine 1 (défaut du Plugin Registration Tool) : à rang égal, le jumeau est passé après l'original
                // (POC du 19/12/2026). Le jumeau prend 0 ; StepRegistrar revient à 1 si Dataverse refuse.
                plan.Rank = Math.Max(0, original.Rank - 1);
                plan.RankOrderNotGuaranteed = original.Rank <= 0;
            }
            else
            {
                // Asynchrone en PostOperation : aucune limite de temps, aucun impact sur l'utilisateur.
                plan.Stage = (int)PipelineStage.PostOperation;
                plan.Mode = (int)StepMode.Asynchronous;
                plan.Rank = Math.Max(1, original.Rank);
            }

            plan.DiffersFromOriginal = plan.Stage != original.Stage || plan.Mode != original.Mode;
            return plan;
        }

        /// <summary>Un step PostOperation asynchrone est déjà fidèle en réglage confortable.</summary>
        public static bool IsNaturallyFaithful(StepDefinition original) =>
            original.Stage == (int)PipelineStage.PostOperation && original.Mode == (int)StepMode.Asynchronous;

        /// <summary>
        /// Indique si une image du step d'origine peut être recopiée sur le jumeau
        /// (pas de PostImage avant PostOperation).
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
