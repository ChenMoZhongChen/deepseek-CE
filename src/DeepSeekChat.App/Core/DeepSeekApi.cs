using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeepSeekChat.Core;

public sealed class ApiException(string message, int statusCode = 0, string? code = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
}

public enum ChatEventKind
{
    MessageStart,
    ThinkingStart,
    ThinkingDelta,
    TextDelta,
    ToolStart,
    SearchResults,
    FetchResults,
    Title,
    Usage,
    Stop,
}

public sealed class ChatStreamEvent
{
    public ChatEventKind Kind { get; init; }
    public string? Text { get; init; }
    public string? ToolName { get; init; }
    public string? ToolKind { get; init; }
    public string? Title { get; init; }
    public string? StopReason { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public int CacheHitTokens { get; init; }
    public IReadOnlyList<SearchResultItem>? Results { get; init; }
    public IReadOnlyList<PageRef>? Pages { get; init; }
}

public sealed record HistoryTurn(string Role, string Content);

public sealed class ChatRequest
{
    public required string ApiKey { get; init; }
    public required IReadOnlyList<HistoryTurn> History { get; init; }
    public required string UserText { get; init; }
    public required string Reminder { get; init; }
    public bool Thinking { get; init; }
    public bool Search { get; init; }
    public string System { get; init; } = "该助手为DeepSeek，由深度求索公司创造。";
    public string Model { get; init; } = "deepseek-flash";
}

/// <summary>DeepSeek 开放平台的 Anthropic 兼容接口（Messages + SSE）。</summary>
public sealed class DeepSeekApi
{
    private const string BaseUrl = "https://api.deepseek.com";
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        BaseAddress = new Uri(BaseUrl),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public async Task VerifyApiKeyAsync(string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "models");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey.Trim());
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw BuildError(response.StatusCode, body);
        }
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "anthropic/v1/messages");
        httpRequest.Headers.TryAddWithoutValidation("x-api-key", request.ApiKey.Trim());
        httpRequest.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        httpRequest.Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw BuildError(response.StatusCode, body);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? eventName = null;
        var data = new StringBuilder();
        var inputTokens = 0;
        var cacheTokens = 0;
        var outputTokens = 0;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    foreach (var item in ParseEvent(eventName, data.ToString(), ref inputTokens, ref cacheTokens, ref outputTokens))
                    {
                        yield return item;
                    }
                }

                eventName = null;
                data.Clear();
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line[5..].TrimStart());
            }
        }
    }

    private static List<ChatStreamEvent> ParseEvent(string? eventName, string json, ref int inputTokens, ref int cacheTokens, ref int outputTokens)
    {
        var events = new List<ChatStreamEvent>(4);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch
        {
            return events;
        }

        if (node is null)
        {
            return events;
        }

        var type = node["type"]?.GetValue<string>() ?? eventName ?? "";

        switch (type)
        {
            case "message_start":
            {
                var usage = node["message"]?["usage"];
                if (usage is not null)
                {
                    inputTokens = ReadInt(usage["input_tokens"]);
                    cacheTokens = ReadInt(usage["cache_read_input_tokens"]);
                }

                events.Add(new ChatStreamEvent
                {
                    Kind = ChatEventKind.MessageStart,
                    InputTokens = inputTokens,
                    CacheHitTokens = cacheTokens,
                });
                break;
            }

            case "content_block_start":
            {
                var block = node["content_block"];
                var blockType = block?["type"]?.GetValue<string>();
                switch (blockType)
                {
                    case "thinking":
                        events.Add(new ChatStreamEvent { Kind = ChatEventKind.ThinkingStart });
                        break;
                    case "server_tool_use":
                        events.Add(new ChatStreamEvent
                        {
                            Kind = ChatEventKind.ToolStart,
                            ToolName = block?["name"]?.GetValue<string>(),
                            ToolKind = block?["kind"]?.GetValue<string>(),
                        });
                        break;
                    case "web_search_tool_result":
                        events.Add(new ChatStreamEvent
                        {
                            Kind = ChatEventKind.SearchResults,
                            ToolKind = block?["kind"]?.GetValue<string>(),
                            Results = ReadSearchResults(block?["content"]),
                        });
                        break;
                    case "web_fetch_tool_result":
                        events.Add(new ChatStreamEvent
                        {
                            Kind = ChatEventKind.FetchResults,
                            Pages = ReadFetchPages(block?["content"]),
                        });
                        break;
                }

                break;
            }

            case "content_block_delta":
            {
                var delta = node["delta"];
                var deltaType = delta?["type"]?.GetValue<string>();
                switch (deltaType)
                {
                    case "thinking_delta":
                        events.Add(new ChatStreamEvent
                        {
                            Kind = ChatEventKind.ThinkingDelta,
                            Text = delta?["thinking"]?.GetValue<string>() ?? "",
                        });
                        break;
                    case "text_delta":
                        events.Add(new ChatStreamEvent
                        {
                            Kind = ChatEventKind.TextDelta,
                            Text = delta?["text"]?.GetValue<string>() ?? "",
                        });
                        break;
                }

                break;
            }

            case "message_delta":
            {
                var delta = node["delta"];
                var usage = node["usage"];
                if (usage is not null)
                {
                    outputTokens = ReadInt(usage["output_tokens"]);
                }

                var title = delta?["title"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    events.Add(new ChatStreamEvent { Kind = ChatEventKind.Title, Title = title });
                }

                events.Add(new ChatStreamEvent
                {
                    Kind = ChatEventKind.Usage,
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                    CacheHitTokens = cacheTokens,
                });
                events.Add(new ChatStreamEvent
                {
                    Kind = ChatEventKind.Stop,
                    StopReason = delta?["stop_reason"]?.GetValue<string>(),
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                    CacheHitTokens = cacheTokens,
                });
                break;
            }

            case "error":
            {
                var message = node["error"]?["message"]?.GetValue<string>() ?? "请求失败";
                throw new ApiException(message, 0, node["error"]?["type"]?.GetValue<string>());
            }
        }

        return events;
    }

    private static List<SearchResultItem> ReadSearchResults(JsonNode? content)
    {
        var results = new List<SearchResultItem>();
        if (content is not JsonArray array)
        {
            return results;
        }

        foreach (var item in array)
        {
            if (item?["type"]?.GetValue<string>() != "web_search_result")
            {
                continue;
            }

            var url = item["url"]?.GetValue<string>() ?? "";
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(new SearchResultItem
            {
                Title = item["title"]?.GetValue<string>() ?? url,
                Url = url,
                SiteName = item["site_name"]?.GetValue<string>(),
                SiteIcon = item["site_icon"]?.GetValue<string>(),
                Snippet = item["snippet"]?.GetValue<string>(),
            });
        }

        return results;
    }

    private static List<PageRef> ReadFetchPages(JsonNode? content)
    {
        var pages = new List<PageRef>();
        IEnumerable<JsonNode?> items = content switch
        {
            JsonArray array => array,
            JsonObject obj => new JsonNode?[] { obj },
            _ => [],
        };

        foreach (var item in items)
        {
            if (item?["type"]?.GetValue<string>() != "web_fetch_result")
            {
                continue;
            }

            var url = item["url"]?.GetValue<string>() ?? "";
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = item["content"]?["title"]?.GetValue<string>()
                ?? item["title"]?.GetValue<string>()
                ?? url;

            pages.Add(new PageRef
            {
                Title = title,
                Url = url,
                SiteName = item["site_name"]?.GetValue<string>(),
                SiteIcon = item["site_icon"]?.GetValue<string>(),
            });
        }

        return pages;
    }

    private static int ReadInt(JsonNode? node)
    {
        try
        {
            return node is null ? 0 : node.GetValue<int>();
        }
        catch
        {
            return 0;
        }
    }

    private static JsonObject BuildBody(ChatRequest request)
    {
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "latest_reminder",
                ["content"] = request.Reminder,
            },
        };

        foreach (var turn in request.History)
        {
            messages.Add(new JsonObject
            {
                ["role"] = turn.Role,
                ["content"] = turn.Content,
            });
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = request.UserText,
        });

        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["system"] = request.System,
            ["messages"] = messages,
            ["thinking"] = new JsonObject { ["type"] = request.Thinking ? "enabled" : "disabled" },
            ["safety_check"] = new JsonObject { ["level"] = "high" },
            ["title"] = new JsonObject { ["enabled"] = true },
            ["stream"] = true,
        };

        if (request.Search)
        {
            body["tools"] = new JsonArray
            {
                new JsonObject { ["type"] = "deepseek_read_url", ["name"] = "deepseek_read_url" },
                new JsonObject { ["type"] = "deepseek_web_search", ["name"] = "deepseek_web_search" },
            };
        }

        return body;
    }

    private static ApiException BuildError(HttpStatusCode status, string body)
    {
        var message = status switch
        {
            HttpStatusCode.Unauthorized => "API Key 无效或已被删除",
            HttpStatusCode.PaymentRequired => "账户余额不足",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后再试",
            _ => $"请求失败（HTTP {(int)status}）",
        };

        try
        {
            var node = JsonNode.Parse(body);
            var serverMessage = node?["error"]?["message"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(serverMessage))
            {
                message = serverMessage;
            }
        }
        catch
        {
            // 非 JSON 错误体直接用默认文案
        }

        return new ApiException(message, (int)status);
    }
}
