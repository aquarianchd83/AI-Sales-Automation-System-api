using Xunit;
using WhatsAppSalesAutomation.Application.ErrorLogs;

namespace WhatsAppSalesAutomation.Tests;

public class ErrorLogMaskerTests
{
    [Fact]
    public void Mask_HidesPhoneNumbersButKeepsLastFourDigits()
    {
        var masked = ErrorLogMasker.Mask("Send failed for +919876543210 and 9123456789");

        Assert.DoesNotContain("98765432", masked);
        Assert.DoesNotContain("91234567", masked);
        Assert.Contains("••••3210", masked);
        Assert.Contains("••••6789", masked);
    }

    [Theory]
    [InlineData("+1 (415) 555-2671", "415", "2671")]
    [InlineData("call 415-555-2671 now", "415-555", "2671")]
    [InlineData("+91 98765 43210", "98765", "3210")]
    public void Mask_HidesFormattedPhoneNumbers(string text, string hidden, string keptLast)
    {
        var masked = ErrorLogMasker.Mask(text);

        Assert.DoesNotContain(hidden, masked);
        Assert.Contains("••••" + keptLast, masked);
    }

    [Fact]
    public void Mask_HidesEmailsBearerTokensAndSecrets()
    {
        var masked = ErrorLogMasker.Mask("User a.b@example.com sent Authorization: Bearer abc.def-123 with token=xyz789 and \"password\":\"hunter2\"");

        Assert.DoesNotContain("a.b@example.com", masked);
        Assert.DoesNotContain("abc.def-123", masked);
        Assert.DoesNotContain("xyz789", masked);
        Assert.DoesNotContain("hunter2", masked);
    }

    [Fact]
    public void Mask_LeavesTimestampsAndGuidsAlone()
    {
        const string text = "At 2026-11-30 21:42:11 tenant 3f2c1a9e-1234-4abc-9def-123456789012 failed at line 120";

        Assert.Equal(text, ErrorLogMasker.Mask(text));
    }

    [Fact]
    public void Mask_HandlesNullAndEmpty()
    {
        Assert.Null(ErrorLogMasker.Mask(null));
        Assert.Equal(string.Empty, ErrorLogMasker.Mask(string.Empty));
    }

    [Fact]
    public void ErrorCode_HasExpectedShapeAndIsNotConstant()
    {
        var codes = Enumerable.Range(0, 50).Select(_ => ErrorCodeGenerator.New()).ToList();

        Assert.All(codes, c => Assert.Matches("^ERR-[2-9A-HJKMNP-Z]{6}$", c));
        Assert.True(codes.Distinct().Count() > 1);
    }
}
