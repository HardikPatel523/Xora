using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Xora.Analysis.Trace
{
    public enum TraceMaskingMode
    {
        /// <summary>Mask user ids and values that look personal (by column name or by pattern). Default.</summary>
        PersonalData,

        /// <summary>Mask every captured and inferred value; only structure (names, timings, SQL shape) is shown.</summary>
        AllValues,

        /// <summary>Show everything (the trace stays local either way).</summary>
        Off,
    }

    /// <summary>
    /// Decides which trace values are shown masked. Values are masked on display only; a value is revealed when the user
    /// asks for it (per value or for the whole trace), never automatically.
    /// </summary>
    public sealed class TraceMasker
    {
        public const string Mask = "••••••";

        private static readonly string[] SensitiveColumnParts =
        {
            "NAME", "EMAIL", "MAIL", "PHONE", "MOBILE", "TELEFAX", "ADDRESS", "STREET", "ZIPCODE",
            "BANKACCOUNT", "IBAN", "SWIFT", "CREDITCARD", "CARDNUM", "TAXREG", "VATNUM", "TAXID",
            "PERSONNELNUMBER", "IDENTIFICATIONNUMBER", "PASSPORT", "BIRTH", "GENDER", "PASSWORD", "SECRET", "TOKEN",
            "USERID", "NETWORKALIAS", "NETWORKDOMAIN", "USERSID", "LOGIN", "IPADDRESS", "SALARY",
        };

        /// <summary>Short words that would hit unrelated columns as substrings (SALESID, CAPACITY): matched as whole column names.</summary>
        private static readonly string[] SensitiveColumnNames = { "SID", "SSN", "CITY", "FAX", "WAGE", "PIN", "DOB" };

        private static readonly string[] NonSensitiveColumns = { "TABLEID", "RECID", "DATAAREAID", "PARTITION", "RECVERSION" };

        /// <summary>Technical names (metadata, not people): a column ending with one of these is not treated as personal.</summary>
        private static readonly string[] TechnicalNameSuffixes =
        {
            "TABLENAME", "FIELDNAME", "CLASSNAME", "METHODNAME", "MENUITEMNAME", "FORMNAME", "REPORTNAME", "ELEMENTNAME", "OBJECTNAME",
            "MODELNAME", "DESIGNNAME", "FEATURENAME", "ENTITYNAME", "PROPERTYNAME", "PARAMETERNAME", "TYPENAME", "SERVICENAME",
            "OPERATIONNAME", "QUERYNAME", "CONTROLNAME", "DATASOURCENAME", "INDEXNAME", "ENUMNAME", "LABELNAME", "FLIGHTNAME", "KEYNAME",
        };

        private static readonly Regex Email = new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);
        private static readonly Regex Sid = new Regex(@"\bS-1-\d+(?:-\d+){2,}\b", RegexOptions.CultureInvariant);
        private static readonly Regex Phone = new Regex(@"^\+?[\d\s().\-]{8,20}$", RegexOptions.CultureInvariant);
        private static readonly Regex Iban = new Regex(@"^[A-Z]{2}\d{2}[A-Z0-9]{11,30}$", RegexOptions.CultureInvariant);
        private static readonly Regex Card = new Regex(@"^(?:\d[ -]?){13,19}$", RegexOptions.CultureInvariant);
        private static readonly Regex Ip = new Regex(@"^\d{1,3}(?:\.\d{1,3}){3}$", RegexOptions.CultureInvariant);

        public TraceMasker(TraceMaskingMode mode)
        {
            Mode = mode;
        }

        public TraceMaskingMode Mode { get; }

        /// <summary>True when the user asked to show every value of this trace unmasked.</summary>
        public bool RevealAll { get; set; }

        public bool MasksUsers => Mode != TraceMaskingMode.Off && !RevealAll;

        public static bool IsSensitiveColumn(string column)
        {
            if (string.IsNullOrEmpty(column))
            {
                return false;
            }

            var c = column.ToUpperInvariant();
            if (NonSensitiveColumns.Contains(c) || TechnicalNameSuffixes.Any(s => c.EndsWith(s, StringComparison.Ordinal)))
            {
                return false;
            }

            return SensitiveColumnNames.Contains(c) || SensitiveColumnParts.Any(part => c.Contains(part));
        }

        public static bool LooksPersonal(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var v = value.Trim();
            if (Email.IsMatch(v) || Sid.IsMatch(v) || Ip.IsMatch(v) || Iban.IsMatch(v.Replace(" ", string.Empty)))
            {
                return true;
            }

            var digits = v.Count(char.IsDigit);
            return (Phone.IsMatch(v) && digits >= 8 && v.Any(c => c == ' ' || c == '-' || c == '+' || c == '(')) ||
                   (Card.IsMatch(v) && digits >= 13 && LuhnValid(v));
        }

        /// <summary>Whether a value (of the given column, when known) is shown masked.</summary>
        public bool ShouldMask(string value, string column)
        {
            if (Mode == TraceMaskingMode.Off || RevealAll || string.IsNullOrEmpty(value))
            {
                return false;
            }

            return Mode == TraceMaskingMode.AllValues || IsSensitiveColumn(column) || LooksPersonal(value);
        }

        public string Show(string value, string column) => ShouldMask(value, column) ? Mask : value;

        /// <summary>Masks personal-looking literals (and, in <see cref="TraceMaskingMode.AllValues"/>, every literal) in SQL text.</summary>
        public string ShowSql(string sql)
        {
            if (string.IsNullOrEmpty(sql) || Mode == TraceMaskingMode.Off || RevealAll)
            {
                return sql;
            }

            var masked = Regex.Replace(sql, @"N?'((?:[^']|'')*)'", m =>
            {
                var text = m.Groups[1].Value.Replace("''", "'");
                return Mode == TraceMaskingMode.AllValues || LooksPersonal(text) ? "'" + Mask + "'" : m.Value;
            }, RegexOptions.CultureInvariant);
            return Mode == TraceMaskingMode.AllValues ? masked : Email.Replace(masked, Mask);
        }

        /// <summary>Masks e-mail addresses and SIDs inside free text such as session ids.</summary>
        public string ShowText(string text) =>
            string.IsNullOrEmpty(text) || Mode == TraceMaskingMode.Off || RevealAll ? text : Sid.Replace(Email.Replace(text, Mask), Mask);

        private static bool LuhnValid(string value)
        {
            var digits = value.Where(char.IsDigit).Select(c => c - '0').Reverse().ToList();
            var sum = 0;
            for (var i = 0; i < digits.Count; i++)
            {
                var d = digits[i];
                if (i % 2 == 1)
                {
                    d *= 2;
                    if (d > 9)
                    {
                        d -= 9;
                    }
                }

                sum += d;
            }

            return sum % 10 == 0;
        }
    }
}
