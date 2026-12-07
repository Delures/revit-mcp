using System.Collections.Generic;
using System.Linq;
using RevitMCP.Shared.Formulas;
using Xunit;

namespace RevitMCP.Tests
{
    public class FormulaAnalyzerTests
    {
        private static List<FormulaParameterInfo> Parameters(params (string Name, string Dimension, bool Reporting)[] items)
        {
            return items
                .Select(i => new FormulaParameterInfo
                {
                    Name = i.Name,
                    Dimension = i.Dimension,
                    IsReporting = i.Reporting
                })
                .ToList();
        }

        private static readonly List<FormulaParameterInfo> Standard = Parameters(
            ("Длина", FormulaDimensions.Length, false),
            ("Ширина", FormulaDimensions.Length, false),
            ("Площадь", FormulaDimensions.Area, false),
            ("Объём", FormulaDimensions.Volume, false),
            ("Угол", FormulaDimensions.Angle, false),
            ("Количество", FormulaDimensions.Number, false),
            ("Видимость", FormulaDimensions.Boolean, false),
            ("Марка", FormulaDimensions.Text, false),
            ("Отчёт", FormulaDimensions.Length, true));

        [Fact]
        public void Divisor_Of_Length_By_Number_Stays_Length()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длина / 2", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Length, analysis.ResultDimension);
        }

        [Fact]
        public void Addition_Of_Two_Lengths_Stays_Length()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длина + Ширина", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Length, analysis.ResultDimension);
        }

        [Fact]
        public void Area_Divided_By_Length_Is_Length()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Площадь / Длина", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Equal(FormulaDimensions.Length, analysis.ResultDimension);
        }

        [Fact]
        public void Length_Times_Length_Is_Area_And_Warns_On_A_Length_Target()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длина * Ширина", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Single(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Area, analysis.ResultDimension);
        }

        [Fact]
        public void Unknown_Parameter_Is_A_Warning_With_A_Suggestion()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длинна / 2", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            FormulaIssue warning = Assert.Single(analysis.Warnings);
            Assert.Contains("Длинна", warning.Message);
            Assert.Contains("Длина", warning.Message);
        }

        [Fact]
        public void Parameter_Names_Are_Case_Sensitive()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "длина / 2", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            FormulaIssue warning = Assert.Single(analysis.Warnings);
            Assert.Contains("case-sensitive", warning.Message);
        }

        [Fact]
        public void Self_Reference_Is_An_Error()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длина / 2", FormulaDimensions.Length, Standard, "Длина");

            FormulaIssue error = Assert.Single(analysis.Errors);
            Assert.Contains("cannot reference", error.Message);
        }

        [Fact]
        public void Asin_Returns_An_Angle_And_Warns_On_A_Length_Target()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "asin(0.5)", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Equal(FormulaDimensions.Angle, analysis.ResultDimension);
            FormulaIssue warning = Assert.Single(analysis.Warnings);
            Assert.Contains("Angle", warning.Message);
        }

        [Fact]
        public void Asin_On_An_Angle_Parameter_Has_No_Warnings()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "asin(0.5)", FormulaDimensions.Angle, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Angle, analysis.ResultDimension);
        }

        [Fact]
        public void Round_Of_A_Length_Warns_About_Unitless_Input()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "round(Длина)", FormulaDimensions.Number, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Warnings);
            Assert.Contains(analysis.Warnings, w => w.Message.Contains("unitless"));
        }

        [Fact]
        public void Round_Of_A_Ratio_Is_Clean()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "round((Длина / 1 mm) / 100)", FormulaDimensions.Number, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Number, analysis.ResultDimension);
        }

        [Fact]
        public void Unit_Literals_Carry_Their_Dimension()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "if(Ширина > 100 mm, 1, 0)", FormulaDimensions.Number, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Number, analysis.ResultDimension);
        }

        [Fact]
        public void Degree_Suffix_Is_An_Angle()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "sin(90°)", FormulaDimensions.Number, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Number, analysis.ResultDimension);
        }

        [Fact]
        public void Sqrt_Of_An_Area_Is_A_Length()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "sqrt(Площадь)", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Length, analysis.ResultDimension);
        }

        [Fact]
        public void Sqrt_Of_A_Length_Warns()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "sqrt(Длина)", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Warnings);
        }

        [Fact]
        public void Not_Equal_Operator_Is_Rejected_With_A_Workaround()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "if(Длина != 0 mm, 1, 0)", FormulaDimensions.Number, Standard);

            Assert.NotEmpty(analysis.Errors);
            Assert.Contains(analysis.Errors, e => e.Message.Contains("not(a = b)"));
        }

        [Fact]
        public void Greater_Or_Equal_Is_Rejected()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "if(Длина >= 0 mm, 1, 0)", FormulaDimensions.Number, Standard);

            Assert.NotEmpty(analysis.Errors);
            Assert.Contains(analysis.Errors, e => e.Message.Contains(">="));
        }

        [Fact]
        public void Unknown_Function_Suggests_The_Real_One()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "sinn(Угол)", FormulaDimensions.Number, Standard);

            FormulaIssue error = analysis.Errors[0];
            Assert.Contains("sinn", error.Message);
            Assert.Contains("sin", error.Message);
        }

        [Fact]
        public void Wrong_Arity_Is_An_Error()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "pi(1)", FormulaDimensions.Number, Standard);

            Assert.NotEmpty(analysis.Errors);
            Assert.Contains(analysis.Errors, e => e.Message.Contains("pi() expects"));
        }

        [Fact]
        public void Unclosed_Parenthesis_Is_An_Error()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "round(Длина / 2", FormulaDimensions.Number, Standard);

            Assert.NotEmpty(analysis.Errors);
            Assert.Contains(analysis.Errors, e => e.Message.Contains("')'"));
        }

        [Fact]
        public void Bracketed_Parameter_Name_Is_Accepted()
        {
            var parameters = Parameters(("Ширина проёма", FormulaDimensions.Length, false));

            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "[Ширина проёма] / 2", FormulaDimensions.Length, parameters);

            Assert.Empty(analysis.Errors);
            Assert.Equal(FormulaDimensions.Length, analysis.ResultDimension);
        }

        [Fact]
        public void Reporting_Parameter_Is_A_Warning_Not_An_Error()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Отчёт * 2", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Warnings);
            Assert.Contains(analysis.Warnings, w => w.Message.Contains("reporting"));
        }

        [Fact]
        public void If_Branches_Must_Share_A_Type()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "if(Видимость, Длина, 1)", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Warnings);
        }

        [Fact]
        public void And_Or_Not_Return_Yes_No()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "and(Длина > 1 mm, not(Ширина < 2 mm))", FormulaDimensions.Boolean, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
            Assert.Equal(FormulaDimensions.Boolean, analysis.ResultDimension);
        }

        [Fact]
        public void Adding_A_Number_To_A_Length_Warns()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "Длина + 1", FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Warnings);
        }

        [Fact]
        public void Empty_Formula_Is_Valid()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                string.Empty, FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
            Assert.Empty(analysis.Warnings);
        }

        [Fact]
        public void Fragments_Are_Deepest_First()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "sin(Угол) + cos(Угол)", FormulaDimensions.Number, Standard);

            Assert.Empty(analysis.Errors);
            Assert.NotEmpty(analysis.Fragments);
            Assert.Contains(analysis.Fragments, f => f.Text == "sin(Угол)");
            Assert.Contains(analysis.Fragments, f => f.Text == "cos(Угол)");
            Assert.Equal("sin(Угол)", analysis.Fragments[0].Text);
            Assert.True(analysis.Fragments[0].Depth > analysis.Fragments[analysis.Fragments.Count - 1].Depth);
        }

        [Fact]
        public void Inch_And_Foot_Marks_Are_Lengths_Not_Strings()
        {
            FormulaAnalysis inches = FamilyFormulaAnalyzer.Analyze(
                "Длина + 1/8\"", FormulaDimensions.Length, Standard);

            Assert.Empty(inches.Errors);
            Assert.Empty(inches.Warnings);

            FormulaAnalysis feet = FamilyFormulaAnalyzer.Analyze(
                "10' / 2", FormulaDimensions.Length, Standard);

            Assert.Empty(feet.Errors);
            Assert.Empty(feet.Warnings);
            Assert.Equal(FormulaDimensions.Length, feet.ResultDimension);
        }

        [Fact]
        public void Quoted_Lookup_Table_Names_Stay_Strings()
        {
            var parameters = Parameters(("Длина", FormulaDimensions.Length, false));
            const string formula = "size_lookup(\"Table\", \"Column\", 0 mm, Длина)";

            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                formula, FormulaDimensions.Length, parameters);

            Assert.Empty(analysis.Errors);
        }

        [Fact]
        public void Size_Lookup_Arguments_Are_Not_Treated_As_Parameters()
        {
            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "size_lookup(\"Таблица\", \"Колонка\", 100 mm, Длина)",
                FormulaDimensions.Length, Standard);

            Assert.Empty(analysis.Errors);
        }

        [Fact]
        public void Referenced_Parameters_Are_Recorded_With_Instance_Flag()
        {
            var parameters = new List<FormulaParameterInfo>
            {
                new FormulaParameterInfo { Name = "A", Dimension = FormulaDimensions.Length, IsInstance = true },
                new FormulaParameterInfo { Name = "B", Dimension = FormulaDimensions.Length, IsInstance = false }
            };

            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                "A * 2 + B", FormulaDimensions.Length, parameters);

            Assert.Equal(2, analysis.ReferencedParameters.Count);
            Assert.Contains(analysis.ReferencedParameters, p => p.Name == "A" && p.IsInstance);
            Assert.Contains(analysis.ReferencedParameters, p => p.Name == "B" && !p.IsInstance);
        }

        [Fact]
        public void Spec_TypeIds_Map_To_Dimensions()
        {
            Assert.Equal(FormulaDimensions.Length, FormulaDimensions.FromSpec("autodesk.spec:spec.length-1.0.0", "Длина"));
            Assert.Equal(FormulaDimensions.Area, FormulaDimensions.FromSpec("autodesk.spec:spec.area-1.0.0", null));
            Assert.Equal(FormulaDimensions.Volume, FormulaDimensions.FromSpec("autodesk.spec:spec.volume-1.0.0", null));
            Assert.Equal(FormulaDimensions.Angle, FormulaDimensions.FromSpec("autodesk.spec:spec.angle-1.0.0", null));
            Assert.Equal(FormulaDimensions.Number, FormulaDimensions.FromSpec("autodesk.spec:spec.number-1.0.0", null));
            Assert.Equal(FormulaDimensions.Number, FormulaDimensions.FromSpec(null, "Integer"));
            Assert.Equal(FormulaDimensions.Boolean, FormulaDimensions.FromSpec("autodesk.spec:spec.bool-1.0.0", null));
            Assert.Equal(FormulaDimensions.Text, FormulaDimensions.FromSpec("autodesk.spec:string.text-1.0.0", null));
            Assert.Equal(FormulaDimensions.Length, FormulaDimensions.FromSpec("autodesk.spec.aec:length-2.0.1", "Длина"));
            Assert.Equal(FormulaDimensions.Area, FormulaDimensions.FromSpec("autodesk.spec.aec:area-2.0.0", null));
            Assert.Equal(FormulaDimensions.Volume, FormulaDimensions.FromSpec("autodesk.spec.aec:volume-2.0.0", null));
            Assert.Equal(FormulaDimensions.Angle, FormulaDimensions.FromSpec("autodesk.spec.aec:angle-2.0.0", null));
            Assert.Equal(FormulaDimensions.Number, FormulaDimensions.FromSpec("autodesk.spec:spec.int-2.0.0", null));
            Assert.Equal(FormulaDimensions.Boolean, FormulaDimensions.FromSpec("autodesk.spec:spec.bool-2.0.0", null));
            Assert.Equal(FormulaDimensions.Text, FormulaDimensions.FromSpec("autodesk.spec:spec.string-2.0.0", null));
            Assert.Equal(FormulaDimensions.Length, FormulaDimensions.FromSpec("Length", null));
            Assert.Equal(FormulaDimensions.Area, FormulaDimensions.FromSpec("Area", null));
            Assert.Equal(FormulaDimensions.Unknown, FormulaDimensions.FromSpec(null, null));
        }
    }
}
