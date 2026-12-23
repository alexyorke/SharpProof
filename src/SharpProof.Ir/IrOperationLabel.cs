namespace SharpProof.Ir;

// What an operation's description says, kept as the parts its text joins: a
// head shared by every site of a kind, a number (a position, or a call's
// effects) and the name of a member, one string per symbol. Few sites of a
// lowering are ever described, so the text is built when something reads it.
internal readonly struct IrOperationLabel /* SPINT001: all values valid - the default label describes nothing */
{
    private readonly string? _head;
    private readonly string? _member;
    private readonly int? _number;

    internal IrOperationLabel(string? text)
    {
        _head = string.IsNullOrWhiteSpace(text) ? null : text;
        _member = null;
        _number = null;
    }

    internal IrOperationLabel(string head, int number, string? member = null)
    {
        _head = RepositoryParameterGuard.NotNull(head, nameof(head));
        _member = member;
        _number = number;
    }

    internal string? Text => _number is not { } number ? _head
        : _head + number.ToString(CultureInfo.InvariantCulture) + (_member == null ? "" : ":" + _member);

    // The number of a site whose head is this one, without building its text.
    internal int? NumberAfter(string head)
    {
        head = RepositoryParameterGuard.NotNull(head, nameof(head));
        return string.Equals(_head, head, StringComparison.Ordinal) ? _number : null;
    }

    // The text is built only when the prefix reaches past the head.
    internal bool StartsWith(string prefix)
    {
        prefix = RepositoryParameterGuard.NotNull(prefix, nameof(prefix));
        var head = _head ?? "";
        return head.Length >= prefix.Length ? head.StartsWith(prefix, StringComparison.Ordinal)
            : _number != null && prefix.StartsWith(head, StringComparison.Ordinal) && Text!.StartsWith(prefix, StringComparison.Ordinal);
    }
}
