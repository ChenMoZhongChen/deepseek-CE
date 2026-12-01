using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeepSeekChat.Core;

public sealed record ExportResult(int Count, string? Error = null);

/// <summary>按 DeepSeek 历史记录格式（export_format_version = 3）导出全部会话。</summary>
public static class HistoryExporter
{
    public static ExportResult ExportAll(string zipPath)
    {
        try
        {
            var sessions = ChatStore.LoadAll();
            var directory = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var stream = File.Create(zipPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
            WriteEntry(archive, "manifest.json", Encoding.UTF8.GetBytes("{\"export_format_version\":3}"));

            var index = new JsonArray();
            var exported = 0;
            foreach (var session in sessions)
            {
                var (node, messageCount) = BuildSession(session);
                if (node is null)
                {
                    continue;
                }

                WriteEntry(
                    archive,
                    $"chat_sessions/{session.Id}.json",
                    Encoding.UTF8.GetBytes(node.ToJsonString(JsonDefaults.Options)));

                index.Add(new JsonObject
                {
                    ["id"] = session.Id,
                    ["title"] = string.IsNullOrWhiteSpace(session.Title) ? null : session.Title,
                    ["pinned"] = false,
                    ["message_count"] = messageCount,
                    ["inserted_at"] = Iso(session.CreatedAt),
                    ["updated_at"] = Iso(session.UpdatedAt),
                });
                exported++;
            }

            WriteEntry(
                archive,
                "chat_session_index.json",
                Encoding.UTF8.GetBytes(index.ToJsonString(JsonDefaults.Options)));

            return new ExportResult(exported);
        }
        catch (Exception ex)
        {
            return new ExportResult(0, ex.Message);
        }
    }

    private static (JsonObject? Node, int MessageCount) BuildSession(ChatSession session)
    {
        var merged = new List<ChatMessage>();
        foreach (var message in session.Messages)
        {
            if (string.IsNullOrWhiteSpace(message.Text) && string.IsNullOrWhiteSpace(message.Thinking))
            {
                continue;
            }

            if (message.Role != "user" && message.Role != "assistant")
            {
                continue;
            }

            if (merged.Count > 0 && merged[^1].Role == message.Role)
            {
                var last = merged[^1];
                if (!string.IsNullOrWhiteSpace(message.Text))
                {
                    last.Text = string.IsNullOrWhiteSpace(last.Text) ? message.Text : last.Text + "\n\n" + message.Text;
                }

                if (!string.IsNullOrWhiteSpace(message.Thinking))
                {
                    last.Thinking = string.IsNullOrWhiteSpace(last.Thinking)
                        ? message.Thinking
                        : last.Thinking + "\n\n" + message.Thinking;
                }

                last.ThinkingSeconds ??= message.ThinkingSeconds;
                if (message.Status is "error" or "stopped")
                {
                    last.Status = message.Status;
                }

                continue;
            }

            merged.Add(new ChatMessage
            {
                Role = message.Role,
                Text = message.Text,
                Thinking = message.Thinking,
                ThinkingSeconds = message.ThinkingSeconds,
                Status = message.Status,
                ThinkingEnabled = message.ThinkingEnabled,
                SearchEnabled = message.SearchEnabled,
                CreatedAt = message.CreatedAt,
            });
        }

        if (merged.Count == 0 || merged[0].Role != "user")
        {
            return (null, 0);
        }

        var messages = new JsonArray();
        for (var i = 0; i < merged.Count; i++)
        {
            var message = merged[i];
            var fragments = new JsonArray();
            if (message.Role == "user")
            {
                fragments.Add(new JsonObject { ["type"] = "REQUEST", ["content"] = message.Text });
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(message.Thinking))
                {
                    fragments.Add(new JsonObject
                    {
                        ["type"] = "THINK",
                        ["content"] = message.Thinking,
                        ["elapsed_secs"] = message.ThinkingSeconds,
                    });
                }

                if (!string.IsNullOrWhiteSpace(message.Text))
                {
                    fragments.Add(new JsonObject { ["type"] = "RESPONSE", ["content"] = message.Text });
                }
            }

            messages.Add(new JsonObject
            {
                ["id"] = i + 1,
                ["parent_id"] = i == 0 ? null : i,
                ["role"] = message.Role == "user" ? "USER" : "ASSISTANT",
                ["status"] = message.Status switch
                {
                    "done" => "FINISHED",
                    "stopped" => "INCOMPLETE",
                    _ => "FAILED",
                },
                ["thinking_enabled"] = message.ThinkingEnabled,
                ["search_enabled"] = message.SearchEnabled,
                ["accumulated_token_usage"] = 0,
                ["inserted_at"] = Iso(message.CreatedAt),
                ["fragments"] = fragments,
            });
        }

        var node = new JsonObject
        {
            ["id"] = session.Id,
            ["title"] = string.IsNullOrWhiteSpace(session.Title) ? null : session.Title,
            ["pinned"] = false,
            ["current_message_id"] = merged.Count,
            ["inserted_at"] = Iso(session.CreatedAt),
            ["updated_at"] = Iso(session.UpdatedAt),
            ["messages"] = messages,
        };

        return (node, merged.Count);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static string Iso(long milliseconds)
    {
        if (milliseconds <= 0)
        {
            milliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            .UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }
}
