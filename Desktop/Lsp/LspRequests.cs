using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Lsp
{
    /// <summary>
    /// Typed wrappers over <see cref="LspClientManager.SendRequestAsync"/>.
    ///
    /// The native bridge is deliberately one generic request/response channel, so
    /// every LSP feature is a method here rather than a new P/Invoke export: build
    /// the params object, await the raw result, hand it to the matching parser in
    /// LspModels.  Adding a feature needs no C++ change.
    ///
    /// Each method returns an empty result rather than throwing when the server has
    /// not advertised the capability, so callers can treat "unsupported" and
    /// "nothing found" the same way.
    /// </summary>
    public static class LspRequests
    {
        // ── Param builders ────────────────────────────────────────────────────

        private static JsonObject TextDocument(string uri) => new() { ["uri"] = uri };

        /// TextDocumentPositionParams, the shape shared by hover, definition,
        /// declaration, typeDefinition, implementation, completion and signatureHelp.
        private static JsonObject PositionParams(string uri, LspPosition position) => new()
        {
            ["textDocument"] = TextDocument(uri),
            ["position"]     = position.ToJson()
        };

        // ── Navigation ────────────────────────────────────────────────────────

        public static Task<List<LspLocation>> RequestDefinitionAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default) =>
            LocationsAsync(manager, languageId, "textDocument/definition",
                "definitionProvider", uri, position, cancellationToken);

        public static Task<List<LspLocation>> RequestDeclarationAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default) =>
            LocationsAsync(manager, languageId, "textDocument/declaration",
                "declarationProvider", uri, position, cancellationToken);

        public static Task<List<LspLocation>> RequestTypeDefinitionAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default) =>
            LocationsAsync(manager, languageId, "textDocument/typeDefinition",
                "typeDefinitionProvider", uri, position, cancellationToken);

        public static Task<List<LspLocation>> RequestImplementationAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default) =>
            LocationsAsync(manager, languageId, "textDocument/implementation",
                "implementationProvider", uri, position, cancellationToken);

        private static async Task<List<LspLocation>> LocationsAsync(
            LspClientManager manager, string languageId, string method,
            string capability, string uri, LspPosition position,
            CancellationToken cancellationToken)
        {
            if (!manager.SupportsCapability(languageId, capability))
                return new List<LspLocation>();

            var result = await manager.SendRequestAsync(
                languageId, method, PositionParams(uri, position),
                cancellationToken).ConfigureAwait(false);

            return LspLocation.ParseMany(result);
        }

        /// References, optionally including the declaration itself.
        public static async Task<List<LspLocation>> RequestReferencesAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, bool includeDeclaration = true,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "referencesProvider"))
                return new List<LspLocation>();

            var parameters = PositionParams(uri, position);
            parameters["context"] = new JsonObject { ["includeDeclaration"] = includeDeclaration };

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/references", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspLocation.ParseMany(result);
        }

        // ── Information ───────────────────────────────────────────────────────

        public static async Task<LspHoverResult?> RequestHoverAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "hoverProvider")) return null;

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/hover", PositionParams(uri, position),
                cancellationToken).ConfigureAwait(false);

            return LspHoverResult.Parse(result);
        }

        public static async Task<LspSignatureHelp?> RequestSignatureHelpAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "signatureHelpProvider")) return null;

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/signatureHelp", PositionParams(uri, position),
                cancellationToken).ConfigureAwait(false);

            return LspSignatureHelp.Parse(result);
        }

        // ── Completion ────────────────────────────────────────────────────────

        /// <param name="triggerCharacter">
        /// The character that opened the list, or null when the user asked explicitly.
        /// Servers use this to decide between member and identifier completions.
        /// </param>
        public static async Task<List<LspCompletionItem>> RequestCompletionAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, string? triggerCharacter = null,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "completionProvider"))
                return new List<LspCompletionItem>();

            var parameters = PositionParams(uri, position);
            parameters["context"] = new JsonObject
            {
                // 1 = Invoked, 2 = TriggerCharacter (LSP CompletionTriggerKind)
                ["triggerKind"] = string.IsNullOrEmpty(triggerCharacter) ? 1 : 2
            };
            if (!string.IsNullOrEmpty(triggerCharacter))
                parameters["context"]!["triggerCharacter"] = triggerCharacter;

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/completion", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspCompletionItem.ParseMany(result);
        }

        // ── Symbols ───────────────────────────────────────────────────────────

        /// Symbols in one document, for the editor's "@" symbol picker.
        public static async Task<List<LspSymbol>> RequestDocumentSymbolsAsync(
            this LspClientManager manager, string languageId, string uri,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "documentSymbolProvider"))
                return new List<LspSymbol>();

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/documentSymbol",
                new JsonObject { ["textDocument"] = TextDocument(uri) },
                cancellationToken).ConfigureAwait(false);

            // Nested DocumentSymbol results carry no URI of their own, so the
            // requested document is the fallback.
            return LspSymbol.ParseMany(result, uri);
        }

        /// Symbols across the workspace, for the palette's "#" symbol search.
        /// An empty query asks the server for everything it has, which some refuse.
        public static async Task<List<LspSymbol>> RequestWorkspaceSymbolsAsync(
            this LspClientManager manager, string languageId, string query,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "workspaceSymbolProvider"))
                return new List<LspSymbol>();

            var result = await manager.SendRequestAsync(
                languageId, "workspace/symbol",
                new JsonObject { ["query"] = query ?? "" },
                cancellationToken).ConfigureAwait(false);

            return LspSymbol.ParseMany(result);
        }

        // ── Editing ───────────────────────────────────────────────────────────

        /// <param name="tabSize">Spaces per indent level the server should assume.</param>
        /// <param name="insertSpaces">True to indent with spaces, false for tabs.</param>
        public static async Task<List<LspTextEdit>> RequestFormattingAsync(
            this LspClientManager manager, string languageId, string uri,
            int tabSize = 4, bool insertSpaces = true,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "documentFormattingProvider"))
                return new List<LspTextEdit>();

            var parameters = new JsonObject
            {
                ["textDocument"] = TextDocument(uri),
                ["options"] = new JsonObject
                {
                    ["tabSize"]      = tabSize,
                    ["insertSpaces"] = insertSpaces
                }
            };

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/formatting", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspTextEdit.ParseMany(result);
        }

        /// Format just the given range, for "format selection".
        public static async Task<List<LspTextEdit>> RequestRangeFormattingAsync(
            this LspClientManager manager, string languageId, string uri,
            LspRange range, int tabSize = 4, bool insertSpaces = true,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "documentRangeFormattingProvider"))
                return new List<LspTextEdit>();

            var parameters = new JsonObject
            {
                ["textDocument"] = TextDocument(uri),
                ["range"]        = range.ToJson(),
                ["options"] = new JsonObject
                {
                    ["tabSize"]      = tabSize,
                    ["insertSpaces"] = insertSpaces
                }
            };

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/rangeFormatting", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspTextEdit.ParseMany(result);
        }

        /// Edits for renaming the symbol at <paramref name="position"/>, possibly
        /// spanning several files.  Null when the server declines the rename.
        public static async Task<LspWorkspaceEdit?> RequestRenameAsync(
            this LspClientManager manager, string languageId, string uri,
            LspPosition position, string newName,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "renameProvider")) return null;
            if (string.IsNullOrWhiteSpace(newName)) return null;

            var parameters = PositionParams(uri, position);
            parameters["newName"] = newName;

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/rename", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspWorkspaceEdit.Parse(result);
        }

        /// Code actions offered for a range, optionally narrowed to certain kinds
        /// (for example "quickfix" alone, or "source.organizeImports").
        public static async Task<List<LspCodeAction>> RequestCodeActionsAsync(
            this LspClientManager manager, string languageId, string uri,
            LspRange range, IReadOnlyList<LspDiagnostic>? diagnostics = null,
            IReadOnlyList<string>? onlyKinds = null,
            CancellationToken cancellationToken = default)
        {
            if (!manager.SupportsCapability(languageId, "codeActionProvider"))
                return new List<LspCodeAction>();

            // The server needs the diagnostics in scope to offer fixes for them.
            var diagnosticsArray = new JsonArray();
            if (diagnostics != null)
            {
                foreach (var d in diagnostics)
                {
                    diagnosticsArray.Add(new JsonObject
                    {
                        ["range"] = new LspRange(
                            new LspPosition(d.StartLine, d.StartCharacter),
                            new LspPosition(d.EndLine, d.EndCharacter)).ToJson(),
                        ["severity"] = (int)d.Severity,
                        ["message"]  = d.Message,
                        ["source"]   = d.Source
                    });
                }
            }

            var context = new JsonObject { ["diagnostics"] = diagnosticsArray };
            if (onlyKinds is { Count: > 0 })
            {
                var kinds = new JsonArray();
                foreach (string kind in onlyKinds) kinds.Add(kind);
                context["only"] = kinds;
            }

            var parameters = new JsonObject
            {
                ["textDocument"] = TextDocument(uri),
                ["range"]        = range.ToJson(),
                ["context"]      = context
            };

            var result = await manager.SendRequestAsync(
                languageId, "textDocument/codeAction", parameters,
                cancellationToken).ConfigureAwait(false);

            return LspCodeAction.ParseMany(result);
        }

        /// Run a code action that carries a command instead of its own edit.  The
        /// server applies the change itself and pushes it back as a notification.
        public static async Task<bool> ExecuteCommandAsync(
            this LspClientManager manager, string languageId, string command,
            JsonArray? arguments = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;

            var parameters = new JsonObject { ["command"] = command };
            if (arguments != null) parameters["arguments"] = arguments.DeepClone();

            try
            {
                await manager.SendRequestAsync(
                    languageId, "workspace/executeCommand", parameters,
                    cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (LspClientManager.LspRequestException)
            {
                return false;
            }
        }
    }
}
