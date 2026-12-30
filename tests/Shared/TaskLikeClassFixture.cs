internal static class TaskLikeClassFixture
{
    internal const string Source = """
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Builder))]
        public sealed class Work
        {
            public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() =>
                System.Threading.Tasks.Task.CompletedTask.GetAwaiter();
        }
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Builder<>))]
        public sealed class Work<T>
        {
            public System.Runtime.CompilerServices.TaskAwaiter<T> GetAwaiter() =>
                System.Threading.Tasks.Task.FromResult(default(T)!).GetAwaiter();
        }
        public struct Builder
        {
            public static Builder Create() => default;
            public Work Task => new Work();
            public void SetResult() { }
            public void SetException(System.Exception error) { }
            public void SetStateMachine(System.Runtime.CompilerServices.IAsyncStateMachine machine) { }
            public void Start<T>(ref T machine) where T : System.Runtime.CompilerServices.IAsyncStateMachine
            { machine.MoveNext(); }
            public void AwaitOnCompleted<A, T>(ref A awaiter, ref T machine)
                where A : System.Runtime.CompilerServices.INotifyCompletion
                where T : System.Runtime.CompilerServices.IAsyncStateMachine => awaiter.OnCompleted(machine.MoveNext);
            public void AwaitUnsafeOnCompleted<A, T>(ref A awaiter, ref T machine)
                where A : System.Runtime.CompilerServices.ICriticalNotifyCompletion
                where T : System.Runtime.CompilerServices.IAsyncStateMachine => awaiter.UnsafeOnCompleted(machine.MoveNext);
        }
        public struct Builder<T>
        {
            public static Builder<T> Create() => default;
            public Work<T> Task => new Work<T>();
            public void SetResult(T value) { }
            public void SetException(System.Exception error) { }
            public void SetStateMachine(System.Runtime.CompilerServices.IAsyncStateMachine machine) { }
            public void Start<S>(ref S machine) where S : System.Runtime.CompilerServices.IAsyncStateMachine => machine.MoveNext();
            public void AwaitOnCompleted<A, S>(ref A awaiter, ref S machine)
                where A : System.Runtime.CompilerServices.INotifyCompletion
                where S : System.Runtime.CompilerServices.IAsyncStateMachine => awaiter.OnCompleted(machine.MoveNext);
            public void AwaitUnsafeOnCompleted<A, S>(ref A awaiter, ref S machine)
                where A : System.Runtime.CompilerServices.ICriticalNotifyCompletion
                where S : System.Runtime.CompilerServices.IAsyncStateMachine => awaiter.UnsafeOnCompleted(machine.MoveNext);
        }
        """;
}
