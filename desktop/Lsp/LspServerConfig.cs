using System;
using System.Collections.Generic;
using System.IO;

namespace HIDE.Lsp
{
    // ─────────────────────────────────────────────────────────────────────────
    // LspServerConfig
    //
    // Describes how to launch a single language server.  All fields are
    // mandatory except Args (which may be empty).
    //
    // Convention: LanguageId matches the LSP "languageId" string used in
    // textDocument/didOpen (e.g. "cpp", "python", "csharp").
    // ─────────────────────────────────────────────────────────────────────────
    public sealed class LspServerConfig
    {
        public string LanguageId   { get; }   // e.g. "cpp"
        public string ServerPath   { get; }   // full path to the server binary
        public string Args         { get; }   // additional CLI args (may be "")
        public string? InitializationOptions { get; }   // JSON sent as initializationOptions, or null
        public uint StartupTimeoutMs { get; }            // how long "initialize" may take before the start counts as failed
        public IReadOnlyDictionary<string, string>? Environment { get; }   // variables set for the server process, or null
        public IReadOnlyList<string>? PathPrepend { get; }                 // folders put in front of the server's PATH, or null

        public const uint DefaultStartupTimeoutMs = 30000;

        public LspServerConfig(string languageId, string serverPath, string args = "", string? initializationOptions = null,
                               uint startupTimeoutMs = DefaultStartupTimeoutMs,
                               IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? pathPrepend = null)
        {
            StartupTimeoutMs = startupTimeoutMs;
            Environment = environment;
            PathPrepend = pathPrepend;
            LanguageId = languageId ?? throw new ArgumentNullException(nameof(languageId));
            ServerPath = serverPath ?? throw new ArgumentNullException(nameof(serverPath));
            Args       = args ?? string.Empty;
            InitializationOptions = initializationOptions;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // LspServerRegistry
    //
    // Resolves a file extension / languageId to an LspServerConfig by probing
    // well-known install locations on the PATH or in common install dirs.
    //
    // Design decisions:
    //   • No bundling of language servers — user must install them.
    //   • No configuration file yet; locations are hard-coded probe lists that
    //     cover the most common install paths for each server.  A JSON config
    //     layer can be added on top later.
    //   • Thread-safe: all state is immutable after construction.
    //   • "Language ID" used here matches the canonical LSP languageId strings
    //     so no mapping is needed between detection and server selection.
    // ─────────────────────────────────────────────────────────────────────────
    public sealed class LspServerRegistry
    {
        // Singleton for convenience; nothing prevents constructing multiple
        // instances (e.g. in tests).
        private static readonly Lazy<LspServerRegistry> _instance =
            new(() => new LspServerRegistry());
        public static LspServerRegistry Instance => _instance.Value;

        // Map: languageId → ordered list of candidate binary paths to probe.
        // First existing path wins.
        private static readonly Dictionary<string, string[]> CandidateBinaries =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // ── C / C++ — clangd ────────────────────────────────────────────
            ["cpp"] = new[]
            {
                "clangd",                                           // on PATH
                @"C:\Program Files\LLVM\bin\clangd.exe",
                @"C:\Program Files (x86)\LLVM\bin\clangd.exe",
                @"C:\msys64\usr\bin\clangd.exe",
                @"C:\msys64\mingw64\bin\clangd.exe",
            },
            ["c"] = new[]
            {
                "clangd",
                @"C:\Program Files\LLVM\bin\clangd.exe",
                @"C:\Program Files (x86)\LLVM\bin\clangd.exe",
            },

            // ── C# — csharp-ls (dotnet tool) or OmniSharp ───────────────────
            ["csharp"] = new[]
            {
                "csharp-ls",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @".dotnet\tools\csharp-ls.exe"),
                // OmniSharp standalone executable from a global tool install
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @".dotnet\tools\OmniSharp.exe"),
                @"C:\OmniSharp\OmniSharp.exe",
            },

            // ── Python — pylsp / pyright / jedi-language-server ─────────────
            ["python"] = new[]
            {
                "pylsp",
                "python-language-server",
                "pyright-langserver",
                "jedi-language-server",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @"AppData\Roaming\Python\Scripts\pylsp.exe"),
            },

            // ── Java — Eclipse JDT LS (jdtls) ────────────────────────────────
            ["java"] = new[]
            {
                "jdtls",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @".jdtls\bin\jdtls"),
            },

            // ── Rust — rust-analyzer ─────────────────────────────────────────
            ["rust"] = new[]
            {
                "rust-analyzer",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @".cargo\bin\rust-analyzer.exe"),
            },

            // ── Go — gopls ──────────────────────────────────────────────────
            ["go"] = new[]
            {
                "gopls",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @"go\bin\gopls.exe"),
            },

            // ── TypeScript / JavaScript — typescript-language-server ─────────
            ["typescript"] = new[]
            {
                "typescript-language-server",
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"npm\typescript-language-server.cmd"),
            },
            ["javascript"] = new[]
            {
                "typescript-language-server",
            },

            // ── HTML — vscode-html-language-server ───────────────────────────
            ["html"] = new[]
            {
                "vscode-html-language-server",
            },

            // ── CSS ──────────────────────────────────────────────────────────
            ["css"] = new[]
            {
                "vscode-css-language-server",
            },

            // ── JSON ─────────────────────────────────────────────────────────
            ["json"] = new[]
            {
                "vscode-json-language-server",
            },

            // ── YAML ─────────────────────────────────────────────────────────
            ["yaml"] = new[]
            {
                "yaml-language-server",
            },

            // ── PHP — intelephense (npm i -g intelephense; not bundled, its licence forbids redistribution)
            ["php"] = new[]
            {
                "intelephense",
            },

            // ── Markdown ─────────────────────────────────────────────────────
            ["markdown"] = new[]
            {
                "marksman",
            },
        };

        // Additional CLI args per server binary name (basename).
        private static readonly Dictionary<string, string> DefaultArgs =
            new(StringComparer.OrdinalIgnoreCase)
        {
            ["clangd"]                        = "--log=error --clang-tidy",
            ["pylsp"]                         = "",
            ["typescript-language-server"]    = "--stdio",
            ["vscode-html-language-server"]   = "--stdio",
            ["vscode-css-language-server"]    = "--stdio",
            ["vscode-json-language-server"]   = "--stdio",
            ["yaml-language-server"]          = "--stdio",
            ["intelephense"]                  = "--stdio",
        };

        // Cached resolved configs (null = no server found for that languageId).
        private readonly Dictionary<string, LspServerConfig?> _cache = new();
        private readonly object _cacheLock = new();

        // Explicit registrations, which win over probing.  The probe lists below
        // cover common installs only, so a server in a non-standard location would
        // otherwise be unreachable no matter that the user has it installed.
        private readonly Dictionary<string, LspServerConfig> _registered =
            new(StringComparer.OrdinalIgnoreCase);

        // ── Public API ───────────────────────────────────────────────────────

        /// <summary>
        /// Point a language at a specific server binary, overriding the probe list.
        /// Replaces any previous registration or cached probe result for that language.
        /// </summary>
        public void Register(LspServerConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            lock (_cacheLock)
            {
                _registered[config.LanguageId] = config;
                _cache.Remove(config.LanguageId);
            }
        }

        /// Drop a registration so the language falls back to probing again.
        public void Unregister(string languageId)
        {
            if (string.IsNullOrWhiteSpace(languageId)) return;
            lock (_cacheLock)
            {
                _registered.Remove(languageId);
                _cache.Remove(languageId);
            }
        }

        /// Forget every probe result, so a server installed while HIDE was running
        /// is picked up without a restart.
        public void InvalidateCache()
        {
            lock (_cacheLock) { _cache.Clear(); }
        }

        /// Try to find an installed language server for the given LSP languageId.
        /// Returns null if no server is found.
        public LspServerConfig? Resolve(string languageId)
        {
            if (string.IsNullOrWhiteSpace(languageId)) return null;

            lock (_cacheLock)
            {
                if (_registered.TryGetValue(languageId, out var registered)) return registered;
                if (_cache.TryGetValue(languageId, out var cached)) return cached;
                var config = Bundled.Value.GetValueOrDefault(languageId) ?? Probe(languageId);
                _cache[languageId] = config;
                return config;
            }
        }

        // ── Bundled servers ──────────────────────────────────────────────────
        // LanguageServers\manifest.json next to the app (written by tools/fetch_language_servers.py):
        // { "servers": { "<languageId>": { "command": "rel/path", "args": [...], "initializationOptions": {...} } } }.
        // Paths are relative to the manifest; "${root}" in initializationOptions is the LanguageServers folder.
        private static readonly Lazy<Dictionary<string, LspServerConfig>> Bundled = new(LoadBundled);

        public static string BundledRoot { get; } = Path.Combine(AppContext.BaseDirectory, "LanguageServers");

        private static Dictionary<string, LspServerConfig> LoadBundled()
        {
            var result = new Dictionary<string, LspServerConfig>(StringComparer.OrdinalIgnoreCase);
            string manifest = Path.Combine(BundledRoot, "manifest.json");
            if (!File.Exists(manifest)) return result;
            try
            {
                var servers = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))?["servers"]?.AsObject();
                if (servers == null) return result;
                string rootForJson = BundledRoot.Replace('\\', '/');
                foreach (var (languageId, node) in servers)
                {
                    string? command = node?["command"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(command)) continue;
                    string commandPath = Path.GetFullPath(Path.Combine(BundledRoot, command));
                    if (!File.Exists(commandPath)) continue;

                    var args = new List<string>();
                    foreach (var a in node!["args"]?.AsArray() ?? new System.Text.Json.Nodes.JsonArray())
                    {
                        string arg = (a?.GetValue<string>() ?? "").Replace("${root}", BundledRoot);
                        string asPath = Path.Combine(BundledRoot, arg);
                        if (!arg.StartsWith('-') && arg.Contains('/') && File.Exists(asPath)) arg = Path.GetFullPath(asPath);
                        args.Add(QuoteArg(arg));
                    }
                    string? init = node["initializationOptions"]?.ToJsonString().Replace("${root}", rootForJson);
                    uint timeout = node["startupTimeoutMs"]?.GetValue<uint>() ?? LspServerConfig.DefaultStartupTimeoutMs;
                    // "env": {NAME: value} and "path": [folders to put first on PATH], e.g. the bundled Go toolchain for gopls.
                    string BundledValue(string v) => v.Contains("${root}")
                        ? Path.GetFullPath(v.Replace("${root}", BundledRoot))
                        : v;
                    Dictionary<string, string>? env = null;
                    foreach (var (name, value) in node["env"]?.AsObject() ?? new System.Text.Json.Nodes.JsonObject())
                        (env ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[name] = BundledValue(value?.GetValue<string>() ?? "");
                    List<string>? path = null;
                    foreach (var dir in node["path"]?.AsArray() ?? new System.Text.Json.Nodes.JsonArray())
                        (path ??= new List<string>()).Add(Path.GetFullPath(Path.Combine(BundledRoot, dir?.GetValue<string>() ?? "")));
                    result[languageId] = new LspServerConfig(languageId, commandPath, string.Join(" ", args), init, timeout, env, path);
                }
            }
            catch { /* a broken manifest only means falling back to installed servers */ }
            return result;
        }

        private static string QuoteArg(string arg) =>
            arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

        /// <summary>What to tell the user when no bundled or installed server exists for a language.</summary>
        public static string InstallHint(string languageId) => languageId.ToLowerInvariant() switch
        {
            "go" => "Install Go (https://go.dev/dl), then run: go install golang.org/x/tools/gopls@latest",
            "java" => "Install a JDK 17+ and the Eclipse JDT Language Server (jdtls), and put jdtls on PATH.",
            "csharp" => "Install the .NET SDK, then run: dotnet tool install --global csharp-ls",
            "php" => "Install Node.js, then run: npm install --global intelephense",
            _ => "Install a language server for it, put it on PATH, and reopen the file.",
        };

        private static LspServerConfig? Probe(string languageId)
        {
            if (!CandidateBinaries.TryGetValue(languageId, out var candidates))
                return null;

            foreach (var candidate in candidates)
            {
                string? resolved = ResolveCandidate(candidate);
                if (resolved == null) continue;

                string args = "";
                string baseName = Path.GetFileNameWithoutExtension(resolved);
                DefaultArgs.TryGetValue(baseName, out args!);

                return new LspServerConfig(languageId, resolved, args ?? "", InitializationOptionsFor(baseName, resolved));
            }
            return null;
        }

        // typescript-language-server only looks for TypeScript in the workspace's node_modules. For a folder without
        // one, point it at the TypeScript that npm installed next to the server (npm i -g typescript) as a fallback;
        // a workspace's own TypeScript still wins.
        private static string? InitializationOptionsFor(string serverBaseName, string serverPath)
        {
            if (!serverBaseName.Equals("typescript-language-server", StringComparison.OrdinalIgnoreCase)) return null;
            string? binDir = Path.GetDirectoryName(serverPath);
            if (binDir == null) return null;
            foreach (string candidate in new[]
            {
                Path.Combine(binDir, "node_modules", "typescript", "lib", "tsserver.js"),          // Windows npm layout
                Path.Combine(binDir, "..", "lib", "node_modules", "typescript", "lib", "tsserver.js"), // Unix npm layout
            })
            {
                if (!File.Exists(candidate)) continue;
                string json = System.Text.Json.JsonSerializer.Serialize(Path.GetFullPath(candidate));
                return "{\"tsserver\":{\"fallbackPath\":" + json + "}}";
            }
            return null;
        }

        // Resolve a candidate string:
        //   • If it's an absolute path and the file exists, return it.
        //   • Otherwise try to find it on PATH using the shell "where" command equivalent.
        private static string? ResolveCandidate(string candidate)
        {
            // Absolute path — simple existence check
            if (Path.IsPathRooted(candidate))
            {
                if (File.Exists(candidate)) return candidate;
                // Try with .exe extension if missing on Windows
                string withExe = candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? candidate
                    : candidate + ".exe";
                return File.Exists(withExe) ? withExe : null;
            }

            // Relative/bare name — search PATH. On Windows only .exe/.cmd/.bat can be started, so try those
            // first: npm puts an extension-less bash script next to its .cmd wrapper, and picking that makes
            // CreateProcess fail.
            string[] extensions = OperatingSystem.IsWindows() && !Path.HasExtension(candidate)
                ? new[] { ".exe", ".cmd", ".bat" }
                : new[] { "" };
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string ext in extensions)
                {
                    string full = Path.Combine(dir.Trim(), candidate + ext);
                    if (File.Exists(full)) return full;
                }
            }
            return null;
        }
    }
}
