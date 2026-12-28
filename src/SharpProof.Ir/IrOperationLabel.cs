namespace SharpProof.Ir;

internal readonly struct IrOperationLabel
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

    internal int? NumberAfter(string head)
    {
        head = RepositoryParameterGuard.NotNull(head, nameof(head));
        return string.Equals(_head, head, StringComparison.Ordinal) ? _number : null;
    }

    internal bool StartsWith(string prefix)
    {
        prefix = RepositoryParameterGuard.NotNull(prefix, nameof(prefix));
        var head = _head ?? "";
        return head.Length >= prefix.Length ? head.StartsWith(prefix, StringComparison.Ordinal)
            : _number != null && prefix.StartsWith(head, StringComparison.Ordinal) && Text!.StartsWith(prefix, StringComparison.Ordinal);
    }
}
