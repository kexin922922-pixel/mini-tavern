using System.Text.Json.Serialization;

namespace MiniTavern;

public class AppSettings
{
    [JsonPropertyName("connection_mode")] public string ConnectionMode { get; set; } = "local"; // local | api
    [JsonPropertyName("local_url")] public string LocalUrl { get; set; } = "http://127.0.0.1:5001/v1";
    [JsonPropertyName("local_model")] public string LocalModel { get; set; } = "";
    [JsonPropertyName("kobold_exe")] public string KoboldExe { get; set; } = "";
    [JsonPropertyName("kobold_gguf")] public string KoboldGguf { get; set; } = "";
    [JsonPropertyName("kobold_port")] public int KoboldPort { get; set; } = 5001;
    [JsonPropertyName("kobold_ctx")] public int KoboldCtx { get; set; } = 32768;
    [JsonPropertyName("kobold_gpu_layers")] public int KoboldGpuLayers { get; set; } = 32;
    [JsonPropertyName("kobold_cuda")] public string KoboldCuda { get; set; } = "0";
    [JsonPropertyName("remote_api_url")] public string RemoteApiUrl { get; set; } = "https://api.openai.com/v1";
    [JsonPropertyName("remote_api_key")] public string RemoteApiKey { get; set; } = "";
    [JsonPropertyName("remote_model")] public string RemoteModel { get; set; } = "";

    // Text-engine routing. "kobold" is the backward-compatible default; "vllm" uses
    // the native OpenAI surface of vLLM without passing through the Kobold harness.
    [JsonPropertyName("text_engine")] public string TextEngine { get; set; } = "kobold";
    [JsonPropertyName("vllm_url")] public string VllmUrl { get; set; } = "http://127.0.0.1:8000/v1";
    [JsonPropertyName("vllm_model")] public string VllmModel { get; set; } = "";
    [JsonPropertyName("vllm_api_key")] public string VllmApiKey { get; set; } = "";

    [JsonPropertyName("api_url")] public string ApiUrl { get; set; } = "http://127.0.0.1:5001/v1";
    [JsonPropertyName("api_key")] public string ApiKey { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("temperature")] public double Temperature { get; set; } = 0.85;
    [JsonPropertyName("top_p")] public double TopP { get; set; } = 0.95;
    [JsonPropertyName("rep_pen")] public double RepPen { get; set; } = 1.12;
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 512;
    [JsonPropertyName("scan_depth")] public int ScanDepth { get; set; } = 4;
    [JsonPropertyName("user_name")] public string UserName { get; set; } = "User";
    [JsonPropertyName("user_persona")] public string UserPersona { get; set; } = "";
    [JsonPropertyName("system_prompt")] public string SystemPrompt { get; set; } =
        "Write {{char}}'s next reply in a fictional roleplay between {{char}} and {{user}}. " +
        "Stay in character, describe actions, expressions, and dialogue vividly in Chinese unless the character card specifies otherwise.";
    [JsonPropertyName("post_history_instructions")] public string PostHistoryInstructions { get; set; } = "";
    [JsonPropertyName("active_worlds")] public List<string> ActiveWorlds { get; set; } = new();
    [JsonPropertyName("use_embedded_world")] public bool UseEmbeddedWorld { get; set; } = true;
    [JsonPropertyName("active_card_id")] public string ActiveCardId { get; set; } = "";

    // AI辅助 / 生图设置（默认台式机本地 ComfyUI）
    [JsonPropertyName("img_provider")] public string ImgProvider { get; set; } = "comfy"; // comfy | webapi
    [JsonPropertyName("comfy_url")] public string ComfyUrl { get; set; } = "http://127.0.0.1:8188";
    [JsonPropertyName("comfy_high_res")] public bool ComfyHighRes { get; set; } = false;
    [JsonPropertyName("comfy_workflow_path")] public string ComfyWorkflowPath { get; set; } = "";
    [JsonPropertyName("img_prompt_prefix")] public string ImgPromptPrefix { get; set; } = "candid photo, natural lighting, photorealistic, high detail";
    [JsonPropertyName("img_negative_prompt")] public string ImgNegativePrompt { get; set; } = "blurry, low quality, deformed hands, extra fingers, missing fingers, bad anatomy, extra people, text, watermark, signature, cartoon, anime, 3d render";
    [JsonPropertyName("img_web_url")] public string ImgWebApiUrl { get; set; } = "";
    [JsonPropertyName("img_web_key")] public string ImgWebApiKey { get; set; } = "";
    [JsonPropertyName("img_web_model")] public string ImgWebApiModel { get; set; } = "dall-e-3";

    // AI辅助 · 智能调参与自动通道（两种模式：rescue_paid=1元/次网页直连，self_api=自连免费）
    [JsonPropertyName("assist_mode")] public string AssistMode { get; set; } = "self_api"; // self_api | rescue_paid
    [JsonPropertyName("assist_channel_url")] public string AssistChannelUrl { get; set; } = "https://ai-prometheus-home.com/api/assist/channel";
    [JsonPropertyName("assist_channel_token")] public string AssistChannelToken { get; set; } = "";
    [JsonPropertyName("assist_auto_guard")] public bool AssistAutoGuard { get; set; } = true;
    [JsonPropertyName("show_think")] public bool ShowThink { get; set; } = false;
    [JsonPropertyName("context_limit")] public int ContextLimit { get; set; } = 32768;
    [JsonPropertyName("detected_model_label")] public string DetectedModelLabel { get; set; } = "";
    [JsonPropertyName("env_check_done")] public bool EnvCheckDone { get; set; } = false;
    [JsonPropertyName("low_spec_choice")] public string LowSpecChoice { get; set; } = ""; // cloud_img | connect_desktop | text_only
    [JsonPropertyName("pricing")] public PricingConfig Pricing { get; set; } = new();

    // Effective text endpoint is selected by an explicit engine, never by hostname.
    // Image/speech settings are deliberately not involved in this selection.
    [JsonIgnore] public bool UsesVllm =>
        string.Equals((TextEngine ?? "kobold").Trim(), "vllm", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public string EffectiveTextUrl =>
        UsesVllm ? (string.IsNullOrWhiteSpace(VllmUrl) ? "http://127.0.0.1:8000/v1" : VllmUrl.Trim())
                 : (ApiUrl ?? "").Trim();
    [JsonIgnore] public string EffectiveTextApiKey =>
        UsesVllm ? (VllmApiKey ?? "").Trim() : (ApiKey ?? "").Trim();
    [JsonIgnore] public string EffectiveTextModel =>
        UsesVllm ? (string.IsNullOrWhiteSpace(VllmModel) ? "local" : VllmModel.Trim())
                 : (string.IsNullOrWhiteSpace(Model) ? "local" : Model.Trim());
}

public class PricingConfig
{
    [JsonPropertyName("rescue_yuan")] public double RescueYuan { get; set; } = 1.0;
    [JsonPropertyName("cloud_preview_yuan")] public double CloudPreviewYuan { get; set; } = 0.1;
    [JsonPropertyName("cloud_hd_yuan")] public double CloudHdYuan { get; set; } = 0.5;
    [JsonPropertyName("env_autofix_yuan")] public double EnvAutofixYuan { get; set; } = 5.0;
    [JsonPropertyName("vip_monthly_yuan")] public double VipMonthlyYuan { get; set; } = 19.0;
}

public class CharacterCard
{
    public string Id { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Source { get; set; } = "tavern"; // local | tavern
    public bool HasAvatar { get; set; }
    public string Spec { get; set; } = "chara_card_v2";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Personality { get; set; } = "";
    public string Scenario { get; set; } = "";
    public string FirstMes { get; set; } = "";
    public string MesExample { get; set; } = "";
    public string CreatorNotes { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string PostHistoryInstructions { get; set; } = "";
    public string Creator { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public List<string> AlternateGreetings { get; set; } = new();
    public WorldBook? EmbeddedWorld { get; set; }

    public List<string> GetAllGreetings()
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(FirstMes)) list.Add(FirstMes);
        foreach (var g in AlternateGreetings)
        {
            if (!string.IsNullOrWhiteSpace(g)) list.Add(g);
        }
        return list;
    }
}

public class WorldEntry
{
    [JsonPropertyName("uid")] public int Uid { get; set; }
    [JsonPropertyName("comment")] public string Comment { get; set; } = "";
    [JsonPropertyName("key")] public List<string> Keys { get; set; } = new();
    [JsonPropertyName("keysecondary")] public List<string> SecondaryKeys { get; set; } = new();
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("constant")] public bool Constant { get; set; }
    [JsonPropertyName("selective")] public bool Selective { get; set; }
    [JsonPropertyName("disable")] public bool Disable { get; set; }
    [JsonPropertyName("order")] public int Order { get; set; } = 100;
    [JsonPropertyName("position")] public int Position { get; set; } = 0; // 0=before_char, 1=after_char, 4=at_depth
    [JsonPropertyName("depth")] public int Depth { get; set; } = 4;
    [JsonPropertyName("role")] public int Role { get; set; } = 0;
    [JsonPropertyName("caseSensitive")] public bool CaseSensitive { get; set; }
    [JsonPropertyName("matchWholeWords")] public bool MatchWholeWords { get; set; }
    [JsonPropertyName("scanDepth")] public int? ScanDepth { get; set; }
}

public class WorldBook
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FilePath { get; set; } = "";
    public bool ReadOnly { get; set; }
    public List<WorldEntry> Entries { get; set; } = new();
}

public class ChatMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("images")] public List<string>? Images { get; set; }
}

public class StoryState
{
    [JsonPropertyName("inject_enabled")] public bool InjectEnabled { get; set; } = true;
    [JsonPropertyName("characters")] public string Characters { get; set; } = "";
    [JsonPropertyName("progress")] public string Progress { get; set; } = "";
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    [JsonPropertyName("clothing")] public string Clothing { get; set; } = "";
    [JsonPropertyName("relations")] public string Relations { get; set; } = "";
    [JsonPropertyName("special")] public string Special { get; set; } = "";

    public bool HasAnyContent() =>
        !string.IsNullOrWhiteSpace(Characters) ||
        !string.IsNullOrWhiteSpace(Progress) ||
        !string.IsNullOrWhiteSpace(Body) ||
        !string.IsNullOrWhiteSpace(Clothing) ||
        !string.IsNullOrWhiteSpace(Relations) ||
        !string.IsNullOrWhiteSpace(Special);

    public string FormatForPrompt()
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(Characters)) lines.Add($"- 角色情况/位置：{Characters.Trim()}");
        if (!string.IsNullOrWhiteSpace(Progress)) lines.Add($"- 剧情进度：{Progress.Trim()}");
        if (!string.IsNullOrWhiteSpace(Body)) lines.Add($"- 身体条件/状态：{Body.Trim()}");
        if (!string.IsNullOrWhiteSpace(Clothing)) lines.Add($"- 当前衣着：{Clothing.Trim()}");
        if (!string.IsNullOrWhiteSpace(Relations)) lines.Add($"- 人物关系：{Relations.Trim()}");
        if (!string.IsNullOrWhiteSpace(Special)) lines.Add($"- 特殊记录：{Special.Trim()}");
        return lines.Count == 0 ? "" : "[当前剧情与角色状态（请严格保持一致，不要吃设定）]\n" + string.Join("\n", lines);
    }
}

public class ChatSession
{
    [JsonPropertyName("card_id")] public string CardId { get; set; } = "";
    [JsonPropertyName("greeting_index")] public int GreetingIndex { get; set; }
    [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = new();
    [JsonPropertyName("story_state")] public StoryState? StoryState { get; set; }
}

public class TriggeredWorldItem
{
    public string Book { get; set; } = "";
    public string Comment { get; set; } = "";
    public string Reason { get; set; } = "";
    public int Position { get; set; }
    public int Order { get; set; }
}
