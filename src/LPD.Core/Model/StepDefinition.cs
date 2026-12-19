using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Model
{
    /// <summary>Image d'un step enregistré (sdkmessageprocessingstepimage).</summary>
    [DataContract]
    public sealed class StepImageDefinition
    {
        [DataMember] public Guid Id { get; set; }
        [DataMember] public string Name { get; set; }
        [DataMember] public string EntityAlias { get; set; }
        [DataMember] public int ImageType { get; set; }

        /// <summary>Colonnes de l'image, séparées par des virgules ; vide = toutes.</summary>
        [DataMember] public string Attributes { get; set; }

        [DataMember] public string MessagePropertyName { get; set; }

        public bool IsPre => ImageType == (int)Model.ImageType.PreImage || ImageType == (int)Model.ImageType.Both;
        public bool IsPost => ImageType == (int)Model.ImageType.PostImage || ImageType == (int)Model.ImageType.Both;
    }

    /// <summary>Step enregistré dans l'environnement pour une classe de la DLL (sdkmessageprocessingstep).</summary>
    [DataContract]
    public sealed class StepDefinition
    {
        [DataMember] public Guid Id { get; set; }
        [DataMember] public string Name { get; set; }
        [DataMember] public string PluginTypeName { get; set; }
        [DataMember] public Guid PluginTypeId { get; set; }
        [DataMember] public Guid MessageId { get; set; }
        [DataMember] public string MessageName { get; set; }
        [DataMember] public Guid? MessageFilterId { get; set; }

        /// <summary>Nom logique de la table ; vide pour un message global.</summary>
        [DataMember] public string PrimaryEntity { get; set; }

        [DataMember] public int Stage { get; set; }
        [DataMember] public int Mode { get; set; }
        [DataMember] public int Rank { get; set; }
        [DataMember] public string FilteringAttributes { get; set; }
        [DataMember] public bool IsDisabled { get; set; }
        [DataMember] public Guid? ImpersonatingUserId { get; set; }
        [DataMember] public string UnsecureConfiguration { get; set; }
        [DataMember] public Guid? SecureConfigurationId { get; set; }
        [DataMember] public string RegisteredAssemblyName { get; set; }
        [DataMember] public string RegisteredAssemblyVersion { get; set; }
        [DataMember] public List<StepImageDefinition> Images { get; set; } = new List<StepImageDefinition>();

        /// <summary>
        /// Configuration sécurisée : jamais sérialisée (ni registre, ni captures, ni journaux).
        /// </summary>
        [IgnoreDataMember] public string SecureConfiguration { get; set; }

        /// <summary>Vrai si la configuration sécurisée existe mais n'a pas pu être lue (droits).</summary>
        [IgnoreDataMember] public bool SecureConfigurationUnreadable { get; set; }

        public bool IsGlobalMessage => string.IsNullOrEmpty(PrimaryEntity) || PrimaryEntity == "none";

        public string DisplayLabel =>
            $"{MessageName} · {(IsGlobalMessage ? "(global)" : PrimaryEntity)} · {EnumText.ShortStage(Stage)} · {EnumText.Mode(Mode)} · {Rank}";

        public override string ToString() => DisplayLabel;
    }
}
