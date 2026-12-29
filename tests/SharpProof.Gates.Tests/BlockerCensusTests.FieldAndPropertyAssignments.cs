using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [Test]
    public void FieldAndPropertyAssignmentsLowerAcrossMethodsConstructorsAndLambdas()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;

            public struct Point { public int X; public int Y; }

            public sealed class GenericHolder<T>
            {
                private T _current;
                private readonly T _fixed;
                public GenericHolder(T value) { _fixed = value; _current = value; }
                public void Update(T value) { _current = value; }
                public void UpdateConditional(bool flag, T a, T b) { _current = flag ? a : b; }
            }

            public sealed class StructAndVolatileHolder
            {
                private Point _point;
                private volatile bool _disposed;
                public Point Location { get; set; }
                public Guid Id { get; set; }
                public void SetPoint(Point p) { _point = p; }
                public void Dispose() { _disposed = true; }
                public void SetDisposed(bool a, bool b) { _disposed = a && b; }
                public void SetAuto(Point p, Guid id) { Location = p; Id = id; }
            }

            public sealed class ExplicitPropertyOwner
            {
                private string _name = "";
                private StructAndVolatileHolder? _holder;
                public string RequiredName { get; }
                public StructAndVolatileHolder RequiredHolder { get; }
                public string Name { get => _name; set { _name = value; GC.KeepAlive(this); } }
                public StructAndVolatileHolder? Holder { get => _holder; set { _holder = value; GC.KeepAlive(this); } }

                public ExplicitPropertyOwner(string? name, StructAndVolatileHolder? holder)
                {
                    RequiredName = name ?? throw new ArgumentNullException(nameof(name));
                    RequiredHolder = holder ?? throw new ArgumentNullException(nameof(holder));
                }

                public static Action<ExplicitPropertyOwner, string> NameSetter() => (owner, text) => owner.Name = text;
                public static Action<ExplicitPropertyOwner, StructAndVolatileHolder> HolderSetter() => (owner, value) => owner.Holder = value;
            }
            """;
        var compilation = CSharpCompilation.Create(
            "field_and_prop_assignments",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var methods = compilation.SyntaxTrees[0].GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        Assert.That(methods, Is.Not.Empty);
        foreach (var method in methods)
        {
            var labels = BlockerCensus.Blockers(compilation, method, token);
            Assert.That(labels, Is.EqualTo(ExactRow), $"{method.Identifier.ValueText}: {string.Join(", ", labels)}");
        }

        var entries = BlockerCensus.NonMethodEntries(compilation, token);
        Assert.That(entries.Where(static entry => entry.Kind == "constructor"), Is.Not.Empty);
        Assert.That(entries.Where(static entry => entry.Kind == "lambda"), Is.Not.Empty);
        foreach (var (kind, labels) in entries.Where(static entry => entry.Kind is "constructor" or "lambda"))
        {
            Assert.That(labels, Is.EqualTo(ExactRow), $"{kind}: {string.Join(", ", labels)}");
        }
    }
}
