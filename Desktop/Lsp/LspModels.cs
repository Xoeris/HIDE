using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;

namespace HIDE.Lsp
{
    // ─────────────────────────────────────────────────────────────────────────
    // Typed views over LSP 3.17 result payloads.
    //
    // The native bridge hands back raw JSON (see LspClientManager.SendRequestAsync),
    // so every shape a server may legally return is parsed here rather than in C++.
    // Positions follow the LSP convention already used by LspDiagnostic: 0-based
    // line, 0-based UTF-16 code unit character.
    //
    // Each Parse method is deliberately forgiving.  Real servers differ on which of
    // the permitted shapes they send (definition alone may answer with a single
    // Location, an array of them, or LocationLinks), and a malformed payload should
    // degrade to "no result" rather than throw into a UI handler.
    // ─────────────────────────────────────────────────────────────────────────

    public readonly struct LspPosition
    {
        public int Line      { get; }
        public int Character  { get; }

        public LspPosition(int line, int character) { Line = line; Character = character; }

        public JsonObject ToJson() => new() { ["line"] = Line, ["character"] = Character };

        public static LspPosition Parse(JsonNode? node) => node is null
            ? default
            : new LspPosition(IntOf(node["line"]), IntOf(node["character"]));

        internal static int IntOf(JsonNode? n)
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<int>(out int i)) return i;
                if (v.TryGetValue<double>(out double d)) return (int)Math.Round(d);
            }
            return 0;
        }

        public override string ToString() => $"{Line + 1}:{Character + 1}";
    }

    public readonly struct LspRange
    {
        public LspPosition Start { get; }
        public LspPosition End   { get; }

        public LspRange(LspPosition start, LspPosition end) { Start = start; End = end; }

        public JsonObject ToJson() => new() { ["start"] = Start.ToJson(), ["end"] = End.ToJson() };

        public static LspRange Parse(JsonNode? node) => node is null
            ? default
            : new LspRange(LspPosition.Parse(node["start"]), LspPosition.Parse(node["end"]));
    }

    public sealed class LspLocation
    {
        public string   Uri   { get; init; } = "";
        public LspRange Range { get; init; }

        /// Accepts a Location or a LocationLink (which names the range differently).
        public static LspLocation? Parse(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;

            string? uri = StringOf(obj["uri"]) ?? StringOf(obj["targetUri"]);
            if (string.IsNullOrEmpty(uri)) return null;

            JsonNode? range = obj["range"]
                           ?? obj["targetSelectionRange"]
                           ?? obj["targetRange"];

            return new LspLocation { Uri = uri!, Range = LspRange.Parse(range) };
        }

        /// Definition, declaration, typeDefinition, implementation and references
        /// may each answer with a single object, an array, or null.
        public static List<LspLocation> ParseMany(JsonNode? node)
        {
            var list = new List<LspLocation>();
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var loc = Parse(item);
                    if (loc != null) list.Add(loc);
                }
            }
            else
            {
                var loc = Parse(node);
                if (loc != null) list.Add(loc);
            }
            return list;
        }

        internal static string? StringOf(JsonNode? n) =>
            n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    public sealed class LspTextEdit
    {
        public LspRange Range   { get; init; }
        public string   NewText { get; init; } = "";

        public static LspTextEdit? Parse(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;
            // An AnnotatedTextEdit or InsertReplaceEdit carries the range under a
            // different name; prefer the replace range when both are offered.
            JsonNode? range = obj["range"] ?? obj["replace"] ?? obj["insert"];
            if (range == null) return null;
            return new LspTextEdit
            {
                Range   = LspRange.Parse(range),
                NewText = LspLocation.StringOf(obj["newText"]) ?? ""
            };
        }

        public static List<LspTextEdit> ParseMany(JsonNode? node)
        {
            var list = new List<LspTextEdit>();
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var edit = Parse(item);
                    if (edit != null) list.Add(edit);
                }
            }
            return list;
        }
    }

    /// Edits grouped by document URI, from a rename or code action.
    public sealed class LspWorkspaceEdit
    {
        public Dictionary<string, List<LspTextEdit>> Changes { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public int FileCount => Changes.Count;
        public int EditCount
        {
            get { int n = 0; foreach (var v in Changes.Values) n += v.Count; return n; }
        }

        /// Handles both the legacy "changes" map and the newer "documentChanges"
        /// array.  Servers pick one based on the client capability we declared, but
        /// several send documentChanges regardless.
        public static LspWorkspaceEdit? Parse(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;
            var result = new LspWorkspaceEdit();

            if (obj["changes"] is JsonObject changes)
            {
                foreach (var kvp in changes)
                {
                    var edits = LspTextEdit.ParseMany(kvp.Value);
                    if (edits.Count > 0) result.Add(kvp.Key, edits);
                }
            }

            if (obj["documentChanges"] is JsonArray docChanges)
            {
                foreach (var entry in docChanges)
                {
                    if (entry is not JsonObject change) continue;
                    // Skip create/rename/delete file operations: applying those is a
                    // separate concern from editing open buffers.
                    if (LspLocation.StringOf(change["kind"]) != null) continue;

                    string? uri = LspLocation.StringOf(change["textDocument"]?["uri"]);
                    if (string.IsNullOrEmpty(uri)) continue;

                    var edits = LspTextEdit.ParseMany(change["edits"]);
                    if (edits.Count > 0) result.Add(uri!, edits);
                }
            }

            return result.Changes.Count > 0 ? result : null;
        }

        private void Add(string uri, List<LspTextEdit> edits)
        {
            if (Changes.TryGetValue(uri, out var existing)) existing.AddRange(edits);
            else Changes[uri] = edits;
        }
    }

    public sealed class LspHoverResult
    {
        /// Flattened hover text.  Markdown fences are preserved so a renderer can
        /// still distinguish code from prose.
        public string    Contents { get; init; } = "";
        public LspRange? Range    { get; init; }

        public bool IsEmpty => string.IsNullOrWhiteSpace(Contents);

        public static LspHoverResult? Parse(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;

            var sb = new StringBuilder();
            AppendContents(obj["contents"], sb);
            string text = sb.ToString().Trim();
            if (text.Length == 0) return null;

            return new LspHoverResult
            {
                Contents = text,
                Range    = obj["range"] != null ? LspRange.Parse(obj["range"]) : null
            };
        }

        // "contents" is one of: MarkupContent {kind,value}, MarkedString (a bare
        // string or {language,value}), or an array of MarkedString.
        private static void AppendContents(JsonNode? contents, StringBuilder sb)
        {
            switch (contents)
            {
                case null:
                    return;

                case JsonArray arr:
                    foreach (var item in arr)
                    {
                        int before = sb.Length;
                        AppendContents(item, sb);
                        if (sb.Length > before) sb.AppendLine();
                    }
                    return;

                case JsonObject obj:
                {
                    string value = LspLocation.StringOf(obj["value"]) ?? "";
                    if (value.Length == 0) return;

                    // A MarkedString with a language is a code block; wrap it so the
                    // renderer shows it as code rather than running prose.
                    string? language = LspLocation.StringOf(obj["language"]);
                    if (!string.IsNullOrEmpty(language))
                        sb.Append("```").Append(language).AppendLine()
                          .AppendLine(value).AppendLine("```");
                    else
                        sb.AppendLine(value);
                    return;
                }

                default:
                    if (LspLocation.StringOf(contents) is string plain && plain.Length > 0)
                        sb.AppendLine(plain);
                    return;
            }
        }
    }

    /// Subset of LSP CompletionItemKind, kept for icon selection.
    public enum LspCompletionItemKind
    {
        Text = 1, Method = 2, Function = 3, Constructor = 4, Field = 5,
        Variable = 6, Class = 7, Interface = 8, Module = 9, Property = 10,
        Unit = 11, Value = 12, Enum = 13, Keyword = 14, Snippet = 15,
        Color = 16, File = 17, Reference = 18, Folder = 19, EnumMember = 20,
        Constant = 21, Struct = 22, Event = 23, Operator = 24, TypeParameter = 25
    }

    public sealed class LspCompletionItem
    {
        public string                Label         { get; init; } = "";
        public LspCompletionItemKind Kind          { get; init; } = LspCompletionItemKind.Text;
        public string                Detail        { get; init; } = "";
        public string                Documentation { get; init; } = "";
        public string                SortText      { get; init; } = "";
        public string                FilterText    { get; init; } = "";
        public string                InsertText    { get; init; } = "";
        public LspTextEdit?          TextEdit      { get; init; }

        /// What to match the user's typing against.
        public string MatchText => FilterText.Length > 0 ? FilterText : Label;

        public static List<LspCompletionItem> ParseMany(JsonNode? node)
        {
            var list = new List<LspCompletionItem>();

            // A CompletionList wraps the array; a server may also return the array
            // directly.
            JsonNode? items = node is JsonObject obj ? obj["items"] : node;
            if (items is not JsonArray arr) return list;

            foreach (var item in arr)
            {
                if (item is not JsonObject o) continue;
                string label = LspLocation.StringOf(o["label"]) ?? "";
                if (label.Length == 0) continue;

                list.Add(new LspCompletionItem
                {
                    Label         = label,
                    Kind          = ParseKind(o["kind"]),
                    Detail        = LspLocation.StringOf(o["detail"]) ?? "",
                    Documentation = ParseDocumentation(o["documentation"]),
                    SortText      = LspLocation.StringOf(o["sortText"]) ?? "",
                    FilterText    = LspLocation.StringOf(o["filterText"]) ?? "",
                    InsertText    = LspLocation.StringOf(o["insertText"]) ?? label,
                    TextEdit      = LspTextEdit.Parse(o["textEdit"])
                });
            }
            return list;
        }

        private static LspCompletionItemKind ParseKind(JsonNode? node)
        {
            int k = LspPosition.IntOf(node);
            return k is >= 1 and <= 25 ? (LspCompletionItemKind)k : LspCompletionItemKind.Text;
        }

        /// "documentation" is either a plain string or a MarkupContent.
        internal static string ParseDocumentation(JsonNode? node) => node switch
        {
            null           => "",
            JsonObject obj => LspLocation.StringOf(obj["value"]) ?? "",
            _              => LspLocation.StringOf(node) ?? ""
        };
    }

    public sealed class LspParameterInformation
    {
        public string Label         { get; init; } = "";
        public string Documentation { get; init; } = "";
    }

    public sealed class LspSignature
    {
        public string Label                              { get; init; } = "";
        public string Documentation                      { get; init; } = "";
        public List<LspParameterInformation> Parameters   { get; init; } = new();
    }

    public sealed class LspSignatureHelp
    {
        public List<LspSignature> Signatures      { get; init; } = new();
        public int                ActiveSignature { get; init; }
        public int                ActiveParameter { get; init; }

        public LspSignature? Active =>
            ActiveSignature >= 0 && ActiveSignature < Signatures.Count
                ? Signatures[ActiveSignature]
                : (Signatures.Count > 0 ? Signatures[0] : null);

        public static LspSignatureHelp? Parse(JsonNode? node)
        {
            if (node is not JsonObject obj) return null;
            if (obj["signatures"] is not JsonArray arr || arr.Count == 0) return null;

            var signatures = new List<LspSignature>();
            foreach (var s in arr)
            {
                if (s is not JsonObject so) continue;
                var parameters = new List<LspParameterInformation>();
                if (so["parameters"] is JsonArray pArr)
                {
                    foreach (var p in pArr)
                    {
                        if (p is not JsonObject po) continue;
                        // A parameter label may be a string or an offset pair; only
                        // the string form is renderable on its own.
                        parameters.Add(new LspParameterInformation
                        {
                            Label         = LspLocation.StringOf(po["label"]) ?? "",
                            Documentation = LspCompletionItem.ParseDocumentation(po["documentation"])
                        });
                    }
                }
                signatures.Add(new LspSignature
                {
                    Label         = LspLocation.StringOf(so["label"]) ?? "",
                    Documentation = LspCompletionItem.ParseDocumentation(so["documentation"]),
                    Parameters    = parameters
                });
            }
            if (signatures.Count == 0) return null;

            return new LspSignatureHelp
            {
                Signatures      = signatures,
                ActiveSignature = LspPosition.IntOf(obj["activeSignature"]),
                ActiveParameter = LspPosition.IntOf(obj["activeParameter"])
            };
        }
    }

    /// Subset of LSP SymbolKind, kept for icon selection and grouping.
    public enum LspSymbolKind
    {
        File = 1, Module = 2, Namespace = 3, Package = 4, Class = 5,
        Method = 6, Property = 7, Field = 8, Constructor = 9, Enum = 10,
        Interface = 11, Function = 12, Variable = 13, Constant = 14, String = 15,
        Number = 16, Boolean = 17, Array = 18, Object = 19, Key = 20,
        Null = 21, EnumMember = 22, Struct = 23, Event = 24, Operator = 25,
        TypeParameter = 26
    }

    public sealed class LspSymbol
    {
        public string        Name          { get; init; } = "";
        public LspSymbolKind Kind          { get; init; } = LspSymbolKind.Variable;
        public string        ContainerName { get; init; } = "";
        public string        Uri           { get; init; } = "";
        public LspRange      Range         { get; init; }

        /// documentSymbol answers with a flat SymbolInformation[] or a nested
        /// DocumentSymbol[]; workspace/symbol always uses the flat form.  Nested
        /// results are flattened, with the parent recorded as the container.
        public static List<LspSymbol> ParseMany(JsonNode? node, string fallbackUri = "")
        {
            var list = new List<LspSymbol>();
            if (node is not JsonArray arr) return list;
            foreach (var item in arr) Flatten(item, fallbackUri, "", list);
            return list;
        }

        private static void Flatten(
            JsonNode? node, string fallbackUri, string container, List<LspSymbol> into)
        {
            if (node is not JsonObject obj) return;

            string name = LspLocation.StringOf(obj["name"]) ?? "";
            if (name.Length == 0) return;

            // SymbolInformation carries "location"; DocumentSymbol carries
            // "selectionRange"/"range" and belongs to the requested document.
            string uri;
            LspRange range;
            if (obj["location"] is JsonObject location)
            {
                uri   = LspLocation.StringOf(location["uri"]) ?? fallbackUri;
                range = LspRange.Parse(location["range"]);
            }
            else
            {
                uri   = fallbackUri;
                range = LspRange.Parse(obj["selectionRange"] ?? obj["range"]);
            }

            int kind = LspPosition.IntOf(obj["kind"]);
            into.Add(new LspSymbol
            {
                Name          = name,
                Kind          = kind is >= 1 and <= 26 ? (LspSymbolKind)kind : LspSymbolKind.Variable,
                ContainerName = LspLocation.StringOf(obj["containerName"]) ?? container,
                Uri           = uri,
                Range         = range
            });

            if (obj["children"] is JsonArray children)
                foreach (var child in children) Flatten(child, fallbackUri, name, into);
        }
    }

    public sealed class LspCodeAction
    {
        public string            Title   { get; init; } = "";
        public string            Kind    { get; init; } = "";
        public bool              IsPreferred { get; init; }
        public LspWorkspaceEdit? Edit    { get; init; }

        /// Set when the action runs server-side via workspace/executeCommand
        /// instead of carrying its own edit.
        public string?     CommandId   { get; init; }
        public JsonArray?  CommandArgs { get; init; }

        public bool HasEdit => Edit != null;

        /// The result mixes Command and CodeAction objects; a Command has no "edit".
        public static List<LspCodeAction> ParseMany(JsonNode? node)
        {
            var list = new List<LspCodeAction>();
            if (node is not JsonArray arr) return list;

            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                string title = LspLocation.StringOf(obj["title"]) ?? "";
                if (title.Length == 0) continue;

                // A bare Command puts its id in "command"; a CodeAction nests a
                // Command object under the same name.
                string? commandId;
                JsonArray? commandArgs;
                if (obj["command"] is JsonObject nested)
                {
                    commandId   = LspLocation.StringOf(nested["command"]);
                    commandArgs = nested["arguments"] as JsonArray;
                }
                else
                {
                    commandId   = LspLocation.StringOf(obj["command"]);
                    commandArgs = obj["arguments"] as JsonArray;
                }

                list.Add(new LspCodeAction
                {
                    Title       = title,
                    Kind        = LspLocation.StringOf(obj["kind"]) ?? "",
                    IsPreferred = obj["isPreferred"] is JsonValue pv &&
                                  pv.TryGetValue<bool>(out bool p) && p,
                    Edit        = LspWorkspaceEdit.Parse(obj["edit"]),
                    CommandId   = commandId,
                    CommandArgs = commandArgs?.DeepClone() as JsonArray
                });
            }
            return list;
        }
    }
}
