using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UseCaseAgent;

public sealed class ApiException(string message) : Exception(message);

public interface IModel
{
    Task<JsonObject> SendAsync(string system, JsonArray tools, JsonArray messages, CancellationToken ct);
}

/// <summary>Calls the Claude Messages API.</summary>
public sealed class ClaudeClient(string apiKey, string baseUrl, string model, int maxTokens, Action<string> log) : IModel
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(10) };

    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<JsonObject> SendAsync(string system, JsonArray tools, JsonArray messages, CancellationToken ct)
    {
        // Cache markers make the growing conversation cheaper to resend. They go on a copy, not the history.
        var sent = messages.DeepClone().AsArray();
        if (sent[^1]?["content"] is JsonArray { Count: > 0 } last && last[^1] is JsonObject block)
            block["cache_control"] = new JsonObject { ["type"] = "ephemeral" };

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["system"] = new JsonArray(new JsonObject
                { ["type"] = "text", ["text"] = system, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }),
            ["tools"] = tools.DeepClone(),
            ["messages"] = sent,
        }.ToJsonString();

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/v1/messages")
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("use-case-coder", "0.4.0"));

            string problem;
            TimeSpan? wait = null;
            try
            {
                using var response = await Http.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                if (response.IsSuccessStatusCode)
                    return JsonNode.Parse(text) as JsonObject ?? throw new ApiException("The API returned an unexpected reply.");

                problem = $"The API returned {(int)response.StatusCode}: {ErrorText(text)}";
                var retry = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500;
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    problem = "The API key was rejected. Set it again with 'Use Case Coder: Set API Key'.";
                if (!retry || attempt >= 5) throw new ApiException(problem);
                wait = response.Headers.RetryAfter?.Delta;
            }
            catch (HttpRequestException e)
            {
                problem = "Couldn't reach the API: " + e.Message;
                if (attempt >= 5) throw new ApiException(problem);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ApiException("The API took too long to answer."); }
            catch (JsonException) { throw new ApiException("The API returned something that isn't JSON."); }

            var delay = wait ?? RetryBase * Math.Pow(2, attempt - 1);
            if (delay > TimeSpan.FromMinutes(2)) throw new ApiException(problem);
            log($"{problem} Trying again in {delay.TotalSeconds:0} seconds.");
            await Task.Delay(delay, ct);
        }
    }

    private static string ErrorText(string body)
    {
        try { return JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() ?? "unknown error"; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "unknown error"; }
    }
}
