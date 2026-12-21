using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;

namespace LPD.Core.Service
{
    /// <summary>
    /// Typed values typed by the user for a workflow activity argument or a Custom API parameter, and their display.
    /// Numbers accept the invariant and the current culture; dates are UTC ("2026-12-21 14:30"); a record is
    /// "table:id", an id alone when the table is known, or a Dataverse record URL.
    /// </summary>
    public static class ArgumentValues
    {
        public const string StringType = "System.String";
        public const string IntType = "System.Int32";
        public const string DecimalType = "System.Decimal";
        public const string DoubleType = "System.Double";
        public const string BoolType = "System.Boolean";
        public const string DateTimeType = "System.DateTime";
        public const string GuidType = "System.Guid";
        public const string StringArrayType = "System.String[]";
        public const string MoneyType = "Microsoft.Xrm.Sdk.Money";
        public const string OptionSetType = "Microsoft.Xrm.Sdk.OptionSetValue";
        public const string ReferenceType = "Microsoft.Xrm.Sdk.EntityReference";

        private static readonly Regex RecordUrl = new Regex(@"[?&]etn=(?<table>[a-z0-9_]+).*?[?&]id=(?<id>[{(]?[0-9a-f\-]{36}[)}]?)|[?&]id=(?<id2>[{(]?[0-9a-f\-]{36}[)}]?).*?[?&]etn=(?<table2>[a-z0-9_]+)",
            RegexOptions.IgnoreCase);

        /// <summary>True if the type can be typed in a text box.</summary>
        public static bool IsSupported(string typeName) =>
            new[] { StringType, IntType, DecimalType, DoubleType, BoolType, DateTimeType, GuidType, StringArrayType, MoneyType, OptionSetType, ReferenceType }
                .Contains(typeName, StringComparer.Ordinal);

        /// <summary>Typed value of the text; null for an empty text. <see cref="FormatException"/> with a readable message otherwise.</summary>
        public static object Parse(string text, string typeName, string referenceTarget = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return typeName == StringType && text != null && text.Length > 0 ? text : null;
            var value = text.Trim();
            try
            {
                switch (typeName)
                {
                    case StringType: return text;
                    case IntType: return int.Parse(Number(value), NumberStyles.Integer, CultureInfo.InvariantCulture);
                    case DecimalType: return ParseDecimal(value);
                    case DoubleType: return double.Parse(Number(value), NumberStyles.Float, CultureInfo.InvariantCulture);
                    case MoneyType: return new Money(ParseDecimal(value));
                    case OptionSetType: return new OptionSetValue(int.Parse(Number(value), NumberStyles.Integer, CultureInfo.InvariantCulture));
                    case BoolType: return ParseBool(value);
                    case DateTimeType: return ParseDate(value);
                    case GuidType: return Guid.Parse(value.Trim('{', '}', '(', ')'));
                    case StringArrayType: return text.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
                    case ReferenceType: return ParseReference(value, referenceTarget);
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is ArgumentException)
            {
                throw new FormatException(Tr.F("Args_Invalid", text, Describe(typeName)), ex);
            }
            throw new FormatException(Tr.F("Args_Unsupported", Describe(typeName)));
        }

        /// <summary>Text of a value, readable by <see cref="Parse"/>.</summary>
        public static string Format(object value)
        {
            switch (value)
            {
                case null: return string.Empty;
                case string s: return s;
                // Dataverse returns money and decimals with their full scale (2500000.0000000000): trailing zeros dropped.
                case Money m: return FormatDecimal(m.Value);
                case decimal d: return FormatDecimal(d);
                case OptionSetValue o: return o.Value.ToString(CultureInfo.InvariantCulture);
                case EntityReference r: return r.LogicalName + ":" + r.Id;
                case DateTime d: return (d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                case bool b: return b ? "true" : "false";
                case string[] lines: return string.Join("; ", lines);
                case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
                default: return value.ToString();
            }
        }

        private static string FormatDecimal(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

        /// <summary>Short type name for the user (Money, EntityReference → account…).</summary>
        public static string Describe(string typeName, string referenceTarget = null)
        {
            var name = string.IsNullOrEmpty(typeName) ? "?" : typeName.Substring(typeName.LastIndexOf('.') + 1);
            return string.IsNullOrEmpty(referenceTarget) ? name : name + " (" + referenceTarget + ")";
        }

        // Comma as decimal separator ("12,5"): accepted when there is no other separator.
        private static string Number(string value) =>
            value.IndexOf(',') >= 0 && value.IndexOf('.') < 0 ? value.Replace(',', '.') : value.Replace(" ", string.Empty).Replace(" ", string.Empty);

        private static decimal ParseDecimal(string value) => decimal.Parse(Number(value), NumberStyles.Number, CultureInfo.InvariantCulture);

        private static bool ParseBool(string value)
        {
            switch (value.ToLowerInvariant())
            {
                case "true": case "1": case "yes": case "oui": case "vrai": return true;
                case "false": case "0": case "no": case "non": case "faux": return false;
                default: throw new FormatException();
            }
        }

        private static DateTime ParseDate(string value)
        {
            var styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, styles, out var date)) return date;
            return DateTime.Parse(value, CultureInfo.CurrentCulture, styles);
        }

        private static EntityReference ParseReference(string value, string referenceTarget)
        {
            var url = RecordUrl.Match(value);
            if (url.Success)
            {
                var table = url.Groups["table"].Success ? url.Groups["table"].Value : url.Groups["table2"].Value;
                var id = url.Groups["id"].Success ? url.Groups["id"].Value : url.Groups["id2"].Value;
                return new EntityReference(table.ToLowerInvariant(), Guid.Parse(id.Trim('{', '}', '(', ')')));
            }

            var colon = value.IndexOf(':');
            if (colon > 0) return new EntityReference(value.Substring(0, colon).Trim().ToLowerInvariant(), Guid.Parse(value.Substring(colon + 1).Trim().Trim('{', '}')));
            if (string.IsNullOrEmpty(referenceTarget)) throw new FormatException();
            return new EntityReference(referenceTarget, Guid.Parse(value.Trim('{', '}', '(', ')')));
        }
    }
}
