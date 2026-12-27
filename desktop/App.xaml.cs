using System.IO;
using System.Text.Json;
using System.Windows;

namespace MiniTavern;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 2 && e.Args[0] == "--self-test-assist")
        {
            string mockBase = e.Args[1].TrimEnd('/');
            string outFile = e.Args.Length >= 3 ? e.Args[2] : Path.Combine(AppContext.BaseDirectory, "assist_selftest_report.json");
            int code = Task.Run(() => RunAssistSelfTestAsync(mockBase, outFile)).GetAwaiter().GetResult();
            Shutdown(code);
            return;
        }
        base.OnStartup(e);
    }

    private static async Task<int> RunAssistSelfTestAsync(string mockBase, string outFile)
    {
        var results = new Dictionary<string, object>();
        bool allPass = true;
        var client = new ChatClient();

        // Test 1: 8192 Context Overflow Guard (feed ~12,000+ tokens into 8192 limit)
        try
        {
            var s1 = new AppSettings
            {
                TextEngine = "kobold",
                ApiUrl = $"{mockBase}/ctx8k/v1",
                Model = "smoke-8k-model",
                AssistAutoGuard = true,
                ContextLimit = 8192,
                MaxTokens = 512,
            };
            var prof1 = await AiAssistEngine.DetectModelProfileAsync(s1);
            AiAssistEngine.ApplyProfileToSettings(s1, prof1);

            var hugeHistory = new List<ChatMessage>();
            for (int i = 0; i < 45; i++)
            {
                hugeHistory.Add(new ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"第{i + 1}轮超长剧情测试内容：" + new string('情', 280) + "。角色在房间中推进剧情并保留所有关键设定。"
                });
            }
            var (trimmed, _, trimReport) = ChatClient.BuildPrompt(s1, new CharacterCard { Name = "测试角色", Description = "成年女性角色设定" }, new(), hugeHistory, new StoryState { Characters = "客厅", Progress = "第45轮" });

            string streamed = "";
            await client.StreamChatAsync(s1, trimmed, tok => streamed += tok, CancellationToken.None);

            bool ok1 = prof1.ContextLimit == 8192 &&
                       trimReport.WasTrimmed &&
                       trimReport.OriginalTokens > 8192 &&
                       trimReport.FinalTokens < 8192 - s1.MaxTokens &&
                       trimmed.Any(m => m.Content.Contains("前情自动摘要")) &&
                       streamed.Contains("CTX_OK");
            if (!ok1) allPass = false;
            results["test1_context_overflow_8192"] = new
            {
                ok = ok1,
                detected_ctx = prof1.ContextLimit,
                original_tokens = trimReport.OriginalTokens,
                final_tokens = trimReport.FinalTokens,
                dropped_messages = trimReport.DroppedMessages,
                has_summary = trimmed.Any(m => m.Content.Contains("前情自动摘要")),
                streamed_reply = streamed,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test1_context_overflow_8192"] = new { ok = false, error = ex.Message };
        }

        // Test 2: Doubao-style API (ark/volces style: detects doubao, auto-tunes, strips rep_pen, streams cleanly)
        try
        {
            var s2 = new AppSettings
            {
                TextEngine = "kobold",
                ConnectionMode = "api",
                ApiUrl = $"{mockBase}/doubao/v1",
                ApiKey = "test-doubao-key",
                Model = "",
                AssistMode = "self_api",
                AssistAutoGuard = true,
            };
            var prof2 = await AiAssistEngine.DetectModelProfileAsync(s2);
            AiAssistEngine.ApplyProfileToSettings(s2, prof2);
            s2.Model = "doubao-1-5-pro-32k-250115";

            var (p2, _, _) = ChatClient.BuildPrompt(s2, new CharacterCard { Name = "林晚" }, new(), new List<ChatMessage> { new() { Role = "user", Content = "继续刚才的对话" } });
            string streamed2 = "";
            await client.StreamChatAsync(s2, p2, tok => streamed2 += tok, CancellationToken.None);

            // Also verify automated list/repetition diagnosis & repair on self_api mode
            var badMsgs = new List<ChatMessage>
            {
                new() { Role = "assistant", Content = "1. 描述她的长发\n2. 描述她的眼睛\n3. 描述她的衣服" }
            };
            var diag = AiAssistEngine.DiagnoseAndRepair(s2, badMsgs);

            bool ok2 = prof2.Kind == "doubao" &&
                       prof2.ContextLimit == 32768 &&
                       streamed2.Contains("DOUBAO_OK") &&
                       diag.HasIssue &&
                       diag.Issues.Any(x => x.Contains("编号列表"));
            if (!ok2) allPass = false;
            results["test2_doubao_api_and_repair"] = new
            {
                ok = ok2,
                detected_kind = prof2.Kind,
                detected_label = prof2.DisplayName,
                context_limit = prof2.ContextLimit,
                tuned_temp = s2.Temperature,
                streamed_reply = streamed2,
                diagnose_issues = diag.Issues,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test2_doubao_api_and_repair"] = new { ok = false, error = ex.Message };
        }

        // Test 3: Auto-Channel connectivity (rescue_paid mode -> ping + tune + apply Xiaoxin patch)
        try
        {
            var s3 = new AppSettings
            {
                AssistMode = "rescue_paid",
                AssistChannelUrl = $"{mockBase}/api/assist/channel",
                AssistChannelToken = "staff-demo-token",
                ContextLimit = 8192,
                Temperature = 0.99,
            };
            var ping = await AiAssistEngine.CallAutoChannelAsync(s3, "ping");
            var tune = await AiAssistEngine.CallAutoChannelAsync(s3, "tune", new List<ChatMessage> { new() { Role = "assistant", Content = "1. 列表测试" } }, null, 9500);
            AiAssistEngine.ApplyChannelPatch(s3, tune.Patch);

            bool ok3 = ping.Ok &&
                       tune.Ok &&
                       tune.Responder == "小欣" &&
                       Math.Abs(s3.Temperature - 0.78) < 0.001 &&
                       s3.ContextLimit == 32768 &&
                       s3.PostHistoryInstructions.Contains("通道预调");
            if (!ok3) allPass = false;
            results["test3_auto_channel_connectivity"] = new
            {
                ok = ok3,
                ping_ok = ping.Ok,
                responder = tune.Responder,
                advice = tune.Advice,
                patched_temp = s3.Temperature,
                patched_ctx = s3.ContextLimit,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test3_auto_channel_connectivity"] = new { ok = false, error = ex.Message };
        }

        // Test 4: Mobile / Low-Spec Environment Check & 3-Button Guide (云端出图 / 连台式 / 纯文字)
        try
        {
            var s4 = new AppSettings();
            var lowRep = AiAssistEngine.RunEnvironmentCheck(s4, simulatedVramMb: 0, simulatedHasComfy: false);
            string msgCloud = AiAssistEngine.ApplyLowSpecChoice(s4, "cloud_img");
            string provAfterCloud = s4.ImgProvider;
            string msgDesk = AiAssistEngine.ApplyLowSpecChoice(s4, "connect_desktop");
            string provAfterDesk = s4.ImgProvider;
            string msgText = AiAssistEngine.ApplyLowSpecChoice(s4, "text_only");
            string provAfterText = s4.ImgProvider;

            bool ok4 = lowRep.IsLowSpecOrMobile &&
                       !lowRep.CanRunLocalImage &&
                       lowRep.LowSpecOptions.SequenceEqual(new[] { "云端出图", "连台式", "纯文字" }) &&
                       !lowRep.HumanSummary.Contains("Exception") &&
                       provAfterCloud == "webapi" &&
                       provAfterDesk == "comfy" &&
                       provAfterText == "none";
            if (!ok4) allPass = false;
            results["test4_lowspec_mobile_popup"] = new
            {
                ok = ok4,
                is_low_spec = lowRep.IsLowSpecOrMobile,
                buttons = lowRep.LowSpecOptions,
                human_summary = lowRep.HumanSummary,
                cloud_choice = msgCloud,
                desktop_choice = msgDesk,
                text_only_choice = msgText,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test4_lowspec_mobile_popup"] = new { ok = false, error = ex.Message };
        }

        // Test 5: Paid Rescue (1元/次) <-> Self API (免费) mode switch & configurable pricing
        try
        {
            var s5 = new AppSettings
            {
                AssistMode = "self_api",
                AssistChannelUrl = $"{mockBase}/api/assist/channel",
                ApiUrl = $"{mockBase}/doubao/v1",
                ConnectionMode = "api",
                Pricing = new PricingConfig { RescueYuan = 1.0, CloudPreviewYuan = 0.1, CloudHdYuan = 0.5, EnvAutofixYuan = 5.0, VipMonthlyYuan = 19.0 }
            };
            // Step A: Self mode free auto-tune
            var profSelf = await AiAssistEngine.DetectModelProfileAsync(s5);
            AiAssistEngine.ApplyProfileToSettings(s5, profSelf);
            bool selfOk = s5.AssistMode == "self_api" && profSelf.Kind == "doubao" && Math.Abs(s5.Temperature - 0.85) < 0.01;

            // Step B: Switch to rescue_paid -> auto-channel applies patch
            s5.AssistMode = "rescue_paid";
            var rescueRes = await AiAssistEngine.CallAutoChannelAsync(s5, "tune");
            AiAssistEngine.ApplyChannelPatch(s5, rescueRes.Patch);
            bool paidOk = s5.AssistMode == "rescue_paid" && rescueRes.Ok && Math.Abs(s5.Temperature - 0.78) < 0.01;

            // Step C: Switch back to self_api & verify pricing config round-trip
            s5.AssistMode = "self_api";
            var pricingRoundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s5))!.Pricing;
            bool priceOk = pricingRoundTrip.RescueYuan == 1.0 &&
                           pricingRoundTrip.CloudPreviewYuan == 0.1 &&
                           pricingRoundTrip.CloudHdYuan == 0.5 &&
                           pricingRoundTrip.EnvAutofixYuan == 5.0 &&
                           pricingRoundTrip.VipMonthlyYuan == 19.0;

            bool ok5 = selfOk && paidOk && priceOk && s5.AssistMode == "self_api";
            if (!ok5) allPass = false;
            results["test5_paid_and_self_mode_switch"] = new
            {
                ok = ok5,
                self_mode_ok = selfOk,
                paid_mode_ok = paidOk,
                pricing_ok = priceOk,
                pricing = pricingRoundTrip,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test5_paid_and_self_mode_switch"] = new { ok = false, error = ex.Message };
        }

        // Test 6: Strip <think> blocks by default + Settings ShowThink toggle
        try
        {
            string sampleClosed = "<think>\n内部推理过程：不应该显示给用户\n</think>\n\n她轻轻抬起眼眸，微笑着说道：\"晚上好。\"";
            string sampleOpen = "<think>正在流式思考中，尚未闭合";
            string strippedClosed = AiAssistEngine.StripThinkBlocks(sampleClosed, showThink: false, isStreaming: false);
            string strippedOpen = AiAssistEngine.StripThinkBlocks(sampleOpen, showThink: false, isStreaming: true);
            string keptWhenEnabled = AiAssistEngine.StripThinkBlocks(sampleClosed, showThink: true, isStreaming: false);

            bool ok6 = !strippedClosed.Contains("<think>") &&
                       strippedClosed.StartsWith("她轻轻抬起眼眸") &&
                       strippedOpen == "（思考中...）" &&
                       keptWhenEnabled.Contains("<think>");
            if (!ok6) allPass = false;
            results["test6_think_strip_and_toggle"] = new
            {
                ok = ok6,
                stripped_closed = strippedClosed,
                stripped_open_streaming = strippedOpen,
                kept_when_enabled_has_think = keptWhenEnabled.Contains("<think>"),
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test6_think_strip_and_toggle"] = new { ok = false, error = ex.Message };
        }

        // Test 7: Rescue real agent wakeup via ConversationService/CreateConversation + ticket log
        try
        {
            string tmpBridge = Path.Combine(Path.GetTempPath(), "minitavern_test_bridge.json");
            string tmpTickets = Path.Combine(Path.GetTempPath(), "minitavern_test_tickets.jsonl");
            if (File.Exists(tmpTickets)) File.Delete(tmpTickets);
            File.WriteAllText(tmpBridge, JsonSerializer.Serialize(new { ls_address = mockBase, csrf_token = "test-csrf-123" }));

            var s7 = new AppSettings { AssistMode = "rescue_paid", ContextLimit = 8192 };
            var wake = await AiAssistEngine.WakeUpAgentRescueAsync(
                s7,
                "测试角色",
                "自动化验收求救唤醒",
                new List<ChatMessage> { new() { Role = "user", Content = "救命" } },
                null,
                bridgePathOverride: tmpBridge,
                ticketLogOverride: tmpTickets,
                writeStaffBoard: false);

            bool ticketSaved = File.Exists(tmpTickets) && File.ReadAllText(tmpTickets).Contains(wake.TicketId);
            bool ok7 = wake.WokeUp && wake.ConversationId == "conv-woken-test-001" && ticketSaved;
            if (!ok7) allPass = false;
            results["test7_rescue_real_wakeup"] = new
            {
                ok = ok7,
                woke_up = wake.WokeUp,
                conversation_id = wake.ConversationId,
                ticket_id = wake.TicketId,
                ticket_saved = ticketSaved,
                summary = wake.Summary,
            };
        }
        catch (Exception ex)
        {
            allPass = false;
            results["test7_rescue_real_wakeup"] = new { ok = false, error = ex.Message };
        }

        results["all_passed"] = allPass;
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        File.WriteAllText(outFile, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return allPass ? 0 : 1;
    }
}
