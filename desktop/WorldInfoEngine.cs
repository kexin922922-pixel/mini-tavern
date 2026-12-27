using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MiniTavern;

public static class WorldInfoEngine
{
    public static WorldBook? LoadFile(string path, string id, bool readOnly)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var wb = ParseJsonElement(doc.RootElement, id, Path.GetFileNameWithoutExtension(path), readOnly);
            wb.FilePath = path;
            return wb;
        }
        catch
        {
            return null;
        }
    }

    public static WorldBook ParseJsonElement(JsonElement root, string id, string fallbackName, bool readOnly)
    {
        var wb = new WorldBook
        {
            Id = id,
            Name = fallbackName,
            ReadOnly = readOnly,
        };
        if (root.ValueKind != JsonValueKind.Object) return wb;
        if (!root.TryGetProperty("entries", out var entriesEl)) return wb;

        int idx = 0;
        if (entriesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in entriesEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                    wb.Entries.Add(ParseEntry(prop.Value, idx++));
            }
        }
        else if (entriesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in entriesEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    wb.Entries.Add(ParseEntry(item, idx++));
            }
        }
        return wb;
    }

    private static List<string> ReadStringList(JsonElement el, params string[] names)
    {
        var list = new List<string>();
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in v.EnumerateArray())
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
                return list;
            }
            if (v.ValueKind == JsonValueKind.String)
            {
                foreach (var part in (v.GetString() ?? "").Split(','))
                {
                    var s = part.Trim();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
                return list;
            }
        }
        return list;
    }

    private static string ReadStr(JsonElement el, params string[] names)
    {
        foreach (var n in names)
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        return "";
    }

    private static int ReadInt(JsonElement el, int def, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString() ?? "";
                if (s == "before_char") return 0;
                if (s == "after_char") return 1;
                if (s == "at_depth") return 4;
                if (int.TryParse(s, out int pi)) return pi;
            }
        }
        return def;
    }

    private static bool ReadBool(JsonElement el, bool def, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return def;
    }

    private static WorldEntry ParseEntry(JsonElement el, int idx)
    {
        bool disable = false;
        if (el.TryGetProperty("disable", out var dis))
            disable = dis.ValueKind == JsonValueKind.True;
        else if (el.TryGetProperty("enabled", out var en))
            disable = en.ValueKind == JsonValueKind.False;

        int? scanDepth = null;
        if (el.TryGetProperty("scanDepth", out var sd) && sd.ValueKind == JsonValueKind.Number && sd.TryGetInt32(out int sdi))
            scanDepth = sdi;

        return new WorldEntry
        {
            Uid = ReadInt(el, idx, "uid", "id"),
            Comment = ReadStr(el, "comment", "name"),
            Keys = ReadStringList(el, "key", "keys"),
            SecondaryKeys = ReadStringList(el, "keysecondary", "secondary_keys"),
            Content = ReadStr(el, "content"),
            Constant = ReadBool(el, false, "constant"),
            Selective = ReadBool(el, false, "selective"),
            Disable = disable,
            Order = ReadInt(el, 100, "order", "insertion_order"),
            Position = ReadInt(el, 0, "position"),
            Depth = ReadInt(el, 4, "depth"),
            Role = ReadInt(el, 0, "role"),
            CaseSensitive = ReadBool(el, false, "caseSensitive"),
            MatchWholeWords = ReadBool(el, false, "matchWholeWords"),
            ScanDepth = scanDepth,
        };
    }

    public static void SaveFile(string path, WorldBook wb)
    {
        var dict = new Dictionary<string, WorldEntry>();
        for (int i = 0; i < wb.Entries.Count; i++)
        {
            wb.Entries[i].Uid = i;
            dict[i.ToString()] = wb.Entries[i];
        }
        var wrapper = new Dictionary<string, object> { ["entries"] = dict };
        var json = JsonSerializer.Serialize(wrapper, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json, Encoding.UTF8);
    }

    private static bool MatchKey(string kw, string haystack, bool caseSensitive, bool wholeWord)
    {
        kw = kw.Trim();
        if (string.IsNullOrEmpty(kw)) return false;

        if (kw.Length >= 2 && kw.StartsWith('/'))
        {
            int last = kw.LastIndexOf('/');
            if (last > 0)
            {
                string pat = kw[1..last];
                string flags = kw[(last + 1)..];
                var opts = (flags.Contains('i') || !caseSensitive) ? RegexOptions.IgnoreCase : RegexOptions.None;
                try { return Regex.IsMatch(haystack, pat, opts); } catch { }
            }
        }

        var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (wholeWord && kw.All(c => c < 128))
        {
            try
            {
                var opts = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
                return Regex.IsMatch(haystack, $@"\b{Regex.Escape(kw)}\b", opts);
            }
            catch { }
        }
        return haystack.IndexOf(kw, cmp) >= 0;
    }

    public record EvalResult(
        List<string> BeforeChar,
        List<string> AfterChar,
        List<(int Depth, int Role, string Content)> AtDepth,
        List<TriggeredWorldItem> Triggered
    );

    public static EvalResult Evaluate(
        List<(string BookName, List<WorldEntry> Entries)> books,
        List<ChatMessage> messages,
        int defaultScanDepth = 4,
        int maxEntries = 40)
    {
        var matched = new List<(int Order, int Seq, string BookName, WorldEntry Entry, string Reason)>();
        int seq = 0;

        foreach (var (bookName, entries) in books)
        {
            foreach (var entry in entries)
            {
                if (entry.Disable) continue;
                var content = (entry.Content ?? "").Trim();
                if (string.IsNullOrEmpty(content)) continue;

                string reason;
                if (entry.Constant)
                {
                    reason = "常驻(蓝灯)";
                }
                else
                {
                    if (entry.Keys.Count == 0) continue;
                    int depthN = Math.Max(1, entry.ScanDepth ?? defaultScanDepth);
                    var recent = messages.Skip(Math.Max(0, messages.Count - depthN)).Select(m => m.Content ?? "");
                    string haystack = string.Join("\n", recent);
                    if (string.IsNullOrEmpty(haystack)) continue;

                    var hitPrimary = entry.Keys.FirstOrDefault(k => MatchKey(k, haystack, entry.CaseSensitive, entry.MatchWholeWords));
                    if (hitPrimary == null) continue;

                    if (entry.Selective && entry.SecondaryKeys.Count > 0)
                    {
                        var hitSec = entry.SecondaryKeys.FirstOrDefault(k => MatchKey(k, haystack, entry.CaseSensitive, entry.MatchWholeWords));
                        if (hitSec == null) continue;
                        reason = $"关键词:{hitPrimary}+{hitSec}";
                    }
                    else
                    {
                        reason = $"关键词:{hitPrimary}";
                    }
                }
                matched.Add((entry.Order, seq++, bookName, entry, reason));
            }
        }

        matched.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Seq.CompareTo(b.Seq));
        if (matched.Count > maxEntries) matched = matched.Take(maxEntries).ToList();

        var beforeChar = new List<string>();
        var afterChar = new List<string>();
        var atDepth = new List<(int, int, string)>();
        var triggered = new List<TriggeredWorldItem>();

        foreach (var m in matched)
        {
            string text = m.Entry.Content.Trim();
            if (m.Entry.Position == 1) afterChar.Add(text);
            else if (m.Entry.Position == 4) atDepth.Add((m.Entry.Depth, m.Entry.Role, text));
            else beforeChar.Add(text);

            triggered.Add(new TriggeredWorldItem
            {
                Book = m.BookName,
                Comment = string.IsNullOrWhiteSpace(m.Entry.Comment) ? (m.Entry.Keys.FirstOrDefault() ?? "无标题") : m.Entry.Comment,
                Reason = m.Reason,
                Position = m.Entry.Position,
                Order = m.Order,
            });
        }

        return new EvalResult(beforeChar, afterChar, atDepth, triggered);
    }
}
