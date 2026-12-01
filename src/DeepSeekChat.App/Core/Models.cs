namespace DeepSeekChat.Core;

public sealed class ChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public List<ChatMessage> Messages { get; set; } = [];
}

public sealed class ChatMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>user | assistant</summary>
    public string Role { get; set; } = "user";

    public string Text { get; set; } = "";
    public string? Thinking { get; set; }
    public List<ThinkStep>? ThinkSteps { get; set; }
    public int? ThinkingSeconds { get; set; }
    public bool ThinkingEnabled { get; set; }
    public bool SearchEnabled { get; set; }
    public long CreatedAt { get; set; }

    /// <summary>done | streaming | stopped | error</summary>
    public string Status { get; set; } = "done";

    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public List<SearchResultItem>? SearchResults { get; set; }
}

public sealed class SearchResultItem
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string? SiteName { get; set; }
    public string? SiteIcon { get; set; }
    public string? Snippet { get; set; }
}

/// <summary>思考面板中的一段：正文 / 搜索步骤 / 浏览步骤。</summary>
public sealed class ThinkStep
{
    /// <summary>text | search | fetch</summary>
    public string Type { get; set; } = "text";

    public string? Text { get; set; }
    public string? Kind { get; set; }
    public List<SearchResultItem>? Results { get; set; }
    public List<PageRef>? Pages { get; set; }
}

public sealed class PageRef
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string? SiteName { get; set; }
    public string? SiteIcon { get; set; }
}

public sealed record SessionSummary(string Id, string Title, long CreatedAt, long UpdatedAt, int MessageCount);

public sealed record SearchHit(
    string SessionId,
    string Title,
    string MessageId,
    string Role,
    string Snippet,
    long UpdatedAt);

public sealed class AppSettings
{
    /// <summary>light | dark | system</summary>
    public string Theme { get; set; } = "system";

    public string Locale { get; set; } = "zh-CN";

    public bool Thinking { get; set; }
    public bool Search { get; set; }
    public string TtsVoice { get; set; } = "stella";
    public string? Location { get; set; }
    public string? LocationProvince { get; set; }
    public string? LocationCity { get; set; }
    public bool SiderCollapsed { get; set; }

    /// <summary>聊天正文字号倍率，1.0 为默认。</summary>
    public double FontScale { get; set; } = 1.0;

    public string? AccountName { get; set; }
    public string? AccountPhone { get; set; }
    public string? AccountAvatar { get; set; }
    public string? AccountBalance { get; set; }
}
