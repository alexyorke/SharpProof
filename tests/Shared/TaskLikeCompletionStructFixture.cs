internal static class TaskLikeCompletionStructFixture
{
    internal const string Source = """
        using System;
        using System.Runtime.CompilerServices;

        [AsyncMethodBuilder(typeof(Builder))]
        public struct Completion : ICriticalNotifyCompletion
        {
            public bool IsCompleted => true;
            public void Coroutine() { }
            public void OnCompleted(Action continuation) { }
            public void UnsafeOnCompleted(Action continuation) { }
        }

        public struct Builder
        {
            public static Action<Exception> Report = null!;
            public static Builder Create() => default;
            public Completion Task => default;
            public void Start<T>(ref T machine) where T : IAsyncStateMachine => machine.MoveNext();
            public void SetStateMachine(IAsyncStateMachine machine) { }
            public void SetException(Exception error) => Report.Invoke(error);
            public void SetResult() { }
            public void AwaitOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                where TAwaiter : INotifyCompletion where TMachine : IAsyncStateMachine
                => awaiter.OnCompleted(machine.MoveNext);
            public void AwaitUnsafeOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                where TAwaiter : ICriticalNotifyCompletion where TMachine : IAsyncStateMachine
                => awaiter.UnsafeOnCompleted(machine.MoveNext);
        }
        """;

    internal static string Receiver(string owner, string result)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(result);
        return Source + $$"""
            internal sealed class {{owner}} : ICriticalNotifyCompletion
            {
                public {{owner}} GetAwaiter() => this;
                public bool IsCompleted => false;
                public void OnCompleted(Action continuation) { }
                public void UnsafeOnCompleted(Action continuation) { }
                public {{result}}
                private async Completion Run() { await this; }
            }
            """;
    }
}
