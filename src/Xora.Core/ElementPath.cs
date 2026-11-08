using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Xora.Core
{
    /// <summary>
    /// A parsed cross-reference path such as <c>/Classes/SalesFormLetter/Methods/run</c> or
    /// <c>/Forms/CustTable/Controls/AddressBooks/Methods/jumpRef</c>. The path string is the identity
    /// used everywhere in Xora (graph node ids, navigation, xref lookups).
    /// </summary>
    public sealed class ElementPath : IEquatable<ElementPath>
    {
        public const int MaxLength = 450; // DYNAMICSXREFDB Names.Path is nvarchar(450)

        private static readonly Regex ValidPath =
            new Regex(@"^/[A-Za-z]+(/[A-Za-z0-9_@.\-]+){1,12}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private ElementPath(string value, string root, string elementName, IReadOnlyList<string> inner, string methodName)
        {
            Value = value;
            Root = root;
            ElementName = elementName;
            InnerSegments = inner;
            MethodName = methodName;
        }

        /// <summary>The full path, e.g. <c>/Classes/SalesFormLetter/Methods/run</c>.</summary>
        public string Value { get; }

        /// <summary>The root folder, e.g. <c>Classes</c>.</summary>
        public string Root { get; }

        /// <summary>The root element name, e.g. <c>SalesFormLetter</c>.</summary>
        public string ElementName { get; }

        /// <summary>Segments between the element and the method, e.g. <c>Controls, AddressBooks</c>.</summary>
        public IReadOnlyList<string> InnerSegments { get; }

        /// <summary>The method name when the path points to a method; otherwise null.</summary>
        public string MethodName { get; }

        public bool IsMethod => MethodName != null;

        /// <summary>Friendly element kind (Class, Table, Form, …) or the raw root.</summary>
        public string ElementKind => ElementKinds.ByCodeRoot(Root)?.Kind ?? Root;

        /// <summary>Human-readable kind, e.g. "Data entity".</summary>
        public string ElementKindDisplay => ElementKinds.ByCodeRoot(Root)?.Display ?? Root;

        /// <summary>Path of the root element, e.g. <c>/Classes/SalesFormLetter</c>.</summary>
        public string ElementRootPath => "/" + Root + "/" + ElementName;

        /// <summary>Path of the method owner (element or nested control/data source).</summary>
        public string OwnerPath => IsMethod ? Value.Substring(0, Value.Length - ("/Methods/" + MethodName).Length) : Value;

        /// <summary>The nested owner name (control, data source) when the method is not on the root element.</summary>
        public string InnerOwnerName => InnerSegments.Count >= 2 ? InnerSegments[InnerSegments.Count - 1] : null;

        /// <summary>Display text for the owner, e.g. <c>CustTable › AddressBooks</c>.</summary>
        public string OwnerDisplay => InnerOwnerName == null ? ElementName : ElementName + " › " + InnerOwnerName;

        /// <summary>Display text such as <c>SalesFormLetter.run</c>.</summary>
        public string Display => IsMethod ? OwnerDisplay + "." + MethodName : OwnerDisplay;

        public static bool IsValid(string path) =>
            !string.IsNullOrEmpty(path) && path.Length <= MaxLength && ValidPath.IsMatch(path);

        public static bool TryParse(string path, out ElementPath result)
        {
            result = null;
            if (!IsValid(path))
            {
                return false;
            }

            var segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                return false;
            }

            string method = null;
            var innerEnd = segments.Length;
            if (segments.Length >= 4 && string.Equals(segments[segments.Length - 2], "Methods", StringComparison.Ordinal))
            {
                method = segments[segments.Length - 1];
                innerEnd = segments.Length - 2;
            }

            var inner = segments.Skip(2).Take(Math.Max(0, innerEnd - 2)).ToArray();
            result = new ElementPath(path, segments[0], segments[1], inner, method);
            return true;
        }

        public static ElementPath Parse(string path) =>
            TryParse(path, out var result) ? result : throw new FormatException("Not a valid cross-reference path: " + path);

        /// <summary>Builds a method path for a root element kind (Class, Table, Form, …).</summary>
        public static string ForMethod(string elementKind, string elementName, string methodName, params string[] inner)
        {
            var root = ElementKinds.ByKind(elementKind)?.CodeRoot ?? elementKind;
            var middle = inner == null || inner.Length == 0 ? string.Empty : "/" + string.Join("/", inner);
            return "/" + root + "/" + elementName + middle + "/Methods/" + methodName;
        }

        /// <summary>Sibling method path on the same owner, e.g. CoC wrapper name on another class.</summary>
        public string WithOwner(string ownerPath) => ownerPath + "/Methods/" + MethodName;

        public bool Equals(ElementPath other) => other != null && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object obj) => Equals(obj as ElementPath);

        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

        public override string ToString() => Value;
    }
}
