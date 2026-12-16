using WhatsAppSalesAutomation.Application.MessageTemplates;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Only the connected WhatsApp account's templates may be used for sending.</summary>
public sealed class TemplateAccountScopeTests
{
    private static MessageTemplate T(string? account) => new() { Name = "t", WhatsAppTemplateName = "t", BodyText = "x", WhatsAppBusinessAccountId = account };

    [Fact]
    public void Template_of_another_account_is_refused() =>
        Assert.False(TemplateAccountScope.BelongsToAccount(T("old"), "current"));

    [Fact]
    public void Template_of_connected_account_is_allowed() =>
        Assert.True(TemplateAccountScope.BelongsToAccount(T("current"), "current"));

    [Fact]
    public void Unlinked_template_is_allowed() =>
        Assert.True(TemplateAccountScope.BelongsToAccount(T(null), "current"));

    [Fact]
    public void Without_a_connected_account_nothing_is_refused() =>
        Assert.True(TemplateAccountScope.BelongsToAccount(T("old"), null));
}
