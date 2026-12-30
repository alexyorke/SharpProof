using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("return Token.None;")]
    [TestCase("if (string.IsNullOrEmpty(sql)) return Token.None; return new System.Collections.Generic.List<Token>();")]
    public void AStaticGetterOnANestedStructCanReturnAnEmptyList(string body)
    {
        var (compilation, declaration) = Compile(
            $$"""
            public static class Mapper
            {
                static Mapper() { System.Console.WriteLine(); }
                public readonly struct Token
                {
                    public string Text { get; }
                    public static System.Collections.Generic.IList<Token> None => System.Array.Empty<Token>();
                }
                public static System.Collections.Generic.IList<Token> M(string sql) { {{body}} }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
