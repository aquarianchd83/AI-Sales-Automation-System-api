using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.LeadDiscovery;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>With "Accepts Ayushman Bharat patients" on, a candidate qualifies only when a page the job actually fetched clearly mentions the scheme.</summary>
public sealed class AyushmanQualifierTests
{
    private const string Page = "https://citycare.example/about";

    private static QualificationRules Rules(bool ayushman) => new(
        PhoneRequired: false, EmailRequired: false, IndependentBusiness: false, MinimumLeadScore: 0,
        RequiredFields: Array.Empty<string>(), AcceptsAyushmanBharat: ayushman);

    private static DiscoveredBusinessCandidate Candidate(string? ayushmanUrl) => new(
        "City Care Hospital", "Hospital", null, null, "Chandigarh", null, null, null, null, null,
        Page, null, false, 80, null, ayushmanUrl);

    private static LeadDiscoveryEvidence Evidence(string text) =>
        new(new[] { Page }, new[] { new FetchedPage(Page, text) });

    private static LeadAssessment Assess(bool ayushman, string? ayushmanUrl, string pageText) =>
        LeadQualification.AssessAll(new[] { Candidate(ayushmanUrl) }, Evidence(pageText), Rules(ayushman)).Single();

    [Theory]
    [InlineData("We are empanelled under Ayushman Bharat.")]
    [InlineData("Cashless treatment for PM-JAY card holders")]
    [InlineData("pmjay accepted here")]
    [InlineData("Ayushman card welcome")]
    public void A_clear_mention_on_the_fetched_page_qualifies(string text)
    {
        Assert.NotNull(Assess(true, Page, text).Lead);
    }

    [Fact]
    public void The_business_source_page_counts_when_the_agent_gave_no_separate_page()
    {
        Assert.NotNull(Assess(true, null, "Ayushman Bharat patients accepted").Lead);
    }

    [Theory]
    [InlineData("Cashless insurance and government schemes accepted.")]
    [InlineData("A multi speciality hospital in Chandigarh.")]
    public void No_clear_mention_is_rejected_with_a_reason(string text)
    {
        var assessment = Assess(true, Page, text);

        Assert.Null(assessment.Lead);
        Assert.Equal("no clear Ayushman Bharat mention found on its page", assessment.RejectionReason);
    }

    [Fact]
    public void A_page_that_was_never_fetched_does_not_count()
    {
        var assessment = LeadQualification.AssessAll(
            new[] { Candidate("https://other.example/ayushman") },
            new LeadDiscoveryEvidence(new[] { Page }, Array.Empty<FetchedPage>()),
            Rules(true)).Single();

        Assert.Null(assessment.Lead);
    }

    [Fact]
    public void The_rule_is_ignored_when_switched_off()
    {
        Assert.NotNull(Assess(false, null, "A multi speciality hospital.").Lead);
    }
}
