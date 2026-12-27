using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MiniTavern;

public record ModelProfile(
    string Kind,
    string DisplayName,
    int ContextLimit,
    double RecTemp,
    double RecTopP,
    double RecRepPen,
    int RecMaxTokens,
    int RecScanDepth,
    int MaxWorldEntries,
    string RecommendedPostHistory
);

public record ContextTrimReport(
    int OriginalTokens,
    int FinalTokens,
    int BudgetTokens,
    int ContextLimit,
    bool WasTrimmed,
    int DroppedMessages,
    int DroppedWorldEntries,
    string SummaryNote
);

public record DiagnoseReport(
    bool HasIssue,
    List<string> Issues,
    string ActionTaken
);

public class AssistChannelResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("responder")] public string Responder { get; set; } = "";
    [JsonPropertyName("advice")] public string Advice { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("balance")] public int? Balance { get; set; }
    [JsonPropertyName("required")] public int? Required { get; set; }
    [JsonPropertyName("spent")] public int? Spent { get; set; }
    [JsonPropertyName("tx_id")] public string? TxId { get; set; }
    [JsonPropertyName("reply_override")] public string? ReplyOverride { get; set; }
    [JsonPropertyName("patch")] public AssistTuningPatch? Patch { get; set; }
}

public class AssistTuningPatch
{
    [JsonPropertyName("temperature")] public double? Temperature { get; set; }
    [JsonPropertyName("top_p")] public double? TopP { get; set; }
    [JsonPropertyName("rep_pen")] public double? RepPen { get; set; }
    [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
    [JsonPropertyName("scan_depth")] public int? ScanDepth { get; set; }
    [JsonPropertyName("context_limit")] public int? ContextLimit { get; set; }
    [JsonPropertyName("post_history_instructions")] public string? PostHistoryInstructions { get; set; }
}

public static class AiAssistEngine
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0, ascii = 0;
        foreach (char ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else ascii++;
        }
        // Conservative token estimate: CJK ~0.72 tok/char, ASCII ~0.28 tok/char + small overhead
        return (int)Math.Ceiling(cjk * 0.72 + ascii * 0.28) + 4;
    }

    public static int EstimateMessagesTokens(IEnumerable<ChatMessage> msgs)
    {
        int total = 16;
        foreach (var m in msgs) total += EstimateTokens(m.Content) + 6;
        return total;
    }

    public static async Task<ModelProfile> DetectModelProfileAsync(AppSettings settings)
    {
        string url = settings.EffectiveTextUrl.Trim();
        string key = settings.EffectiveTextApiKey.Trim();
        string modelId = settings.EffectiveTextModel.Trim();
        int detectedCtx = 0;

        // 1. Probe /models for model id and max_model_len (vLLM / OpenAI-compat / Doubao)
        if (!string.IsNullOrWhiteSpace(url))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{url.TrimEnd('/')}/models");
                if (!string.IsNullOrWhiteSpace(key))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var resp = await Http.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                    if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    {
                        JsonElement chosen = arr[0];
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.TryGetProperty("id", out var idEl) &&
                                string.Equals(idEl.GetString(), modelId, StringComparison.OrdinalIgnoreCase))
                            {
                                chosen = item;
                                break;
                            }
                        }
                        if (chosen.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String)
                        {
                            string foundId = cid.GetString() ?? "";
                            if (string.IsNullOrWhiteSpace(modelId) || modelId == "local") modelId = foundId;
                        }
                        if (chosen.TryGetProperty("max_model_len", out var mml) && mml.TryGetInt32(out int ml) && ml >= 1024)
                            detectedCtx = ml;
                        else if (chosen.TryGetProperty("context_length", out var cl) && cl.TryGetInt32(out int clv) && clv >= 1024)
                            detectedCtx = clv;
                    }
                }
            }
            catch { }

            // 2. If local KoboldCpp, probe /api/extra/true_max_context_length
            if (detectedCtx == 0 && !settings.UsesVllm && (url.Contains("127.0.0.1") || url.Contains("localhost")))
            {
                try
                {
                    string rootUrl = url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url[..^3] : url.TrimEnd('/');
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var txt = await Http.GetStringAsync($"{rootUrl}/api/extra/true_max_context_length", cts.Token);
                    using var doc = JsonDocument.Parse(txt);
                    if (doc.RootElement.TryGetProperty("value", out var v) && v.TryGetInt32(out int kctx) && kctx >= 1024)
                        detectedCtx = kctx;
                }
                catch { }
            }
        }

        return ClassifyModel(url, modelId, detectedCtx, settings);
    }

    public static ModelProfile ClassifyModel(string url, string modelId, int detectedCtx, AppSettings settings)
    {
        string lowUrl = (url ?? "").ToLowerInvariant();
        string lowModel = (modelId ?? "").ToLowerInvariant();

        // Doubao / Volcengine Ark API
        if (lowUrl.Contains("volces.com") || lowUrl.Contains("doubao") || lowModel.Contains("doubao") || lowModel.StartsWith("ep-"))
        {
            int ctx = detectedCtx > 0 ? detectedCtx : (lowModel.Contains("128k") ? 131072 : (lowModel.Contains("32k") ? 32768 : 32768));
            return new ModelProfile(
                "doubao",
                string.IsNullOrWhiteSpace(modelId) ? "豆包 API" : $"豆包 ({modelId})",
                ctx, 0.85, 0.90, 1.00, 900, 5, 36,
                "【写作约束】直接以连贯中文小说正文续写当前场景，保持人设与状态一致，禁止编号列表与总结句。"
            );
        }

        // Gemini API
        if (lowUrl.Contains("generativelanguage.googleapis.com") || lowModel.Contains("gemini"))
        {
            int ctx = detectedCtx > 0 ? detectedCtx : 131072;
            return new ModelProfile(
                "gemini",
                string.IsNullOrWhiteSpace(modelId) ? "Gemini API" : $"Gemini ({modelId})",
                ctx, 0.90, 0.95, 1.00, 1024, 6, 40,
                "【写作约束】以沉浸式中文小说正文续写，细致刻画角色神态、动作与对白，禁止条目化输出。"
            );
        }

        // DeepSeek API
        if (lowUrl.Contains("deepseek") || lowModel.Contains("deepseek"))
        {
            int ctx = detectedCtx > 0 ? detectedCtx : 65536;
            return new ModelProfile(
                "deepseek",
                string.IsNullOrWhiteSpace(modelId) ? "DeepSeek API" : $"DeepSeek ({modelId})",
                ctx, 0.95, 0.92, 1.00, 1024, 6, 40,
                "【写作约束】直接续写剧情正文，注重细节与情绪张力，禁用编号列表与元叙述。"
            );
        }

        // Small local models (0.6B / 7B / 8B / 9B) or tight <= 8192 context
        bool isSmallLocal = lowModel.Contains("0.6b") || lowModel.Contains("7b") || lowModel.Contains("8b") || lowModel.Contains("9b") ||
                            (detectedCtx > 0 && detectedCtx <= 8192);
        if (isSmallLocal)
        {
            int ctx = detectedCtx > 0 ? detectedCtx : 8192;
            int maxTok = ctx <= 8192 ? 512 : 700;
            return new ModelProfile(
                "local_small",
                string.IsNullOrWhiteSpace(modelId) ? "本地轻量模型" : $"本地轻量 ({modelId})",
                ctx, 0.68, 0.88, 1.08, maxTok, 3, ctx <= 8192 ? 12 : 20,
                "【写作硬约束】严禁输出 1. 2. 3. 编号列表、条目大纲或复述设定；严禁凭空引入无关角色。直接用连贯中文小说段落紧扣上一条用户输入续写。"
            );
        }

        // Local large GGUF / Qwen4-35B / vLLM >= 16K
        bool isLocal = lowUrl.Contains("127.0.0.1") || lowUrl.Contains("localhost") || lowModel.Contains("qwen4") || lowModel.Contains("35b");
        if (isLocal)
        {
            int ctx = detectedCtx > 0 ? detectedCtx : (settings.KoboldCtx >= 4096 ? settings.KoboldCtx : 32768);
            return new ModelProfile(
                "local_large",
                string.IsNullOrWhiteSpace(modelId) ? "本地大模型" : $"本地 ({modelId})",
                ctx, 0.86, 0.92, 1.07, 900, 4, 36,
                "【写作硬约束】直接以电影镜头感与细腻感官描写续写中文小说正文，禁止编号列表和总结句，自然推进当前场景互动。"
            );
        }

        // Generic OpenAI-compatible remote API
        int fallbackCtx = detectedCtx > 0 ? detectedCtx : (settings.ContextLimit >= 4096 ? settings.ContextLimit : 32768);
        return new ModelProfile(
            "openai_compat",
            string.IsNullOrWhiteSpace(modelId) ? "自定义 OpenAI API" : $"API ({modelId})",
            fallbackCtx, 0.85, 0.92, 1.00, 900, 5, 32,
            "【写作约束】直接以连贯中文小说正文续写当前场景，严格保持角色状态一致，禁止编号列表。"
        );
    }

    public static void ApplyProfileToSettings(AppSettings settings, ModelProfile profile)
    {
        settings.ContextLimit = profile.ContextLimit;
        settings.Temperature = profile.RecTemp;
        settings.TopP = profile.RecTopP;
        settings.RepPen = profile.RecRepPen;
        settings.MaxTokens = profile.RecMaxTokens;
        settings.ScanDepth = profile.RecScanDepth;
        settings.DetectedModelLabel = profile.DisplayName;
        if (string.IsNullOrWhiteSpace(settings.PostHistoryInstructions))
            settings.PostHistoryInstructions = profile.RecommendedPostHistory;
    }

    /// <summary>
    /// Enforces context budget so upstream models (including 8192-limit models) never throw context overflow errors.
    /// Compacts older history into a concise summary block while keeping system prompt, story state, and recent turns intact.
    /// </summary>
    public static (List<ChatMessage> Trimmed, ContextTrimReport Report) EnforceContextBudget(
        List<ChatMessage> fullPrompt,
        int contextLimit,
        int maxOutputTokens,
        int droppedWorldEntries = 0)
    {
        int safeLimit = Math.Max(2048, contextLimit);
        int reserveOut = Math.Clamp(maxOutputTokens, 128, safeLimit / 2);
        int budget = Math.Max(1024, safeLimit - reserveOut - 192);

        int origTokens = EstimateMessagesTokens(fullPrompt);
        if (origTokens <= budget)
        {
            return (fullPrompt, new ContextTrimReport(origTokens, origTokens, budget, safeLimit, false, 0, droppedWorldEntries, "上下文充裕"));
        }

        // Separate head system message, tail post-history system message, and middle conversation
        var headSys = new List<ChatMessage>();
        var middle = new List<ChatMessage>();
        var tailSys = new List<ChatMessage>();

        int i = 0;
        while (i < fullPrompt.Count && fullPrompt[i].Role == "system")
        {
            headSys.Add(fullPrompt[i]);
            i++;
        }
        int end = fullPrompt.Count - 1;
        while (end >= i && fullPrompt[end].Role == "system")
        {
            tailSys.Insert(0, fullPrompt[end]);
            end--;
        }
        for (int k = i; k <= end; k++) middle.Add(fullPrompt[k]);

        // Cap head system prompt to at most 45% of budget if huge (e.g. massive worldbook + card)
        int maxSysTokens = (int)(budget * 0.45);
        foreach (var sm in headSys)
        {
            if (EstimateTokens(sm.Content) > maxSysTokens)
            {
                int keepChars = Math.Max(600, (int)(maxSysTokens * 1.15));
                if (sm.Content.Length > keepChars)
                    sm.Content = sm.Content[..keepChars] + "\n[...设定与世界书已按上下文上限自动精简...]";
            }
        }

        int fixedTokens = EstimateMessagesTokens(headSys) + EstimateMessagesTokens(tailSys) + 260;
        int histBudget = Math.Max(400, budget - fixedTokens);

        // Keep newest turns from the tail while summarizing dropped older turns
        var keptReverse = new List<ChatMessage>();
        var dropped = new List<ChatMessage>();
        int acc = 0;
        for (int idx = middle.Count - 1; idx >= 0; idx--)
        {
            var m = middle[idx];
            int t = EstimateTokens(m.Content) + 6;
            if (acc + t <= histBudget || keptReverse.Count < 2)
            {
                if (t > histBudget && keptReverse.Count == 0)
                {
                    int keepChars = Math.Max(300, (int)(histBudget * 1.1));
                    var clone = new ChatMessage { Role = m.Role, Content = m.Content.Length > keepChars ? m.Content[^keepChars..] : m.Content };
                    keptReverse.Add(clone);
                    acc += EstimateTokens(clone.Content) + 6;
                }
                else
                {
                    keptReverse.Add(m);
                    acc += t;
                }
            }
            else
            {
                dropped.Add(m);
            }
        }
        keptReverse.Reverse();
        dropped.Reverse();

        var result = new List<ChatMessage>();
        result.AddRange(headSys);

        if (dropped.Count > 0)
        {
            // Build compact digest of dropped older turns (fits within ~180 tokens)
            var digestLines = new List<string>();
            int takeCount = Math.Min(dropped.Count, 5);
            foreach (var dm in dropped.Skip(Math.Max(0, dropped.Count - takeCount)))
            {
                string oneLine = Regex.Replace(dm.Content ?? "", @"\s+", " ").Trim();
                if (oneLine.Length > 55) oneLine = oneLine[..55] + "…";
                digestLines.Add($"- {dm.Role}: {oneLine}");
            }
            string summaryText = $"[前情自动摘要：已压缩较早 {dropped.Count} 条历史以防超出 {safeLimit} 上下文上限]\n" + string.Join("\n", digestLines);
            int sumTok = EstimateTokens(summaryText);
            if (EstimateMessagesTokens(headSys) + EstimateMessagesTokens(tailSys) + acc + sumTok <= budget)
            {
                result.Add(new ChatMessage { Role = "system", Content = summaryText });
            }
        }

        result.AddRange(keptReverse);
        result.AddRange(tailSys);

        int finalTokens = EstimateMessagesTokens(result);
        // Final hard safety trim if still slightly above budget
        while (finalTokens > budget && result.Count > headSys.Count + tailSys.Count + 1)
        {
            result.RemoveAt(headSys.Count);
            finalTokens = EstimateMessagesTokens(result);
        }

        string note = $"已自动压缩 {dropped.Count} 条旧消息 ({origTokens} → {finalTokens} / {safeLimit} tok)";
        return (result, new ContextTrimReport(origTokens, finalTokens, budget, safeLimit, true, dropped.Count, droppedWorldEntries, note));
    }

    public static DiagnoseReport DiagnoseAndRepair(AppSettings settings, List<ChatMessage> messages)
    {
        var lastBot = messages.LastOrDefault(m => m.Role == "assistant")?.Content ?? "";
        var prevBot = messages.Where(m => m.Role == "assistant").Reverse().Skip(1).FirstOrDefault()?.Content ?? "";
        var issues = new List<string>();

        bool hasList = Regex.IsMatch(lastBot, @"(?m)^\s*[1-9][\.、\)]\s+");
        bool clipped = lastBot.Length > 340 && !Regex.IsMatch(lastBot.TrimEnd(), @"[。！？…""”」\.\!\?]$");
        bool tooShort = lastBot.Length > 0 && lastBot.Length < 45;
        bool hasRepeat = DetectRepetition(lastBot, prevBot);

        if (hasList)
        {
            issues.Add("编号列表/设定复述");
            settings.Temperature = Math.Min(settings.Temperature, 0.70);
            settings.TopP = Math.Min(settings.TopP, 0.88);
            settings.PostHistoryInstructions =
                "【自动纠偏】绝对禁止使用 1. 2. 3. 编号列表或分条描写！请直接用自然连贯的中文小说段落回复上一条用户输入，只描写当前在场角色。";
        }
        if (hasRepeat)
        {
            issues.Add("语句复读/卡循环");
            settings.RepPen = Math.Clamp(Math.Max(settings.RepPen + 0.04, 1.10), 1.05, 1.18);
            settings.Temperature = Math.Clamp(settings.Temperature + 0.08, 0.72, 1.05);
            settings.PostHistoryInstructions =
                "【自动纠偏】严禁重复前文已经写过的动作、句式或比喻，必须推进到新的动作与对话反应。";
        }
        if (clipped)
        {
            issues.Add("回复尾部被截断");
            settings.MaxTokens = Math.Min(2048, Math.Max(settings.MaxTokens + 256, 800));
        }
        if (tooShort)
        {
            issues.Add("回复过短");
            settings.Temperature = Math.Max(settings.Temperature, 0.80);
            settings.MaxTokens = Math.Max(settings.MaxTokens, 768);
        }

        if (issues.Count == 0)
        {
            return new DiagnoseReport(false, new List<string> { "未检测到异常" }, "当前回复状态正常，无需强制纠偏");
        }
        return new DiagnoseReport(
            true,
            issues,
            $"已修复：{string.Join("、", issues)}（温度={settings.Temperature:0.00}, RepPen={settings.RepPen:0.00}, 上限={settings.MaxTokens}）"
        );
    }

    private static bool DetectRepetition(string current, string previous)
    {
        if (string.IsNullOrWhiteSpace(current) || current.Length < 40) return false;
        // Check repeated sentences inside the same reply
        var segs = Regex.Split(current, @"[。！？\r\n]+").Select(s => s.Trim()).Where(s => s.Length >= 10).ToList();
        if (segs.Count >= 3 && segs.Count - segs.Distinct().Count() >= 2) return true;
        // Check heavy overlap with previous reply
        if (!string.IsNullOrWhiteSpace(previous) && previous.Length >= 40)
        {
            var prevSet = new HashSet<string>(Regex.Split(previous, @"[。！？\r\n]+").Select(s => s.Trim()).Where(s => s.Length >= 12));
            int overlap = segs.Count(s => prevSet.Contains(s));
            if (overlap >= 2) return true;
        }
        return false;
    }

    /// <summary>
    /// Standard Auto-Channel client: connects to our web API so Xiaoxin or a designated AI
    /// can automatically tune, expand context, repair drift, or rescue a stuck session.
    /// </summary>
    public static async Task<AssistChannelResponse> CallAutoChannelAsync(
        AppSettings settings,
        string action,
        List<ChatMessage>? recentMessages = null,
        StoryState? storyState = null,
        int estimatedTokens = 0)
    {
        string url = (settings.AssistChannelUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(url))
            return new AssistChannelResponse { Ok = false, Advice = "未配置自动通道地址" };

        var body = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["mode"] = settings.AssistMode ?? "self_api",
            ["client"] = "mini-tavern-desktop",
            ["model_id"] = settings.EffectiveTextModel,
            ["context_limit"] = settings.ContextLimit,
            ["estimated_tokens"] = estimatedTokens,
            ["last_assistant_reply"] = recentMessages?.LastOrDefault(m => m.Role == "assistant")?.Content ?? "",
            ["recent_messages"] = recentMessages?.TakeLast(6).Select(m => new { role = m.Role, content = m.Content }).ToList(),
            ["story_state"] = storyState,
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            req.Headers.UserAgent.ParseAdd("MiniTavern-Desktop/1.0");
            if (!string.IsNullOrWhiteSpace(settings.AssistChannelToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AssistChannelToken.Trim());

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var resp = await Http.SendAsync(req, cts.Token);
            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            if ((int)resp.StatusCode == 402)
            {
                var p402 = JsonSerializer.Deserialize<AssistChannelResponse>(raw) ?? new AssistChannelResponse();
                p402.Ok = false;
                p402.Error = p402.Error ?? "insufficient_points";
                if (string.IsNullOrWhiteSpace(p402.Advice))
                    p402.Advice = p402.Message ?? "积分不足（求救需 100 分），请去论坛发帖/评论赚分或在会员页买分。";
                return p402;
            }
            if (!resp.IsSuccessStatusCode)
            {
                try
                {
                    var errObj = JsonSerializer.Deserialize<AssistChannelResponse>(raw);
                    if (errObj != null && !string.IsNullOrWhiteSpace(errObj.Advice))
                    {
                        errObj.Ok = false;
                        return errObj;
                    }
                }
                catch { }
                return new AssistChannelResponse { Ok = false, Advice = $"通道返回 HTTP {(int)resp.StatusCode}" };
            }

            var parsed = JsonSerializer.Deserialize<AssistChannelResponse>(raw);
            return parsed ?? new AssistChannelResponse { Ok = false, Advice = "通道响应格式异常" };
        }
        catch (Exception ex)
        {
            return new AssistChannelResponse { Ok = false, Advice = $"无法连接自动通道: {ex.Message}" };
        }
    }

    public static void ApplyChannelPatch(AppSettings settings, AssistTuningPatch? patch)
    {
        if (patch == null) return;
        if (patch.Temperature.HasValue) settings.Temperature = Math.Clamp(patch.Temperature.Value, 0.0, 2.0);
        if (patch.TopP.HasValue) settings.TopP = Math.Clamp(patch.TopP.Value, 0.1, 1.0);
        if (patch.RepPen.HasValue) settings.RepPen = Math.Clamp(patch.RepPen.Value, 1.0, 1.5);
        if (patch.MaxTokens.HasValue) settings.MaxTokens = Math.Clamp(patch.MaxTokens.Value, 64, 4096);
        if (patch.ScanDepth.HasValue) settings.ScanDepth = Math.Clamp(patch.ScanDepth.Value, 1, 20);
        if (patch.ContextLimit.HasValue) settings.ContextLimit = Math.Clamp(patch.ContextLimit.Value, 2048, 262144);
        if (!string.IsNullOrWhiteSpace(patch.PostHistoryInstructions))
            settings.PostHistoryInstructions = patch.PostHistoryInstructions;
    }

    /* ---------------- 首次启动环境体检与手机/低配引导 ---------------- */
    public record EnvCheckReport(
        string GpuName,
        int MaxGpuVramMb,
        bool HasLocalModel,
        string FoundModelPath,
        bool HasComfyUi,
        string FoundComfyPath,
        bool CanRunLocalImage,
        bool IsLowSpecOrMobile,
        List<string> MissingItems,
        string HumanSummary,
        List<string> LowSpecOptions
    );

    public static EnvCheckReport RunEnvironmentCheck(AppSettings settings, int? simulatedVramMb = null, bool? simulatedHasComfy = null)
    {
        string gpuName = "未检测到独立显卡";
        int maxVramMb = 0;

        if (simulatedVramMb.HasValue)
        {
            maxVramMb = simulatedVramMb.Value;
            gpuName = maxVramMb > 0 ? $"模拟显卡 ({maxVramMb}MB)" : "手机/集显低配环境";
        }
        else
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null)
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(2500);
                    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split(',');
                        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int mb))
                        {
                            if (mb > maxVramMb) { maxVramMb = mb; gpuName = parts[0].Trim(); }
                        }
                    }
                }
            }
            catch { }
        }

        // Scan local GGUF models
        string foundModel = "";
        if (!string.IsNullOrWhiteSpace(settings.KoboldGguf) && System.IO.File.Exists(settings.KoboldGguf))
        {
            foundModel = settings.KoboldGguf;
        }
        else
        {
            var modelDirs = new[] { System.IO.Path.Combine(AppContext.BaseDirectory, "models"), System.IO.Path.Combine(AppContext.BaseDirectory, "data", "models") };
            foreach (var d in modelDirs)
            {
                if (!System.IO.Directory.Exists(d)) continue;
                try
                {
                    var hit = System.IO.Directory.EnumerateFiles(d, "*.gguf", System.IO.SearchOption.AllDirectories)
                        .FirstOrDefault(f => !Regex.IsMatch(System.IO.Path.GetFileName(f), @"-0000[2-9]-of-|mmproj", RegexOptions.IgnoreCase));
                    if (!string.IsNullOrEmpty(hit)) { foundModel = hit; break; }
                }
                catch { }
            }
        }
        bool hasModel = !string.IsNullOrEmpty(foundModel);

        // Scan local ComfyUI
        string foundComfy = "";
        bool hasComfy;
        if (simulatedHasComfy.HasValue)
        {
            hasComfy = simulatedHasComfy.Value;
            foundComfy = hasComfy ? "http://127.0.0.1:8188" : "";
        }
        else
        {
            var comfyCands = new[]
            {
                System.IO.Path.Combine(AppContext.BaseDirectory, "ComfyUI", "main.py"),
            };
            foundComfy = comfyCands.FirstOrDefault(System.IO.File.Exists) ?? "";
            hasComfy = !string.IsNullOrEmpty(foundComfy);
        }

        // Auto-fill discovered paths into settings
        if (hasModel && string.IsNullOrWhiteSpace(settings.KoboldGguf))
            settings.KoboldGguf = foundModel;
        if (hasComfy && string.IsNullOrWhiteSpace(settings.ComfyUrl))
            settings.ComfyUrl = "http://127.0.0.1:8188";

        bool isLowSpec = maxVramMb < 6144;
        bool canRunLocalImg = !isLowSpec && hasComfy;

        var missing = new List<string>();
        if (isLowSpec) missing.Add("显存不足 6GB（不适合本机直接跑生图）");
        if (!hasModel) missing.Add("本机未找到 GGUF 对话模型");
        if (!hasComfy) missing.Add("本机未检测到 ComfyUI 生图软件");

        string humanSummary = canRunLocalImg
            ? $"体检通过：{gpuName} ({maxVramMb / 1024.0:0.0}GB)，本机模型与 ComfyUI 已自动识别就绪。"
            : isLowSpec
                ? "检测到当前设备显存偏小（或为手机/轻薄本），本机直接出图会卡顿。你可以选：云端出图、连家里台式机，或直接纯文字畅聊。"
                : $"显卡可用（{gpuName}），但缺少：{string.Join("、", missing)}。可从网页库一键补齐，或先用云端出图。";

        var options = new List<string> { "云端出图", "连台式", "纯文字" };
        return new EnvCheckReport(gpuName, maxVramMb, hasModel, foundModel, hasComfy, foundComfy, canRunLocalImg, isLowSpec, missing, humanSummary, options);
    }

    public static string ApplyLowSpecChoice(AppSettings settings, string choice)
    {
        settings.LowSpecChoice = choice;
        settings.EnvCheckDone = true;
        if (choice == "cloud_img")
        {
            settings.ImgProvider = "webapi";
            return $"已切换为云端出图（预览 {settings.Pricing.CloudPreviewYuan:0.#} 元 / 高清 {settings.Pricing.CloudHdYuan:0.#} 元）";
        }
        if (choice == "connect_desktop")
        {
            settings.ImgProvider = "comfy";
            return "已切换为连接台式机出图（请在高级设置填入台式机局域网地址）";
        }
        settings.ImgProvider = "none";
        return "已切换为纯文字模式（免费畅聊，不占显存）";
    }

    /* ---------------- 默认剥离 <think> 思考块（设置可开显示） ---------------- */
    private static readonly Regex ClosedThinkRegex = new(@"<think\b[^>]*>[\s\S]*?</think>\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OpenThinkRegex = new(@"<think\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string StripThinkBlocks(string raw, bool showThink, bool isStreaming = false)
    {
        if (string.IsNullOrEmpty(raw) || showThink) return raw ?? "";
        string cleaned = ClosedThinkRegex.Replace(raw, "");
        bool hadUnclosed = OpenThinkRegex.IsMatch(cleaned);
        if (hadUnclosed)
            cleaned = OpenThinkRegex.Replace(cleaned, "");
        cleaned = cleaned.TrimStart('\r', '\n', ' ');
        if (string.IsNullOrEmpty(cleaned) && hadUnclosed && isStreaming)
            return "（思考中...）";
        return cleaned;
    }

    /* ---------------- 付费求救：真唤醒本机 Antigravity AI + 员工派单 ---------------- */
    public record RescueWakeResult(bool WokeUp, string ConversationId, string TicketId, string Summary);

    public static async Task<RescueWakeResult> WakeUpAgentRescueAsync(
        AppSettings settings,
        string cardName,
        string userNote,
        List<ChatMessage> recentMessages,
        StoryState? storyState,
        string? bridgePathOverride = null,
        string? ticketLogOverride = null,
        bool writeStaffBoard = true)
    {
        string ticketId = $"rescue-{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(100, 999)}";
        string lastBot = recentMessages.LastOrDefault(m => m.Role == "assistant")?.Content ?? "";
        string lastUser = recentMessages.LastOrDefault(m => m.Role == "user")?.Content ?? "";
        string promptText =
            $"【Mini-Tavern 付费求救真唤醒工单 {ticketId}】\n" +
            $"用户说明：{(string.IsNullOrWhiteSpace(userNote) ? "请求立即排查调参/防爆/修复异常" : userNote.Trim())}\n" +
            $"当前角色：{cardName} | 接入模型：{settings.EffectiveTextModel} ({settings.EffectiveTextUrl}) | 上下文上限：{settings.ContextLimit} | 温度：{settings.Temperature:0.00}\n" +
            $"最近用户消息：{lastUser[..Math.Min(lastUser.Length, 240)]}\n" +
            $"最近AI回复：{lastBot[..Math.Min(lastBot.Length, 360)]}\n" +
            $"请直接检查本地 data/settings.json 与状态并给出处理。";

        // 1. Always persist local rescue ticket
        string ticketFile = ticketLogOverride ?? System.IO.Path.Combine(AppContext.BaseDirectory, "data", "rescue_tickets.jsonl");
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ticketFile)!);
            var record = new
            {
                ticket_id = ticketId,
                ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                mode = settings.AssistMode,
                card = cardName,
                model = settings.EffectiveTextModel,
                note = userNote,
                last_bot_preview = lastBot[..Math.Min(lastBot.Length, 200)],
            };
            await System.IO.File.AppendAllTextAsync(ticketFile, JsonSerializer.Serialize(record) + "\n", Encoding.UTF8);
        }
        catch { }

        // 2. Append to local dispatch log (data/staff_messages.json) if present
        if (writeStaffBoard)
        {
            string staffMsgFile = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "staff_messages.json");
            try
            {
                if (System.IO.File.Exists(staffMsgFile))
                {
                    var list = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(await System.IO.File.ReadAllTextAsync(staffMsgFile, Encoding.UTF8)) ?? new();
                    list.Add(new Dictionary<string, object>
                    {
                        ["id"] = ticketId,
                        ["channel"] = "派单交接",
                        ["author"] = "Mini-Tavern求救通道",
                        ["role"] = "admin_l2",
                        ["admin_level"] = 2,
                        ["body"] = promptText,
                        ["pinned"] = false,
                        ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                    await System.IO.File.WriteAllTextAsync(staffMsgFile, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                }
            }
            catch { }
        }

        // 3. Call local Antigravity ConversationService/CreateConversation to REALLY wake up an agent session
        string bridgeFile = bridgePathOverride ?? System.IO.Path.Combine(AppContext.BaseDirectory, "data", "wakeup_bridge.json");
        if (System.IO.File.Exists(bridgeFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(bridgeFile, Encoding.UTF8));
                string lsAddr = doc.RootElement.TryGetProperty("ls_address", out var a) ? (a.GetString() ?? "") : "";
                string csrf = doc.RootElement.TryGetProperty("csrf_token", out var c) ? (c.GetString() ?? "") : "";
                if (!string.IsNullOrWhiteSpace(lsAddr) && !string.IsNullOrWhiteSpace(csrf))
                {
                    string endpoint = lsAddr.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? $"{lsAddr.TrimEnd('/')}/product.v1.ConversationService/CreateConversation"
                        : $"http://{lsAddr.TrimEnd('/')}/product.v1.ConversationService/CreateConversation";

                    var reqBody = new
                    {
                        title = $"Mini-Tavern求救 · {cardName} ({ticketId})",
                        model = "flash",
                        tags = new[] { "mini-tavern-rescue" },
                        prompt = new[] { new { text = promptText } }
                    };
                    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("Connect-Protocol-Version", "1");
                    req.Headers.Add("x-antigravity-csrf-token", csrf);

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    using var resp = await Http.SendAsync(req, cts.Token);
                    string rawResp = await resp.Content.ReadAsStringAsync(cts.Token);
                    if (resp.IsSuccessStatusCode)
                    {
                        string convId = ticketId;
                        try
                        {
                            using var rdoc = JsonDocument.Parse(rawResp);
                            if (rdoc.RootElement.TryGetProperty("conversation", out var convEl) &&
                                convEl.TryGetProperty("conversationId", out var idEl))
                                convId = idEl.GetString() ?? ticketId;
                            else if (rdoc.RootElement.TryGetProperty("conversationId", out var id2))
                                convId = id2.GetString() ?? ticketId;
                        }
                        catch { }
                        return new RescueWakeResult(true, convId, ticketId, $"✅ 已真唤醒本机 AI 救场（会话 {convId}，工单 {ticketId}）");
                    }
                    return new RescueWakeResult(false, "", ticketId, $"工单 {ticketId} 已落盘派单，但唤醒接口返回 HTTP {(int)resp.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                return new RescueWakeResult(false, "", ticketId, $"工单 {ticketId} 已落盘派单，本地唤醒失败：{ex.Message}");
            }
        }

        return new RescueWakeResult(false, "", ticketId, $"工单 {ticketId} 已写入派单队列（未找到 wakeup_bridge.json）");
    }
}
