using System.Text.RegularExpressions;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

/// <summary>
/// Hides what must not sit in an error log: customer phone numbers, email addresses, bearer tokens and secret-looking values.
/// Applied to the message and the stack trace before an error row is written.
/// </summary>
public static partial class ErrorLogMasker
{
    // Phone numbers: 10-13 digits in a row (optionally behind a +country code), or the same number written with spaces, dashes, dots and
    // brackets ("+91 98765 43210", "+1 (415) 555-2671", "415-555-2671"). MaskPhone then checks the digit count, so dates, timestamps,
    // GUID parts and line numbers are left alone. The last 4 digits are kept so two numbers can still be told apart.
    [GeneratedRegex(@"(?<![\w.:\-/])(?:\+\d{1,3}[\s\-]?)?\d{10,13}(?![\w])|(?<![\w.:\-/])\+?\(?\d{1,4}\)?(?:[\s\-.]\(?\d{2,5}\)?){2,5}(?![\w])")]
    private static partial Regex PhonePattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?i)bearer\s+[A-Za-z0-9\-._~+/]+=*")]
    private static partial Regex BearerPattern();

    // key=value / "key":"value" for names that usually carry a secret.
    [GeneratedRegex(@"(?i)(?<k>""?(?:access[_-]?token|refresh[_-]?token|token|secret|password|pwd|api[_-]?key|authorization|signature)""?\s*[:=]\s*)(?<q>""?)(?<v>[^\s"",;&]+)")]
    private static partial Regex SecretPattern();

    public static string? Mask(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var masked = BearerPattern().Replace(text, "Bearer ***");
        masked = SecretPattern().Replace(masked, m => m.Groups["k"].Value + m.Groups["q"].Value + "***");
        masked = EmailPattern().Replace(masked, "***@***");
        masked = PhonePattern().Replace(masked, MaskPhone);
        return masked;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}")]
    private static partial Regex DatePrefixPattern();

    private static string MaskPhone(Match match)
    {
        var digits = new string(match.Value.Where(char.IsDigit).ToArray());
        // Too short or too long for a phone number, or a date like "2026-11-30 21": not a phone number.
        if (digits.Length is < 10 or > 15 || DatePrefixPattern().IsMatch(match.Value))
            return match.Value;

        return "••••" + digits[^4..];
    }
}
