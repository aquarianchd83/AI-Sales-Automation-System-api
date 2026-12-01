using System.Text.RegularExpressions;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

/// <summary>
/// Hides what must not sit in an error log: customer phone numbers, email addresses, bearer tokens and secret-looking values.
/// Applied to the message and the stack trace before an error row is written.
/// </summary>
public static partial class ErrorLogMasker
{
    // Phone numbers: 10-13 digits in a row (optionally behind a +country code), or "+91 98765 43210" style. Kept deliberately strict so
    // timestamps, GUID parts and line numbers are left alone. Keeps the last 4 digits so two numbers can still be told apart.
    [GeneratedRegex(@"(?<![\w.:\-])(?:\+\d{1,3}[\s\-]?)?\d{10,13}(?![\w])|\+\d{1,3}[\s\-]\d{5}[\s\-]?\d{5}(?![\w])")]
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

    private static string MaskPhone(Match match)
    {
        var digits = new string(match.Value.Where(char.IsDigit).ToArray());
        return digits.Length < 10 ? match.Value : "••••" + digits[^4..];
    }
}
