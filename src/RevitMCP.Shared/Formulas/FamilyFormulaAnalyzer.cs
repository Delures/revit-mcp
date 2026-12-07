using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitMCP.Shared.Formulas
{
    public enum FormulaIssueSeverity
    {
        Error,
        Warning
    }

    /// <summary>
    /// One structural error (Revit will reject the formula) or one dimensional hint
    /// (Revit may reject it; the oracle decides).
    /// </summary>
    public sealed class FormulaIssue
    {
        public FormulaIssueSeverity Severity { get; set; }
        public string? Node { get; set; }
        public string? Expected { get; set; }
        public string? Actual { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormulaParameterInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Dimension { get; set; } = FormulaDimensions.Unknown;
        public bool IsReporting { get; set; }
        public bool IsInstance { get; set; }
    }

    /// <summary>One subexpression with its source span and nesting depth.</summary>
    public sealed class FormulaFragment
    {
        public string Text { get; set; } = string.Empty;
        public int Start { get; set; }
        public int End { get; set; }
        public int Depth { get; set; }
        public string Kind { get; set; } = string.Empty;
    }

    public sealed class FormulaAnalysis
    {
        public string? Formula { get; set; }
        public string TargetDimension { get; set; } = FormulaDimensions.Unknown;
        public string? ResultDimension { get; set; }
        public List<FormulaIssue> Errors { get; } = new List<FormulaIssue>();
        public List<FormulaIssue> Warnings { get; } = new List<FormulaIssue>();

        /// <summary>Parameters the formula actually references, resolved against the family.</summary>
        public List<FormulaParameterInfo> ReferencedParameters { get; } = new List<FormulaParameterInfo>();

        /// <summary>
        /// Subexpressions, deepest first: used to localize a Revit rejection to the smallest
        /// fragment that Revit also rejects. Never a substitute for Revit's own answer.
        /// </summary>
        public List<FormulaFragment> Fragments { get; } = new List<FormulaFragment>();

        public bool HasBlockingIssues => Errors.Count > 0;

        public FormulaIssue? PrimaryIssue =>
            Errors.Count > 0 ? Errors[0] : (Warnings.Count > 0 ? Warnings[0] : null);
    }

    /// <summary>
    /// Static analysis of a Revit family formula: parameter names (case-sensitive), function names,
    /// arity, operators and dimensions. It never replaces Revit: a formula that has no issues can
    /// still be rejected, and dimensional hints are attached to the Revit error to explain it.
    /// </summary>
    public static class FamilyFormulaAnalyzer
    {
        public static FormulaAnalysis Analyze(
            string? formula,
            string targetDimension,
            IEnumerable<FormulaParameterInfo>? parameters,
            string? targetParameterName = null)
        {
            var analysis = new FormulaAnalysis
            {
                Formula = formula ?? string.Empty,
                TargetDimension = string.IsNullOrEmpty(targetDimension)
                    ? FormulaDimensions.Unknown
                    : targetDimension
            };

            if (string.IsNullOrWhiteSpace(formula))
            {
                // Clearing a formula is always valid.
                return analysis;
            }

            var validator = new Validator(formula!, analysis, parameters, targetParameterName);
            validator.Run();
            return analysis;
        }

        private enum TokenKind
        {
            Number,
            Identifier,
            BracketIdentifier,
            String,
            Symbol,
            End
        }

        private sealed class Token
        {
            public Token(TokenKind kind, string text, double number, int start, int end)
            {
                Kind = kind;
                Text = text;
                Number = number;
                Start = start;
                End = end;
            }

            public TokenKind Kind { get; }
            public string Text { get; }
            public double Number { get; }
            public int Start { get; }
            public int End { get; }
        }

        private abstract class FormulaNode
        {
            protected FormulaNode(int start, int end)
            {
                Start = start;
                End = end;
            }

            public int Start { get; }
            public int End { get; }
        }

        private sealed class UnknownNode : FormulaNode
        {
            public UnknownNode(int start, int end) : base(start, end) { }
        }

        private sealed class NumberNode : FormulaNode
        {
            public NumberNode(double value, string dimension, int start, int end) : base(start, end)
            {
                Value = value;
                Dimension = dimension;
            }

            public double Value { get; }
            public string Dimension { get; }
        }

        private sealed class TextNode : FormulaNode
        {
            public TextNode(int start, int end) : base(start, end) { }
        }

        private sealed class ParameterNode : FormulaNode
        {
            public ParameterNode(string name, bool bracketed, int start, int end) : base(start, end)
            {
                Name = name;
                Bracketed = bracketed;
            }

            public string Name { get; }
            public bool Bracketed { get; }
        }

        private sealed class UnaryNode : FormulaNode
        {
            public UnaryNode(string op, FormulaNode operand) : base(operand.Start, operand.End)
            {
                Op = op;
                Operand = operand;
            }

            public string Op { get; }
            public FormulaNode Operand { get; }
        }

        private sealed class BinaryNode : FormulaNode
        {
            public BinaryNode(string op, FormulaNode left, FormulaNode right)
                : base(left.Start, right.End)
            {
                Op = op;
                Left = left;
                Right = right;
            }

            public string Op { get; }
            public FormulaNode Left { get; }
            public FormulaNode Right { get; }
        }

        private sealed class CallNode : FormulaNode
        {
            public CallNode(string name, List<FormulaNode> arguments, int start, int end) : base(start, end)
            {
                Name = name;
                Arguments = arguments;
            }

            public string Name { get; }
            public List<FormulaNode> Arguments { get; }
        }

        private sealed class Validator
        {
            private static readonly Dictionary<string, string> Units = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "mm", FormulaDimensions.Length },
                { "cm", FormulaDimensions.Length },
                { "m", FormulaDimensions.Length },
                { "in", FormulaDimensions.Length },
                { "ft", FormulaDimensions.Length },
                { "mm2", FormulaDimensions.Area },
                { "m2", FormulaDimensions.Area },
                { "m3", FormulaDimensions.Volume },
                { "mm3", FormulaDimensions.Volume },
                { "deg", FormulaDimensions.Angle },
                { "rad", FormulaDimensions.Angle }
            };

            private readonly string _text;
            private readonly FormulaAnalysis _analysis;
            private readonly Dictionary<string, FormulaParameterInfo> _parameters;
            private readonly Dictionary<string, FormulaParameterInfo> _parametersCaseInsensitive;
            private readonly string? _targetName;
            private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);

            private List<Token> _tokens = new List<Token>();
            private int _position;

            public Validator(
                string text,
                FormulaAnalysis analysis,
                IEnumerable<FormulaParameterInfo>? parameters,
                string? targetName)
            {
                _text = text;
                _analysis = analysis;
                _targetName = targetName;

                _parameters = new Dictionary<string, FormulaParameterInfo>(StringComparer.Ordinal);
                _parametersCaseInsensitive = new Dictionary<string, FormulaParameterInfo>(StringComparer.OrdinalIgnoreCase);

                if (parameters != null)
                {
                    foreach (FormulaParameterInfo parameter in parameters)
                    {
                        if (string.IsNullOrEmpty(parameter.Name)) continue;
                        if (!_parameters.ContainsKey(parameter.Name)) _parameters[parameter.Name] = parameter;
                        if (!_parametersCaseInsensitive.ContainsKey(parameter.Name)) _parametersCaseInsensitive[parameter.Name] = parameter;
                    }
                }
            }

            public void Run()
            {
                _tokens = Tokenize();
                if (_tokens.Count == 0) return;

                FormulaNode root = ParseExpression();
                if (Peek().Kind != TokenKind.End)
                {
                    Token token = Peek();
                    AddError(token.Start, token.End,
                        $"Unexpected '{token.Text}' after the formula. Check the parentheses and operators.");
                }

                CollectFragments(root, 0);
                _analysis.Fragments.Sort((a, b) =>
                {
                    int byDepth = b.Depth.CompareTo(a.Depth);
                    return byDepth != 0 ? byDepth : (b.End - b.Start).CompareTo(a.End - a.Start);
                });

                string result = Evaluate(root);
                _analysis.ResultDimension = result == FormulaDimensions.Unknown ? null : result;

                if (result != FormulaDimensions.Unknown &&
                    FormulaDimensions.IsKnown(_analysis.TargetDimension) &&
                    !FormulaDimensions.Compatible(_analysis.TargetDimension, result))
                {
                    AddIssue(FormulaIssueSeverity.Warning, root, _analysis.TargetDimension, result,
                        $"The formula returns {Describe(result)} but the parameter is {Describe(_analysis.TargetDimension)}.");
                }
            }

            // ---------------- tokenizer ----------------

            private List<Token> Tokenize()
            {
                var tokens = new List<Token>();
                int i = 0;

                while (i < _text.Length)
                {
                    char c = _text[i];

                    if (char.IsWhiteSpace(c))
                    {
                        i++;
                        continue;
                    }

                    int start = i;

                    if (char.IsDigit(c) || (c == '.' && i + 1 < _text.Length && char.IsDigit(_text[i + 1])))
                    {
                        i++;
                        while (i < _text.Length && (char.IsDigit(_text[i]) || _text[i] == '.')) i++;

                        string raw = _text.Substring(start, i - start);
                        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                        {
                            AddError(start, i, $"'{raw}' is not a valid number.");
                            value = 0;
                        }

                        tokens.Add(new Token(TokenKind.Number, raw, value, start, i));
                        continue;
                    }

                    if (IsIdentifierChar(c))
                    {
                        i++;
                        while (i < _text.Length && IsIdentifierChar(_text[i])) i++;
                        tokens.Add(new Token(TokenKind.Identifier, _text.Substring(start, i - start), 0, start, i));
                        continue;
                    }

                    if (c == '[')
                    {
                        int close = _text.IndexOf(']', i + 1);
                        if (close < 0)
                        {
                            AddError(i, _text.Length,
                                "Unclosed '['. Parameter names with spaces must be written as [Name].");
                            i = _text.Length;
                            continue;
                        }

                        string name = _text.Substring(i + 1, close - i - 1).Trim();
                        tokens.Add(new Token(TokenKind.BracketIdentifier, name, 0, i, close + 1));
                        i = close + 1;
                        continue;
                    }

                    if (c == '"')
                    {
                        // A quote right after a number is the inch mark of an imperial literal
                        // (1/2", 1'-6"), not the start of a lookup-table name.
                        if (IsUnitSuffixContext(i))
                        {
                            tokens.Add(new Token(TokenKind.Symbol, "\"", 0, i, i + 1));
                            i++;
                            continue;
                        }

                        int close = _text.IndexOf('"', i + 1);
                        if (close < 0)
                        {
                            AddError(i, _text.Length, "Unclosed string literal.");
                            i = _text.Length;
                            continue;
                        }

                        tokens.Add(new Token(TokenKind.String, _text.Substring(i + 1, close - i - 1), 0, i, close + 1));
                        i = close + 1;
                        continue;
                    }

                    if ((c == '<' || c == '>' || c == '=' || c == '!') &&
                        i + 1 < _text.Length && _text[i + 1] == '=')
                    {
                        string op = _text.Substring(i, 2);
                        string message = c == '!'
                            ? "Revit has no '!=' operator; use not(a = b)."
                            : $"Revit does not support '{op}'; use not(a > b) for a >= b and not(a < b) for a <= b.";
                        AddError(i, i + 2, message);
                        tokens.Add(new Token(TokenKind.Symbol, op, 0, i, i + 2));
                        i += 2;
                        continue;
                    }

                    if (c == '<' && i + 1 < _text.Length && _text[i + 1] == '>')
                    {
                        AddError(i, i + 2, "Revit has no '<>' operator; use not(a = b).");
                        tokens.Add(new Token(TokenKind.Symbol, "<>", 0, i, i + 2));
                        i += 2;
                        continue;
                    }

                    if ("+-*/^(),<>=°'".IndexOf(c) >= 0)
                    {
                        tokens.Add(new Token(TokenKind.Symbol, c.ToString(), 0, i, i + 1));
                        i++;
                        continue;
                    }

                    AddError(i, i + 1, c == '.'
                        ? "Unexpected '.'. Parameter names with dots or spaces must be written in brackets, e.g. [A.B]."
                        : $"Unexpected character '{c}'.");
                    i++;
                }

                tokens.Add(new Token(TokenKind.End, string.Empty, 0, _text.Length, _text.Length));
                return tokens;
            }

            private static bool IsIdentifierChar(char c)
            {
                return char.IsLetterOrDigit(c) || c == '_' || c == '$';
            }

            private bool IsUnitSuffixContext(int quoteIndex)
            {
                for (int i = quoteIndex - 1; i >= 0; i--)
                {
                    char c = _text[i];
                    if (char.IsWhiteSpace(c)) continue;
                    return char.IsDigit(c) || c == '.';
                }

                return false;
            }

            // ---------------- parser ----------------

            private Token Peek()
            {
                return _position < _tokens.Count ? _tokens[_position] : _tokens[_tokens.Count - 1];
            }

            private Token Next()
            {
                Token token = Peek();
                if (_position < _tokens.Count - 1) _position++;
                return token;
            }

            private bool IsSymbol(string text)
            {
                Token token = Peek();
                return token.Kind == TokenKind.Symbol && token.Text == text;
            }

            private FormulaNode ParseExpression()
            {
                return ParseComparison();
            }

            private FormulaNode ParseComparison()
            {
                FormulaNode left = ParseAdditive();

                while (Peek().Kind == TokenKind.Symbol &&
                       (Peek().Text == "<" || Peek().Text == ">" || Peek().Text == "="))
                {
                    Token op = Next();
                    FormulaNode right = ParseAdditive();
                    left = new BinaryNode(op.Text, left, right);

                    if (Peek().Kind == TokenKind.Symbol &&
                        (Peek().Text == "<" || Peek().Text == ">" || Peek().Text == "="))
                    {
                        Token extra = Peek();
                        AddError(extra.Start, extra.End,
                            "Chained comparisons are not supported; combine them with and(a < b, b < c).");
                    }
                }

                return left;
            }

            private FormulaNode ParseAdditive()
            {
                FormulaNode left = ParseMultiplicative();

                while (Peek().Kind == TokenKind.Symbol && (Peek().Text == "+" || Peek().Text == "-"))
                {
                    Token op = Next();
                    FormulaNode right = ParseMultiplicative();
                    left = new BinaryNode(op.Text, left, right);
                }

                return left;
            }

            private FormulaNode ParseMultiplicative()
            {
                FormulaNode left = ParseUnary();

                while (Peek().Kind == TokenKind.Symbol && (Peek().Text == "*" || Peek().Text == "/"))
                {
                    Token op = Next();
                    FormulaNode right = ParseUnary();
                    left = new BinaryNode(op.Text, left, right);
                }

                return left;
            }

            private FormulaNode ParseUnary()
            {
                if (IsSymbol("-"))
                {
                    Token op = Next();
                    FormulaNode operand = ParseUnary();
                    return new UnaryNode(op.Text, operand);
                }

                return ParsePower();
            }

            private FormulaNode ParsePower()
            {
                FormulaNode left = ParsePrimary();

                if (IsSymbol("^"))
                {
                    Next();
                    FormulaNode right = ParseUnary();
                    return new BinaryNode("^", left, right);
                }

                return left;
            }

            private FormulaNode ParsePrimary()
            {
                Token token = Peek();

                if (token.Kind == TokenKind.Number)
                {
                    Next();
                    string dimension = FormulaDimensions.Number;
                    int end = token.End;

                    Token unit = Peek();
                    if (unit.Kind == TokenKind.Identifier && Units.TryGetValue(unit.Text, out string? unitDimension))
                    {
                        Next();
                        dimension = unitDimension;
                        end = unit.End;
                    }
                    else if (unit.Kind == TokenKind.Symbol &&
                             (unit.Text == "°" || unit.Text == "\"" || unit.Text == "'"))
                    {
                        // ° is an angle; " (inch) and ' (foot) are lengths.
                        Next();
                        dimension = unit.Text == "°" ? FormulaDimensions.Angle : FormulaDimensions.Length;
                        end = unit.End;
                    }

                    return new NumberNode(token.Number, dimension, token.Start, end);
                }

                if (token.Kind == TokenKind.String)
                {
                    Next();
                    return new TextNode(token.Start, token.End);
                }

                if (token.Kind == TokenKind.BracketIdentifier)
                {
                    Next();
                    return new ParameterNode(token.Text, true, token.Start, token.End);
                }

                if (token.Kind == TokenKind.Identifier)
                {
                    Next();

                    if (IsSymbol("("))
                    {
                        return ParseCall(token);
                    }

                    return new ParameterNode(token.Text, false, token.Start, token.End);
                }

                if (token.Kind == TokenKind.Symbol && token.Text == "(")
                {
                    Next();
                    FormulaNode inner = ParseExpression();
                    ExpectCloseParenthesis();
                    return inner;
                }

                if (token.Kind == TokenKind.End)
                {
                    AddError(token.Start, token.End, "The formula ends unexpectedly.");
                    return new UnknownNode(token.Start, token.End);
                }

                AddError(token.Start, token.End, $"Unexpected '{token.Text}' in the formula.");
                Next();
                return new UnknownNode(token.Start, token.End);
            }

            private FormulaNode ParseCall(Token name)
            {
                Next(); // '('

                var arguments = new List<FormulaNode>();
                if (!IsSymbol(")"))
                {
                    while (true)
                    {
                        if (Peek().Kind == TokenKind.End)
                        {
                            AddError(name.Start, Peek().End, $"Unclosed call to {name.Text}(...).");
                            break;
                        }

                        arguments.Add(ParseExpression());

                        if (IsSymbol(","))
                        {
                            Next();
                            continue;
                        }

                        break;
                    }
                }

                int end = ExpectCloseParenthesis();
                return new CallNode(name.Text, arguments, name.Start, end);
            }

            private int ExpectCloseParenthesis()
            {
                if (IsSymbol(")"))
                {
                    return Next().End;
                }

                Token token = Peek();
                AddError(token.Start, token.End, "Missing ')'.");
                return token.Start;
            }

            // ---------------- fragments ----------------

            private void CollectFragments(FormulaNode node, int depth)
            {
                if (node is UnaryNode unary)
                {
                    AddFragment(node, depth, "unary");
                    CollectFragments(unary.Operand, depth + 1);
                    return;
                }

                if (node is BinaryNode binary)
                {
                    AddFragment(node, depth, "operator");
                    CollectFragments(binary.Left, depth + 1);
                    CollectFragments(binary.Right, depth + 1);
                    return;
                }

                if (node is CallNode call)
                {
                    AddFragment(node, depth, "call");
                    foreach (FormulaNode argument in call.Arguments)
                    {
                        CollectFragments(argument, depth + 1);
                    }
                }
            }

            private void AddFragment(FormulaNode node, int depth, string kind)
            {
                if (node.Start < 0 || node.End <= node.Start || node.End > _text.Length) return;

                _analysis.Fragments.Add(new FormulaFragment
                {
                    Text = _text.Substring(node.Start, node.End - node.Start).Trim(),
                    Start = node.Start,
                    End = node.End,
                    Depth = depth,
                    Kind = kind
                });
            }

            // ---------------- evaluation ----------------

            private string Evaluate(FormulaNode node)
            {
                if (node is UnknownNode) return FormulaDimensions.Unknown;

                if (node is NumberNode number) return number.Dimension;

                if (node is TextNode) return FormulaDimensions.Text;

                if (node is ParameterNode parameter) return EvaluateParameter(parameter);

                if (node is UnaryNode unary)
                {
                    string operand = Evaluate(unary.Operand);
                    if (unary.Op == "-" && (operand == FormulaDimensions.Boolean || operand == FormulaDimensions.Text))
                    {
                        AddIssue(FormulaIssueSeverity.Warning, unary, FormulaDimensions.Number, operand,
                            "Only numeric values can be negated.");
                        return FormulaDimensions.Unknown;
                    }

                    return operand;
                }

                if (node is BinaryNode binary) return EvaluateBinary(binary);

                if (node is CallNode call) return EvaluateCall(call);

                return FormulaDimensions.Unknown;
            }

            private string EvaluateParameter(ParameterNode node)
            {
                if (_parameters.TryGetValue(node.Name, out FormulaParameterInfo? exact))
                {
                    RecordReference(exact);
                    if (_targetName != null && string.Equals(node.Name, _targetName, StringComparison.Ordinal))
                    {
                        AddError(node.Start, node.End,
                            $"The formula cannot reference the parameter it defines ('{node.Name}').");
                    }
                    else if (exact.IsReporting)
                    {
                        AddIssue(FormulaIssueSeverity.Warning, node, null, null,
                            $"'{node.Name}' is a reporting parameter. Revit allows it in a formula only when all of its dimension references point to host elements.");
                    }

                    return exact.Dimension;
                }

                if (_parametersCaseInsensitive.TryGetValue(node.Name, out FormulaParameterInfo? loose))
                {
                    RecordReference(loose);
                    // Revit's own message names the parameter and says names are case sensitive;
                    // this is a hint, not a block (the oracle still decides).
                    AddIssue(FormulaIssueSeverity.Warning, node, null, null,
                        $"Revit parameter names are case-sensitive: use '{loose.Name}', not '{node.Name}'.");
                    return loose.Dimension;
                }

                List<string> suggestions = SuggestParameters(node.Name);
                string message = $"Unknown parameter '{node.Name}' in the formula.";
                if (suggestions.Count > 0)
                {
                    message += " Did you mean: " + string.Join(", ", suggestions) + "?";
                }

                // A warning, not an error: Definition.Name for built-in parameters can be localized,
                // so only Revit can decide whether the name is valid in a formula.
                AddIssue(FormulaIssueSeverity.Warning, node, null, null, message);
                return FormulaDimensions.Unknown;
            }

            private void RecordReference(FormulaParameterInfo parameter)
            {
                foreach (FormulaParameterInfo existing in _analysis.ReferencedParameters)
                {
                    if (string.Equals(existing.Name, parameter.Name, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                _analysis.ReferencedParameters.Add(parameter);
            }

            private string EvaluateBinary(BinaryNode node)
            {
                string left = Evaluate(node.Left);
                string right = Evaluate(node.Right);

                switch (node.Op)
                {
                    case "+":
                    case "-":
                        return Additive(node, left, right);

                    case "*":
                        return FormulaDimensions.Multiply(left, right);

                    case "/":
                        return FormulaDimensions.Divide(left, right);

                    case "^":
                        return Power(node, left, right);

                    case "<":
                    case ">":
                    case "=":
                        return Compare(node, left, right);

                    default:
                        return FormulaDimensions.Unknown;
                }
            }

            private string Additive(BinaryNode node, string left, string right)
            {
                if (left == FormulaDimensions.Unknown || right == FormulaDimensions.Unknown)
                {
                    return FormulaDimensions.Unknown;
                }

                if (left == right) return left;

                if (FormulaDimensions.IsNumeric(left) && FormulaDimensions.IsNumeric(right))
                {
                    if (left == FormulaDimensions.Number || right == FormulaDimensions.Number)
                    {
                        AddIssue(FormulaIssueSeverity.Warning, node,
                            left == FormulaDimensions.Number ? right : left,
                            FormulaDimensions.Number,
                            "A unitless number cannot be added to or subtracted from a dimensioned value. " +
                            "Use a parameter of the same type, or write the literal with a unit (e.g. 10 mm).");
                    }
                    else
                    {
                        AddIssue(FormulaIssueSeverity.Warning, node, left, right,
                            $"Inconsistent dimensions: {Describe(left)} and {Describe(right)} cannot be added or subtracted.");
                    }
                }
                else
                {
                    AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number,
                        left == FormulaDimensions.Number ? right : left,
                        "Only numeric values can be added or subtracted.");
                }

                return FormulaDimensions.Unknown;
            }

            private string Compare(BinaryNode node, string left, string right)
            {
                if (left != FormulaDimensions.Unknown && right != FormulaDimensions.Unknown && left != right)
                {
                    AddIssue(FormulaIssueSeverity.Warning, node, left, right,
                        $"Comparisons need the same type on both sides, but they are {Describe(left)} and {Describe(right)}.");
                }

                return FormulaDimensions.Boolean;
            }

            private string Power(BinaryNode node, string left, string right)
            {
                if (right != FormulaDimensions.Number && right != FormulaDimensions.Unknown)
                {
                    AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, right,
                        "The exponent must be a unitless Number.");
                }

                if (node.Right is NumberNode exponent)
                {
                    string? dimension = FormulaDimensions.Power(left, exponent.Value);
                    if (dimension == null)
                    {
                        if (left != FormulaDimensions.Unknown && left != FormulaDimensions.Other)
                        {
                            AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Unknown, left,
                                $"{Describe(left)} raised to {exponent.Value} has no Revit dimension.");
                        }
                        return FormulaDimensions.Unknown;
                    }

                    return dimension;
                }

                return left == FormulaDimensions.Number ? FormulaDimensions.Number : FormulaDimensions.Unknown;
            }

            private string EvaluateCall(CallNode node)
            {
                string name = node.Name.ToLowerInvariant();

                if (!FormulaFunctionTable.TryGet(name, out FormulaFunction function))
                {
                    List<string> suggestions = FormulaFunctionTable.Suggest(name).ToList();
                    string message = $"Unknown function '{node.Name}'.";
                    if (suggestions.Count > 0) message += " Did you mean: " + string.Join(", ", suggestions) + "?";
                    AddError(node.Start, node.End, message);
                    foreach (FormulaNode argument in node.Arguments) Evaluate(argument);
                    return FormulaDimensions.Unknown;
                }

                if (!function.Accepts(node.Arguments.Count))
                {
                    AddError(node.Start, node.End,
                        $"{function.Name}() expects {function.ArityText()}, not {node.Arguments.Count}. {function.Rule}");
                    return FormulaDimensions.Unknown;
                }

                // size_lookup arguments (table name, column, inputs) are not parameter references;
                // do not analyze them, or every valid lookup would be reported as unknown names.
                if (name == "size_lookup")
                {
                    return FormulaDimensions.Unknown;
                }

                if (name == "if")
                {
                    return EvaluateIf(node);
                }

                if (name == "and" || name == "or" || name == "not")
                {
                    foreach (FormulaNode argument in node.Arguments)
                    {
                        string dimension = Evaluate(argument);
                        if (dimension != FormulaDimensions.Boolean && dimension != FormulaDimensions.Unknown)
                        {
                            AddIssue(FormulaIssueSeverity.Warning, argument, FormulaDimensions.Boolean, dimension,
                                $"{function.Name}() expects a condition (comparison), not {Describe(dimension)}.");
                        }
                    }

                    return FormulaDimensions.Boolean;
                }

                string argumentDimension = node.Arguments.Count == 1
                    ? Evaluate(node.Arguments[0])
                    : FormulaDimensions.Unknown;

                switch (name)
                {
                    case "sin":
                    case "cos":
                    case "tan":
                        RequireDimension(node, argumentDimension, FormulaDimensions.Angle,
                            "The trigonometric functions take an Angle parameter.");
                        return FormulaDimensions.Number;

                    case "asin":
                    case "acos":
                    case "atan":
                        RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                            "The inverse trigonometric functions take a unitless Number (a ratio).");
                        return FormulaDimensions.Angle;

                    case "sqrt":
                        if (argumentDimension == FormulaDimensions.Area) return FormulaDimensions.Length;
                        if (argumentDimension == FormulaDimensions.Number ||
                            argumentDimension == FormulaDimensions.Unknown ||
                            argumentDimension == FormulaDimensions.Other)
                        {
                            return FormulaDimensions.Number;
                        }

                        AddIssue(FormulaIssueSeverity.Warning, node,
                            argumentDimension == FormulaDimensions.Length
                                ? FormulaDimensions.Area
                                : FormulaDimensions.Number,
                            argumentDimension,
                            "sqrt() takes an Area (returns Length) or a unitless Number; it cannot take a Length directly.");
                        return FormulaDimensions.Unknown;

                    case "abs":
                        return argumentDimension;

                    case "exp":
                    case "ln":
                    case "log":
                        RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                            "This function takes a unitless Number.");
                        return FormulaDimensions.Number;

                    case "round":
                    case "roundup":
                    case "rounddown":
                        RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                            "Rounding takes a unitless Number; divide a length by a unit first (e.g. (Length / 1 mm)).");
                        return FormulaDimensions.Number;

                    case "pi":
                        return FormulaDimensions.Number;

                    default:
                        return FormulaDimensions.Unknown;
                }
            }

            private string EvaluateIf(CallNode node)
            {
                string condition = Evaluate(node.Arguments[0]);
                if (condition != FormulaDimensions.Boolean && condition != FormulaDimensions.Unknown)
                {
                    AddIssue(FormulaIssueSeverity.Warning, node.Arguments[0], FormulaDimensions.Boolean, condition,
                        "The first argument of if() must be a comparison (Yes/No).");
                }

                string whenTrue = Evaluate(node.Arguments[1]);
                string whenFalse = Evaluate(node.Arguments[2]);

                if (whenTrue == FormulaDimensions.Unknown) return whenFalse;
                if (whenFalse == FormulaDimensions.Unknown) return whenTrue;
                if (whenTrue == whenFalse) return whenTrue;

                AddIssue(FormulaIssueSeverity.Warning, node, whenTrue, whenFalse,
                    $"Both if() results must have the same type, but they are {Describe(whenTrue)} and {Describe(whenFalse)}.");
                return FormulaDimensions.Unknown;
            }

            private void RequireDimension(CallNode node, string actual, string expected, string message)
            {
                if (actual == FormulaDimensions.Unknown || actual == expected || actual == FormulaDimensions.Other)
                {
                    return;
                }

                AddIssue(FormulaIssueSeverity.Warning, node.Arguments[0], expected, actual, message);
            }

            // ---------------- issues ----------------

            private void AddError(int start, int end, string message)
            {
                AddIssue(FormulaIssueSeverity.Error, start, end, null, null, message);
            }

            private void AddIssue(FormulaIssueSeverity severity, FormulaNode node, string? expected, string? actual, string message)
            {
                AddIssue(severity, node.Start, node.End, expected, actual, message);
            }

            private void AddIssue(FormulaIssueSeverity severity, int start, int end, string? expected, string? actual, string message)
            {
                string key = severity + "|" + start + "|" + end + "|" + message;
                if (!_reported.Add(key)) return;

                string nodeText = start >= 0 && end > start && end <= _text.Length
                    ? _text.Substring(start, end - start).Trim()
                    : string.Empty;

                var issue = new FormulaIssue
                {
                    Severity = severity,
                    Node = string.IsNullOrEmpty(nodeText) ? null : nodeText,
                    Expected = expected,
                    Actual = actual,
                    Message = message
                };

                if (severity == FormulaIssueSeverity.Error) _analysis.Errors.Add(issue);
                else _analysis.Warnings.Add(issue);
            }

            private List<string> SuggestParameters(string name)
            {
                return _parameters.Keys
                    .Select(candidate => new { candidate, distance = Distance(candidate, name) })
                    .Where(x => x.distance <= 2 || x.candidate.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(x => x.distance)
                    .Select(x => x.candidate)
                    .Take(3)
                    .ToList();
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

            private static string Describe(string dimension)
            {
                switch (dimension)
                {
                    case FormulaDimensions.Number: return "a unitless Number";
                    case FormulaDimensions.Length: return "a Length";
                    case FormulaDimensions.Area: return "an Area";
                    case FormulaDimensions.Volume: return "a Volume";
                    case FormulaDimensions.Angle: return "an Angle";
                    case FormulaDimensions.Boolean: return "Yes/No";
                    case FormulaDimensions.Text: return "Text";
                    case FormulaDimensions.Other: return "another data type";
                    default: return "an unknown type";
                }
            }
        }
    }
}
