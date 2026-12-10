using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Locates the pieces needed to run Xalme on the IDE host machine:
    /// the Python interpreter, the bridge worker script, and the native
    /// Xalme-XE engine package (xalme_xe) from the Xalme repository.
    ///
    /// Discovery order per asset:
    ///   1. Explicit environment override (XALME_PYTHON / XALME_ENGINE_PATH / XALME_HOME)
    ///   2. Deployed layout (next to the IDE executable)
    ///   3. Xoeris applications layout (walking up parent directories to find
    ///      a sibling "Xalme" application folder, i.e.
    ///      .../applications/&lt;any&gt;/  containing  ../Xalme/engine/xalme_xe)
    /// </summary>
    public static class XalmePaths
    {
        private const int MaxWalkUp = 12;

        /// <summary>
        /// Built-in fallback location of the Xalme-XE engine used when
        /// auto-discovery finds nothing. Can be overridden via XALME_ENGINE_PATH.
        /// </summary>
        public static readonly string DefaultEngineRoot =
            @"D:\Home\Projects\Users\Acelbyte\Categories\Programmings\projects\applications\Xalme\engine";

        public static string? FindPythonExe()
        {
            var env = Environment.GetEnvironmentVariable("XALME_PYTHON");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
                return env;

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (dir.Contains("%", StringComparison.Ordinal)) continue; // unexpanded env var
                foreach (var name in new[] { "python.exe", "python3.exe" })
                {
                    try
                    {
                        var candidate = Path.Combine(dir, name);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { /* malformed PATH entry */ }
                }
            }

            return null; // caller falls back to plain "python"
        }

        public static string? FindWorkerScript()
        {
            var overrides = new[]
            {
                Environment.GetEnvironmentVariable("XALME_WORKER_SCRIPT")
            };

            foreach (var o in overrides)
            {
                if (!string.IsNullOrWhiteSpace(o) && File.Exists(o)) return o;
            }

            var bases = CandidateBaseDirectories();
            foreach (var baseDir in bases)
            {
                // Deployed: <exe>/Xalme/xalme_worker.py
                var deployed = Path.Combine(baseDir, "Xalme", "xalme_worker.py");
                if (File.Exists(deployed)) return deployed;

                // Dev fallback: walk up to find intern/ai-assistant/backend/xalme/python/
                foreach (var dir in WalkUp(baseDir))
                {
                    var dev = Path.Combine(dir,
                        "intern", "ai-assistant", "backend", "xalme", "python", "xalme_worker.py");
                    if (File.Exists(dev)) return dev;
                }
            }

            return null;
        }

        public static string? FindEngineRoot()
        {
            var env = Environment.GetEnvironmentVariable("XALME_ENGINE_PATH");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(Path.Combine(env, "xalme_xe")))
                return env;

            var home = Environment.GetEnvironmentVariable("XALME_HOME");
            if (!string.IsNullOrWhiteSpace(home))
            {
                var viaHome = Path.Combine(home, "engine");
                if (Directory.Exists(Path.Combine(viaHome, "xalme_xe"))) return viaHome;
            }

            // Hardcoded default (per project setup) - checked before auto-discovery.
            if (Directory.Exists(Path.Combine(DefaultEngineRoot, "xalme_xe")))
                return DefaultEngineRoot;

            foreach (var baseDir in CandidateBaseDirectories())
            {
                // Deployed alongside app: <exe>/engine/xalme_xe
                var local = Path.Combine(baseDir, "engine");
                if (Directory.Exists(Path.Combine(local, "xalme_xe"))) return local;

                // Source layout: sibling Xalme application -> <up>/Xalme/engine
                foreach (var dir in WalkUp(baseDir))
                {
                    var candidate = Path.Combine(dir, "Xalme", "engine");
                    if (Directory.Exists(Path.Combine(candidate, "xalme_xe"))) return candidate;
                }
            }

            return null;
        }

        public static string? FindModelsDir()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models");
        }

        public static string? FindModelsDirPreferCli()
        {
            var cliModels = Path.Combine(DefaultEngineRoot, "..", "cli", "xalme_cli", "models");
            try
            {
                var full = Path.GetFullPath(cliModels);
                if (Directory.Exists(full)) return full;
            }
            catch { }
            return FindModelsDir();
        }

        /// <summary>"xcu.exe" on Windows, "xcu" on Linux and macOS.</summary>
        public static string XcuFileName => OperatingSystem.IsWindows() ? "xcu.exe" : "xcu";

        /// <summary>
        /// Finds an xcu this machine can actually run. A copy built for another OS (for example the Windows xcu.exe
        /// that an older Linux package shipped) is skipped rather than returned, since starting it only fails with
        /// "Exec format error".
        /// </summary>
        public static string? FindXcuBinary()
        {
            foreach (var cand in XcuCandidates())
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(cand)) continue;
                    var full = Path.GetFullPath(cand);
                    if (File.Exists(full) && IsRunnableHere(full)) return full;
                }
                catch { /* malformed path */ }
            }
            return null;
        }

        private static IEnumerable<string?> XcuCandidates()
        {
            string name = XcuFileName;
            yield return Environment.GetEnvironmentVariable("XCU_BIN");
            yield return Environment.GetEnvironmentVariable("XALME_XCU_PATH");

            // 1. Built-in next to the HIDE executable (publish layout)
            yield return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
            yield return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Binaries", name);

            // 2. Installed by the user: on PATH, or with "cargo install" into ~/.cargo/bin
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                yield return Path.Combine(dir.Trim('"'), name);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin", name);

            // 3. A Xalme source checkout: the default location, then walking up from the IDE to a sibling Xalme folder
            yield return Path.Combine(DefaultEngineRoot, "..", "utilities", "target", "release", name);
            foreach (var baseDir in CandidateBaseDirectories())
                foreach (var dir in WalkUp(baseDir))
                    yield return Path.Combine(dir, "Xalme", "utilities", "target", "release", name);
        }

        /// <summary>
        /// True when the file is a program for this OS: a PE image ("MZ") on Windows, ELF on Linux, Mach-O on macOS.
        /// On Linux/macOS a file copied from a Windows share or zip can lose its execute bit, so that is restored.
        /// </summary>
        internal static bool IsRunnableHere(string path)
        {
            try
            {
                Span<byte> head = stackalloc byte[4];
                using (var fs = File.OpenRead(path))
                    if (fs.Read(head) < 4) return false;

                bool pe = head[0] == (byte)'M' && head[1] == (byte)'Z';
                bool elf = head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F';
                uint magic = BitConverter.ToUInt32(head);
                bool macho = magic is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;

                if (OperatingSystem.IsWindows()) return pe;
                if (!(OperatingSystem.IsMacOS() ? macho : elf)) return false;

                var mode = File.GetUnixFileMode(path);
                if (!mode.HasFlag(UnixFileMode.UserExecute))
                    File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Locates a standalone llama-server binary (the official llama.cpp server, run as a
        /// subprocess and spoken to over its OpenAI-compatible HTTP API). Unlike LLamaSharp -
        /// which embeds a specific llama.cpp snapshot chosen at HIDE's build time - this binary
        /// can be swapped by the user at any time, so a model needing a newer llama.cpp (a brand
        /// new architecture LLamaSharp hasn't caught up to yet) can still run: drop a fresher
        /// llama-server(.exe) in one of the locations below and HIDE picks it up on next launch.
        /// </summary>
        public static string? FindLlamaServerBinary()
        {
            string exeName = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";

            var env = Environment.GetEnvironmentVariable("LLAMA_SERVER_BIN");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

            // 1. Built-in next to HIDE executable (publish layout) - same convention as xcu.
            try
            {
                var builtIn = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName);
                if (File.Exists(builtIn)) return builtIn;
            }
            catch { }
            try
            {
                var builtIn2 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Binaries", exeName);
                if (File.Exists(builtIn2)) return builtIn2;
            }
            catch { }

            // 2. Anywhere on PATH (a user who already has llama.cpp installed for other tools).
            try
            {
                var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        var cand = Path.Combine(dir, exeName);
                        if (File.Exists(cand)) return cand;
                    }
                    catch { }
                }
            }
            catch { }

            return null;
        }

        public static string? FindApexScript()
        {
            var env = Environment.GetEnvironmentVariable("XALME_APEX_PATH");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
            var cand = Path.Combine(DefaultEngineRoot, "..", "apex", "apex.py");
            try
            {
                var full = Path.GetFullPath(cand);
                if (File.Exists(full)) return full;
            }
            catch { }
            return null;
        }

        public static IEnumerable<string> FindXtfDocs()
        {
            var candidates = new[]
            {
                Path.Combine(DefaultEngineRoot, "..", "docs"),
                Environment.GetEnvironmentVariable("XALME_DOCS_PATH") ?? ""
            };
            foreach (var raw in candidates)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string dir;
                try { dir = Path.GetFullPath(raw); } catch { continue; }
                if (!Directory.Exists(dir)) continue;
                string[] files;
                try { files = Directory.GetFiles(dir, "*.xtf", SearchOption.TopDirectoryOnly); }
                catch { continue; }
                foreach (var f in files) yield return f;
            }
        }

        /// <summary>
        /// Returns the preferred default model (xalme1.1-forge.xesc when present) plus the full list,
        /// mirroring cli/xalme_cli/engine.py default selection.
        /// </summary>
        public static (string? preferred, List<string> all) FindPreferredAndAllModels()
        {
            var all = FindKnownXescModelFiles().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (all.Count == 0) return (null, all);
            var preferred = all.FirstOrDefault(p => Path.GetFileName(p).Equals("xalme1.1-forge.xesc", StringComparison.OrdinalIgnoreCase))
                            ?? all.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).First();
            return (preferred, all);
        }

        /// <summary>
        /// Known model directories including the primary ai-assistant/models directory.
        /// </summary>
        public static IEnumerable<string> GetCandidateModelDirectories()
        {
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models"),
                Environment.GetEnvironmentVariable("XALME_MODELS_PATH") ?? "",
                Environment.GetEnvironmentVariable("HIDE_MODELS_PATH") ?? ""
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in candidates)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string dir;
                try { dir = Path.GetFullPath(raw); } catch { continue; }
                if (Directory.Exists(dir) && seen.Add(dir))
                {
                    yield return dir;
                }
            }
        }

        /// <summary>
        /// Known .xesc locations outside the IDE's own models folder.
        /// </summary>
        public static IEnumerable<string> FindKnownXescModelFiles()
        {
            foreach (var dir in GetCandidateModelDirectories())
            {
                string[] files;
                try { files = Directory.GetFiles(dir, "*.xesc", SearchOption.TopDirectoryOnly); }
                catch { continue; }

                foreach (var f in files) yield return f;
            }
        }

        /// <summary>
        /// Known .gguf locations including intern/ai-assistant/models.
        /// </summary>
        public static IEnumerable<string> FindKnownGgufModelFiles()
        {
            foreach (var dir in GetCandidateModelDirectories())
            {
                string[] files;
                try { files = Directory.GetFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly); }
                catch { continue; }

                foreach (var f in files) yield return f;
            }
        }

        private static IEnumerable<string> CandidateBaseDirectories()
        {
            yield return AppDomain.CurrentDomain.BaseDirectory;
            string cwd;
            try { cwd = Directory.GetCurrentDirectory(); } catch { cwd = null!; }
            if (!string.IsNullOrEmpty(cwd)) yield return cwd;
        }

        private static IEnumerable<string> WalkUp(string start)
        {
            var dir = Path.GetFullPath(start);
            for (int i = 0; i < MaxWalkUp; i++)
            {
                yield return dir;
                var parent = Directory.GetParent(dir)?.FullName;
                if (parent == null || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                    break;
                dir = parent;
            }
        }
    }
}
