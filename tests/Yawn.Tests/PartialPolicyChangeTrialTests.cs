using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Yawn.Core;
using Yawn.Demo;

namespace Yawn.Tests;

public sealed class PartialPolicyChangeTrialTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementIsInactiveUntilApprovalAndReplaysAgainstFrozenExpectations(bool approve)
    {
        var report = await PartialPolicyChangeTrial.RunAsync(approve, CancellationToken.None);

        Assert.Equal(PublicationStatus.Retired, report.PreviousHistory[^1].Status);
        Assert.Equal(approve ? PublicationStatus.Published : PublicationStatus.Validated, report.Status);
        Assert.Equal(approve, report.Approval is not null);
        Assert.Equal(11, report.Validation.Length);
        Assert.All(report.Validation, check => Assert.True(check.Passed));
        Assert.All(report.Cases, item =>
        {
            Assert.Equal(item.ExpectedBefore, item.PreviousRule.QuoteCents);
            Assert.Null(item.WhilePending.RuleId);
            Assert.Equal(Truth.Unknown, item.WhilePending.Eligibility);
            Assert.True(item.BaselineMatches);
            Assert.True(item.WorkflowMatches);
            Assert.Equal(approve ? item.ExpectedAfter : null, item.ReplacementRule.QuoteCents);
        });
        Assert.Equal(2, report.Cases.Count(item => item.ExpectedBefore.HasValue && !item.ExpectedAfter.HasValue));
        Assert.Equal(2, report.Cases.Count(item => !item.UnchangedWorkflowMatches));
        Assert.Equal(1, report.ProposalCalls);
        Assert.Equal(6, report.BaselineDecisionCalls);
        Assert.Equal(0, report.WarmYawnModelCalls);
        Assert.Empty(report.Generations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelOnlyReceivesPolicyForProposalAndAnOverbroadProposalCannotPublish(bool includeCorroboration)
    {
        var requirements = PartialPolicyChangeTrial.StandardRequirements;
        if (includeCorroboration)
            requirements = requirements.Add(PartialPaymentDomain.Corroborated);
        using var transport = new MockResponses(JsonSerializer.Serialize(new { requires = requirements }));
        using var http = new HttpClient(transport);
        var client = new OpenAiPartialPolicyClient(http, "test-model", 5_000, 7, "test-key");

        var report = await PartialPolicyChangeTrial.RunAsync(scriptedApproval: true, CancellationToken.None, client);

        Assert.Equal(7, transport.GenerationInputs.Count);
        using var proposal = JsonDocument.Parse(transport.GenerationInputs[0]);
        Assert.Equal(PartialPaymentPolicy.Corroborated.Text, proposal.RootElement.GetProperty("policy").GetString());
        Assert.Equal(2, proposal.RootElement.EnumerateObject().Count());
        Assert.All(transport.GenerationInputs.Skip(1), input =>
        {
            using var decision = JsonDocument.Parse(input);
            Assert.True(decision.RootElement.TryGetProperty("observations", out _));
            Assert.False(decision.RootElement.TryGetProperty("expectedAfter", out _));
        });
        Assert.Equal(ModelPurpose.RuleProposal, report.Generations[0].Purpose);
        Assert.All(report.Generations.Skip(1), generation => Assert.Equal(ModelPurpose.PolicyDecision, generation.Purpose));
        Assert.Equal(includeCorroboration ? PublicationStatus.Published : PublicationStatus.Rejected, report.Status);
        if (!includeCorroboration)
        {
            Assert.Null(report.Approval);
            Assert.Contains(report.Validation, check => check.CaseId == "validate-warehouse-disagrees" && !check.Passed);
            Assert.All(report.Cases, item => Assert.Null(item.ReplacementRule.RuleId));
        }
    }

    private sealed class MockResponses(string proposal) : HttpMessageHandler
    {
        public List<string> GenerationInputs { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { input_tokens = 100 }) };

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            GenerationInputs.Add(body.RootElement.GetProperty("input").GetString()!);
            var json = GenerationInputs.Count == 1 ? proposal : """{"cents":null}""";
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "completed",
                    model = "test-model",
                    usage = new
                    {
                        input_tokens = 100,
                        input_tokens_details = new { cached_tokens = 0 },
                        output_tokens = 20,
                        total_tokens = 120
                    },
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = json } } } }
                })
            };
        }
    }
}
