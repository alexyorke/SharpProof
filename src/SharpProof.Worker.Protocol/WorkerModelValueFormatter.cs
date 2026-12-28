using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SharpProof.Worker.Protocol;

// Formats counterexample model values into readable C#-style literals without
// altering the canonical wire representation in result.json.
internal static class WorkerModelValueFormatter
{
    internal static string Format(WorkerModelValue modelValue)
    {
        ArgumentNullGuard.NotNull(modelValue, nameof(modelValue));
        if (string.Equals(modelValue.Kind, "String", StringComparison.Ordinal) &&
            modelValue.Value.Length >= 2 &&
            modelValue.Value[0] == '"' &&
            modelValue.Value[modelValue.Value.Length - 1] == '"')
        {
            try
            {
                return FormatCSharpStringLiteral(JsonSerializer.Deserialize<string>(modelValue.Value)!);
            }
            catch (JsonException)
            {
                return modelValue.Value;
            }
        }

        if (string.Equals(modelValue.Kind, "Char", StringComparison.Ordinal))
        {
            if (int.TryParse(modelValue.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var codePoint) &&
                codePoint >= char.MinValue && codePoint <= char.MaxValue)
            {
                return FormatCSharpCharLiteral((char)codePoint);
            }
            if (modelValue.Value.Length == 1)
            {
                return FormatCSharpCharLiteral(modelValue.Value[0]);
            }
        }

        if (string.Equals(modelValue.Kind, "Double", StringComparison.Ordinal))
        {
            return modelValue.Value switch
            {
                "NaN" => "double.NaN",
                "Infinity" => "double.PositiveInfinity",
                "-Infinity" => "double.NegativeInfinity",
                _ => modelValue.Value
            };
        }

        if (string.Equals(modelValue.Kind, "Single", StringComparison.Ordinal) ||
            string.Equals(modelValue.Kind, "Float", StringComparison.Ordinal))
        {
            return modelValue.Value switch
            {
                "NaN" => "float.NaN",
                "Infinity" => "float.PositiveInfinity",
                "-Infinity" => "float.NegativeInfinity",
                _ => modelValue.Value
            };
        }

        return modelValue.Value;
    }

    private static string FormatCSharpStringLiteral(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
        {
            builder.Append(EscapeCSharpChar(ch, isCharLiteral: false));
        }
        return builder.Append('"').ToString();
    }

    private static string FormatCSharpCharLiteral(char value)
    {
        return "'" + EscapeCSharpChar(value, isCharLiteral: true) + "'";
    }

    private static string EscapeCSharpChar(char ch, bool isCharLiteral)
    {
        return ch switch
        {
            '\\' => "\\\\",
            '"' when !isCharLiteral => "\\\"",
            '\'' when isCharLiteral => "\\'",
            '\0' => "\\0",
            '\a' => "\\a",
            '\b' => "\\b",
            '\f' => "\\f",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            '\v' => "\\v",
            _ when char.IsControl(ch) || char.IsSurrogate(ch) =>
                "\\u" + ((int)ch).ToString("x4", CultureInfo.InvariantCulture),
            _ => ch.ToString()
        };
    }
}
