using Microsoft.UI.Xaml.Controls;

namespace Harbor;

/// A standard text box that groups the digits of a phone number once editing ends.
internal static class PhoneBox
{
    public static TextBox Create(string? header, string value, Action<string> changed)
    {
        var box = new TextBox { Header = header, Text = value, PlaceholderText = "+994 __ ___ __ __" };
        box.TextChanged += (_, _) => changed(box.Text.Trim());
        box.LostFocus += (_, _) => { if (Format(box.Text) is var formatted && formatted != box.Text) box.Text = formatted; };
        return box;
    }

    // Country code, shortest full length, digit groups after the code
    private static readonly (string Code, int Length, int[] Groups)[] Countries =
    [
        ("994", 12, [2, 3, 2, 2]), ("995", 12, [3, 3, 3]), ("998", 12, [2, 3, 2, 2]), ("380", 12, [2, 3, 2, 2]),
        ("375", 12, [2, 3, 2, 2]), ("374", 11, [2, 6]), ("90", 12, [3, 3, 2, 2]), ("44", 12, [4, 6]),
        ("49", 11, [3, 4, 4]), ("33", 11, [1, 2, 2, 2, 2]), ("7", 11, [3, 3, 2, 2]), ("1", 11, [3, 3, 4])
    ];

    public static string Format(string input)
    {
        var digits = string.Concat(input.Where(char.IsAsciiDigit));
        if (digits.Length < 7) return input;
        foreach (var (code, length, groups) in Countries)
        {
            if (!digits.StartsWith(code) || digits.Length < length) continue;
            var parts = new List<string> { "+" + code };
            var rest = digits[code.Length..];
            foreach (var size in groups)
            {
                if (rest.Length == 0) break;
                var take = Math.Min(size, rest.Length);
                parts.Add(rest[..take]);
                rest = rest[take..];
            }
            if (rest.Length > 0) parts.Add(rest);
            return string.Join(' ', parts);
        }
        var trimmed = input.Trim();
        return !trimmed.StartsWith('+') ? digits : trimmed.Contains(' ') ? input : "+" + digits;
    }
}
