internal static class WorkerTestSources
{
    internal const string UnsupportedEffectCallables =
        """
        using System;
        using System.Threading.Tasks;
        using SharpProof.Attributes;

        public static class Subject {
            [ZeroAllocations]
            public static object Generic<T>() =>
                new object();

            // The async void builder admits unknown allocation.
            [ZeroAllocations]
            public static async void Async() {
                await Task.Yield();
                _ = new object();
            }

            [ZeroAllocations]
            public static object DelegateCall(
                Func<object> factory) =>
                new object();
        }
        """;

    internal const string UnsupportedContractCallables =
        """
        using System.Threading.Tasks;
        using SharpProof.Attributes;

        public static class Subject {
            public static int Generic<T>() {
                Contract.Ensures(
                    Contract.Result<int>() == 1);
                return 1;
            }

            // An async body supplies no completion postcondition.
            public static async void Async() {
                Contract.Ensures(true);
                await Task.Yield();
            }
        }
        """;
}
