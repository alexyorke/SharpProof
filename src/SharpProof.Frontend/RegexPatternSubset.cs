namespace SharpProof.Frontend;

internal sealed class RegexPatternSubset
{
    private const int MaximumPatternLength = 1000;
    private const int MaximumGroupDepth = 32;
    private const int MaximumRepetition = 1000;
    private const string Punctuation = "!\"#$%&()*+,-./:;=>?@[\\]^`{|}~ ";

    private readonly string _pattern;
    private int _position;
    private int _depth;

    private RegexPatternSubset(string pattern)
    {
        _pattern = RepositoryParameterGuard.NotNull(pattern, nameof(pattern));
    }

    private enum Atom
    {
        Refused,
        Repeatable,
        Fixed
    }

    internal static bool Accepts(string pattern)
    {
        pattern = RepositoryParameterGuard.NotNull(pattern, nameof(pattern));
        if (pattern.Length > MaximumPatternLength)
        { return false; }
        var subset = new RegexPatternSubset(pattern);
        return subset.Alternation() && subset._position == pattern.Length;
    }

    private bool AtEnd => _position >= _pattern.Length;

    private bool At(char expected)
    {
        return !AtEnd && _pattern[_position] == expected;
    }

    private bool Take(char expected)
    {
        if (!At(expected))
        { return false; }
        _position++;
        return true;
    }

    private bool AtQuantifier()
    {
        return !AtEnd && _pattern[_position] is '*' or '+' or '?' or '{';
    }

    private bool Alternation()
    {
        do
        {
            while (!AtEnd && _pattern[_position] is not ('|' or ')'))
            {
                var atom = NextAtom();
                if (atom == Atom.Refused || !Quantifier(atom))
                { return false; }
            }
        }
        while (Take('|'));
        return true;
    }

    private Atom NextAtom()
    {
        switch (_pattern[_position++])
        {
            case '\\':
                return Escape();
            case '[':
                return CharacterClass() ? Atom.Repeatable : Atom.Refused;
            case '(':
                return Group();
            case '^' or '$':
                return Atom.Fixed;
            case '*' or '+' or '?' or '{' or '}' or ']':
                return Atom.Refused;
            default:
                return Atom.Repeatable;
        }
    }

    private bool Quantifier(Atom atom)
    {
        if (!AtQuantifier())
        { return true; }
        if (atom != Atom.Repeatable)
        { return false; }
        if (_pattern[_position++] == '{' && !Bounds())
        { return false; }
        Take('?');
        return !AtQuantifier();
    }

    private bool Bounds()
    {
        if (Count() is not { } lower)
        { return false; }
        if (Take(',') && !At('}') && (Count() is not { } upper || upper < lower))
        { return false; }
        return Take('}');
    }

    private int? Count()
    {
        var start = _position;
        var count = 0;
        while (!AtEnd && _pattern[_position] is >= '0' and <= '9')
        {
            count = count * 10 + (_pattern[_position++] - '0');
            if (count > MaximumRepetition)
            { return null; }
        }
        return _position == start ? null : count;
    }

    private Atom Escape()
    {
        if (AtEnd)
        { return Atom.Refused; }
        var escaped = _pattern[_position++];
        if (escaped is 'b' or 'B' or 'A' or 'z' or 'Z' or 'G')
        { return Atom.Fixed; }
        return escaped is 'd' or 'D' or 'w' or 'W' or 's' or 'S' || EscapedCharacter(escaped) != null
            ? Atom.Repeatable
            : Atom.Refused;
    }

    private int? EscapedCharacter(char escaped)
    {
        return escaped switch
        {
            't' => '\t',
            'n' => '\n',
            'r' => '\r',
            'f' => '\f',
            'v' => '\v',
            'x' => Hex(2),
            'u' => Hex(4),
            _ => Punctuation.IndexOf(escaped) >= 0 ? escaped : null
        };
    }

    private int? Hex(int digits)
    {
        var value = 0;
        for (var index = 0; index < digits; index++)
        {
            if (AtEnd)
            { return null; }
            var digit = _pattern[_position++];
            var next = digit is >= '0' and <= '9' ? digit - '0'
                : digit is >= 'a' and <= 'f' ? digit - 'a' + 10
                : digit is >= 'A' and <= 'F' ? digit - 'A' + 10
                : -1;
            if (next < 0)
            { return null; }
            value = value * 16 + next;
        }
        return value;
    }

    private Atom Group()
    {
        var kind = Atom.Repeatable;
        if (Take('?'))
        {
            if (Take('=') || Take('!'))
            { kind = Atom.Fixed; }
            else if (Take('<'))
            {
                if (Take('=') || Take('!'))
                { kind = Atom.Fixed; }
                else if (!GroupName())
                { return Atom.Refused; }
            }
            else if (!Take(':') && !Take('>'))
            { return Atom.Refused; }
        }
        if (++_depth > MaximumGroupDepth || !Alternation() || !Take(')'))
        { return Atom.Refused; }
        _depth--;
        return kind;
    }

    private bool GroupName()
    {
        if (AtEnd || !IsLetter(_pattern[_position]))
        { return false; }
        while (!AtEnd && (IsLetter(_pattern[_position]) || _pattern[_position] is >= '0' and <= '9' or '_'))
        { _position++; }
        return Take('>');
    }

    private static bool IsLetter(char value)
    {
        return value is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }

    private bool CharacterClass()
    {
        Take('^');
        var first = true;
        while (!AtEnd)
        {
            if (Take(']'))
            { return !first; }
            if (Take('-'))
            {
                if (!first && !At(']'))
                { return false; }
                first = false;
                continue;
            }
            first = false;
            if (!ClassMember(out var lower))
            { return false; }
            if (!Take('-') || At(']'))
            { continue; }
            if (lower == null || At('-') || !ClassMember(out var upper) || upper == null || upper < lower)
            { return false; }
        }
        return false;
    }

    private bool ClassMember(out int? single)
    {
        single = null;
        if (AtEnd)
        { return false; }
        var member = _pattern[_position++];
        if (member == '[')
        { return false; }
        if (member != '\\')
        {
            single = member;
            return true;
        }
        if (AtEnd)
        { return false; }
        var escaped = _pattern[_position++];
        if (escaped is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
        { return true; }
        single = EscapedCharacter(escaped);
        return single != null;
    }
}
