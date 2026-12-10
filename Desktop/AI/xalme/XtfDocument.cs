using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HIDE.AI.Xalme
{
    public class XtfBlock
    {
        public string Kind { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public class XtfDocument
    {
        public Dictionary<string, string> Meta { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<XtfBlock> Blocks { get; } = new();

        public string GetMeta(string key, string def = "") => Meta.TryGetValue(key, out var v) ? v : def;

        public const string Magic = "#XoerisTextFormat2026";
        private static readonly Regex MetaRe = new(@"^\{(\w+)\}=\[(.*)\]\s*$", RegexOptions.Compiled);
        private static readonly Regex ChatRe = new(@"^\[([^\]]+)\]=(.*)$", RegexOptions.Compiled);
        private static readonly Regex TagRe = new(@"^\(([\w+-]+)\)\s*$", RegexOptions.Compiled);

        private static string Dedent(List<string> lines)
        {
            if (lines.Count == 0) return "";
            int common = int.MaxValue;
            foreach (var ln in lines)
            {
                var stripped = ln.TrimStart(' ', '\t');
                if (!string.IsNullOrEmpty(stripped))
                {
                    int indent = ln.Length - stripped.Length;
                    if (indent < common) common = indent;
                }
            }
            if (common == int.MaxValue) common = 0;
            var sb = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                var ln = lines[i];
                string outLn = string.IsNullOrWhiteSpace(ln) ? "" : (common < ln.Length ? ln.Substring(common).TrimEnd() : "");
                sb.Append(outLn);
                if (i < lines.Count - 1) sb.Append('\n');
            }
            return sb.ToString().Trim('\n');
        }

        public static XtfDocument Parse(string text)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            int idx = 0;
            while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx])) idx++;
            if (idx >= lines.Length || lines[idx].Trim() != Magic)
                throw new InvalidDataException($"missing magic header '{Magic}' as the first line");
            idx++;
            var doc = new XtfDocument();
            bool seenSeparator = false;
            while (idx < lines.Length)
            {
                var raw = lines[idx];
                var line = raw.TrimEnd();
                var trimmed = line.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#"))
                {
                    idx++;
                    continue;
                }
                if (!seenSeparator)
                {
                    var m = MetaRe.Match(trimmed);
                    if (m.Success)
                    {
                        doc.Meta[m.Groups[1].Value.ToLower()] = m.Groups[2].Value.Trim();
                        idx++;
                        continue;
                    }
                    if (trimmed == "---")
                    {
                        seenSeparator = true;
                        idx++;
                        continue;
                    }
                    throw new InvalidDataException($"line {idx + 1}: expected {{field}}=[value] or '---', got: {line}");
                }

                // body
                var m2 = MetaRe.Match(trimmed);
                if (m2.Success && m2.Groups[1].Value.ToLower() == "content")
                {
                    doc.Blocks.Add(new XtfBlock { Kind = "content", Text = m2.Groups[2].Value });
                    idx++;
                    continue;
                }

                string? directive = null;
                var dm = Regex.Match(trimmed, @"^\{(content|chat|document|script|note)\}=\s*$");
                if (!dm.Success)
                {
                    var dm2 = Regex.Match(trimmed, @"^\{(content|chat|document|script|note)\}=\[(.*)\]\s*$");
                    if (dm2.Success)
                    {
                        doc.Blocks.Add(new XtfBlock { Kind = dm2.Groups[1].Value, Text = dm2.Groups[2].Value });
                        idx++;
                        continue;
                    }
                }
                else
                {
                    directive = dm.Groups[1].Value;
                }

                if (directive == null)
                {
                    doc.Blocks.Add(new XtfBlock { Kind = "content", Text = trimmed });
                    idx++;
                    continue;
                }

                idx++;
                while (idx < lines.Length && (string.IsNullOrWhiteSpace(lines[idx]) || lines[idx].Trim().StartsWith("#")))
                    idx++;

                if (directive == "chat")
                {
                    while (idx < lines.Length)
                    {
                        var l = lines[idx].Trim();
                        if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#"))
                        {
                            idx++;
                            continue;
                        }
                        var cm = ChatRe.Match(l);
                        if (cm.Success)
                        {
                            doc.Blocks.Add(new XtfBlock { Kind = "chat", Tag = cm.Groups[1].Value.Trim(), Text = cm.Groups[2].Value.Trim() });
                            idx++;
                            continue;
                        }
                        break;
                    }
                    continue;
                }

                string tag = "";
                int SkipBlank(int i)
                {
                    while (i < lines.Length && (string.IsNullOrWhiteSpace(lines[i]) || lines[i].Trim().StartsWith("#"))) i++;
                    return i;
                }
                if (directive == "script" || directive == "note")
                {
                    idx = SkipBlank(idx);
                    if (idx < lines.Length)
                    {
                        var tm = TagRe.Match(lines[idx].Trim());
                        if (tm.Success)
                        {
                            tag = tm.Groups[1].Value;
                            idx++;
                        }
                    }
                }
                idx = SkipBlank(idx);
                var blockLines = new List<string>();
                if (idx < lines.Length && lines[idx].Trim().StartsWith("["))
                {
                    idx++;
                    int depth = 1;
                    while (idx < lines.Length)
                    {
                        var l = lines[idx];
                        var s = l.Trim();
                        if (s == "[") depth++;
                        else if (s == "]")
                        {
                            depth--;
                            if (depth == 0) { idx++; break; }
                        }
                        blockLines.Add(l);
                        idx++;
                    }
                    if (depth != 0) throw new InvalidDataException($"unterminated [ ] block for {{{directive}}}");
                }
                else
                {
                    throw new InvalidDataException($"{{{directive}}} requires a [ ] block");
                }
                doc.Blocks.Add(new XtfBlock { Kind = directive, Tag = tag, Text = Dedent(blockLines) });
            }

            if (doc.Meta.Count == 0) throw new InvalidDataException("no metadata found");
            return doc;
        }

        public static XtfDocument ParseFile(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

        public string Render(bool includeMetadata = true)
        {
            var sb = new StringBuilder();
            var title = GetMeta("title", "(untitled)");
            sb.AppendLine($"# {title}");
            sb.AppendLine();
            var desc = GetMeta("descriptions");
            if (!string.IsNullOrEmpty(desc))
            {
                sb.AppendLine(desc);
                sb.AppendLine();
            }
            if (includeMetadata)
            {
                var rows = new List<(string, string)>();
                foreach (var k in new[] { "version", "category", "format" })
                {
                    var v = GetMeta(k);
                    if (!string.IsNullOrEmpty(v)) rows.Add((char.ToUpper(k[0]) + k.Substring(1), v));
                }
                if (rows.Count > 0)
                {
                    sb.AppendLine("| Field | Value |");
                    sb.AppendLine("|-------|-------|");
                    foreach (var (k, v) in rows) sb.AppendLine($"| {k} | {v} |");
                    sb.AppendLine();
                }
            }
            foreach (var b in Blocks)
            {
                sb.AppendLine("---");
                sb.AppendLine();
                switch (b.Kind)
                {
                    case "content":
                        sb.AppendLine(b.Text);
                        sb.AppendLine();
                        break;
                    case "chat":
                        var hdr = b.Tag != "" && b.Tag != "chat" ? $"### Chat - {b.Tag}" : "### Chat";
                        sb.AppendLine(hdr);
                        sb.AppendLine();
                        sb.AppendLine(!string.IsNullOrEmpty(b.Tag) ? $"**{b.Tag}:** {b.Text}" : b.Text);
                        sb.AppendLine();
                        break;
                    case "document":
                        sb.AppendLine(b.Text);
                        sb.AppendLine();
                        break;
                    case "script":
                        var lang = string.IsNullOrEmpty(b.Tag) ? "text" : b.Tag;
                        sb.AppendLine($"### Script ({lang})");
                        sb.AppendLine();
                        sb.AppendLine($"```{lang}");
                        sb.AppendLine(b.Text);
                        sb.AppendLine("```");
                        sb.AppendLine();
                        break;
                    case "note":
                        var heading = !string.IsNullOrEmpty(b.Tag) ? $"Note ({b.Tag})" : "Note";
                        sb.AppendLine($"## {heading}");
                        sb.AppendLine();
                        sb.AppendLine(b.Text);
                        sb.AppendLine();
                        break;
                }
            }
            return sb.ToString().TrimEnd() + "\n";
        }

        public static string RenderFile(string path, bool includeMetadata = true) => ParseFile(path).Render(includeMetadata);
    }
}
