using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace MiniTavern;

public static class CardParser
{
    private static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static Dictionary<string, string> ExtractPngChunks(byte[] raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw.Length < 8) return result;
        for (int i = 0; i < 8; i++)
            if (raw[i] != PngSig[i]) return result;

        int pos = 8;
        while (pos + 12 <= raw.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(pos, 4));
            string ctype = Encoding.ASCII.GetString(raw, pos + 4, 4);
            int dataStart = pos + 8;
            long dataEndLong = dataStart + (long)len;
            if (dataEndLong + 4 > raw.Length) break;
            int dataEnd = (int)dataEndLong;
            pos = dataEnd + 4;

            if (ctype == "tEXt")
            {
                int nul = Array.IndexOf(raw, (byte)0, dataStart, (int)len);
                if (nul > dataStart)
                {
                    string key = Encoding.Latin1.GetString(raw, dataStart, nul - dataStart);
                    string val = Encoding.Latin1.GetString(raw, nul + 1, dataEnd - (nul + 1));
                    result[key] = val;
                }
            }
            else if (ctype == "zTXt")
            {
                int nul = Array.IndexOf(raw, (byte)0, dataStart, (int)len);
                if (nul > dataStart && nul + 2 <= dataEnd && raw[nul + 1] == 0)
                {
                    string key = Encoding.Latin1.GetString(raw, dataStart, nul - dataStart);
                    try
                    {
                        using var ms = new MemoryStream(raw, nul + 2, dataEnd - (nul + 2));
                        using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                        using var outMs = new MemoryStream();
                        zs.CopyTo(outMs);
                        result[key] = Encoding.Latin1.GetString(outMs.ToArray());
                    }
                    catch { }
                }
            }
            else if (ctype == "iTXt")
            {
                int nul1 = Array.IndexOf(raw, (byte)0, dataStart, (int)len);
                if (nul1 > dataStart && nul1 + 3 <= dataEnd)
                {
                    string key = Encoding.Latin1.GetString(raw, dataStart, nul1 - dataStart);
                    byte compFlag = raw[nul1 + 1];
                    int nul2 = Array.IndexOf(raw, (byte)0, nul1 + 3, dataEnd - (nul1 + 3));
                    if (nul2 != -1)
                    {
                        int nul3 = Array.IndexOf(raw, (byte)0, nul2 + 1, dataEnd - (nul2 + 1));
                        if (nul3 != -1)
                        {
                            int payloadStart = nul3 + 1;
                            int payloadLen = dataEnd - payloadStart;
                            try
                            {
                                if (compFlag == 1)
                                {
                                    using var ms = new MemoryStream(raw, payloadStart, payloadLen);
                                    using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                                    using var outMs = new MemoryStream();
                                    zs.CopyTo(outMs);
                                    result[key] = Encoding.UTF8.GetString(outMs.ToArray());
                                }
                                else
                                {
                                    result[key] = Encoding.UTF8.GetString(raw, payloadStart, payloadLen);
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            else if (ctype == "IEND")
            {
                break;
            }
        }
        return result;
    }

    private static JsonDocument? DecodePayload(string text)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(text.Trim());
            return JsonDocument.Parse(bytes);
        }
        catch
        {
            try { return JsonDocument.Parse(text); }
            catch { return null; }
        }
    }

    private static string GetStr(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? "";
        return "";
    }

    public static CharacterCard? ParseFile(string path, string id, string source)
    {
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            JsonDocument? doc = null;
            if (ext == ".png")
            {
                var chunks = ExtractPngChunks(File.ReadAllBytes(path));
                if (chunks.TryGetValue("ccv3", out var v3)) doc = DecodePayload(v3);
                if (doc == null && chunks.TryGetValue("chara", out var v2)) doc = DecodePayload(v2);
            }
            else if (ext == ".json")
            {
                doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            }
            if (doc == null) return null;

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;

                string name = GetStr(data, "name");
                if (string.IsNullOrWhiteSpace(name)) name = GetStr(root, "name");
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);

                var card = new CharacterCard
                {
                    Id = id,
                    FilePath = path,
                    FileName = Path.GetFileName(path),
                    Source = source,
                    HasAvatar = ext == ".png",
                    Spec = GetStr(root, "spec") is { Length: > 0 } sp ? sp : "chara_card_v1",
                    Name = name.Trim(),
                    Description = GetStr(data, "description"),
                    Personality = GetStr(data, "personality"),
                    Scenario = GetStr(data, "scenario"),
                    FirstMes = GetStr(data, "first_mes"),
                    MesExample = GetStr(data, "mes_example"),
                    CreatorNotes = GetStr(data, "creator_notes"),
                    SystemPrompt = GetStr(data, "system_prompt"),
                    PostHistoryInstructions = GetStr(data, "post_history_instructions"),
                    Creator = GetStr(data, "creator"),
                };

                if (data.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tags.EnumerateArray())
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                            card.Tags.Add(t.GetString()!);
                }

                if (data.TryGetProperty("alternate_greetings", out var alt) && alt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in alt.EnumerateArray())
                        if (g.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(g.GetString()))
                            card.AlternateGreetings.Add(g.GetString()!);
                }

                if (data.TryGetProperty("character_book", out var cb) && cb.ValueKind == JsonValueKind.Object)
                {
                    card.EmbeddedWorld = WorldInfoEngine.ParseJsonElement(cb, "embedded", GetStr(cb, "name") is { Length: > 0 } bn ? bn : "卡内世界书", true);
                }

                return card;
            }
        }
        catch
        {
            return null;
        }
    }

    public static string ReplaceMacros(string text, string charName, string userName)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text
            .Replace("{{char}}", charName, StringComparison.OrdinalIgnoreCase)
            .Replace("<BOT>", charName, StringComparison.OrdinalIgnoreCase)
            .Replace("{{user}}", userName, StringComparison.OrdinalIgnoreCase)
            .Replace("<USER>", userName, StringComparison.OrdinalIgnoreCase);
    }
}
