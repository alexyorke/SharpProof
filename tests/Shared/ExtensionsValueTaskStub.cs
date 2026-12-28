using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

// On an older target the ValueTask types come from the extensions package, not the core library. Its assembly supplies the same
// structs, awaited through the same awaiter and built by the same default builder. A test cannot reference the package here,
// so this stub carries its assembly name and the members a lowering looks at, under the extern alias `ext`.
internal static class ExtensionsValueTaskStub
{
    internal const string Source =
        "namespace System.Threading.Tasks { "
        + "public struct ValueTaskAwaiter : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public void OnCompleted(System.Action a) { } public void GetResult() { } }"
        + " public struct ValueTaskAwaiter<T> : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public void OnCompleted(System.Action a) { } public T GetResult() => default; }"
        + " public struct ConfiguredValueTaskAwaitable { public ValueTaskAwaiter GetAwaiter() => default; }"
        + " public struct ConfiguredValueTaskAwaitable<T> { public ValueTaskAwaiter<T> GetAwaiter() => default; }"
        + " [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder))] public readonly struct ValueTask {"
        + " public ValueTaskAwaiter GetAwaiter() => default; public ConfiguredValueTaskAwaitable ConfigureAwait(bool c) => default; }"
        + " [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))] public readonly struct ValueTask<T> {"
        + " public ValueTask(T result) { } public ValueTaskAwaiter<T> GetAwaiter() => default; public ConfiguredValueTaskAwaitable<T> ConfigureAwait(bool c) => default; } }"
        + " namespace System.Runtime.CompilerServices { public struct AsyncValueTaskMethodBuilder { public static AsyncValueTaskMethodBuilder Create() => default; public System.Threading.Tasks.ValueTask Task => default;"
        + " public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : IAsyncStateMachine => s.MoveNext(); public void SetStateMachine(IAsyncStateMachine s) { } public void SetResult() { } public void SetException(System.Exception e) { }"
        + " public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }"
        + " public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { } }"
        + " public struct AsyncValueTaskMethodBuilder<T> { public static AsyncValueTaskMethodBuilder<T> Create() => default; public System.Threading.Tasks.ValueTask<T> Task => default;"
        + " public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : IAsyncStateMachine => s.MoveNext(); public void SetStateMachine(IAsyncStateMachine s) { } public void SetResult(T r) { } public void SetException(System.Exception e) { }"
        + " public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }"
        + " public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { } } }";

    internal static MetadataReference Create(string assemblyName)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        return MetadataReference.CreateFromImage(Emit(assemblyName)).WithAliases(["ext"]);
    }

    // A producer captures the files its compilation references, so a reference it can capture is one on disk.
    internal static async Task<MetadataReference> CreateFileAsync(string assemblyName, string directory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        ArgumentNullException.ThrowIfNull(directory);
        var path = Path.Combine(directory, assemblyName + ".dll");
        await File.WriteAllBytesAsync(path, Emit(assemblyName), cancellationToken).ConfigureAwait(false);
        return MetadataReference.CreateFromFile(path).WithAliases(["ext"]);
    }

    private static byte[] Emit(string assemblyName)
    {
        var parse = new CSharpParseOptions(LanguageVersion.CSharp12);
        var stub = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(Source, parse, cancellationToken: TestContext.CurrentContext.CancellationToken)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();
        Assert.That(stub.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);
        return image.ToArray();
    }
}
