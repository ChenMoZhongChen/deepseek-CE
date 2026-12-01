using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeekChat.Core;

public sealed record ImportResult(int Imported, int Skipped, string? Error = null);

/// <summary>导入 DeepSeek App 导出的 deepseek_data-*.zip（export_format_version = 3）。</summary>
public static class HistoryImporter
{
    private const int SupportedVersion = 3;

    public static ImportResult Import(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entries = archive.Entries.ToDictionary(
                entry => entry.FullName.Replace('\\', '/'),
                entry => entry,
                StringComparer.Ordinal);

            if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            {
                return new ImportResult(0, 0, "不是有效的 DeepSeek 历史记录文件（缺少 manifest.json）");
            }

            var manifest = ReadJson<ManifestFile>(manifestEntry) ?? throw new InvalidDataException("manifest.json 无法解析");
            if (manifest.ExportFormatVersion != SupportedVersion)
            {
                return new ImportResult(0, 0, $"不支持的历史记录版本（{manifest.ExportFormatVersion}），请重新从 DeepSeek 导出");
            }

            var imported = 0;
            var skipped = 0;
            foreach (var (name, entry) in entries)
            {
                if (!name.StartsWith("chat_sessions/", StringComparison.Ordinal) ||
                    !name.EndsWith(".json", StringComparison.Ordinal) ||
                    name.Count(c => c == '/') != 1)
                {
                    continue;
                }

                var file = ReadJson<SessionFile>(entry);
                if (file is null || string.IsNullOrWhiteSpace(file.Id))
                {
                    continue;
                }

                if (ChatStore.Exists(file.Id))
                {
                    skipped++;
                    continue;
                }

                var session = ConvertSession(file);
                if (session.Messages.Count == 0)
                {
                    skipped++;
                    continue;
                }

                ChatStore.Save(session);
                imported++;
            }

            return new ImportResult(imported, skipped);
        }
        catch (Exception ex)
        {
            return new ImportResult(0, 0, "导入失败：" + ex.Message);
        }
    }

    private static ChatSession ConvertSession(SessionFile file)
    {
        var session = new ChatSession
        {
            Id = file.Id,
            Title = file.Title ?? "",
            CreatedAt = ParseTime(file.InsertedAt) ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = ParseTime(file.UpdatedAt) ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var byId = new Dictionary<int, ImportMessage>();
        foreach (var message in file.Messages)
        {
            byId[message.Id] = message;
        }

        // 按 current_message_id 回溯到根，得到当前分支
        var branch = new List<ImportMessage>();
        if (byId.TryGetValue(file.CurrentMessageId, out var current))
        {
            var guard = 0;
            while (current is not null && guard++ < 100_000)
            {
                branch.Add(current);
                current = current.ParentId is int parentId && byId.TryGetValue(parentId, out var parent) ? parent : null;
            }

            branch.Reverse();
        }

        foreach (var message in branch)
        {
            var converted = ConvertMessage(message);
            if (converted is not null)
            {
                session.Messages.Add(converted);
            }
        }

        return session;
    }

    private static ChatMessage? ConvertMessage(ImportMessage message)
    {
        var isUser = string.Equals(message.Role, "USER", StringComparison.OrdinalIgnoreCase);
        var fragments = message.Fragments;

        if (isUser)
        {
            var text = string.Concat(fragments.Where(f => f.Type == "REQUEST").Select(f => f.Content ?? ""));
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return new ChatMessage
            {
                Id = StableId(message),
                Role = "user",
                Text = text,
                CreatedAt = ParseTime(message.InsertedAt) ?? 0,
                Status = "done",
                ThinkingEnabled = message.ThinkingEnabled,
                SearchEnabled = message.SearchEnabled,
            };
        }

        var refused = string.Equals(message.Status, "CONTENT_FILTER", StringComparison.OrdinalIgnoreCase);
        var templates = string.Concat(fragments.Where(f => f.Type == "TEMPLATE_RESPONSE").Select(f => f.Content ?? ""));
        var response = refused
            ? templates
            : string.Concat(fragments
                .Where(f => f.Type is "RESPONSE" or "TEMPLATE_RESPONSE")
                .Select(f => f.Content ?? ""));

        var thinkParts = fragments.Where(f => f.Type == "THINK").ToList();
        var thinking = refused ? "" : string.Concat(thinkParts.Select(f => f.Content ?? ""));
        var elapsed = thinkParts
            .Select(f => f.ElapsedSecs)
            .LastOrDefault(value => value is not null);

        var searchResults = fragments
            .Where(f => f.Type == "TOOL_SEARCH")
            .SelectMany(f => f.Results ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r.Url))
            .Select(r => new SearchResultItem
            {
                Title = r.Title ?? r.Url!,
                Url = r.Url!,
                SiteName = r.SiteName,
                Snippet = r.Snippet,
            })
            .ToList();

        return new ChatMessage
        {
            Id = StableId(message),
            Role = "assistant",
            Text = response,
            Thinking = string.IsNullOrWhiteSpace(thinking) ? null : thinking,
            ThinkingSeconds = elapsed is null ? null : (int)Math.Round(elapsed.Value),
            CreatedAt = ParseTime(message.InsertedAt) ?? 0,
            Status = MapStatus(message.Status),
            ThinkingEnabled = message.ThinkingEnabled,
            SearchEnabled = message.SearchEnabled,
            SearchResults = searchResults.Count > 0 ? searchResults : null,
        };
    }

    private static string StableId(ImportMessage message) => "h" + message.Id.ToString(CultureInfo.InvariantCulture);

    private static string MapStatus(string status) => status switch
    {
        "FINISHED" => "done",
        "INCOMPLETE" or "WIP" => "stopped",
        "FAILED" or "CONTEXT_LENGTH_EXCEEDED" or "TIMEOUT" => "error",
        "CONTENT_FILTER" => "done",
        _ => "done",
    };

    private static long? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : null;
    }

    private static T? ReadJson<T>(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        });
    }

    private sealed class ManifestFile
    {
        [JsonPropertyName("export_format_version")]
        public int ExportFormatVersion { get; set; }
    }

    private sealed class SessionFile
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("current_message_id")]
        public int CurrentMessageId { get; set; }

        [JsonPropertyName("inserted_at")]
        public string? InsertedAt { get; set; }

        [JsonPropertyName("updated_at")]
        public string? UpdatedAt { get; set; }

        [JsonPropertyName("messages")]
        public List<ImportMessage> Messages { get; set; } = [];
    }

    private sealed class ImportMessage
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("parent_id")]
        public int? ParentId { get; set; }

        [JsonPropertyName("role")]
        public string Role { get; set; } = "";

        [JsonPropertyName("status")]
        public string Status { get; set; } = "";

        [JsonPropertyName("thinking_enabled")]
        public bool ThinkingEnabled { get; set; }

        [JsonPropertyName("search_enabled")]
        public bool SearchEnabled { get; set; }

        [JsonPropertyName("inserted_at")]
        public string? InsertedAt { get; set; }

        [JsonPropertyName("fragments")]
        public List<ImportFragment> Fragments { get; set; } = [];
    }

    private sealed class ImportFragment
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "";

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("elapsed_secs")]
        public double? ElapsedSecs { get; set; }

        [JsonPropertyName("results")]
        public List<ImportSearchResult>? Results { get; set; }
    }

    private sealed class ImportSearchResult
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("snippet")]
        public string? Snippet { get; set; }

        [JsonPropertyName("site_name")]
        public string? SiteName { get; set; }
    }
}
