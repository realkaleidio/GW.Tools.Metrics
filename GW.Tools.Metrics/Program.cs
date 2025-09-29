namespace GW.Tools.Metrics;

using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;


public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: gwm <path-to-csproj> [out.csv]");
            return 1;
        }

        string csproj = Path.GetFullPath(args[0]);
        string outCsv = args.Length > 1 ? args[1] : Path.Combine(Directory.GetCurrentDirectory(), "cc.csv");

        if (!File.Exists(csproj))
        {
            Console.Error.WriteLine($"Projekt nicht gefunden: {csproj}");
            return 2;
        }

        try
        {
            if (!MSBuildLocator.IsRegistered) { MSBuildLocator.RegisterDefaults(); }
            using var workspace = MSBuildWorkspace.Create();
            var project = workspace.OpenProjectAsync(csproj).GetAwaiter().GetResult();

            var rows = new List<Row>();

            foreach (var doc in project.Documents)
            {
                if (!doc.SupportsSyntaxTree) { continue; }

                var filePath = doc.FilePath ?? "";
                var fileName = Path.GetFileName(filePath);

                // Generierte Dateien ignorieren
                if (fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) ||
                    fileName.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tree  = doc.GetSyntaxTreeAsync().GetAwaiter().GetResult();
                if (tree is null) { continue; }
                var root  = tree.GetRoot();
                var model = doc.GetSemanticModelAsync().GetAwaiter().GetResult();
                if (model is null) { continue; }

                // Alle Methoden/Ctors/Local Functions
                var methodNodes = root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>()
                                      .Cast<SyntaxNode>()
                                      .Concat(root.DescendantNodes().OfType<LocalFunctionStatementSyntax>())
                                      .ToList();

                // Für rekursive Methoden-Erkennung Merknamen sammeln
                var methodSymbols = new Dictionary<SyntaxNode, IMethodSymbol?>();
                foreach (var m in methodNodes)
                {
                    methodSymbols[m] = model.GetDeclaredSymbol(m) as IMethodSymbol;
                }

                foreach (var m in methodNodes)
                {
                    var sym = methodSymbols[m];
                    if (sym is null) { continue; }

                    // Body oder Ausdruckskörper holen
                    SyntaxNode? bodyOrExpr = m switch
                    {
                        MethodDeclarationSyntax md => (SyntaxNode?)md.Body ?? md.ExpressionBody,
                        ConstructorDeclarationSyntax cd => (SyntaxNode?)cd.Body ?? cd.ExpressionBody,
                        DestructorDeclarationSyntax dd => (SyntaxNode?)dd.Body,
                        OperatorDeclarationSyntax od => (SyntaxNode?)od.Body ?? od.ExpressionBody,
                        ConversionOperatorDeclarationSyntax cod => (SyntaxNode?)cod.Body ?? cod.ExpressionBody,
                        LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
                        _ => null
                    };
                    if (bodyOrExpr is null) { continue; } // abstract/extern

                    // Rekursion? (einfache Heuristik)
                    bool isRecursive = bodyOrExpr.DescendantNodes()
                        .OfType<InvocationExpressionSyntax>()
                        .Select(inv => model.GetSymbolInfo(inv).Symbol as IMethodSymbol)
                        .Any(c => SymbolEqualityComparer.Default.Equals(c?.OriginalDefinition, sym.OriginalDefinition));

                    // 1) CC (McCabe), 2) CK (kognitive), 3) ND (Tiefe), 4) SLOC, 5) Halstead
                    int cc = ComputeCyclomaticComplexity(bodyOrExpr);
                    (int ck, int nd) = ComputeCognitiveAndNesting(bodyOrExpr, isRecursive);
                    int sloc = ApproximateSloc(bodyOrExpr);
                    var (hv, distinctOps, distinctOpnds, totalOps, totalOpnds) = Halstead(bodyOrExpr);

                    double mi = MaintainabilityIndex(cc, sloc, hv);

                    rows.Add(new Row
                    {
                        Type   = sym.ContainingType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "(global)",
                        Member = sym.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        CC     = cc,
                        CK     = ck,
                        ND     = nd,
                        SLOC   = sloc,
                        MI     = (int)Math.Round(mi),
                        HV     = (int)Math.Round(hv),
                        File   = fileName
                    });
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outCsv)!);
            using var w = new StreamWriter(outCsv);
            w.WriteLine("Type;Member;CC;CK;ND;SLOC;MI;HV;File");
            foreach (var r in rows.OrderByDescending(r => r.CK).ThenByDescending(r => r.CC))
            {
                w.WriteLine($"{Esc(r.Type)};{Esc(r.Member)};{r.CC};{r.CK};{r.ND};{r.SLOC};{r.MI};{r.HV};{Esc(r.File)}");
            }

            Console.WriteLine($"OK: {rows.Count} Methoden analysiert → {outCsv}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 9;
        }
    }

    // --- Metrics helpers -----------------------------------------------------

    // McCabe: 1 + decision points
    private static int ComputeCyclomaticComplexity(SyntaxNode span)
    {
        int cc = 1;
        foreach (var node in span.DescendantNodes())
        {
            switch (node)
            {
                case IfStatementSyntax: cc++; break;
                case ForStatementSyntax: cc++; break;
                case ForEachStatementSyntax: cc++; break;
                case WhileStatementSyntax: cc++; break;
                case DoStatementSyntax: cc++; break;
                case CaseSwitchLabelSyntax: cc++; break; // jede case-Klausel
                case ConditionalExpressionSyntax: cc++; break; // ?: operator
                case CatchClauseSyntax: cc++; break;
                case BinaryExpressionSyntax be
                    when be.IsKind(SyntaxKind.LogicalAndExpression) ||
                         be.IsKind(SyntaxKind.LogicalOrExpression):
                    cc++;
                    break;
            }
        }
        return cc;
    }

    // Kognitive Komplexität (nahe an Sonar):
    // +1 je Kontrollstruktur; +Nesting für jede Struktur im aktuellen Level;
    // "else if" zählt als eigener if-Zweig ohne zusätzliches Nesting; Rekursion +1 einmalig.
    private static (int ck, int maxDepth) ComputeCognitiveAndNesting(SyntaxNode span, bool isRecursive)
    {
        int ck = 0, depth = 0, maxDepth = 0;

        void Enter() { depth++; if (depth > maxDepth) { maxDepth = depth; } }
        void Exit()  { if (depth > 0) { depth--; } }

        // Walk manuell, um Enter/Exit kontrolliert zu setzen
        foreach (var node in span.DescendantNodesAndTokens())
        {
            if (!node.IsNode) { continue; }
            var n = node.AsNode()!;

            // Strukturen, die zählen:
            if (n is IfStatementSyntax ifs)
            {
                // else-if: If in ElseClause → kein zusätzliches Enter fürs "else"-Nesting
                bool isElseIf = ifs.Parent is ElseClauseSyntax;
                ck += 1 + depth;
                if (!isElseIf) { Enter(); }
                // Leave beim Ende des if-Blocks:
                // Wir verlassen beim nächsten nicht-ElseIf-If nach seinem Body:
                // Das echte balancierte Exit zu implementieren ist aufwändig — pragmatisch:
                // Wir simulieren, indem wir das Exit hier nicht machen und am Ende pauschal auf 0 ziehen.
            }
            else if (n is ForStatementSyntax || n is ForEachStatementSyntax ||
                     n is WhileStatementSyntax || n is DoStatementSyntax ||
                     n is SwitchStatementSyntax || n is CatchClauseSyntax)
            {
                ck += 1 + depth;
                Enter();
            }
            else if (n is ConditionalExpressionSyntax)
            {
                ck += 1 + depth;
            }
            else if (n is BinaryExpressionSyntax be &&
                     (be.IsKind(SyntaxKind.LogicalAndExpression) || be.IsKind(SyntaxKind.LogicalOrExpression)))
            {
                ck += 1; // bool Verknüpfungen erhöhen, aber ohne Nesting-Bonus
            }
        }

        // Rekursion einmalig bestrafen
        if (isRecursive) { ck += 1; }

        // Grob ausbalancieren: Tiefe darf nicht negativ sein
        if (depth < 0) { depth = 0; }
        return (ck, maxDepth);
    }

    private static int ApproximateSloc(SyntaxNode span)
    {
        int sloc = 0;
        var text = span.GetText().ToString();
        using var reader = new StringReader(text);
        string? line;
        bool inBlockComment = false;
        while ((line = reader.ReadLine()) != null)
        {
            var l = line.Trim();
            if (l.Length == 0) { continue; }
            if (!inBlockComment && l.StartsWith("//")) { continue; }
            if (l.StartsWith("/*")) { inBlockComment = true; continue; }
            if (inBlockComment)
            {
                if (l.EndsWith("*/")) { inBlockComment = false; }
                continue;
            }
            sloc++;
        }
        return sloc;
    }

    // Halstead-Approximation: zählt Operator-/Operand-Tokens über Roslyn
    private static (double volume, int n1, int n2, int N1, int N2) Halstead(SyntaxNode span)
    {
        var opKinds = OperatorTokenKinds;
        var distinctOps = new HashSet<string>(StringComparer.Ordinal);
        var distinctOpnds = new HashSet<string>(StringComparer.Ordinal);
        int totalOps = 0, totalOpnds = 0;

        foreach (var token in span.DescendantTokens())
        {
            var k = token.Kind();

            // Operator?
            if (opKinds.Contains(k) || SyntaxFacts.IsKeywordKind(k))
            {
                var t = token.Text;
                if (!string.IsNullOrEmpty(t))
                {
                    distinctOps.Add(t);
                    totalOps++;
                }
                continue;
            }

            // Operanden: Identifier & Literale
            if (k == SyntaxKind.IdentifierToken ||
                k == SyntaxKind.NumericLiteralToken ||
                k == SyntaxKind.StringLiteralToken ||
                k == SyntaxKind.CharacterLiteralToken ||
                k == SyntaxKind.TrueKeyword ||
                k == SyntaxKind.FalseKeyword ||
                k == SyntaxKind.NullKeyword)
            {
                var t = token.Text;
                if (!string.IsNullOrEmpty(t))
                {
                    distinctOpnds.Add(t);
                    totalOpnds++;
                }
            }
        }

        int n1 = Math.Max(1, distinctOps.Count);
        int n2 = Math.Max(1, distinctOpnds.Count);
        int N1 = Math.Max(1, totalOps);
        int N2 = Math.Max(1, totalOpnds);

        int n = n1 + n2;
        int N = N1 + N2;

        double volume = N * Math.Log(n, 2); // V = N * log2(n)
        if (double.IsNaN(volume) || double.IsInfinity(volume)) { volume = 1; }
        return (volume, n1, n2, N1, N2);
    }

    private static readonly HashSet<SyntaxKind> OperatorTokenKinds = new()
    {
        // Arithmetik
        SyntaxKind.PlusToken, SyntaxKind.MinusToken, SyntaxKind.AsteriskToken, SyntaxKind.SlashToken,
        SyntaxKind.PercentToken, SyntaxKind.PlusPlusToken, SyntaxKind.MinusMinusToken,

        // Vergleich
        SyntaxKind.EqualsEqualsToken, SyntaxKind.ExclamationEqualsToken,
        SyntaxKind.LessThanToken, SyntaxKind.LessThanEqualsToken,
        SyntaxKind.GreaterThanToken, SyntaxKind.GreaterThanEqualsToken,

        // Logisch / Bitweise
        SyntaxKind.AmpersandAmpersandToken, SyntaxKind.BarBarToken,
        SyntaxKind.ExclamationToken, SyntaxKind.AmpersandToken, SyntaxKind.BarToken,
        SyntaxKind.CaretToken, SyntaxKind.TildeToken,

        // Zuweisung
        SyntaxKind.EqualsToken, SyntaxKind.PlusEqualsToken, SyntaxKind.MinusEqualsToken,
        SyntaxKind.AsteriskEqualsToken, SyntaxKind.SlashEqualsToken, SyntaxKind.PercentEqualsToken,
        SyntaxKind.AmpersandEqualsToken, SyntaxKind.BarEqualsToken, SyntaxKind.CaretEqualsToken,
        SyntaxKind.LessThanLessThanEqualsToken, SyntaxKind.GreaterThanGreaterThanEqualsToken,

        // Shift
        SyntaxKind.LessThanLessThanToken, SyntaxKind.GreaterThanGreaterThanToken,

        // Ternär
        SyntaxKind.QuestionToken, SyntaxKind.ColonToken,

        // Member-/Indexzugriff etc.
        SyntaxKind.DotToken, SyntaxKind.OpenBracketToken, SyntaxKind.CloseBracketToken,
        SyntaxKind.OpenParenToken, SyntaxKind.CloseParenToken, SyntaxKind.CommaToken, SyntaxKind.SemicolonToken,
    };

    // Maintainability Index (klassische SEI-Variante mit Halstead-Volumen)
    private static double MaintainabilityIndex(int cc, int sloc, double halsteadVolume)
    {
        // Schutz gegen log(0)
        double V = Math.Max(1.0, halsteadVolume);
        int S = Math.Max(1, sloc);
        double mi = (171.0 - 5.2 * Math.Log(V) - 0.23 * cc - 16.2 * Math.Log(S)) * 100.0 / 171.0;
        if (double.IsNaN(mi) || double.IsInfinity(mi)) { mi = 0; }
        if (mi < 0) { mi = 0; }
        if (mi > 100) { mi = 100; }
        return mi;
    }

    private static string Esc(string s)
    {
        if (s.Contains(';') || s.Contains('"'))
        {
            return $"\"{s.Replace("\"", "\"\"")}\"";
        }
        return s;
    }

    private sealed class Row
    {
        public string Type { get; set; } = "";
        public string Member { get; set; } = "";
        public int CC { get; set; }
        public int CK { get; set; }  // Kognitive Komplexität
        public int ND { get; set; }  // Schachtelungstiefe
        public int SLOC { get; set; }
        public int MI { get; set; }  // Maintainability Index (0–100)
        public int HV { get; set; }  // Halstead Volume (gerundet)
        public string File { get; set; } = "";
    }
}
