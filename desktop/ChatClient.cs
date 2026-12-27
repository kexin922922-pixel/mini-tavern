using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MiniTavern;

public class ChatClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(300) };

    public async Task<(bool Ok, List<string> Models, string Error)> FetchModelsAsync(string apiUrl, string apiKey)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{apiUrl.TrimEnd('/')}/models");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var resp = await _http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, new(), $"HTTP {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(body);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        list.Add(idEl.GetString()!);
            }
            return (list.Count > 0, list, list.Count > 0 ? "" : "无模型");
        }
        catch (Exception ex)
        {
            return (false, new(), ex.Message);
        }
    }

    public static (List<ChatMessage> PromptMessages, WorldInfoEngine.EvalResult WorldEval, ContextTrimReport TrimReport) BuildPrompt(
        AppSettings settings,
        CharacterCard? card,
        List<WorldBook> allWorlds,
        List<ChatMessage> chatMessages,
        StoryState? storyState = null)
    {
        string charName = card?.Name ?? "Assistant";
        string userName = string.IsNullOrWhiteSpace(settings.UserName) ? "User" : settings.UserName;
        string M(string s) => CardParser.ReplaceMacros(s, charName, userName);

        var books = new List<(string, List<WorldEntry>)>();
        if (settings.UseEmbeddedWorld && card?.EmbeddedWorld != null)
            books.Add(($"[卡内]{card.EmbeddedWorld.Name}", card.EmbeddedWorld.Entries));

        var activeSet = new HashSet<string>(settings.ActiveWorlds ?? new());
        foreach (var wb in allWorlds)
        {
            if (activeSet.Contains(wb.Id))
                books.Add((wb.Name, wb.Entries));
        }

        var wi = WorldInfoEngine.Evaluate(books, chatMessages, Math.Max(1, settings.ScanDepth));

        var sysBlocks = new List<string>();
        string mainSys = (!string.IsNullOrWhiteSpace(card?.SystemPrompt) ? card!.SystemPrompt : settings.SystemPrompt).Trim();
        if (!string.IsNullOrEmpty(mainSys)) sysBlocks.Add(M(mainSys));
        if (wi.BeforeChar.Count > 0)
            sysBlocks.Add("[World Info]\n" + string.Join("\n\n", wi.BeforeChar.Select(M)));

        if (card != null)
        {
            var cp = new List<string>();
            if (!string.IsNullOrWhiteSpace(card.Description)) cp.Add($"[{charName}'s Description]\n{M(card.Description)}");
            if (!string.IsNullOrWhiteSpace(card.Personality)) cp.Add($"[{charName}'s Personality]\n{M(card.Personality)}");
            if (!string.IsNullOrWhiteSpace(card.Scenario)) cp.Add($"[Scenario]\n{M(card.Scenario)}");
            if (cp.Count > 0) sysBlocks.Add(string.Join("\n\n", cp));
        }

        if (!string.IsNullOrWhiteSpace(settings.UserPersona))
            sysBlocks.Add($"[{userName}'s Persona]\n{M(settings.UserPersona)}");

        if (wi.AfterChar.Count > 0)
            sysBlocks.Add("[World Info]\n" + string.Join("\n\n", wi.AfterChar.Select(M)));

        if (!string.IsNullOrWhiteSpace(card?.MesExample))
            sysBlocks.Add($"[Example Dialogue]\n{M(card!.MesExample)}");

        var prompt = new List<ChatMessage>();
        if (sysBlocks.Count > 0)
            prompt.Add(new ChatMessage { Role = "system", Content = string.Join("\n\n", sysBlocks) });

        var history = new List<ChatMessage>();
        foreach (var m in chatMessages)
        {
            string r = m.Role is "user" or "assistant" or "system" ? m.Role : "user";
            string c = M(m.Content ?? "");
            if (!string.IsNullOrEmpty(c))
                history.Add(new ChatMessage { Role = r, Content = c });
        }

        foreach (var (depth, roleCode, content) in wi.AtDepth.OrderByDescending(x => x.Depth))
        {
            string roleName = roleCode switch { 1 => "user", 2 => "assistant", _ => "system" };
            int insertPos = Math.Max(0, history.Count - Math.Max(0, depth));
            history.Insert(insertPos, new ChatMessage { Role = roleName, Content = M(content) });
        }

        if (storyState != null && storyState.InjectEnabled && storyState.HasAnyContent())
        {
            int pos = Math.Max(0, history.Count - 1);
            history.Insert(pos, new ChatMessage { Role = "system", Content = M(storyState.FormatForPrompt()) });
        }
        prompt.AddRange(history);

        string postHist = (!string.IsNullOrWhiteSpace(card?.PostHistoryInstructions)
            ? card!.PostHistoryInstructions
            : settings.PostHistoryInstructions).Trim();
        if (!string.IsNullOrEmpty(postHist))
            prompt.Add(new ChatMessage { Role = "system", Content = M(postHist) });

        int ctxLimit = settings.ContextLimit >= 2048 ? settings.ContextLimit : 32768;
        if (settings.AssistAutoGuard)
        {
            var (trimmed, trimReport) = AiAssistEngine.EnforceContextBudget(prompt, ctxLimit, settings.MaxTokens);
            return (trimmed, wi, trimReport);
        }
        int tok = AiAssistEngine.EstimateMessagesTokens(prompt);
        return (prompt, wi, new ContextTrimReport(tok, tok, ctxLimit - settings.MaxTokens, ctxLimit, false, 0, 0, "未启用裁剪"));
    }

    public async Task<string> CompleteOnceAsync(AppSettings settings, List<ChatMessage> messages, int maxTokens = 600, double temperature = 0.25)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = settings.EffectiveTextModel,
            ["messages"] = messages.Select(m => new { role = m.Role, content = m.Content }).ToList(),
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
            ["stream"] = false,
        };
        string json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{settings.EffectiveTextUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(settings.EffectiveTextApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.EffectiveTextApiKey);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var resp = await _http.SendAsync(req, cts.Token);
        string body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"上游 API 错误 ({(int)resp.StatusCode}): {body[..Math.Min(body.Length, 200)]}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";
    }

    public async Task StreamChatAsync(
        AppSettings settings,
        List<ChatMessage> promptMessages,
        Action<string> onToken,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = settings.EffectiveTextModel,
            ["messages"] = promptMessages.Select(m => new { role = m.Role, content = m.Content }).ToList(),
            ["temperature"] = settings.Temperature,
            ["top_p"] = settings.TopP,
            ["max_tokens"] = settings.MaxTokens,
            ["stream"] = true,
        };
        // rep_pen is a KoboldCpp extension. vLLM accepts the standard
        // repetition_penalty but rejects unknown Kobold sampling fields.
        bool isLocalKobold = !settings.UsesVllm && settings.ConnectionMode != "api" &&
                             (settings.EffectiveTextUrl.Contains("127.0.0.1") || settings.EffectiveTextUrl.Contains("localhost"));
        if (isLocalKobold && Math.Abs(settings.RepPen - 1.0) > 0.001)
        {
            payload["rep_pen"] = settings.RepPen;
            payload["repetition_penalty"] = settings.RepPen;
        }
        else if (settings.UsesVllm && Math.Abs(settings.RepPen - 1.0) > 0.001)
        {
            payload["repetition_penalty"] = settings.RepPen;
        }

        string json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{settings.EffectiveTextUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(settings.EffectiveTextApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.EffectiveTextApiKey);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct);
            throw new Exception($"上游 API 错误 ({(int)resp.StatusCode}): {err[..Math.Min(err.Length, 240)]}");
        }

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            line = line.Trim();
            if (!line.StartsWith("data:")) continue;
            string dataStr = line[5..].Trim();
            if (dataStr == "[DONE]") break;
            try
            {
                using var doc = JsonDocument.Parse(dataStr);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var c0 = choices[0];
                    if (c0.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.String)
                    {
                        var tok = content.GetString();
                        if (!string.IsNullOrEmpty(tok)) onToken(tok);
                    }
                }
            }
            catch { }
        }
    }
}
