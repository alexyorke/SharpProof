using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class CanonicalHashWriterTests
{
    [Test]
    public void TypedWritesPreserveTheCanonicalByteFormat()
    {
        static string Compute()
        {
            using var typed = new CanonicalHashWriter();
            return typed
                .Add("domain")
                .Add(true)
                .Add(42)
                .Add(uint.MaxValue)
                .Add(long.MinValue)
                .Add(ImmutableArray.Create<byte>(0, 1, 255))
                .Finish();
        }

        var first = Compute();
        var second = Compute();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(second, Is.EqualTo(first));
        }
    }

    [Test]
    public void TypeAndNullFramesPreventCanonicalValueCollisions()
    {
        static string Hash(object? value)
        {
            using var writer = new CanonicalHashWriter();
            return writer.Add(value).Finish();
        }

        Assert.That(
            ImmutableArray.Create(
                Hash(null),
                Hash(string.Empty),
                Hash("1"),
                Hash(1),
                Hash(1U),
                Hash(1L),
                Hash(true),
                Hash(TestEnum.One),
                Hash(new byte[] { 1 })
            ),
            Is.Unique
        );
    }

    [Test]
    public void UnsupportedBatchValueFailsClosed()
    {
        using var writer = new CanonicalHashWriter();
        using var enumWriter = new CanonicalHashWriter();

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentException>((Action)(() => writer.Add(DateTime.UnixEpoch)));
            Assert.Throws<ArgumentOutOfRangeException>((Action)(() => enumWriter.Add((TestEnum)2)));
        }
    }

    [Test]
    public void MalformedUtf16StringFramesFailClosedAndValidUtf8HashIsStable()
    {
        static string Hash(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            using var writer = new CanonicalHashWriter();
            return writer.Add(value).Finish();
        }

        var replacementHash = Hash("probe\uFFFD");
        var supplementaryHash = Hash("probe" + char.ConvertFromUtf32(0x1F642));
        using var highSurrogateWriter = new CanonicalHashWriter();
        using var lowSurrogateWriter = new CanonicalHashWriter();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacementHash, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(Hash("probe\uFFFD"), Is.EqualTo(replacementHash));
            Assert.That(supplementaryHash, Is.Not.EqualTo(replacementHash));
            Assert.Throws<System.Text.EncoderFallbackException>((Action)(() => highSurrogateWriter.Add("probe" + (char)0xD800)));
            Assert.Throws<System.Text.EncoderFallbackException>((Action)(() => lowSurrogateWriter.Add("probe" + (char)0xDC00)));
        }
    }

    [Test]
    public void StreamFramesPreserveByteArrayIdentity()
    {
        ImmutableArray<byte> bytes = [0, 1, 2, 3];
        using var arrayWriter = new CanonicalHashWriter();
        using var streamWriter = new CanonicalHashWriter();
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        var expected = arrayWriter.Add(bytes).Finish();

        Assert.That(streamWriter.Add(stream).Finish(), Is.EqualTo(expected));
    }

    [Test]
    public void StreamGrowthBeyondTheDeclaredLengthFailsClosed()
    {
        AssertStreamGrowthFails([0, 1, 2, 3]);
    }

    [Test]
    public void ZeroLengthStreamGrowthFailsClosed()
    {
        AssertStreamGrowthFails([]);
    }

    private static void AssertStreamGrowthFails(ImmutableArray<byte> initial)
    {
        if (initial.IsDefault)
        {
            throw new ArgumentNullException(nameof(initial));
        }
        using var writer = new CanonicalHashWriter();
        using var stream = new GrowingStream(initial);

        Assert.That((Action)(() => writer.Add(stream)), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void FinishedWriterRejectsFurtherUse()
    {
        using var writer = new CanonicalHashWriter();
        writer.Add("value");
        _ = writer.Finish();

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ObjectDisposedException>((Action)(() => _ = writer.Add("late")));
            Assert.Throws<ObjectDisposedException>((Action)(() => _ = writer.Finish()));
        }
    }

    [Test]
    public void ImmutableByteFramesRejectDefaultAndRetainInitializedEmpty()
    {
        using var writer = new CanonicalHashWriter();

        var failure = Assert.Throws<ArgumentNullException>((Action)(() => writer.Add(default(ImmutableArray<byte>))));
        Assert.That(failure!.ParamName, Is.EqualTo("bytes"));

        using var streamWriter = new CanonicalHashWriter();
        using var emptyStream = new MemoryStream();

        Assert.That(writer.Add(ImmutableArray<byte>.Empty).Finish(), Is.EqualTo(streamWriter.Add(emptyStream).Finish()));
    }

    [Test]
    public void BoxedImmutableAndNativeByteFramesRetainTheSameEncoding()
    {
        using var immutableWriter = new CanonicalHashWriter();
        using var nativeWriter = new CanonicalHashWriter();

        Assert.That(
            immutableWriter.Add((object)ImmutableArray.Create<byte>(0, 1, 255)).Finish(),
            Is.EqualTo(nativeWriter.Add((object)new byte[] { 0, 1, 255 }).Finish())
        );
    }

    private enum TestEnum
    {
        One = 1,
    }

    private sealed class GrowingStream : MemoryStream
    {
        private bool _grown;

        internal GrowingStream(ImmutableArray<byte> initial)
        {
            if (initial.IsDefault)
            {
                throw new ArgumentNullException(nameof(initial));
            }
            Write(initial.AsSpan());
            Position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer, nameof(buffer));
            if (!_grown)
            {
                _grown = true;
                SetLength(Length + 1);
                Position = Length - 1;
                WriteByte(4);
                Position = 0;
            }

            return base.Read(buffer, offset, count);
        }
    }
}
