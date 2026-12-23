namespace SharpProof.Frontend;

// What the lowering admits in a callee's body beyond what it admitted before the
// audit's first gaps were closed, one flag per feature, in the order they were
// added. A lowering that runs out of work may recover by lowering again
// without the newest of them (RoslynProgramLowering.LowerCandidate).
[Flags]
internal enum CalleeExtension : long
{
    None = 0,

    // A handler's exception variable.
    CaughtException = 1,

    // A primary constructor's parameter read in a member.
    PrimaryParameter = 2,

    // A lock statement found through the reference assemblies.
    Lock = 4,

    // An interpolation hole of a struct, a type parameter or a nullable, or one
    // with an alignment or a format clause.
    Interpolation = 8,

    // A type whose initializer holds only framework values that store their
    // arguments (TimeSpan.FromSeconds of a constant, a new AsyncLocal, Lazy,
    // SemaphoreSlim, UTF8Encoding), so that a call into the type is expanded.
    FrameworkInitializer = 16,

    // The same with a constant Regex among those values. It is newer than the
    // rest, so it can be refused alone.
    PatternInitializer = 32,

    // An `await foreach` or `await using` in a source async callee.
    AsyncDisposal = 64,

    // An unknown call with an expanded `params` array.
    ExpandedParams = 128,

    // A concatenation of five or more operands, or one built by an
    // interpolated string handler, lowered as an unknown string.
    LongConcatenation = 256,

    // A call into a type with an explicit static constructor that is not
    // admitted, run as an unknown call that leaves entry initialization
    // incomplete.
    UnknownInitializer = 512,

    // The body of a C# 14 `field` getter that does more than return the field.
    // Refused, the getter runs as an unknown call, so that a body whose
    // expansion fails still lowers.
    FieldGetterBody = 1024,

    // Source callees expanded by their bodies. Refusing this feature runs
    // them as unknown calls, separately from the retries that refuse All.
    ExpandedCallee = 2048,

    // Reads of fields and properties of structs the heap model does not hold,
    // as unknown values. A callee holding one was an unknown call.
    UnmodeledStructRead = 4096,

    // Replacing a ref/out call also requires forgetting its outputs. Only
    // the final retry can do this, after all precise writebacks have failed.
    ExpandedReferenceCallee = 8192,

    // Inlining a source method needs the contents of its params array.
    // A separate retry can evaluate the elements and leave the call opaque.
    ExpandedParamsCallee = 16384,

    // A framework tuple literal evaluates its elements and yields an opaque struct.
    TupleLiteral = 32768,

    // A separate retry for a root's forwarded ref-like inputs.
    ExpandedRefLikeCallee = 65536,

    // Preserve precise reads of in parameters until every earlier attempt fails.
    ExpandedReadOnlyCallee = 131072,

    // A local function invoked by the instance method whose receiver it captures.
    LocalFunctionReceiver = 262144,

    // Keep ordinary async body expansion ahead of unknown ValueTask results.
    ExpandedValueTaskCallee = 524288,

    // Widening a sequence to an interface or array base class.
    ArrayWidening = 1048576,

    // Try an unknown local call only after all expansions have failed.
    ExpandedLocalFunction = 2097152,

    // A branching value stored through an object other than `this`, whose
    // receiver is evaluated before the branches run. A callee holding one was
    // an unknown call. Only the first lowering of a body admits it, so it is
    // not part of the ladder in RoslynProgramLowering.s_newest.
    StoreReceiver = 4194304,

    // A target-typed `new(arguments) { ... }` of a class, whose captured
    // creation the conversion to its own type keeps. A callee holding one was
    // an unknown call. Admitted like StoreReceiver, in the first lowering only.
    TargetTypedInitializer = 8388608,

    // A deconstruction of a framework tuple into locals and discards: the tuple
    // is evaluated and each local takes an unknown value. A callee holding one
    // was an unknown call.
    Deconstruction = 16777216,

    // An anonymous object creation: its values are evaluated, then an object
    // the model does not know is allocated and its storage written by an
    // unknown call. A callee holding one was an unknown call. Admitted like
    // StoreReceiver, in the first lowering only.
    AnonymousObject = 33554432,

    // An empty collection expression `[]` of an array or of IEnumerable<T>,
    // IReadOnlyCollection<T> or IReadOnlyList<T>: the cached empty array of the
    // element type, as Array.Empty. A callee holding one was an unknown call.
    // Admitted like StoreReceiver, in the first lowering only.
    EmptyCollection = 67108864,

    // An awaited source async callee run as an unknown call and an unknown await, in place of its body. A callee that
    // could not be expanded, such as a generic one returning a ValueTask of a constructed type, made its caller inexact,
    // though an unknown call stands for anything it does. Only the last retry of a body that is not exact refuses it, so
    // no caller loses a callee that expands.
    ExpandedAwaitedCallee = 134217728,

    // A user-defined conversion declared in another assembly (`"name"` as an `XName`): one unknown call after its operand. A
    // callee holding one was an unknown call whose body was never lowered; expanding it spends work its caller may need.
    // Admitted like StoreReceiver, in the first lowering only.
    MetadataConversion = 268435456,

    // A string `+` with an operand that is not a string, a string `+=`, and an interpolated string converted to
    // FormattableString or IFormattable. A callee holding one was an unknown call.
    // Admitted like StoreReceiver, in the first lowering only.
    StringBuilding = 1L << 29,

    // A read of a field-like event, as an unknown delegate, and a subscription
    // to an event, as an unknown call to its accessor. A callee holding one was
    // an unknown call. Admitted like StoreReceiver, in the first lowering only.
    Events = 1L << 30,

    // Built-in float and double arithmetic, comparisons and patterns, and an element of a Span<T> or a ReadOnlySpan<T>.
    // A callee holding one was an unknown call. Admitted like StoreReceiver, in the first lowering only.
    FloatingAndSpan = 1L << 32,

    // A built-in conversion to or from a type parameter, `x as T`, and the null test of `??`, `?.` or `using` on a
    // type-parameter value. A callee holding one was an unknown call.
    // Admitted like StoreReceiver, in the first lowering only.
    TypeParameterValue = 1L << 33,

    // A lambda that writes a captured scalar. A callee holding one was an
    // unknown call. Admitted like StoreReceiver, in the first lowering only.
    CapturedWrite = 1L << 36,

    // A numeric conversion from float, double or decimal, or from an enum to one of them, as an unknown value. A callee
    // holding one was an unknown call. Admitted like StoreReceiver, in the first lowering only.
    ValueChangingConversion = 1L << 34,

    // A type whose initializer makes a framework encoding or lock, so that a call into the type is expanded.
    // Admitted like StoreReceiver, in the first lowering only.
    EncodingInitializer = 1L << 35,

    // The extensions only the first lowering of a body admits.
    FirstLoweringOnly = StoreReceiver | TargetTypedInitializer | AnonymousObject | EmptyCollection | MetadataConversion | StringBuilding |
        Events | FloatingAndSpan | TypeParameterValue | EncodingInitializer |
        CapturedWrite | ValueChangingConversion,

    All = CaughtException | PrimaryParameter | Lock | Interpolation | FrameworkInitializer | PatternInitializer | AsyncDisposal |
        ExpandedParams | LongConcatenation | UnknownInitializer | FieldGetterBody | UnmodeledStructRead | TupleLiteral | Deconstruction | ArrayWidening |
        FirstLoweringOnly
}
