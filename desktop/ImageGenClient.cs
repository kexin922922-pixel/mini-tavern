using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniTavern;

public class ImageGenClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(300) };

    public async Task<(bool Ok, string Info)> TestComfyAsync(string comfyUrl)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var resp = await _http.GetAsync($"{comfyUrl.TrimEnd('/')}/system_stats", cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            var txt = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array && devs.GetArrayLength() > 0)
            {
                var d0 = devs[0];
                string name = d0.TryGetProperty("name", out var n) ? (n.GetString() ?? "GPU") : "GPU";
                return (true, $"在线 · {name}");
            }
            return (true, "ComfyUI 在线");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static JsonObject BuildDefaultKrea2Workflow(string prompt, string negative, long seed, bool highRes)
    {
        int w = highRes ? 1216 : 640;
        int h = highRes ? 832 : 448;
        int steps = highRes ? 8 : 4;

        var wf = new JsonObject
        {
            ["1"] = new JsonObject
            {
                ["class_type"] = "UNETLoader",
                ["inputs"] = new JsonObject { ["unet_name"] = "your-unet-model.safetensors", ["weight_dtype"] = "default" }
            },
            ["2"] = new JsonObject
            {
                ["class_type"] = "CLIPLoader",
                ["inputs"] = new JsonObject { ["clip_name"] = "your-clip-model.safetensors", ["type"] = "krea2", ["device"] = "default" }
            },
            ["3"] = new JsonObject
            {
                ["class_type"] = "VAELoader",
                ["inputs"] = new JsonObject { ["vae_name"] = "your-vae-model.safetensors" }
            },
            ["10"] = new JsonObject
            {
                ["class_type"] = "LoraLoader",
                ["inputs"] = new JsonObject
                {
                    ["model"] = new JsonArray("1", 0),
                    ["clip"] = new JsonArray("2", 0),
                    ["lora_name"] = "your-style-lora.safetensors",
                    ["strength_model"] = 0.45,
                    ["strength_clip"] = 0.45
                }
            },
            ["6"] = new JsonObject
            {
                ["class_type"] = "EmptyLatentImage",
                ["inputs"] = new JsonObject { ["width"] = w, ["height"] = h, ["batch_size"] = 1 }
            },
            ["4"] = new JsonObject
            {
                ["class_type"] = "CLIPTextEncode",
                ["inputs"] = new JsonObject { ["clip"] = new JsonArray("10", 1), ["text"] = prompt }
            },
            ["5"] = new JsonObject
            {
                ["class_type"] = "CLIPTextEncode",
                ["inputs"] = new JsonObject { ["clip"] = new JsonArray("10", 1), ["text"] = negative }
            },
            ["7"] = new JsonObject
            {
                ["class_type"] = "KSampler",
                ["inputs"] = new JsonObject
                {
                    ["model"] = new JsonArray("10", 0),
                    ["positive"] = new JsonArray("4", 0),
                    ["negative"] = new JsonArray("5", 0),
                    ["latent_image"] = new JsonArray("6", 0),
                    ["seed"] = seed,
                    ["steps"] = steps,
                    ["cfg"] = 1.0,
                    ["sampler_name"] = "euler",
                    ["scheduler"] = "simple",
                    ["denoise"] = 1.0
                }
            },
            ["8"] = new JsonObject
            {
                ["class_type"] = "VAEDecode",
                ["inputs"] = new JsonObject { ["samples"] = new JsonArray("7", 0), ["vae"] = new JsonArray("3", 0) }
            },
            ["9"] = new JsonObject
            {
                ["class_type"] = "SaveImage",
                ["inputs"] = new JsonObject { ["images"] = new JsonArray("8", 0), ["filename_prefix"] = $"minitavern-{seed}" }
            }
        };
        return wf;
    }

    private static JsonObject LoadCustomWorkflow(string path, string prompt, string negative, long seed, bool highRes)
    {
        string raw = File.ReadAllText(path, Encoding.UTF8);
        bool hasPlaceholder = raw.Contains("{{prompt}}");
        if (hasPlaceholder)
        {
            raw = raw.Replace("{{prompt}}", JsonEncodedText.Encode(prompt).ToString())
                     .Replace("{{negative}}", JsonEncodedText.Encode(negative).ToString())
                     .Replace("{{seed}}", seed.ToString());
        }
        var wf = JsonNode.Parse(raw)!.AsObject();
        int clipCount = 0;
        foreach (var kv in wf)
        {
            if (kv.Value is not JsonObject node) continue;
            string ct = node["class_type"]?.GetValue<string>() ?? "";
            var inputs = node["inputs"] as JsonObject;
            if (inputs == null) continue;
            if (!hasPlaceholder && ct == "CLIPTextEncode" && inputs.ContainsKey("text"))
            {
                inputs["text"] = clipCount == 0 ? prompt : negative;
                clipCount++;
            }
            else if (ct.Contains("KSampler") && inputs.ContainsKey("seed"))
            {
                inputs["seed"] = seed;
                if (highRes && inputs.ContainsKey("steps")) inputs["steps"] = 24;
            }
            else if (highRes && ct == "EmptyLatentImage" && inputs.ContainsKey("width") && inputs.ContainsKey("height"))
            {
                inputs["width"] = 832;
                inputs["height"] = 1216;
            }
        }
        return wf;
    }

    public async Task<string> GenerateComfyAsync(
        AppSettings settings,
        string prompt,
        bool highRes,
        string outputDir,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        string baseUrl = (string.IsNullOrWhiteSpace(settings.ComfyUrl) ? "http://127.0.0.1:8188" : settings.ComfyUrl).TrimEnd('/');
        long seed = Random.Shared.NextInt64(100000, 9999999999L);
        string fullPrompt = string.IsNullOrWhiteSpace(settings.ImgPromptPrefix)
            ? prompt.Trim()
            : $"{settings.ImgPromptPrefix.Trim()}, {prompt.Trim()}";
        string neg = string.IsNullOrWhiteSpace(settings.ImgNegativePrompt)
            ? "blurry, low quality, deformed hands, extra fingers, bad anatomy, watermark, text"
            : settings.ImgNegativePrompt.Trim();

        JsonObject wf = (!string.IsNullOrWhiteSpace(settings.ComfyWorkflowPath) && File.Exists(settings.ComfyWorkflowPath))
            ? LoadCustomWorkflow(settings.ComfyWorkflowPath, fullPrompt, neg, seed, highRes)
            : BuildDefaultKrea2Workflow(fullPrompt, neg, seed, highRes);

        var bodyObj = new JsonObject
        {
            ["prompt"] = wf,
            ["client_id"] = "minitavern-desktop"
        };

        onProgress?.Invoke("正在提交 ComfyUI 任务...");
        using var postResp = await _http.PostAsync(
            $"{baseUrl}/prompt",
            new StringContent(bodyObj.ToJsonString(), Encoding.UTF8, "application/json"),
            ct);
        string postTxt = await postResp.Content.ReadAsStringAsync(ct);
        if (!postResp.IsSuccessStatusCode)
            throw new Exception($"ComfyUI 提交失败 ({(int)postResp.StatusCode}): {postTxt[..Math.Min(postTxt.Length, 240)]}");

        using var postDoc = JsonDocument.Parse(postTxt);
        string promptId = postDoc.RootElement.GetProperty("prompt_id").GetString() ?? throw new Exception("ComfyUI 未返回 prompt_id");

        // Poll /history/{prompt_id}
        string? imgFile = null, imgSub = "", imgType = "output";
        for (int i = 0; i < 180; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1000, ct);
            onProgress?.Invoke($"ComfyUI 出图中... ({i + 1}s)");

            using var histResp = await _http.GetAsync($"{baseUrl}/history/{promptId}", ct);
            if (!histResp.IsSuccessStatusCode) continue;
            string histTxt = await histResp.Content.ReadAsStringAsync(ct);
            using var histDoc = JsonDocument.Parse(histTxt);
            if (!histDoc.RootElement.TryGetProperty(promptId, out var job)) continue;

            if (job.TryGetProperty("status", out var st) &&
                st.TryGetProperty("status_str", out var stStr) &&
                stStr.GetString() == "error")
            {
                throw new Exception("ComfyUI 执行出错（请检查显存或模型文件名）");
            }

            if (job.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Object)
            {
                foreach (var nodeOut in outputs.EnumerateObject())
                {
                    if (nodeOut.Value.TryGetProperty("images", out var imgs) &&
                        imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
                    {
                        var first = imgs[0];
                        imgFile = first.GetProperty("filename").GetString();
                        imgSub = first.TryGetProperty("subfolder", out var sf) ? (sf.GetString() ?? "") : "";
                        imgType = first.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "output") : "output";
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(imgFile)) break;
            }
        }

        if (string.IsNullOrEmpty(imgFile))
            throw new Exception("ComfyUI 等待超时，未获取到输出图片");

        onProgress?.Invoke("正在下载成图...");
        string viewUrl = $"{baseUrl}/view?filename={Uri.EscapeDataString(imgFile)}&subfolder={Uri.EscapeDataString(imgSub)}&type={Uri.EscapeDataString(imgType)}";
        byte[] pngBytes = await _http.GetByteArrayAsync(viewUrl, ct);

        Directory.CreateDirectory(outputDir);
        string destPath = Path.Combine(outputDir, $"img_{DateTime.Now:yyyyMMdd_HHmmss}_{seed % 10000}.png");
        await File.WriteAllBytesAsync(destPath, pngBytes, ct);
        return destPath;
    }

    public async Task<string> GenerateWebApiAsync(
        AppSettings settings,
        string prompt,
        bool highRes,
        string outputDir,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        string baseUrl = settings.ImgWebApiUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new Exception("请先在「AI辅助」里填写网页生图 API 地址");

        string fullPrompt = string.IsNullOrWhiteSpace(settings.ImgPromptPrefix)
            ? prompt.Trim()
            : $"{settings.ImgPromptPrefix.Trim()}, {prompt.Trim()}";

        var payload = new Dictionary<string, object>
        {
            ["model"] = string.IsNullOrWhiteSpace(settings.ImgWebApiModel) ? "dall-e-3" : settings.ImgWebApiModel.Trim(),
            ["prompt"] = fullPrompt,
            ["n"] = 1,
            ["size"] = highRes ? "1024x1024" : "512x512",
            ["response_format"] = "b64_json",
        };

        string endpoint = baseUrl.EndsWith("/images/generations", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/images/generations";

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(settings.ImgWebApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ImgWebApiKey.Trim());

        onProgress?.Invoke("正在请求网页生图 API...");
        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"生图 API 错误 ({(int)resp.StatusCode}): {body[..Math.Min(body.Length, 240)]}");

        using var doc = JsonDocument.Parse(body);
        var d0 = doc.RootElement.GetProperty("data")[0];
        byte[] bytes;
        if (d0.TryGetProperty("b64_json", out var b64El) && b64El.ValueKind == JsonValueKind.String)
        {
            bytes = Convert.FromBase64String(b64El.GetString()!);
        }
        else if (d0.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
        {
            bytes = await _http.GetByteArrayAsync(urlEl.GetString()!, ct);
        }
        else
        {
            throw new Exception("生图 API 未返回图片数据");
        }

        Directory.CreateDirectory(outputDir);
        string destPath = Path.Combine(outputDir, $"img_{DateTime.Now:yyyyMMdd_HHmmss}_{Random.Shared.Next(1000, 9999)}.png");
        await File.WriteAllBytesAsync(destPath, bytes, ct);
        return destPath;
    }
}
