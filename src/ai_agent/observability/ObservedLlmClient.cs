using System.Diagnostics;
using AiAgent.Shared;

namespace AiAgent.Observability;

/// <summary>Records only model, timing and token counts. Payloads and exceptions are never recorded.</summary>
public sealed class ObservedLlmClient(ILlmClient inner, string model) : ILlmClient
{
    public async Task<LlmResponse> CompleteAsync(IReadOnlyList<Message> messages, IReadOnlyList<ToolDefinition> tools, CancellationToken cancellationToken = default)
    {
        using var activity = AgentTelemetry.Source.StartActivity("llm.complete", ActivityKind.Client);
        var safeModel = model.Length <= 128 && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/' or ':') ? model : "custom";
        activity?.SetTag("langfuse.observation.type", "generation");
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.provider.name", "litellm");
        activity?.SetTag("gen_ai.request.model", safeModel);
        var start = Stopwatch.GetTimestamp();
        var status = "completed";
        try
        {
            var result = await inner.CompleteAsync(messages, tools, cancellationToken);
            if (result.Usage?.InputTokens is int input)
            {
                activity?.SetTag("gen_ai.usage.input_tokens", input);
                AgentTelemetry.Tokens.Add(input, new TagList { { "model", safeModel }, { "direction", "input" } });
            }
            if (result.Usage?.OutputTokens is int output)
            {
                activity?.SetTag("gen_ai.usage.output_tokens", output);
                AgentTelemetry.Tokens.Add(output, new TagList { { "model", safeModel }, { "direction", "output" } });
            }
            if (result.FinishReason == "error") { status = "failed"; activity?.SetStatus(ActivityStatusCode.Error); }
            return result;
        }
        catch (OperationCanceledException) { status = "cancelled"; activity?.SetTag("damir.cancelled", true); throw; }
        catch { status = "failed"; activity?.SetStatus(ActivityStatusCode.Error); throw; }
        finally
        {
            var tags = new TagList { { "model", safeModel }, { "status", status } };
            AgentTelemetry.LlmCalls.Add(1, tags);
            AgentTelemetry.LlmDuration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tags);
        }
    }
}
