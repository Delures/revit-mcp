using System;

namespace RevitMCP.Shared.Formulas
{
    /// <summary>
    /// Revit formula dimensions and the arithmetic rules between them.
    /// Named dimensions come from the parameter spec; anything not modelled stays "Other" and
    /// is never used to raise a warning, because the oracle is always Revit itself.
    /// </summary>
    public static class FormulaDimensions
    {
        public const string Number = "Number";
        public const string Length = "Length";
        public const string Area = "Area";
        public const string Volume = "Volume";
        public const string Angle = "Angle";
        public const string Boolean = "Boolean";
        public const string Text = "Text";
        public const string Other = "Other";
        public const string Unknown = "Unknown";

        /// <summary>
        /// Maps a parameter data type to a formula dimension.
        /// 2019-2021 pass a ParameterType name ("Length"), 2022+ a spec TypeId
        /// ("autodesk.spec:spec.length-1.0.0"); the label is only a fallback.
        /// </summary>
        public static string FromSpec(string? dataTypeId, string? dataTypeLabel)
        {
            string id = (dataTypeId ?? string.Empty).Trim().ToLowerInvariant();
            string label = (dataTypeLabel ?? string.Empty).Trim().ToLowerInvariant();

            if (Matches(id, label, "length", "spec.length", ":length-")) return Length;
            if (Matches(id, label, "area", "spec.area", ":area-")) return Area;
            if (Matches(id, label, "volume", "spec.volume", ":volume-")) return Volume;
            if (Matches(id, label, "angle", "spec.angle", ":angle-")) return Angle;
            if (Matches(id, label, "integer", "int.integer", "spec.int", ":int-", ":integer-")) return Number;
            if (Matches(id, label, "number", "spec.number", ":number-")) return Number;
            if (Matches(id, label, "yesno", "spec.bool", ":bool-", "spec.boolean") ||
                Matches(id, label, "yes/no", "spec.boolean")) return Boolean;
            if (Matches(id, label, "text", "string.text", "spec.string", ":string-", ":text-")) return Text;
            if (Matches(id, label, "material", "reference.material")) return Other;
            if (id.Length == 0 && label.Length == 0) return Unknown;

            return Other;
        }

        private static bool Matches(string id, string label, string idToken, params string[] typeIdTokens)
        {
            if (id == idToken || label == idToken) return true;

            // ForgeTypeId is versioned and namespaced ("autodesk.spec.aec:length-2.0.1"), so the
            // spec token sits after a colon and before a version suffix, not at the start.
            foreach (string token in typeIdTokens)
            {
                if (id.IndexOf(token, StringComparison.Ordinal) >= 0) return true;
            }

            return false;
        }

        public static bool IsKnown(string? dimension)
        {
            return !string.IsNullOrEmpty(dimension) && dimension != Unknown;
        }

        public static bool IsNumeric(string? dimension)
        {
            return dimension == Number || dimension == Length || dimension == Area ||
                   dimension == Volume || dimension == Angle || dimension == Other;
        }

        /// <summary>Product of two dimensions; Unknown when the result has no Revit spec.</summary>
        public static string Multiply(string left, string right)
        {
            if (left == Unknown || right == Unknown) return Unknown;
            if (left == Number) return right;
            if (right == Number) return left;
            if (left == Length && right == Length) return Area;
            if ((left == Length && right == Area) || (left == Area && right == Length)) return Volume;
            if (left == Other || right == Other) return Other;
            return Unknown;
        }

        /// <summary>Quotient of two dimensions; same dimensions cancel to Number.</summary>
        public static string Divide(string left, string right)
        {
            if (left == Unknown || right == Unknown) return Unknown;
            if (right == Number) return left;
            if (left == right) return Number;
            if (left == Area && right == Length) return Length;
            if (left == Volume && right == Length) return Area;
            if (left == Volume && right == Area) return Length;
            return Unknown;
        }

        /// <summary>Dimension of base^exponent, or null when it has no Revit spec.</summary>
        public static string? Power(string baseDimension, double exponent)
        {
            if (baseDimension == Unknown) return Unknown;
            if (baseDimension == Number) return Number;
            if (exponent == 1) return baseDimension;
            if (exponent == 0) return Number;

            if (baseDimension == Length)
            {
                if (exponent == 2) return Area;
                if (exponent == 3) return Volume;
                if (exponent == 0.5) return null;
            }

            if (baseDimension == Area && exponent == 0.5) return Length;

            return null;
        }

        /// <summary>
        /// Whether a formula result can be assigned to a parameter of the target dimension.
        /// Unknown/Other never produce a mismatch (the oracle decides).
        /// </summary>
        public static bool Compatible(string target, string result)
        {
            if (target == Unknown || result == Unknown) return true;
            if (target == Other || result == Other) return true;
            return target == result;
        }
    }
}
