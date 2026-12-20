using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace LPD.Core.Localization
{
    public enum UiLanguage
    {
        Auto,
        English,
        French
    }

    /// <summary>
    /// Textes de l'interface (spécification, section 13.2) : anglais par défaut, français en ressources.
    /// Chaque domaine a sa paire de fichiers <c>Resources/&lt;Domaine&gt;.resx</c> et <c>&lt;Domaine&gt;.fr.resx</c>,
    /// incorporés dans l'assembly (pas d'assembly satellite : XrmToolBox ne les chercherait pas dans le dossier Plugins).
    /// Les clés sont uniques sur l'ensemble des fichiers ; un test vérifie que chaque clé utilisée existe dans les deux langues.
    /// </summary>
    public static class Tr
    {
        private const string Prefix = "LPD.Core.Resources.";
        private const string Suffix = ".resources";

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> French = new Dictionary<string, string>(StringComparer.Ordinal);

        static Tr()
        {
            var assembly = typeof(Tr).Assembly;
            foreach (var name in assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Suffix, StringComparison.Ordinal)) continue;
                var target = name.EndsWith(".fr" + Suffix, StringComparison.Ordinal) ? French : English;
                using (var stream = assembly.GetManifestResourceStream(name))
                using (var reader = new ResourceReader(stream))
                {
                    foreach (DictionaryEntry entry in reader) target[(string)entry.Key] = entry.Value as string;
                }
            }
            IsFrench = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
        }

        /// <summary>Langue en cours. Par défaut, celle de Windows (français si l'interface Windows est en français).</summary>
        public static bool IsFrench { get; private set; }

        public static void SetLanguage(UiLanguage language) =>
            IsFrench = language == UiLanguage.French ||
                       (language == UiLanguage.Auto && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr");

        /// <summary>Texte de la clé dans la langue en cours ; à défaut l'anglais, puis la clé elle-même.</summary>
        public static string T(string key)
        {
            if (IsFrench && French.TryGetValue(key, out var fr) && fr != null) return fr;
            return English.TryGetValue(key, out var en) && en != null ? en : key;
        }

        /// <summary>Texte composite (<c>{0}</c>, <c>{1:N0}</c>…) mis en forme avec la culture courante.</summary>
        public static string F(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);

        internal static IReadOnlyDictionary<string, string> EnglishTexts => English;
        internal static IReadOnlyDictionary<string, string> FrenchTexts => French;
    }

    /// <summary>
    /// Valeurs d'une énumération affichées traduites dans une grille de propriétés : clé « Enum_&lt;Type&gt;_&lt;Valeur&gt; »,
    /// à défaut le nom de la valeur. L'enregistrement des paramètres (XML) garde les noms.
    /// </summary>
    public sealed class TrEnumConverter : EnumConverter
    {
        public TrEnumConverter(Type type) : base(type) { }

        internal static string KeyFor(Type type, object value) => "Enum_" + type.Name + "_" + value;

        public override object ConvertTo(ITypeDescriptorContext context, CultureInfo culture, object value, Type destinationType)
        {
            if (destinationType == typeof(string) && value != null && value.GetType() == EnumType)
            {
                var key = KeyFor(EnumType, value);
                var text = Tr.T(key);
                return text == key ? value.ToString() : text;
            }
            return base.ConvertTo(context, culture, value, destinationType);
        }

        public override object ConvertFrom(ITypeDescriptorContext context, CultureInfo culture, object value)
        {
            if (value is string text)
            {
                foreach (var candidate in Enum.GetValues(EnumType))
                {
                    if (string.Equals(text, Tr.T(KeyFor(EnumType, candidate)), StringComparison.Ordinal)) return candidate;
                }
            }
            return base.ConvertFrom(context, culture, value);
        }
    }

    /// <summary>Nom affiché dans une grille de propriétés, traduit.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
    public sealed class TrDisplayNameAttribute : DisplayNameAttribute
    {
        public TrDisplayNameAttribute(string key) : base(key) { Key = key; }
        public string Key { get; }
        public override string DisplayName => Tr.T(Key);
    }

    /// <summary>Description affichée dans une grille de propriétés, traduite.</summary>
    [AttributeUsage(AttributeTargets.All)]
    public sealed class TrDescriptionAttribute : DescriptionAttribute
    {
        public TrDescriptionAttribute(string key) : base(key) { Key = key; }
        public string Key { get; }
        public override string Description => Tr.T(Key);
    }

    /// <summary>Catégorie d'une grille de propriétés, traduite.</summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class TrCategoryAttribute : CategoryAttribute
    {
        public TrCategoryAttribute(string key) : base(key) { }
        protected override string GetLocalizedString(string value) => Tr.T(value);
    }
}
