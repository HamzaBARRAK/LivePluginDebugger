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
    /// UI strings (specification, section 13.2): English by default, French in resources.
    /// Each domain has its pair of files <c>Resources/&lt;Domain&gt;.resx</c> and <c>&lt;Domain&gt;.fr.resx</c>,
    /// embedded in the assembly (no satellite assembly: XrmToolBox would not look for them in the Plugins folder).
    /// Keys are unique across all files; a test checks that every key in use exists in both languages.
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

        /// <summary>Current language. Defaults to the Windows one (French if the Windows UI is in French).</summary>
        public static bool IsFrench { get; private set; }

        public static void SetLanguage(UiLanguage language) =>
            IsFrench = language == UiLanguage.French ||
                       (language == UiLanguage.Auto && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr");

        /// <summary>Text for the key in the current language; falls back to English, then to the key itself.</summary>
        public static string T(string key)
        {
            if (IsFrench && French.TryGetValue(key, out var fr) && fr != null) return fr;
            return English.TryGetValue(key, out var en) && en != null ? en : key;
        }

        /// <summary>Composite text (<c>{0}</c>, <c>{1:N0}</c>…) formatted with the current culture.</summary>
        /// <summary>
        /// Culture of the tool's language, for numbers and dates in texts: "17.0 s" in English, "17,0 s" in French,
        /// whatever the regional settings of Windows.
        /// </summary>
        public static CultureInfo Culture => IsFrench ? CultureInfo.GetCultureInfo("fr-FR") : CultureInfo.GetCultureInfo("en-US");

        public static string F(string key, params object[] args) => string.Format(Culture, T(key), args);

        internal static IReadOnlyDictionary<string, string> EnglishTexts => English;
        internal static IReadOnlyDictionary<string, string> FrenchTexts => French;
    }

    /// <summary>
    /// Enum values displayed translated in a property grid: key "Enum_&lt;Type&gt;_&lt;Value&gt;",
    /// falling back to the value name. Saved settings (XML) keep the names.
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

    /// <summary>Translated display name in a property grid.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
    public sealed class TrDisplayNameAttribute : DisplayNameAttribute
    {
        public TrDisplayNameAttribute(string key) : base(key) { Key = key; }
        public string Key { get; }
        public override string DisplayName => Tr.T(Key);
    }

    /// <summary>Translated description in a property grid.</summary>
    [AttributeUsage(AttributeTargets.All)]
    public sealed class TrDescriptionAttribute : DescriptionAttribute
    {
        public TrDescriptionAttribute(string key) : base(key) { Key = key; }
        public string Key { get; }
        public override string Description => Tr.T(Key);
    }

    /// <summary>Translated category in a property grid.</summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class TrCategoryAttribute : CategoryAttribute
    {
        public TrCategoryAttribute(string key) : base(key) { }
        protected override string GetLocalizedString(string value) => Tr.T(value);
    }
}
