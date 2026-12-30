using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DeepSeekChat.Core;
using Microsoft.Win32;

namespace DeepSeekChat.Bridge;

/// <summary>WebView2 页面与 C# 之间的消息桥。</summary>
public sealed class WebBridge
{
    private readonly MainWindow _window;
    private readonly DeepSeekApi _api = new();
    private readonly Dictionary<string, CancellationTokenSource> _streams = new(StringComparer.Ordinal);
    private readonly LanSync _lanSync;
    private readonly AppSettings _settings;

    public WebBridge(MainWindow window)
    {
        _window = window;
        _settings = SettingsStore.Load();
        _lanSync = new LanSync((type, payload) => _window.PostToWeb(type, payload));
        MainWindow.Log($"bridge init: theme={_settings.Theme} key={(ApiKey is null ? "none" : "set")}");
    }

    private string? ApiKey => SecretStore.LoadApiKey();

    public void Handle(string json) => _ = HandleAsync(json);

    private async Task HandleAsync(string json)
    {
        string? requestId = null;
        var type = "";
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "" : "";
            requestId = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            var payload = root.TryGetProperty("payload", out var payloadElement) ? payloadElement : default;

            switch (type)
            {
                case "app.init":
                {
                    var key = ApiKey;
                    Reply(requestId, "app.state", new
                    {
                        hasKey = key is not null,
                        maskedKey = key is null ? null : MaskKey(key),
                        keyMask = key is null ? null : new string('*', key.Length),
                        settings = _settings,
                        sessions = ChatStore.List(),
                        version = typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                        dataRoot = AppPaths.DataRoot,
                    });
                    break;
                }

                case "key.set":
                    await HandleSetKeyAsync(requestId, payload);
                    break;

                case "key.clear":
                    SecretStore.Clear();
                    Reply(requestId, "key.result", new { ok = true, cleared = true });
                    break;

                case "settings.patch":
                    ApplySettings(payload);
                    SettingsStore.Save(_settings);
                    Reply(requestId, "settings.saved", new { settings = _settings });
                    break;

                case "session.list":
                    Reply(requestId, "session.list", new { sessions = ChatStore.List() });
                    break;

                case "session.load":
                {
                    var id = Str(payload, "id") ?? "";
                    var session = ChatStore.Load(id);
                    if (session is null)
                    {
                        Reply(requestId, "session.error", new { message = "对话不存在或已损坏" });
                    }
                    else
                    {
                        Reply(requestId, "session.loaded", new { session });
                    }

                    break;
                }

                case "session.delete":
                {
                    var id = Str(payload, "id") ?? "";
                    ChatStore.Delete(id);
                    Reply(requestId, "session.deleted", new { id, sessions = ChatStore.List() });
                    break;
                }

                case "sessions.deleteAll":
                    ChatStore.DeleteAll();
                    Reply(requestId, "sessions.deleted", new { ok = true, sessions = ChatStore.List() });
                    break;

                case "session.rename":
                {
                    var id = Str(payload, "id") ?? "";
                    var title = Str(payload, "title") ?? "";
                    var session = ChatStore.Load(id);
                    if (session is not null)
                    {
                        session.Title = title.Trim();
                        ChatStore.Save(session);
                        Reply(requestId, "session.renamed", new { id, title = session.Title, sessions = ChatStore.List() });
                    }

                    break;
                }

                case "search.query":
                {
                    var query = Str(payload, "query") ?? "";
                    var results = await Task.Run(() => ChatStore.Search(query));
                    Reply(requestId, "search.query", new { results });
                    break;
                }

                case "chat.send":
                    HandleChatSend(payload);
                    break;

                case "chat.stop":
                {
                    var id = Str(payload, "sessionId") ?? "";
                    lock (_streams)
                    {
                        if (_streams.TryGetValue(id, out var cts))
                        {
                            cts.Cancel();
                        }
                    }

                    break;
                }

                case "history.import":
                    await HandleImportAsync(requestId);
                    break;

                case "history.export":
                {
                    var dialog = new SaveFileDialog
                    {
                        Title = "导出所有历史对话",
                        Filter = "ZIP 文件 (*.zip)|*.zip",
                        FileName = $"deepseek_data-{DateTime.Now:yyyy-MM-dd}.zip",
                        DefaultExt = ".zip",
                        AddExtension = true,
                    };

                    if (dialog.ShowDialog(_window) != true)
                    {
                        Reply(requestId, "export.result", new { ok = false, canceled = true });
                        break;
                    }

                    var path = dialog.FileName;
                    var result = await Task.Run(() => HistoryExporter.ExportAll(path));
                    Reply(requestId, "export.result", new
                    {
                        ok = result.Error is null,
                        count = result.Count,
                        error = result.Error,
                        path,
                    });
                    break;
                }

                case "clipboard.write":
                    Clipboard.SetText(Str(payload, "text") ?? "");
                    Reply(requestId, "clipboard.written", new { ok = true });
                    break;

                case "app.openExternal":
                {
                    var url = Str(payload, "url") ?? "";
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    {
                        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
                    }

                    break;
                }

                case "window.minimize":
                    _window.MinimizeWindow();
                    break;

                case "window.maximizeToggle":
                    _window.ToggleMaximizeWindow();
                    break;

                case "window.close":
                    _window.CloseWindow();
                    break;

                case "window.drag":
                    _window.StartDrag();
                    break;

                case "window.resize":
                    _window.StartResize(Int(payload, "hit", 0));
                    break;
                case "settings.key":
                {
                    var key = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("key", out var keyElement)
                        ? keyElement.GetString()
                        : null;

                    if (string.IsNullOrWhiteSpace(key))
                    {
                        SecretStore.Clear();
                    }
                    else
                    {
                        SecretStore.SaveApiKey(key.Trim());
                    }

                    _window.PostToWeb("toast", new { message = string.IsNullOrWhiteSpace(key) ? "API Key 已清除" : "API Key 已保存" });
                    break;
                }

                case "account.state":
                {
                    var settings = SettingsStore.Load();
                    Reply(requestId, "account.state", new
                    {
                        loggedIn = !string.IsNullOrWhiteSpace(settings.AccountName) ||
                                   !string.IsNullOrWhiteSpace(settings.AccountPhone),
                        name = settings.AccountName,
                        phone = settings.AccountPhone,
                        avatar = settings.AccountAvatar,
                        balance = settings.AccountBalance,
                    });
                    break;
                }

                case "account.balance":
                {
                    var key = ApiKey;
                    if (key is null)
                    {
                        Reply(requestId, "account.balance", new { ok = false, error = "no-key" });
                        break;
                    }

                    try
                    {
                        var (amount, currency) = await FetchBalanceAsync(key);
                        Reply(requestId, "account.balance", new { ok = true, amount, currency });
                    }
                    catch (Exception ex)
                    {
                        Reply(requestId, "account.balance", new { ok = false, error = ex.Message });
                    }

                    break;
                }

                case "account.login":
                    _window.OpenPlatformInApp("https://platform.deepseek.com/sign_in", true);
                    break;

                case "account.open":
                {
                    var url = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("url", out var urlElement)
                        ? urlElement.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        _window.OpenPlatformInApp(url, false);
                    }

                    break;
                }

                case "platform.back":
                    _window.NavigateApp();
                    break;

                case "account.profile":
                {
                    var name = Str(payload, "name");
                    var email = Str(payload, "email");
                    var phone = Str(payload, "phone");
                    var avatar = Str(payload, "avatar");
                    var balance = Str(payload, "balance");
                    var token = Str(payload, "token");

                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        SecretStore.SavePlatformToken(token);
                    }

                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = !string.IsNullOrWhiteSpace(email) ? email : phone;
                    }

                    var settings = SettingsStore.Load();
                    settings.AccountName = name;
                    settings.AccountPhone = phone;
                    settings.AccountAvatar = avatar;
                    settings.AccountBalance = balance;
                    SettingsStore.Save(settings);

                    _window.PostToWeb("account.profile", new
                    {
                        loggedIn = true,
                        name,
                        phone,
                        email,
                        avatar,
                        balance,
                    });

                    if (_window.ConsumePlatformLogin())
                    {
                        _window.NavigateApp();
                    }

                    break;
                }

                case "account.refresh":
                {
                    var platformToken = SecretStore.LoadPlatformToken();
                    if (platformToken is null)
                    {
                        Reply(requestId, "account.refresh", new { ok = false });
                        break;
                    }

                    try
                    {
                        var balance = await FetchPlatformBalanceAsync(platformToken);
                        var settings = SettingsStore.Load();
                        settings.AccountBalance = balance;
                        SettingsStore.Save(settings);
                        Reply(requestId, "account.refresh", new { ok = true, balance });
                    }
                    catch (Exception ex)
                    {
                        Reply(requestId, "account.refresh", new { ok = false, error = ex.Message });
                    }

                    break;
                }

                case "account.logout":
                {
                    var settings = SettingsStore.Load();
                    settings.AccountName = null;
                    settings.AccountPhone = null;
                    settings.AccountAvatar = null;
                    settings.AccountBalance = null;
                    SettingsStore.Save(settings);
                    SecretStore.ClearPlatformToken();
                    Reply(requestId, "account.state", new
                    {
                        loggedIn = false,
                        name = (string?)null,
                        phone = (string?)null,
                        avatar = (string?)null,
                    });
                    break;
                }

                case "app.log":
                    Log(Str(payload, "message") ?? "");
                    break;

                case "sync.host.begin":
                    Reply(requestId, "sync.host.begin", _lanSync.BeginHost());
                    break;

                case "sync.host.chunk":
                    _lanSync.AppendHostChunk(Str(payload, "data") ?? "");
                    break;

                case "sync.host.end":
                    Reply(requestId, "sync.host.end", _lanSync.EndHost());
                    break;

                case "sync.join.begin":
                    Reply(requestId, "sync.join.begin", _lanSync.BeginJoin());
                    break;

                case "sync.join.chunk":
                    _lanSync.AppendJoinChunk(Str(payload, "data") ?? "");
                    break;

                case "sync.join.end":
                {
                    var result = await _lanSync.JoinAsync(Str(payload, "url") ?? "");
                    Reply(requestId, "sync.join.end", result);
                    break;
                }

                case "sync.cancel":
                    _lanSync.StopAll();
                    Reply(requestId, "sync.cancel", new Dictionary<string, object?> { ["ok"] = true });
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"[{type}] {ex}");
            Reply(requestId, "app.error", new { message = ex.Message });
        }
    }

    private async Task HandleSetKeyAsync(string? requestId, JsonElement payload)
    {
        var key = (Str(payload, "key") ?? "").Trim();
        if (string.IsNullOrEmpty(key))
        {
            Reply(requestId, "key.result", new { ok = false, error = "请输入 API Key" });
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await _api.VerifyApiKeyAsync(key, cts.Token);
            SecretStore.SaveApiKey(key);
            Reply(requestId, "key.result", new { ok = true, masked = MaskKey(key), keyMask = new string('*', key.Length) });
        }
        catch (ApiException ex)
        {
            Reply(requestId, "key.result", new { ok = false, error = ex.Message });
        }
        catch (OperationCanceledException)
        {
            Reply(requestId, "key.result", new { ok = false, error = "验证超时，请检查网络后重试" });
        }
        catch (Exception)
        {
            Reply(requestId, "key.result", new { ok = false, error = "网络异常，无法验证 API Key" });
        }
    }

    private void HandleChatSend(JsonElement payload)
    {
        var text = (Str(payload, "text") ?? "").Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var apiKey = ApiKey;
        if (apiKey is null)
        {
            _window.PostToWeb("chat.error", new
            {
                code = "no-key",
                message = "还没有配置 API Key",
            });
            return;
        }

        var thinking = Bool(payload, "thinking");
        var search = Bool(payload, "search");
        var sessionId = Str(payload, "sessionId");

        var session = sessionId is not null ? ChatStore.Load(sessionId) : null;
        session ??= ChatStore.Create();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (string.IsNullOrWhiteSpace(session.Title))
        {
            session.Title = Shorten(text, 30);
        }

        var userMessage = new ChatMessage
        {
            Role = "user",
            Text = text,
            CreatedAt = now,
            Status = "done",
            ThinkingEnabled = thinking,
            SearchEnabled = search,
        };

        var assistant = new ChatMessage
        {
            Role = "assistant",
            Text = "",
            Thinking = "",
            CreatedAt = now,
            Status = "streaming",
            ThinkingEnabled = thinking,
            SearchEnabled = search,
        };

        session.Messages.Add(userMessage);
        session.Messages.Add(assistant);
        ChatStore.Save(session);

        var history = BuildHistory(session);

        _window.PostToWeb("chat.started", new
        {
            sessionId = session.Id,
            session = Summary(session),
            userMessage,
            assistantMessage = assistant,
            title = session.Title,
        });

        _ = Task.Run(() => RunStreamAsync(session, assistant, apiKey, text, history, thinking, search));
    }

    private async Task RunStreamAsync(
        ChatSession session,
        ChatMessage assistant,
        string apiKey,
        string userText,
        List<HistoryTurn> history,
        bool thinking,
        bool search)
    {
        var cts = new CancellationTokenSource();
        lock (_streams)
        {
            _streams[session.Id] = cts;
        }

        var text = new StringBuilder();
        var think = new StringBuilder();
        var textBuffer = new StringBuilder();
        var thinkBuffer = new StringBuilder();
        var results = new List<SearchResultItem>();
        var thinkSteps = new List<ThinkStep>();
        var stopwatch = Stopwatch.StartNew();
        int? thinkingSeconds = null;
        var inputTokens = 0;
        var outputTokens = 0;
        var cacheTokens = 0;
        string? serverTitle = null;
        var stopReason = "";

        void FlushText()
        {
            if (textBuffer.Length == 0)
            {
                return;
            }

            var chunk = textBuffer.ToString();
            textBuffer.Clear();
            _window.PostToWeb("chat.delta", new { sessionId = session.Id, messageId = assistant.Id, text = chunk });
        }

        void FlushThinking()
        {
            if (thinkBuffer.Length == 0)
            {
                return;
            }

            var chunk = thinkBuffer.ToString();
            thinkBuffer.Clear();
            _window.PostToWeb("chat.thinking", new { sessionId = session.Id, messageId = assistant.Id, text = chunk });
        }

        void AppendThinkStep(string chunk)
        {
            if (chunk.Length == 0)
            {
                return;
            }

            if (thinkSteps.Count == 0 || thinkSteps[^1].Type != "text")
            {
                thinkSteps.Add(new ThinkStep { Type = "text", Text = "" });
            }

            thinkSteps[^1].Text = (thinkSteps[^1].Text ?? "") + chunk;
        }

        try
        {
            var request = new ChatRequest
            {
                ApiKey = apiKey,
                History = history,
                UserText = userText,
                Reminder = BuildReminder(),
                Thinking = thinking,
                Search = search,
            };

            await foreach (var item in _api.StreamChatAsync(request, cts.Token).ConfigureAwait(false))
            {
                switch (item.Kind)
                {
                    case ChatEventKind.ThinkingStart:
                        if (thinkSteps.Count == 0 || thinkSteps[^1].Type != "text")
                        {
                            thinkSteps.Add(new ThinkStep { Type = "text", Text = "" });
                        }

                        _window.PostToWeb("chat.thinkingStart", new { sessionId = session.Id, messageId = assistant.Id });
                        break;

                    case ChatEventKind.ThinkingDelta:
                        var thinkingChunk = item.Text ?? string.Empty;
                        think.Append(thinkingChunk);
                        thinkBuffer.Append(thinkingChunk);
                        AppendThinkStep(thinkingChunk);
                        if (thinkBuffer.Length >= 24)
                        {
                            FlushThinking();
                        }

                        break;

                    case ChatEventKind.TextDelta:
                        if (thinkingSeconds is null)
                        {
                            thinkingSeconds = (int)Math.Max(0, Math.Round(stopwatch.Elapsed.TotalSeconds));
                        }

                        var delta = item.Text ?? string.Empty;
                        text.Append(delta);
                        textBuffer.Append(delta);
                        if (textBuffer.Length >= 24 || delta.Contains('\n'))
                        {
                            FlushText();
                        }

                        break;

                    case ChatEventKind.SearchResults:
                        if (item.Results is { Count: > 0 })
                        {
                            results.AddRange(item.Results.Where(r => results.All(existing => existing.Url != r.Url)));
                            thinkSteps.Add(new ThinkStep
                            {
                                Type = "search",
                                Kind = item.ToolKind ?? "deep_search",
                                Results = item.Results.ToList(),
                            });
                            _window.PostToWeb("chat.search", new
                            {
                                sessionId = session.Id,
                                messageId = assistant.Id,
                                kind = item.ToolKind ?? "deep_search",
                                results = results.Select(r => new { r.Title, r.Url, r.SiteName, r.SiteIcon, r.Snippet }),
                                newResults = item.Results.Select(r => new { r.Title, r.Url, r.SiteName, r.SiteIcon, r.Snippet }),
                            });
                        }

                        break;

                    case ChatEventKind.FetchResults:
                        if (item.Pages is { Count: > 0 })
                        {
                            thinkSteps.Add(new ThinkStep
                            {
                                Type = "fetch",
                                Pages = item.Pages.ToList(),
                            });
                            _window.PostToWeb("chat.fetch", new
                            {
                                sessionId = session.Id,
                                messageId = assistant.Id,
                                pages = item.Pages.Select(p => new { p.Title, p.Url, p.SiteName, p.SiteIcon }),
                            });
                        }

                        break;

                    case ChatEventKind.Title:
                        serverTitle = item.Title;
                        _window.PostToWeb("chat.title", new { sessionId = session.Id, title = item.Title });
                        break;

                    case ChatEventKind.Usage:
                        inputTokens = item.InputTokens;
                        outputTokens = item.OutputTokens;
                        cacheTokens = item.CacheHitTokens;
                        break;

                    case ChatEventKind.Stop:
                        stopReason = item.StopReason ?? "";
                        break;
                }
            }

            FlushText();
            FlushThinking();

            if (stopReason == "refusal")
            {
                assistant.Text = "你好，这个问题我暂时无法回答，让我们换个话题再聊聊吧。";
                assistant.Thinking = null;
                assistant.ThinkingSeconds = null;
                assistant.ThinkSteps = null;
                assistant.SearchResults = null;
            }
            else
            {
                assistant.Text = text.ToString();
                assistant.Thinking = think.Length > 0 ? think.ToString() : null;
                assistant.ThinkingSeconds = thinkingSeconds;
                assistant.ThinkSteps = CleanSteps(thinkSteps);
                assistant.SearchResults = results.Count > 0 ? results : null;
            }

            assistant.Status = "done";
            if (!string.IsNullOrWhiteSpace(serverTitle))
            {
                session.Title = serverTitle.Trim();
            }

            ChatStore.Save(session);

            _window.PostToWeb("chat.done", new
            {
                sessionId = session.Id,
                messageId = assistant.Id,
                status = "done",
                title = session.Title,
                session = Summary(session),
                usage = new { inputTokens, outputTokens, cacheTokens },
            });
        }
        catch (OperationCanceledException)
        {
            FlushText();
            FlushThinking();
            assistant.Text = text.ToString();
            assistant.Thinking = think.Length > 0 ? think.ToString() : null;
            assistant.ThinkSteps = CleanSteps(thinkSteps);
            assistant.ThinkingSeconds = thinkingSeconds;
            assistant.SearchResults = results.Count > 0 ? results : null;
            assistant.Status = "stopped";
            ChatStore.Save(session);

            _window.PostToWeb("chat.done", new
            {
                sessionId = session.Id,
                messageId = assistant.Id,
                status = "stopped",
                title = session.Title,
                session = Summary(session),
            });
        }
        catch (Exception ex)
        {
            FlushText();
            FlushThinking();
            var (code, message) = Classify(ex);
            assistant.Text = text.ToString();
            assistant.Thinking = think.Length > 0 ? think.ToString() : null;
            assistant.ThinkSteps = CleanSteps(thinkSteps);
            assistant.ThinkingSeconds = thinkingSeconds;
            assistant.SearchResults = results.Count > 0 ? results : null;
            assistant.Status = "error";
            assistant.Error = message;
            assistant.ErrorCode = code;
            ChatStore.Save(session);

            _window.PostToWeb("chat.error", new
            {
                sessionId = session.Id,
                messageId = assistant.Id,
                code,
                message,
                session = Summary(session),
            });
        }
        finally
        {
            lock (_streams)
            {
                _streams.Remove(session.Id);
            }

            cts.Dispose();
        }
    }

    private async Task HandleImportAsync(string? requestId)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入 DeepSeek 聊天记录",
            Filter = "DeepSeek 历史记录 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            Reply(requestId, "import.result", new { ok = false, canceled = true });
            return;
        }

        var path = dialog.FileName;
        _window.PostToWeb("toast", new { message = "正在导入聊天记录…" });
        var result = await Task.Run(() => HistoryImporter.Import(path));

        Reply(requestId, "import.result", new
        {
            ok = result.Error is null,
            imported = result.Imported,
            skipped = result.Skipped,
            error = result.Error,
        });

        _window.PostToWeb("session.list", new { sessions = ChatStore.List() });
    }

    private List<HistoryTurn> BuildHistory(ChatSession session)
    {
        var turns = new List<HistoryTurn>();
        foreach (var message in session.Messages.Take(Math.Max(0, session.Messages.Count - 2)))
        {
            if (string.IsNullOrWhiteSpace(message.Text))
            {
                continue;
            }

            if (message.Role == "user")
            {
                turns.Add(new HistoryTurn("user", message.Text));
            }
            else if (message.Role == "assistant" && message.Status is "done" or "stopped")
            {
                turns.Add(new HistoryTurn("assistant", message.Text));
            }
        }

        return turns;
    }

    private string BuildReminder()
    {
        var now = DateTimeOffset.Now;
        var weekday = "星期" + "日一二三四五六"[(int)now.DayOfWeek];
        return $"{now:yyyy-MM-dd},{weekday},{_settings.Location ?? ""},Web,中文";
    }

    private void ApplySettings(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (payload.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String)
        {
            var value = theme.GetString();
            if (value is "light" or "dark" or "system")
            {
                _settings.Theme = value;
            }
        }

        if (payload.TryGetProperty("locale", out var locale) && locale.ValueKind == JsonValueKind.String)
        {
            _settings.Locale = locale.GetString() ?? "zh-CN";
        }

        if (payload.TryGetProperty("thinking", out var thinking) && thinking.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _settings.Thinking = thinking.GetBoolean();
        }

        if (payload.TryGetProperty("search", out var search) && search.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _settings.Search = search.GetBoolean();
        }

        if (payload.TryGetProperty("ttsVoice", out var voice) && voice.ValueKind == JsonValueKind.String)
        {
            _settings.TtsVoice = voice.GetString() ?? "stella";
        }

        if (payload.TryGetProperty("location", out var location) && location.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            _settings.Location = location.ValueKind == JsonValueKind.Null ? null : location.GetString();
        }

        if (payload.TryGetProperty("locationProvince", out var province) && province.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            _settings.LocationProvince = province.ValueKind == JsonValueKind.Null ? null : province.GetString();
        }

        if (payload.TryGetProperty("locationCity", out var city) && city.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            _settings.LocationCity = city.ValueKind == JsonValueKind.Null ? null : city.GetString();
        }

        if (payload.TryGetProperty("siderCollapsed", out var collapsed) && collapsed.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _settings.SiderCollapsed = collapsed.GetBoolean();
        }

        if (payload.TryGetProperty("fontScale", out var fontScale) &&
            fontScale.ValueKind == JsonValueKind.Number &&
            fontScale.TryGetDouble(out var scale))
        {
            _settings.FontScale = Math.Clamp(scale, 0.8, 1.5);
        }
    }

    private static (string Code, string Message) Classify(Exception ex) => ex switch
    {
        ApiException { StatusCode: 401 } => ("invalid-key", "API Key 无效或已被删除，请更换后重试"),
        ApiException { StatusCode: 402 } => ("insufficient-balance", "账户余额不足，请充值后重试"),
        ApiException { StatusCode: 429 } => ("rate-limited", "请求过于频繁，请稍后再试"),
        ApiException { StatusCode: >= 500 } => ("server-busy", "服务器繁忙，请稍后再试"),
        ApiException api => ("api", api.Message),
        HttpRequestException => ("network", "网络异常，请检查你的网络状况"),
        IOException => ("network", "网络连接中断，请稍后再试"),
        _ => ("unknown", ex.Message),
    };

    private static List<ThinkStep>? CleanSteps(List<ThinkStep> steps)
    {
        var cleaned = new List<ThinkStep>();
        foreach (var step in steps)
        {
            if (step.Type == "text")
            {
                if (!string.IsNullOrWhiteSpace(step.Text))
                {
                    cleaned.Add(step);
                }
            }
            else if (step.Type == "search")
            {
                if (step.Results is { Count: > 0 })
                {
                    cleaned.Add(step);
                }
            }
            else if (step.Type == "fetch")
            {
                if (step.Pages is { Count: > 0 })
                {
                    cleaned.Add(step);
                }
            }
        }

        return cleaned.Count > 0 ? cleaned : null;
    }

    private static SessionSummary Summary(ChatSession session) =>
        new(session.Id, session.Title, session.CreatedAt, session.UpdatedAt, session.Messages.Count);

    private static string Shorten(string text, int length)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= length ? single : single[..length] + "…";
    }

    private static string MaskKey(string key) =>
        key.Length <= 8 ? "****" : $"{key[..4]}…{key[^4..]}";

    private void Reply(string? requestId, string type, object payload)
    {
        // 没有请求 id 的消息（如 app.init、session.list）也要送达页面
        _window.PostToWeb(type, payload, requestId);
    }

    /// <summary>关闭窗口时停止局域网同步临时服务并清理临时包。</summary>
    public void Shutdown() => _lanSync.StopAll();

    private static string? Str(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out var element) &&
        element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static bool Bool(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out var element) &&
        element.ValueKind is JsonValueKind.True or JsonValueKind.False &&
        element.GetBoolean();

    private static int Int(JsonElement payload, string name, int fallback) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out var element) &&
        element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out var value)
            ? value
            : fallback;

    private static async Task<(string Amount, string Currency)> FetchBalanceAsync(string key)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/user/balance");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(json);
        }

        using var document = JsonDocument.Parse(json);
        var infos = document.RootElement.GetProperty("balance_infos");
        if (infos.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("balance unavailable");
        }

        var first = infos[0];
        return (
            first.GetProperty("total_balance").GetString() ?? "0",
            first.GetProperty("currency").GetString() ?? "CNY");
    }

    private static async Task<string> FetchPlatformBalanceAsync(string token)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://platform.deepseek.com/api/v0/users/get_user_summary");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(json);
        }

        using var document = JsonDocument.Parse(json);
        var data = document.RootElement.GetProperty("data").GetProperty("biz_data");
        decimal total = 0;

        foreach (var name in new[] { "normal_wallets", "bonus_wallets" })
        {
            if (!data.TryGetProperty(name, out var wallets) || wallets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var wallet in wallets.EnumerateArray())
            {
                if (!wallet.TryGetProperty("currency", out var currency) ||
                    currency.GetString() != "CNY" ||
                    !wallet.TryGetProperty("balance", out var balance))
                {
                    continue;
                }

                if (decimal.TryParse(balance.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                {
                    total += value;
                }
            }
        }

        return total.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppPaths.LogsDir, "app.log"),
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
