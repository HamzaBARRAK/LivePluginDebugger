using System;
using System.Linq;

namespace MergedPlugin.Utility
{
    public static class TextHelper
    {
        /// <summary>"  contoso   ltd " → "Contoso Ltd".</summary>
        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            var words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1).ToLowerInvariant());
            return string.Join(" ", words);
        }
    }
}
