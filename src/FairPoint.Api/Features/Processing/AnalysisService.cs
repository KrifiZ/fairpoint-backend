using System.Text.Json;
using Anthropic;

namespace FairPoint.Api.Features.Processing;

// Two structured-JSON calls to Claude: (1) script + summary, (2) verdict + safety check.
// Only transcripts are ever sent; output stays in the conversation's language.
public class AnalysisService(AnthropicClient claude)
{
    public const string Model = "claude-sonnet-5-5";
    readonly AnthropicClient _claude = claude;

    public Task<(JsonDocument Script, JsonDocument Summary)> WriteScriptAsync(JsonDocument transcript, CancellationToken ct) =>
        throw new NotImplementedException("Prompt + output schema pending (design: Verdict, script and summary).");

    public Task<(JsonDocument Verdict, bool SafetyFlag)> JudgeAsync(JsonDocument transcript, CancellationToken ct) =>
        throw new NotImplementedException("Prompt + output schema pending (design: Verdict, script and summary).");

    // Court posting: flags names, places, workplaces and handles in the anonymised copy.
    public Task<string[]> FindIdentifyingDetailsAsync(string caseName, JsonDocument script, CancellationToken ct) =>
        throw new NotImplementedException();
}
