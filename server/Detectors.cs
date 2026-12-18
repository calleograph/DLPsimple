using System.Text.RegularExpressions;

internal static partial class Detectors
{
    internal static readonly string[] Names = ["ru-inn", "ru-snils", "bank-card", "email", "password-like"];
    private static readonly int[] Inn10Weights = [2, 4, 10, 3, 5, 9, 4, 6, 8];
    private static readonly int[] Inn11Weights = [7, 2, 4, 10, 3, 5, 9, 4, 6, 8];
    private static readonly int[] Inn12Weights = [3, 7, 2, 4, 10, 3, 5, 9, 4, 6, 8];

    internal static void Validate(string? name)
    {
        if (name is null || !Names.Contains(name, StringComparer.Ordinal))
            throw new RequestError("Поддерживаемые встроенные детекторы: " + string.Join(", ", Names) + ".");
    }

    internal static bool Matches(string name, string value) => name switch
    {
        "ru-inn" => InnRegex().Matches(value).Any(match => ValidInn(match.Value)),
        "ru-snils" => SnilsRegex().Matches(value).Any(match => ValidSnils(match.Value)),
        "bank-card" => CardRegex().Matches(value).Any(match => ValidLuhn(match.Value)),
        "email" => EmailRegex().IsMatch(value),
        "password-like" => PasswordRegex().IsMatch(value),
        _ => false
    };

    private static int InnChecksum(string digits, int[] weights)
    {
        var sum = 0;
        for (var index = 0; index < weights.Length; index++)
            sum += (digits[index] - '0') * weights[index];
        return sum % 11 % 10;
    }

    private static bool ValidInn(string value) => value.Length switch
    {
        10 => InnChecksum(value, Inn10Weights) == value[9] - '0',
        12 => InnChecksum(value, Inn11Weights) == value[10] - '0' &&
              InnChecksum(value, Inn12Weights) == value[11] - '0',
        _ => false
    };

    private static bool ValidSnils(string value)
    {
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length != 11 || digits.All(character => character == '0'))
            return false;
        var sum = 0;
        for (var index = 0; index < 9; index++)
            sum += (digits[index] - '0') * (9 - index);
        var check = sum < 100 ? sum : sum is 100 or 101 ? 0 : sum % 101;
        if (check == 100) check = 0;
        return check == (digits[9] - '0') * 10 + (digits[10] - '0');
    }

    private static bool ValidLuhn(string value)
    {
        var digits = value.Where(char.IsAsciiDigit).ToArray();
        if (digits.Length is < 13 or > 19 || digits[0] is < '2' or > '6')
            return false;
        var sum = 0;
        var doubled = false;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            if (doubled)
            {
                digit *= 2;
                if (digit > 9) digit -= 9;
            }
            sum += digit;
            doubled = !doubled;
        }
        return sum % 10 == 0;
    }

    [GeneratedRegex(@"(?<!\d)\d{10}(?!\d)|(?<!\d)\d{12}(?!\d)", RegexOptions.CultureInvariant, 50)]
    private static partial Regex InnRegex();

    [GeneratedRegex(@"(?<!\d)(?:\d{3}[- ]){2}\d{3}[ -]\d{2}(?!\d)|(?<!\d)\d{11}(?!\d)",
        RegexOptions.CultureInvariant, 50)]
    private static partial Regex SnilsRegex();

    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){12,18}\d(?!\d)", RegexOptions.CultureInvariant, 50)]
    private static partial Regex CardRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 50)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?i)(?:password|passwd|pwd|пароль|пароля|секретный\s+код)\s*[:=]\s*\S{4,}",
        RegexOptions.CultureInvariant, 50)]
    private static partial Regex PasswordRegex();
}
