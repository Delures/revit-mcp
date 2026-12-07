using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Shared.Formulas
{
    /// <summary>
    /// The only hand-written part of formula validation: Revit exposes no function list in the
    /// API and RevitAPI.xml has no formula grammar. Names and arity are stable across 2019-2027;
    /// the dimensional rules are enforced in <see cref="FamilyFormulaAnalyzer"/> and are hints,
    /// never a substitute for Revit's own answer.
    /// </summary>
    public sealed class FormulaFunction
    {
        public FormulaFunction(string name, int minArgs, int maxArgs, string rule)
        {
            Name = name;
            MinArgs = minArgs;
            MaxArgs = maxArgs;
            Rule = rule;
        }

        public string Name { get; }
        public int MinArgs { get; }
        public int MaxArgs { get; }
        public string Rule { get; }

        public bool Accepts(int count) => count >= MinArgs && count <= MaxArgs;

        public string ArityText()
        {
            if (MinArgs == MaxArgs) return MinArgs == 1 ? "1 argument" : $"{MinArgs} arguments";
            if (MaxArgs == int.MaxValue) return $"at least {MinArgs} arguments";
            return $"{MinArgs}-{MaxArgs} arguments";
        }
    }

    public static class FormulaFunctionTable
    {
        private static readonly Dictionary<string, FormulaFunction> Functions = Build();

        public static bool TryGet(string name, out FormulaFunction function)
        {
            return Functions.TryGetValue(name ?? string.Empty, out function!);
        }

        public static IEnumerable<FormulaFunction> All => Functions.Values.OrderBy(f => f.Name, StringComparer.Ordinal);

        public static IEnumerable<string> Suggest(string name)
        {
            string wanted = (name ?? string.Empty).ToLowerInvariant();
            if (wanted.Length == 0) return Array.Empty<string>();

            return Functions.Keys
                .Select(candidate => new { candidate, distance = Distance(candidate, wanted) })
                .Where(x => x.distance <= 2 || x.candidate.IndexOf(wanted, StringComparison.Ordinal) >= 0)
                .OrderBy(x => x.distance)
                .Select(x => x.candidate)
                .Take(3)
                .ToList();
        }

        private static Dictionary<string, FormulaFunction> Build()
        {
            var map = new Dictionary<string, FormulaFunction>(StringComparer.Ordinal);
            void Add(FormulaFunction function) => map[function.Name] = function;

            Add(new FormulaFunction("sin", 1, 1, "sin(Angle) -> Number"));
            Add(new FormulaFunction("cos", 1, 1, "cos(Angle) -> Number"));
            Add(new FormulaFunction("tan", 1, 1, "tan(Angle) -> Number"));
            Add(new FormulaFunction("asin", 1, 1, "asin(Number in [-1, 1]) -> Angle"));
            Add(new FormulaFunction("acos", 1, 1, "acos(Number in [-1, 1]) -> Angle"));
            Add(new FormulaFunction("atan", 1, 1, "atan(Number) -> Angle"));
            Add(new FormulaFunction("sqrt", 1, 1, "sqrt(Area) -> Length, sqrt(Number) -> Number"));
            Add(new FormulaFunction("abs", 1, 1, "abs(X) -> X"));
            Add(new FormulaFunction("exp", 1, 1, "exp(Number) -> Number"));
            Add(new FormulaFunction("ln", 1, 1, "ln(Number > 0) -> Number"));
            Add(new FormulaFunction("log", 1, 1, "log(Number > 0) -> Number"));
            Add(new FormulaFunction("round", 1, 1, "round(Number) -> Number; the argument must be unitless"));
            Add(new FormulaFunction("roundup", 1, 1, "roundup(Number) -> Number; the argument must be unitless"));
            Add(new FormulaFunction("rounddown", 1, 1, "rounddown(Number) -> Number; the argument must be unitless"));
            Add(new FormulaFunction("pi", 0, 0, "pi() -> Number"));
            Add(new FormulaFunction("if", 3, 3, "if(Boolean, X, X) -> X; both branches must have the same type"));
            Add(new FormulaFunction("and", 2, int.MaxValue, "and(Boolean, ...) -> Boolean"));
            Add(new FormulaFunction("or", 2, int.MaxValue, "or(Boolean, ...) -> Boolean"));
            Add(new FormulaFunction("not", 1, 1, "not(Boolean) -> Boolean"));
            Add(new FormulaFunction("size_lookup", 3, int.MaxValue, "size_lookup(table, column, default, input...) -> from a CSV lookup table; arguments are not analyzed"));

            return map;
        }

        private static int Distance(string left, string right)
        {
            if (left == right) return 0;
            if (left.Length == 0) return right.Length;
            if (right.Length == 0) return left.Length;

            var previous = new int[right.Length + 1];
            var current = new int[right.Length + 1];

            for (int j = 0; j <= right.Length; j++) previous[j] = j;

            for (int i = 1; i <= left.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= right.Length; j++)
                {
                    int cost = left[i - 1] == right[j - 1] ? 0 : 1;
                    current[j] = Math.Min(
                        Math.Min(current[j - 1] + 1, previous[j] + 1),
                        previous[j - 1] + cost);
                }

                var swap = previous;
                previous = current;
                current = swap;
            }

            return previous[right.Length];
        }
    }
}
