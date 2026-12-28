using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

// What an exported clause may carry into a caller's factory. Anything else is
// refused, so the call stays unchecked.
[TestFixture]
public sealed class ExportedClauseImporterTests
{
    [Test]
    public void OnlyWhatMapsCrossesToTheCallersFactory()
    {
        var source = new IrFactory();
        var target = new IrFactory();
        var importer = new CompilerContractExports.ExportedClauseImporter(source, target);
        var numbers = source.GetOrCreateSequenceType(source.GetOrCreateIntegerType(32, true));
        var values = source.CreateVariable("values", numbers);
        var callerValues = target.CreateVariable("values", target.GetOrCreateSequenceType(target.GetOrCreateIntegerType(32, true)));
        var words = source.CreateVariable("words", source.GetOrCreateSequenceType(source.StringType));
        var longs = target.CreateVariable("longs", target.GetOrCreateSequenceType(target.GetOrCreateIntegerType(64, true)));
        var flag = source.CreateVariable("flag", source.BooleanType);
        var item = source.CreateVariable("item", source.ObjectType);
        var callerItem = target.CreateVariable("item", target.ObjectType);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(importer.MapParameter(values, callerValues), Is.True);
            Assert.That(importer.MapParameter(values, callerValues), Is.False, "a parameter maps once");
            Assert.That(importer.MapParameter(words, longs), Is.False, "element types must agree");
            Assert.That(importer.MapParameter(item, callerItem), Is.True);
            Assert.That(importer.TryImport(source.EmptyArray(numbers), out _), Is.True);
            Assert.That(importer.TryImport(source.Variable(flag), out _), Is.False, "not a parameter");
            Assert.That(importer.TryImport(source.Variable(words), out _), Is.False, "its type was never mapped");
            Assert.That(
                importer.TryImport(source.TypeTest(source.Variable(item), source.StringType, exact: false), out _),
                Is.False,
                "a type test is not exported"
            );
            Assert.That(importer.TryImport(new IrFactory().Boolean(true), out _), Is.False, "a term of another factory");
        }
    }

    // Text that is not a stamped export of this version is not one, and an origin it lacks has no digest.
    [TestCase("{")]
    [TestCase(null)]
    public void AnUnreadableExportIsRejected(string? text)
    {
        var json = text ?? new string(' ', Protocol.WorkerProtocolJson.MaximumJsonBytes + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CompilerArtifact.CompilerContractsExportJson.TryDeserializeStamped(json), Is.Null);
            Assert.That(CompilerArtifact.CompilerContractsExportJson.TryGetOriginDigest(null, out _), Is.False);
        }
    }

    [Test]
    public void ATermDeeperThanTheExportBoundIsRefused()
    {
        var source = new IrFactory();
        var target = new IrFactory();
        var importer = new CompilerContractExports.ExportedClauseImporter(source, target);
        var term = (IrTerm)source.Boolean(true);
        var flags = Enumerable.Range(0, 400).Select(index => source.CreateVariable("flag" + index, source.BooleanType)).ToArray();
        foreach (var flag in flags)
        {
            Assert.That(importer.MapParameter(flag, target.CreateVariable("flag", target.BooleanType)), Is.True);
            term = source.Binary(IrBinaryOperator.AndAlso, source.Variable(flag), term);
        }

        Assert.That(importer.TryImport(term, out _), Is.False);
    }
}
