using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Rules XrmToolBox imposes on the tool's code.</summary>
    public class XrmToolBoxRulesTests
    {
        private static string SourceFolder()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LivePluginDebugger.sln"))) dir = dir.Parent;
            Assert.NotNull(dir);
            return Path.Combine(dir.FullName, "src", "LPD.XTB");
        }

        [Fact]
        public void ExecuteMethod_is_never_given_a_lambda()
        {
            // Without a connection, XrmToolBox throws "The Action of an Execute Method must not be a lambda" (acceptance test of 2026-12-20).
            var lambda = new Regex(@"ExecuteMethod\s*\(\s*(\(|delegate\b|\w+\s*=>)", RegexOptions.Compiled);
            var offenders = Directory.GetFiles(SourceFolder(), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(@"\obj\"))
                .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
                .Where(l => lambda.IsMatch(l.Text))
                .Select(l => $"{l.File}:{l.Line}")
                .ToList();

            Assert.True(offenders.Count == 0, "ExecuteMethod with a lambda: " + string.Join(", ", offenders));
        }
    }
}
