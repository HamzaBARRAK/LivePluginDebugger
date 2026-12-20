using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LPD.Core.Localization;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Textes de l'interface (spécification, section 13.2) : chaque clé existe en anglais et en français.</summary>
    public class LocalizationTests
    {
        private static readonly Regex KeyUse = new Regex(@"\bTr(?:\.T|\.F|DisplayName|Description|Category)\(\s*""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex Placeholder = new Regex(@"\{(\d+)(?:[,:][^}]*)?\}", RegexOptions.Compiled);

        private static string SourceFolder()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LivePluginDebugger.sln"))) dir = dir.Parent;
            Assert.NotNull(dir);
            return Path.Combine(dir.FullName, "src");
        }

        [Fact]
        public void Every_key_used_in_code_exists_in_both_languages()
        {
            var used = Directory.GetFiles(SourceFolder(), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
                .SelectMany(f => KeyUse.Matches(File.ReadAllText(f)).Cast<Match>().Select(m => m.Groups[1].Value))
                .Distinct()
                .ToList();

            var missingEnglish = used.Where(k => !Tr.EnglishTexts.ContainsKey(k)).ToList();
            var missingFrench = used.Where(k => !Tr.FrenchTexts.ContainsKey(k)).ToList();
            Assert.True(missingEnglish.Count == 0, "Missing in English: " + string.Join(", ", missingEnglish));
            Assert.True(missingFrench.Count == 0, "Missing in French: " + string.Join(", ", missingFrench));
        }

        [Fact]
        public void Both_languages_have_the_same_keys_and_placeholders()
        {
            var onlyEnglish = Tr.EnglishTexts.Keys.Except(Tr.FrenchTexts.Keys).ToList();
            var onlyFrench = Tr.FrenchTexts.Keys.Except(Tr.EnglishTexts.Keys).ToList();
            Assert.True(onlyEnglish.Count == 0, "Only in English: " + string.Join(", ", onlyEnglish));
            Assert.True(onlyFrench.Count == 0, "Only in French: " + string.Join(", ", onlyFrench));

            var mismatched = Tr.EnglishTexts.Keys
                .Where(k => !Placeholders(Tr.EnglishTexts[k]).SequenceEqual(Placeholders(Tr.FrenchTexts[k])))
                .ToList();
            Assert.True(mismatched.Count == 0, "Placeholders differ: " + string.Join(", ", mismatched));
        }

        [Fact]
        public void Language_switch_changes_the_text()
        {
            try
            {
                Tr.SetLanguage(UiLanguage.English);
                Assert.Equal("Cancel", Tr.T("Common_Cancel"));
                Tr.SetLanguage(UiLanguage.French);
                Assert.Equal("Annuler", Tr.T("Common_Cancel"));
                Assert.Equal("Unknown_key", Tr.T("Unknown_key"));
            }
            finally
            {
                Tr.SetLanguage(UiLanguage.Auto);
            }
        }

        [Fact]
        public void Enum_values_are_shown_translated_and_read_back()
        {
            try
            {
                Tr.SetLanguage(UiLanguage.French);
                var converter = new TrEnumConverter(typeof(LPD.Core.Model.CallerScopeMode));
                Assert.Equal("Mes appels", converter.ConvertToString(LPD.Core.Model.CallerScopeMode.Mine));
                Assert.Equal(LPD.Core.Model.CallerScopeMode.All, converter.ConvertFromString("Tous les appels"));
                Assert.Equal(LPD.Core.Model.CallerScopeMode.Users, converter.ConvertFromString("Users")); // nom brut encore accepté
            }
            finally
            {
                Tr.SetLanguage(UiLanguage.Auto);
            }
        }

        private static int[] Placeholders(string text) =>
            Placeholder.Matches(text ?? string.Empty).Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(i => i).ToArray();
    }
}
