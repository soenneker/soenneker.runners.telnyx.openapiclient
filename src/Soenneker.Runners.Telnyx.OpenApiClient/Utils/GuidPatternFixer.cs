using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;

/// <summary>
/// Represents the guid pattern fixer.
/// </summary>
public static class GuidPatternFixer
{
    /// <summary>
    /// Scans all C# files under <paramref name="srcRoot"/>, finds any
    /// ...AsList() is List of Guid patterns and rewrites them to List of Guid?.
    /// </summary>
    public static async ValueTask FixDirectoryAsync(string srcRoot, IDirectoryUtil directoryUtil, IFileUtil fileUtil,
        CancellationToken cancellationToken = default)
    {
        if (!(await directoryUtil.Exists(srcRoot, cancellationToken))) return;
        List<string> paths = await directoryUtil.GetFilesByExtension(srcRoot, "cs", true, cancellationToken);
        var rewriter = new PatternRewriter();
        foreach (string path in paths)
        {
            string text = await fileUtil.Read(path, log: false, cancellationToken);
            if (!text.Contains("Guid", StringComparison.Ordinal) || !text.Contains("List", StringComparison.Ordinal))
                continue;

            SyntaxTree tree = CSharpSyntaxTree.ParseText(text, cancellationToken: cancellationToken);
            SyntaxNode root = await tree.GetRootAsync(cancellationToken);
            SyntaxNode? newRoot = rewriter.Visit(root);
            if (newRoot != null && !ReferenceEquals(newRoot, root) && !newRoot.IsEquivalentTo(root))
                await fileUtil.Write(path, newRoot.ToFullString(), log: false, cancellationToken);
        }
    }

    private sealed class PatternRewriter : CSharpSyntaxRewriter
    {
        private static readonly TypeSyntax _nullableGuidList = SyntaxFactory.ParseTypeName("List<Guid?>");

        public override SyntaxNode? VisitIsPatternExpression(IsPatternExpressionSyntax node)
        {
            // match:  expr is List<Guid> varName
            if (node.Pattern is DeclarationPatternSyntax dp && dp.Type is GenericNameSyntax gns && gns.Identifier.Text == "List" &&
                gns.TypeArgumentList.Arguments.Count == 1 && gns.TypeArgumentList.Arguments[0] is IdentifierNameSyntax { Identifier.Text: "Guid" })
            {
                // replace with List<Guid?>
                TypeSyntax newType = _nullableGuidList.WithTriviaFrom(gns);
                DeclarationPatternSyntax newDp = dp.WithType(newType);
                return node.WithPattern(newDp);
            }

            return base.VisitIsPatternExpression(node);
        }
    }
}