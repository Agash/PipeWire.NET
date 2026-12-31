using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// ClangSharp writes the expression a macro expands to, with every cast and bracket of the macros in it. The compiler
// knows what it comes to, and the macro itself stays in the attribute.
sealed class ConstantValues : CSharpSyntaxRewriter
{
    private static readonly MetadataReference[] CoreLibrary =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
    ];

    private readonly SemanticModel _model;

    private ConstantValues(SemanticModel model) => _model = model;

    public static string Evaluate(string text)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(text);
        var compilation = CSharpCompilation.Create("constants", [tree], CoreLibrary);
        return new ConstantValues(compilation.GetSemanticModel(tree))
            .Visit(tree.GetRoot())
            .ToFullString();
    }

    public override SyntaxNode VisitFieldDeclaration(FieldDeclarationSyntax node) =>
        node.Modifiers.Any(SyntaxKind.ConstKeyword) ? base.VisitFieldDeclaration(node)! : node;

    public override SyntaxNode VisitVariableDeclarator(VariableDeclaratorSyntax node)
    {
        if (node.Initializer is not { Value: not LiteralExpressionSyntax } initializer)
        {
            return node;
        }

        object value = (_model.GetDeclaredSymbol(node) as IFieldSymbol)?.ConstantValue
            ?? throw new InvalidOperationException($"{node} has no constant value.");
        return node.WithInitializer(
            initializer.WithValue(SyntaxFactory.ParseExpression(Literal(value)))
        );
    }

    private static string Literal(object value) =>
        value switch
        {
            0 or 0u or 0L or 0ul => "0",
            int and < 0 or long and < 0 => string.Create(CultureInfo.InvariantCulture, $"{value}"),
            int or uint or long or ulong => string.Create(
                CultureInfo.InvariantCulture,
                $"0x{value:x}"
            ),
            _ => throw new InvalidOperationException($"{value.GetType()} is no type of a macro."),
        };
}
