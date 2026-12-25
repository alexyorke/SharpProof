namespace SharpProof.Smt;

// String content is a sequence of UTF-16 code units, read through `text` from
// a string reference. Content is encoded only once a query compares string
// content; until then strings stay plain references.
internal sealed partial class BvEncoder
{
    private Sort? _codeUnitSort;
    private SeqSort? _textSort;
    private FuncDecl? _text;
    private bool _initializingText;
    private int _literalTextCount;
    private int _concatenationTextCount;
    private readonly ImmutableHashSet<uint>.Builder _textLinked = ImmutableHashSet.CreateBuilder<uint>();
    private readonly ImmutableList<(Expr Value, Expr Left, Expr Right)>.Builder _concatenations = ImmutableList.CreateBuilder<(Expr Value, Expr Left, Expr Right)>();

    private Expr EncodeStringEquals(Expr left, Expr right, SmtQueryResourceMeter meter)
    {
        var leftNull = owner.Own(context.MkEq(left, NullReference));
        var rightNull = owner.Own(context.MkEq(right, NullReference));
        var sameText = owner.Own(context.MkEq(Text(left, meter), Text(right, meter)));
        return owner.Own(context.MkITE(leftNull, rightNull,
            owner.Own(context.MkAnd(owner.Own(context.MkNot(rightNull)), sameText))));
    }

    // The content of a non-null string; its length is the reference's length.
    private SeqExpr Text(Expr value, SmtQueryResourceMeter meter)
    {
        meter.Consume();
        EnsureText(meter);
        var text = (SeqExpr)owner.Own(context.MkApp(_text!, value));
        if (!_textLinked.Contains(value.Id))
        {
            var length = owner.Own(context.MkBV2Int((BitVecExpr)EncodeLength(value, meter), false));
            AddReferenceFact(owner.Own(context.MkOr(owner.Own(context.MkEq(value, NullReference)),
                owner.Own(context.MkEq(length, owner.Own(context.MkLength(text)))))));
            _textLinked.Add(value.Id);
        }
        return text;
    }

    private void EnsureText(SmtQueryResourceMeter meter)
    {
        if (_initializingText)
        { return; }
        if (_text == null)
        {
            _codeUnitSort = context.MkBitVecSort(16);
            _textSort = context.MkSeqSort(_codeUnitSort);
            _text = context.MkFuncDecl("text", ReferenceSort, _textSort);
        }
        // A query may exhaust its meter while adding facts. Resume only the
        // unfinished entries when a later query uses this persistent encoder.
        _initializingText = true;
        try
        {
            while (_literalTextCount < _stringLiteralOrder.Count)
            {
                var literal = _stringLiteralOrder[_literalTextCount];
                AddLiteralText(literal.Value, factory.GetString(literal.Key), meter);
                _literalTextCount++;
            }
            while (_concatenationTextCount < _concatenations.Count)
            {
                AddConcatenationText(_concatenations[_concatenationTextCount], meter);
                _concatenationTextCount++;
            }
        }
        finally
        { _initializingText = false; }
    }

    private void AddLiteralText(Expr value, string content, SmtQueryResourceMeter meter)
    {
        meter.Consume(content.Length + 1L);
        AddReferenceFact(owner.Own(context.MkEq(Text(value, meter), Literal(content))));
    }

    private void RegisterConcatenation(Expr value, Expr left, Expr right, SmtQueryResourceMeter meter)
    {
        var concatenation = (value, left, right);
        _concatenations.Add(concatenation);
        // The length is the operands' total whether or not a query reads
        // content, so a claim about the length alone has it too.
        var sum = LengthSum(left, right, meter);
        AddReferenceFact(owner.Own(context.MkImplies(ConcatenationFits(sum),
            owner.Own(context.MkEq(EncodeLength(value, meter), sum)))));
        if (_text != null)
        { EnsureText(meter); }
    }

    private BitVecExpr LengthSum(Expr left, Expr right, SmtQueryResourceMeter meter)
    {
        return (BitVecExpr)owner.Own(context.MkBVAdd((BitVecExpr)EncodeLength(left, meter), (BitVecExpr)EncodeLength(right, meter)));
    }

    // An oversized concatenation has no representable result. Its term may
    // belong to an untaken branch or an earlier, inactive query, so its
    // result facts must never restrict the operands' entry lengths. Two
    // nonnegative Int32 lengths cannot overflow the unsigned sum.
    private BoolExpr ConcatenationFits(BitVecExpr sum)
    {
        return (BoolExpr)owner.Own(context.MkBVULE(sum, (BitVecExpr)owner.Own(context.MkBV(int.MaxValue, 32))));
    }

    // A null operand concatenates as the empty string.
    private void AddConcatenationText((Expr Value, Expr Left, Expr Right) concatenation, SmtQueryResourceMeter meter)
    {
        SeqExpr Operand(Expr operand)
        {
            return (SeqExpr)owner.Own(context.MkITE(owner.Own(context.MkEq(operand, NullReference)),
                owner.Own(context.MkEmptySeq(_textSort!)), Text(operand, meter)));
        }
        AddReferenceFact(owner.Own(context.MkImplies(ConcatenationFits(LengthSum(concatenation.Left, concatenation.Right, meter)),
            owner.Own(context.MkEq(Text(concatenation.Value, meter),
                owner.Own(context.MkConcat(Operand(concatenation.Left), Operand(concatenation.Right))))))));
    }

    private SeqExpr Literal(string content)
    {
        if (content.Length == 0)
        { return (SeqExpr)owner.Own(context.MkEmptySeq(_textSort!)); }
        var units = content.Select(unit => (SeqExpr)owner.Own(context.MkUnit(owner.Own(context.MkBV(unit, 16))))).ToImmutableArray();
        return units.Length == 1 ? units[0] : (SeqExpr)owner.Own(context.MkConcat(units.ToArray()));
    }

    // The model's content for a string, or null when no query read content.
    // A reference whose content was never linked to its length may decode to
    // content of another length; the caller then keeps the length.
    private string? DecodeText(Expr value, Model model, SmtQueryResourceMeter meter)
    {
        if (_text == null)
        { return null; }
        using var evaluated = model.Evaluate(owner.Own(context.MkApp(_text, value)), true);
        var units = ImmutableArray.CreateBuilder<char>();
        void Append(Expr sequence)
        {
            meter.Consume();
            switch (sequence.FuncDecl.DeclKind)
            {
                case Z3_decl_kind.Z3_OP_SEQ_EMPTY:
                    return;
                case Z3_decl_kind.Z3_OP_SEQ_UNIT when sequence.Args[0] is BitVecNum unit:
                    units.Add((char)unit.UInt);
                    return;
                default:
                    foreach (var part in sequence.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_SEQ_CONCAT
                        ? sequence.Args : throw new UnsupportedIrEncodingException())
                    { Append(part); }
                    return;
            }
        }
        Append(evaluated);
        return string.Concat(units.ToImmutable());
    }

    private void DisposeStrings()
    {
        _text?.Dispose();
        _textSort?.Dispose();
        _codeUnitSort?.Dispose();
    }
}
