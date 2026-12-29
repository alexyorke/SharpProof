using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PrimaryConstructorLambdaEmissionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void CapturedPrimaryParameterUsesTheReceiverAndSharedStorage(bool release)
    {
        const string source =
            "public class C(int value) { "
            + "public System.Func<int> Make() => () => ++value; "
            + "public System.Func<int> Mixed(int local) => () => value + local; "
            + "public System.Func<string> Name() => () => nameof(value); }";
        var compilation = TestCompilation.CreateExact("PrimaryConstructorLambdaOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PrimaryConstructorLambdaOracle", isCollectible: true);
        try
        {
            var type = runtime.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type, 7)!;
            var make = type.GetMethod("Make")!;
            var first = (Func<int>)make.Invoke(receiver, null)!;
            var second = (Func<int>)make.Invoke(receiver, null)!;
            Assert.That((object)first, Is.Not.SameAs(second));
            Assert.That(first.Target, Is.SameAs(receiver));
            Assert.That(second.Target, Is.SameAs(receiver));
            Assert.That(first(), Is.EqualTo(8));
            Assert.That(second(), Is.EqualTo(9));
            var mixed = (Func<int>)type.GetMethod("Mixed")!.Invoke(receiver, [5])!;
            Assert.That(mixed(), Is.EqualTo(14));
            Assert.That(first(), Is.EqualTo(10));
            Assert.That(mixed(), Is.EqualTo(15));
            var name = type.GetMethod("Name")!;
            var firstName = (Func<string>)name.Invoke(receiver, null)!;
            var secondName = (Func<string>)name.Invoke(receiver, null)!;
            Assert.That(firstName.Target, Is.Not.SameAs(receiver));
            Assert.That((object)firstName, Is.SameAs(secondName));
            Assert.That(firstName(), Is.EqualTo("value"));
        }
        finally
        {
            runtime.Unload();
        }
    }
}
