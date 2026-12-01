using System.Security.Cryptography;

namespace WhatsAppSalesAutomation.Application.ErrorLogs;

/// <summary>Makes the short, easy-to-read code ("ERR-8F3K2") that ties an error toast to its row in the Error Logs screen and to the log file.</summary>
public static class ErrorCodeGenerator
{
    public const string Prefix = "ERR-";

    // No 0/O, 1/I/L - the code is read out and typed by people.
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    public static string New()
    {
        Span<char> chars = stackalloc char[6];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Prefix + new string(chars);
    }
}
