"""Downloads the language servers HIDE ships with into LanguageServers/<rid>/ and writes manifest.json.

    python tools/fetch_language_servers.py --rid win-x64 [--out LanguageServers/win-x64] [--force]

Node-based servers share one bundled Node.js runtime; native servers come from their GitHub releases. The result is
cached: a second run only fills in what is missing (use --force to refresh everything). The IDE reads manifest.json
(see Lsp/LspServerConfig.cs); paths in it are relative to the manifest, and "${root}" stands for its folder.
"""
import argparse
import gzip
import io
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import urllib.request
import zipfile

NODE_PACKAGES = [
    "typescript-language-server",
    "typescript@6",                      # TypeScript 7 (native port) has no tsserver.js, which the server drives
    "vscode-langservers-extracted",      # html / css / json
    "yaml-language-server",
    "pyright",
    "bash-language-server",
    "dockerfile-language-server-nodejs",
    # Not intelephense (PHP): its licence forbids redistribution, so PHP users install it themselves and the IDE finds it.
]

# rid -> (node dist suffix, archive ext, platform tag used below)
RIDS = {
    "win-x64":     ("win-x64", "zip", "win-x64"),
    "win-arm64":   ("win-arm64", "zip", "win-arm64"),
    "linux-x64":   ("linux-x64", "tar.xz", "linux-x64"),
    "linux-arm64": ("linux-arm64", "tar.xz", "linux-arm64"),
    "osx-x64":     ("darwin-x64", "tar.gz", "osx-x64"),
    "osx-arm64":   ("darwin-arm64", "tar.gz", "osx-arm64"),
}

# Native servers: repo, asset name per platform tag (regex), and where the executable ends up.
NATIVE = {
    "clangd": ("clangd/clangd", {
        "win-x64": r"^clangd-windows-[\d.]+\.zip$", "win-arm64": r"^clangd-windows-[\d.]+\.zip$",
        "linux-x64": r"^clangd-linux-[\d.]+\.zip$", "osx-x64": r"^clangd-mac-[\d.]+\.zip$", "osx-arm64": r"^clangd-mac-[\d.]+\.zip$"}),
    "rust-analyzer": ("rust-lang/rust-analyzer", {
        "win-x64": r"^rust-analyzer-x86_64-pc-windows-msvc\.zip$", "win-arm64": r"^rust-analyzer-aarch64-pc-windows-msvc\.zip$",
        "linux-x64": r"^rust-analyzer-x86_64-unknown-linux-gnu\.gz$", "linux-arm64": r"^rust-analyzer-aarch64-unknown-linux-gnu\.gz$",
        "osx-x64": r"^rust-analyzer-x86_64-apple-darwin\.gz$", "osx-arm64": r"^rust-analyzer-aarch64-apple-darwin\.gz$"}),
    "marksman": ("artempyanykh/marksman", {
        "win-x64": r"^marksman\.exe$", "win-arm64": r"^marksman\.exe$",
        "linux-x64": r"^marksman-linux-x64$", "linux-arm64": r"^marksman-linux-arm64$", "osx-x64": r"^marksman-macos$", "osx-arm64": r"^marksman-macos$"}),
    "harper-ls": ("Automattic/harper", {
        "win-x64": r"^harper-ls-x86_64-pc-windows-msvc\.zip$", "win-arm64": r"^harper-ls-x86_64-pc-windows-msvc\.zip$",
        "linux-x64": r"^harper-ls-x86_64-unknown-linux-gnu\.tar\.gz$", "linux-arm64": r"^harper-ls-aarch64-unknown-linux-gnu\.tar\.gz$",
        "osx-x64": r"^harper-ls-x86_64-apple-darwin\.tar\.gz$", "osx-arm64": r"^harper-ls-aarch64-apple-darwin\.tar\.gz$"}),
    "taplo": ("tamasfe/taplo", {
        "win-x64": r"^taplo-windows-x86_64\.zip$", "win-arm64": r"^taplo-windows-aarch64\.zip$",
        "linux-x64": r"^taplo-linux-x86_64\.gz$", "linux-arm64": r"^taplo-linux-aarch64\.gz$",
        "osx-x64": r"^taplo-darwin-x86_64\.gz$", "osx-arm64": r"^taplo-darwin-aarch64\.gz$"}),
    "shellcheck": ("koalaman/shellcheck", {   # used by bash-language-server for shell diagnostics
        "win-x64": r"^shellcheck-v[\d.]+\.zip$", "win-arm64": r"^shellcheck-v[\d.]+\.zip$",
        "linux-x64": r"^shellcheck-v[\d.]+\.linux\.x86_64\.tar\.gz$", "linux-arm64": r"^shellcheck-v[\d.]+\.linux\.aarch64\.tar\.gz$",
        "osx-x64": r"^shellcheck-v[\d.]+\.darwin\.x86_64\.tar\.gz$", "osx-arm64": r"^shellcheck-v[\d.]+\.darwin\.aarch64\.tar\.gz$"}),
    "lemminx": ("redhat-developer/vscode-xml", {
        "win-x64": r"^lemminx-win32\.zip$", "win-arm64": r"^lemminx-win32\.zip$",
        "linux-x64": r"^lemminx-linux-x86_64\.zip$", "linux-arm64": r"^lemminx-linux-aarch_64\.zip$",
        "osx-x64": r"^lemminx-osx-x86_64\.zip$", "osx-arm64": r"^lemminx-osx-aarch_64\.zip$"}),
}


def log(msg):
    print(f"[language-servers] {msg}", flush=True)


def fetch(url):
    req = urllib.request.Request(url, headers={"User-Agent": "hide-build"})
    if "api.github.com" in url and os.environ.get("GITHUB_TOKEN"):
        req.add_header("Authorization", "Bearer " + os.environ["GITHUB_TOKEN"])
    with urllib.request.urlopen(req, timeout=300) as r:
        return r.read()


def extract(blob, name, dest):
    os.makedirs(dest, exist_ok=True)
    if name.endswith(".zip"):
        zipfile.ZipFile(io.BytesIO(blob)).extractall(dest)
    elif name.endswith((".tar.gz", ".tgz", ".tar.xz")):
        tarfile.open(fileobj=io.BytesIO(blob)).extractall(dest)
    elif name.endswith(".gz"):
        out = os.path.join(dest, re.sub(r"\.gz$", "", name))
        with open(out, "wb") as f:
            f.write(gzip.decompress(blob))
    else:  # a bare executable
        with open(os.path.join(dest, name), "wb") as f:
            f.write(blob)


def make_executable(root):
    for base, _, files in os.walk(root):
        for f in files:
            p = os.path.join(base, f)
            try:
                os.chmod(p, os.stat(p).st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
            except OSError:
                pass


def find_file(root, pattern):
    rx = re.compile(pattern, re.I)
    for base, _, files in os.walk(root):
        for f in sorted(files):
            if rx.search(f):
                return os.path.join(base, f)
    return None


def fetch_node(out, rid, force):
    dist, ext, _ = RIDS[rid]
    node_dir = os.path.join(out, "node")
    exe = os.path.join(node_dir, "node.exe" if rid.startswith("win") else os.path.join("bin", "node"))
    if os.path.exists(exe) and not force:
        return node_dir, exe
    index = json.loads(fetch("https://nodejs.org/dist/index.json"))
    version = next(v["version"] for v in index if v["lts"])
    name = f"node-{version}-{dist}.{ext}"
    log(f"Node.js {version} ({name})")
    tmp = os.path.join(out, "_node_tmp")
    shutil.rmtree(tmp, ignore_errors=True)
    extract(fetch(f"https://nodejs.org/dist/{version}/{name}"), name, tmp)
    shutil.rmtree(node_dir, ignore_errors=True)
    shutil.move(os.path.join(tmp, os.listdir(tmp)[0]), node_dir)
    shutil.rmtree(tmp, ignore_errors=True)
    make_executable(node_dir)
    with open(os.path.join(node_dir, ".version"), "w") as fh:   # read by write_notices; another platform's node can't be run here
        fh.write(version)
    return node_dir, exe


def npm_install(out, host_node, force):
    prefix = os.path.join(out, "npm")
    stamp = os.path.join(prefix, ".installed")
    if os.path.exists(stamp) and not force and open(stamp).read() == "\n".join(NODE_PACKAGES):
        return prefix
    os.makedirs(prefix, exist_ok=True)
    npm_cli = os.path.join(os.path.dirname(host_node) if os.name != "nt" else os.path.dirname(host_node), "node_modules", "npm", "bin", "npm-cli.js")
    if not os.path.exists(npm_cli):  # unix layout: <node>/lib/node_modules/npm
        npm_cli = os.path.join(os.path.dirname(os.path.dirname(host_node)), "lib", "node_modules", "npm", "bin", "npm-cli.js")
    log("npm install " + " ".join(NODE_PACKAGES))
    # Only pure-JavaScript packages are listed, so installing them with the build machine's Node is fine for any rid.
    subprocess.run([host_node, npm_cli, "install", "--prefix", prefix, "--omit=dev", "--no-audit", "--no-fund",
                    "--loglevel=error", *NODE_PACKAGES], check=True)
    prune_node_modules(os.path.join(prefix, "node_modules"))
    with open(stamp, "w") as f:
        f.write("\n".join(NODE_PACKAGES))
    return prefix


def prune_node_modules(root):
    """Drops what is never loaded at run time: source maps, test folders, Markdown and TypeScript sources that sit
    next to their compiled .js. .d.ts files stay (the TypeScript server reads them), and "doc" folders stay because
    some packages keep runtime code there (yaml/dist/doc)."""
    freed = 0
    for base, dirs, files in os.walk(root):
        for d in [d for d in dirs if d in ("test", "tests", "__tests__")]:
            path = os.path.join(base, d)
            freed += sum(os.path.getsize(os.path.join(b, f)) for b, _, fs in os.walk(path) for f in fs)
            shutil.rmtree(path, ignore_errors=True)
            dirs.remove(d)
        for f in files:
            lower = f.lower()
            if LICENSE_FILE_RX.search(f):
                continue   # licence / notice files are shipped (THIRD-PARTY-NOTICES.txt is built from them)
            if lower.endswith((".map", ".md", ".markdown")) or (lower.endswith(".ts") and not lower.endswith(".d.ts")
                                                                and os.path.exists(os.path.join(base, f[:-3] + ".js"))):
                path = os.path.join(base, f)
                freed += os.path.getsize(path)
                os.remove(path)
    log(f"pruned {freed // 1048576} MB of source maps, tests and docs from node_modules")


def package_bin(prefix, package, command):
    """Path (relative to the output dir) of a package's bin script, read from its package.json."""
    pkg_dir = os.path.join(prefix, "node_modules", package)
    meta = json.load(open(os.path.join(pkg_dir, "package.json"), encoding="utf-8"))
    bins = meta.get("bin") or {}
    rel = bins if isinstance(bins, str) else bins[command]
    return os.path.relpath(os.path.normpath(os.path.join(pkg_dir, rel)), os.path.dirname(prefix))


def fetch_native(out, rid, force):
    tag = RIDS[rid][2]
    found = {}
    for name, (repo, patterns) in NATIVE.items():
        dest = os.path.join(out, "bin", name)
        exe_rx = rf"^{re.escape(name)}(-win32)?(\.exe)?$" if name != "rust-analyzer" else r"^rust-analyzer(-[\w-]+)?(\.exe)?$"
        if name == "lemminx":
            exe_rx = r"^lemminx[\w-]*(\.exe)?$"
        if name == "taplo":
            exe_rx = r"^taplo[\w.-]*(\.exe)?$"
        if name == "marksman":
            exe_rx = r"^marksman[\w-]*(\.exe)?$"
        existing = os.path.isdir(dest) and find_file(dest, exe_rx)
        if existing and not force:
            found[name] = existing
            continue
        pattern = patterns.get(tag)
        if pattern is None:
            log(f"{name}: no build for {rid}, skipped")
            continue
        release = json.loads(fetch(f"https://api.github.com/repos/{repo}/releases/latest"))
        asset = next((a for a in release["assets"] if re.match(pattern, a["name"])), None)
        if asset is None:
            log(f"{name}: no asset matching {pattern} in {repo} {release.get('tag_name')}, skipped")
            continue
        log(f"{name} {release.get('tag_name')} ({asset['name']}, {asset['size'] // 1048576} MB)")
        shutil.rmtree(dest, ignore_errors=True)
        extract(fetch(asset["browser_download_url"]), asset["name"], dest)
        make_executable(dest)
        with open(os.path.join(dest, ".release.json"), "w", encoding="utf-8") as f:   # read by write_notices
            json.dump({"repo": repo, "tag": release.get("tag_name"), "asset": asset["name"]}, f)
        exe = find_file(dest, exe_rx)
        if exe is None:
            log(f"{name}: executable not found after extracting {asset['name']}")
            continue
        found[name] = exe
    return found


def write_manifest(out, prefix, native, rid=None, java=None, go=None, csharp=None):
    rel = lambda p: os.path.relpath(p, out).replace("\\", "/")
    node = rel(os.path.join(out, "node", "node.exe")) if os.path.exists(os.path.join(out, "node", "node.exe")) else rel(os.path.join(out, "node", "bin", "node"))

    def node_server(package, command, *args):
        return {"command": node, "args": [package_bin(prefix, package, command).replace("\\", "/"), *args]}

    ts = node_server("typescript-language-server", "typescript-language-server", "--stdio")
    ts["initializationOptions"] = {"tsserver": {"fallbackPath": "${root}/npm/node_modules/typescript/lib/tsserver.js"}}
    servers = {
        "typescript": ts,
        "javascript": ts,
        "html": node_server("vscode-langservers-extracted", "vscode-html-language-server", "--stdio"),
        "css": node_server("vscode-langservers-extracted", "vscode-css-language-server", "--stdio"),
        "json": node_server("vscode-langservers-extracted", "vscode-json-language-server", "--stdio"),
        "yaml": node_server("yaml-language-server", "yaml-language-server", "--stdio"),
        "python": node_server("pyright", "pyright-langserver", "--stdio"),
        "shellscript": node_server("bash-language-server", "bash-language-server", "start"),
        "dockerfile": node_server("dockerfile-language-server-nodejs", "docker-langserver", "--stdio"),
    }
    if "shellcheck" in native:
        servers["shellscript"]["initializationOptions"] = {"shellcheckPath": "${root}/" + rel(native["shellcheck"])}
    if "clangd" in native:
        servers["c"] = servers["cpp"] = {"command": rel(native["clangd"]), "args": ["--log=error"]}
    if "rust-analyzer" in native:
        servers["rust"] = {"command": rel(native["rust-analyzer"]), "args": []}
    if "marksman" in native:
        servers["markdown"] = {"command": rel(native["marksman"]), "args": ["server"]}
    if "harper-ls" in native:
        servers["plaintext"] = {"command": rel(native["harper-ls"]), "args": ["--stdio"]}
    if "taplo" in native:
        servers["toml"] = {"command": rel(native["taplo"]), "args": ["lsp", "stdio"]}
    if java:
        servers["java"] = java_server(out, rid, *java)
    if go:
        servers["go"] = go_server(out, *go)
    if csharp:
        servers["csharp"] = csharp_server(out, *csharp)
    if "lemminx" in native:
        servers["xml"] = {"command": rel(native["lemminx"]), "args": []}
    with open(os.path.join(out, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump({"servers": servers}, f, indent=2)
    log(f"manifest.json: {', '.join(sorted(servers))}")


# Java: Eclipse Temurin JRE (runtime) + Eclipse JDT Language Server (jdtls, pure Java).
JAVA_VERSION = 21                      # jdtls needs Java 21+
ADOPTIUM = {"win-x64": ("windows", "x64"), "win-arm64": ("windows", "aarch64"), "linux-x64": ("linux", "x64"),
            "linux-arm64": ("linux", "aarch64"), "osx-x64": ("mac", "x64"), "osx-arm64": ("mac", "aarch64")}
JDTLS_CONFIG = {"win": "config_win", "linux": "config_linux", "osx": "config_mac"}


def fetch_java(out, rid, force):
    """Returns (java executable, jdtls folder) or None."""
    jre_dir, jdtls_dir = os.path.join(out, "bin", "jre"), os.path.join(out, "bin", "jdtls")
    java_rx = r"^java(\.exe)?$"

    java = os.path.isdir(jre_dir) and find_file(jre_dir, java_rx)
    if not java or force:
        os_name, arch = ADOPTIUM[rid]
        assets = json.loads(fetch(f"https://api.adoptium.net/v3/assets/latest/{JAVA_VERSION}/hotspot"
                                  f"?architecture={arch}&image_type=jre&os={os_name}&vendor=eclipse"))
        pkg = assets[0]["binary"]["package"]
        log(f"Temurin JRE {assets[0]['release_name']} ({pkg['name']}, {pkg['size'] // 1048576} MB)")
        shutil.rmtree(jre_dir, ignore_errors=True)
        extract(fetch(pkg["link"]), pkg["name"], jre_dir)
        make_executable(jre_dir)
        with open(os.path.join(jre_dir, ".release.json"), "w", encoding="utf-8") as f:
            json.dump({"repo": f"adoptium/temurin{JAVA_VERSION}-binaries", "tag": assets[0]["release_name"], "asset": pkg["name"]}, f)
        java = find_file(jre_dir, java_rx)

    launcher_rx = r"^org\.eclipse\.equinox\.launcher_.*\.jar$"
    have_jdtls = os.path.isdir(jdtls_dir) and find_file(jdtls_dir, launcher_rx)
    if not have_jdtls or force:
        index = fetch("https://download.eclipse.org/jdtls/milestones/").decode("utf-8", "replace")
        versions = sorted(set(re.findall(r"milestones/(\d+\.\d+\.\d+)", index)), key=lambda v: tuple(map(int, v.split("."))))
        version = versions[-1]
        name = fetch(f"https://download.eclipse.org/jdtls/milestones/{version}/latest.txt").decode().strip()
        log(f"jdtls {version} ({name})")
        shutil.rmtree(jdtls_dir, ignore_errors=True)
        extract(fetch(f"https://download.eclipse.org/jdtls/milestones/{version}/{name}"), name, jdtls_dir)
        with open(os.path.join(jdtls_dir, ".release.json"), "w", encoding="utf-8") as f:
            json.dump({"repo": "eclipse-jdtls/eclipse.jdt.ls", "tag": version, "asset": name}, f)
    return (java, jdtls_dir) if java and find_file(jdtls_dir, launcher_rx) else None


def java_server(out, rid, java, jdtls_dir):
    rel = lambda p: os.path.relpath(p, out).replace("\\", "/")
    launcher = find_file(os.path.join(jdtls_dir, "plugins"), r"^org\.eclipse\.equinox\.launcher_.*\.jar$")
    config = os.path.join(jdtls_dir, JDTLS_CONFIG[rid.split("-")[0]] + ("_arm" if rid == "osx-arm64" and os.path.isdir(os.path.join(jdtls_dir, "config_mac_arm")) else ""))
    # Same flags as jdtls's own bin/jdtls launcher (a Python script, so it is not used). The shared configuration is
    # read-only (the install folder may be Program Files); ${workspaceData} is a per-project writable folder the IDE fills in.
    # jdtls answers "initialize" only after loading its plugins and importing the project: allow minutes, not seconds.
    return {"command": rel(java), "startupTimeoutMs": 180000, "args": [
        "-Declipse.application=org.eclipse.jdt.ls.core.id1", "-Dosgi.bundles.defaultStartLevel=4",
        "-Declipse.product=org.eclipse.jdt.ls.core.product", "-Dosgi.checkConfiguration=true",
        "-Dosgi.sharedConfiguration.area=${root}/" + rel(config), "-Dosgi.sharedConfiguration.area.readOnly=true",
        "-Dosgi.configuration.cascaded=true", "-Xms256m", "-Xmx2G",
        "--add-modules=ALL-SYSTEM", "--add-opens", "java.base/java.util=ALL-UNNAMED", "--add-opens", "java.base/java.lang=ALL-UNNAMED",
        "-jar", rel(launcher), "-data", "${workspaceData}"]}


# Go: the official toolchain (gopls runs "go list" to understand packages) + gopls, built from source because the Go
# team publishes no gopls binaries. Built with the host's Go and cross-compiled for the target platform.
GO_PLATFORM = {"win-x64": ("windows", "amd64"), "win-arm64": ("windows", "arm64"), "linux-x64": ("linux", "amd64"),
               "linux-arm64": ("linux", "arm64"), "osx-x64": ("darwin", "amd64"), "osx-arm64": ("darwin", "arm64")}
GO_PRUNE = ["test", "api", "doc", "misc"]   # the toolchain's own tests and docs; gopls needs bin, pkg, src and lib


def _host_rid():
    import platform
    arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
    return {"nt": "win", "posix": "osx" if sys.platform == "darwin" else "linux"}[os.name] + "-" + arch


def _go_module_dir(modcache, path, version):
    # Module paths are case-encoded in the cache: an upper-case letter becomes "!" + its lower-case form.
    esc = lambda s: re.sub(r"[A-Z]", lambda m: "!" + m.group(0).lower(), s)
    return os.path.join(modcache, esc(path) + "@" + esc(version))


def fetch_go(out, rid, force):
    """Returns (go folder, gopls executable) or None."""
    go_dir, gopls_dir = os.path.join(out, "bin", "go"), os.path.join(out, "bin", "gopls")
    goos, goarch = GO_PLATFORM[rid]
    exe = ".exe" if goos == "windows" else ""
    go = os.path.join(go_dir, "bin", "go" + exe)
    if not os.path.exists(go) or force:
        release = next(r for r in json.loads(fetch("https://go.dev/dl/?mode=json")) if r["stable"])
        f = next(f for f in release["files"] if f["os"] == goos and f["arch"] == goarch and f["kind"] == "archive")
        log(f"Go {release['version']} ({f['filename']}, {f['size'] // 1048576} MB)")
        tmp = os.path.join(out, "bin", "_go_tmp")
        shutil.rmtree(tmp, ignore_errors=True)
        extract(fetch("https://go.dev/dl/" + f["filename"]), f["filename"], tmp)
        shutil.rmtree(go_dir, ignore_errors=True)
        shutil.move(os.path.join(tmp, "go"), go_dir)
        shutil.rmtree(tmp, ignore_errors=True)
        for d in GO_PRUNE:
            shutil.rmtree(os.path.join(go_dir, d), ignore_errors=True)
        make_executable(go_dir)
        with open(os.path.join(go_dir, ".release.json"), "w", encoding="utf-8") as fh:
            json.dump({"repo": "golang/go", "tag": release["version"], "asset": f["filename"]}, fh)

    gopls = os.path.join(gopls_dir, "gopls" + exe)
    if not os.path.exists(gopls) or force:
        host_go = go if rid == _host_rid() else shutil.which("go")
        if not host_go:
            log("skipping gopls: Go is needed on the build machine to build it for another platform")
            return None
        work = os.path.join(__import__("tempfile").gettempdir(), "hide-gopls-build")
        os.makedirs(work, exist_ok=True)
        env = dict(os.environ, GOPATH=os.path.join(work, "gopath"), GOCACHE=os.path.join(work, "gocache"),
                   GOFLAGS="-modcacherw", GOOS=goos, GOARCH=goarch, CGO_ENABLED="0", GOTOOLCHAIN="local")
        run = lambda *args: subprocess.run([host_go, *args], cwd=work, env=env, check=True, capture_output=True, text=True).stdout
        if not os.path.exists(os.path.join(work, "go.mod")):
            run("mod", "init", "hide/gopls-build")
        run("get", "golang.org/x/tools/gopls@latest")
        shutil.rmtree(gopls_dir, ignore_errors=True)
        run("build", "-trimpath", "-ldflags=-s -w", "-o", gopls, "golang.org/x/tools/gopls")
        # The modules compiled into gopls, with their licence files, for THIRD-PARTY-NOTICES.
        modcache = run("env", "GOMODCACHE").strip()
        deps = []
        for line in run("version", "-m", gopls).splitlines():
            parts = line.strip().split("\t")
            if len(parts) >= 3 and parts[0] in ("mod", "dep"):
                deps.append((parts[1], parts[2]))
        for path, version in deps:
            src = _go_module_dir(modcache, path, version)
            for n in os.listdir(src) if os.path.isdir(src) else []:
                if LICENSE_FILE_RX.search(n) and os.path.isfile(os.path.join(src, n)):
                    dst = os.path.join(gopls_dir, "licenses", path.replace("/", os.sep))
                    os.makedirs(dst, exist_ok=True)
                    shutil.copy(os.path.join(src, n), dst)
        version = next((v for p, v in deps if p == "golang.org/x/tools/gopls"), "?")
        with open(os.path.join(gopls_dir, ".release.json"), "w", encoding="utf-8") as fh:
            json.dump({"repo": "golang/tools", "tag": "gopls/" + version, "deps": deps}, fh)
        log(f"gopls {version} built for {goos}/{goarch} ({len(deps)} modules)")
    return go_dir, gopls


def go_server(out, go_dir, gopls):
    rel = lambda p: os.path.relpath(p, out).replace("\\", "/")
    # gopls runs "go" from PATH, so the bundled toolchain goes first. GOTOOLCHAIN=local stops a go.mod that asks for a
    # newer Go from downloading one behind the user's back; gopls then reports the version mismatch instead.
    return {"command": rel(gopls), "args": [], "startupTimeoutMs": 60000,
            "path": [rel(os.path.join(go_dir, "bin"))],
            "env": {"GOROOT": "${root}/" + rel(go_dir), "GOTOOLCHAIN": "local", "GOTELEMETRY": "off"}}


# C#: a .NET SDK (csharp-ls loads projects through MSBuild, which lives in the SDK) + csharp-ls from its NuGet package.
# The package holds framework-dependent IL, so the same files run on every platform with the bundled "dotnet".
# Parts of the SDK csharp-ls never uses: runtimes that only run ASP.NET / desktop apps (their reference packs, which
# code intelligence needs, stay), the dotnet-watch/format tools, F#, container publishing and "dotnet new" templates.
DOTNET_PRUNE = ["shared/Microsoft.AspNetCore.App", "shared/Microsoft.WindowsDesktop.App", "templates",
                "sdk/*/DotnetTools", "sdk/*/FSharp", "sdk/*/Containers"]


def fetch_csharp(out, rid, force):
    """Returns (dotnet executable, csharp-ls entry dll) or None."""
    ls_dir, sdk_dir = os.path.join(out, "bin", "csharp-ls"), os.path.join(out, "bin", "dotnet")
    entry = find_file(ls_dir, r"^CSharpLanguageServer\.dll$") if os.path.isdir(ls_dir) else None
    if not entry or force:
        version = json.loads(fetch("https://api.nuget.org/v3-flatcontainer/csharp-ls/index.json"))["versions"][-1]
        log(f"csharp-ls {version} (NuGet)")
        pkg = zipfile.ZipFile(io.BytesIO(fetch(f"https://api.nuget.org/v3-flatcontainer/csharp-ls/{version}/csharp-ls.{version}.nupkg")))
        shutil.rmtree(ls_dir, ignore_errors=True)
        tool = [n for n in pkg.namelist() if re.match(r"^tools/[^/]+/any/", n)]
        tfm = tool[0].split("/")[1]
        for n in tool:
            dst = os.path.join(ls_dir, n.split("/", 3)[3])
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            if not n.endswith("/"):
                with open(dst, "wb") as fh:
                    fh.write(pkg.read(n))
        for n in pkg.namelist():   # the package's own licence, if it carries one
            if LICENSE_FILE_RX.search(n.rsplit("/", 1)[-1]):
                with open(os.path.join(ls_dir, n.rsplit("/", 1)[-1]), "wb") as fh:
                    fh.write(pkg.read(n))
        with open(os.path.join(ls_dir, ".release.json"), "w", encoding="utf-8") as fh:
            json.dump({"repo": "razzmatazz/csharp-language-server", "tag": version, "tfm": tfm}, fh)
        entry = find_file(ls_dir, r"^CSharpLanguageServer\.dll$")
    tfm = json.load(open(os.path.join(ls_dir, ".release.json"), encoding="utf-8"))["tfm"]
    channel = re.match(r"net(\d+\.\d+)", tfm).group(1)   # the SDK whose runtime csharp-ls is built for

    dotnet = os.path.join(sdk_dir, "dotnet.exe" if rid.startswith("win") else "dotnet")
    meta_path = os.path.join(sdk_dir, ".release.json")
    have = os.path.exists(dotnet) and os.path.exists(meta_path) and json.load(open(meta_path))["channel"] == channel
    if not have or force:
        rel = json.loads(fetch(f"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{channel}/releases.json"))
        sdk = rel["releases"][0]["sdk"]
        f = next(f for f in sdk["files"] if f.get("rid") == rid and f["name"].endswith((".zip", ".tar.gz")))
        log(f".NET SDK {sdk['version']} ({f['name']})")
        shutil.rmtree(sdk_dir, ignore_errors=True)
        extract(fetch(f["url"]), f["name"], sdk_dir)
        for pattern in DOTNET_PRUNE:
            for p in __import__("glob").glob(os.path.join(sdk_dir, pattern)):
                shutil.rmtree(p, ignore_errors=True)
        make_executable(sdk_dir)
        with open(meta_path, "w", encoding="utf-8") as fh:
            json.dump({"repo": "dotnet/sdk", "tag": "v" + sdk["version"], "channel": channel, "asset": f["name"]}, fh)
    return (dotnet, entry) if entry and os.path.exists(dotnet) else None


def csharp_server(out, dotnet, entry):
    rel = lambda p: os.path.relpath(p, out).replace("\\", "/")
    dotnet_root = "${root}/" + rel(os.path.dirname(dotnet))
    # DOTNET_ROOT + no multi-level lookup: the server and MSBuild use the bundled SDK even if another .NET is installed.
    return {"command": rel(dotnet), "args": [rel(entry)], "startupTimeoutMs": 120000,
            "path": [rel(os.path.dirname(dotnet))],
            "env": {"DOTNET_ROOT": dotnet_root, "DOTNET_MULTILEVEL_LOOKUP": "0", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                    "DOTNET_NOLOGO": "1", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1"}}


def _csharp_ls_packages(ls_dir):
    """(name, version, licence) of every NuGet package csharp-ls is built from, read from its .deps.json + nuspecs."""
    deps_json = find_file(ls_dir, r"^CSharpLanguageServer\.deps\.json$")
    if not deps_json:
        return []
    libs = json.load(open(deps_json, encoding="utf-8")).get("libraries", {})
    result = []
    for key, lib in sorted(libs.items()):
        if lib.get("type") != "package":
            continue
        name, version = key.split("/", 1)
        try:
            nuspec = fetch(f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version.lower()}/{name.lower()}.nuspec").decode("utf-8", "replace")
            m = re.search(r"<license[^>]*>([^<]+)</license>", nuspec) or re.search(r"<licenseUrl>([^<]+)</licenseUrl>", nuspec)
            lic = m.group(1).strip() if m else "see package"
            texts = []
            if not re.fullmatch(r"[A-Za-z0-9.\-]+( (OR|AND|WITH) [A-Za-z0-9.\-]+)*", lic):
                # Only a licence URL: take the licence of the package's GitHub repository instead.
                gh = re.search(r"github\.com/([\w.-]+/[\w.-]+)", nuspec)
                pages = re.search(r"([\w-]+)\.github\.io/([\w.-]+)", nuspec)   # GitHub Pages: owner.github.io/repo
                repo = gh.group(1) if gh else f"{pages.group(1)}/{pages.group(2)}" if pages else None
                repo = repo and re.sub(r"\.git$", "", repo)
                spdx, gh_text = _github_license(repo) if repo else (None, None)
                if gh_text:
                    lic, texts = spdx or lic, [(f"LICENSE (from github.com/{repo})", gh_text)]
        except Exception:
            lic, texts = "see package", []
        result.append((name, version, lic, texts))
    return result


# Extra obligations beyond "include the licence text", keyed by native component.
NATIVE_NOTES = {
    "shellcheck": "ShellCheck is free software under the GNU GPL v3. It is shipped unmodified as a separate program that "
                  "HIDE runs as its own process (mere aggregation); HIDE is not a derivative of it. The "
                  "complete corresponding source code for this exact version is available at "
                  "https://github.com/koalaman/shellcheck/tree/{tag} and, on request, from Xoeris for at least three years.",
    "jre": "Eclipse Temurin is licensed under the GNU General Public License v2 with the Classpath Exception and is shipped "
           "unmodified. Its source code is available at https://github.com/adoptium/jdk21u and, for this build, from "
           "https://github.com/{repo}/releases/tag/{tag}. The third-party notices of the runtime are in its legal/ folder.",
    "jdtls": "Eclipse JDT Language Server is made available under the Eclipse Public License 2.0 and is shipped unmodified. "
             "Its source code is available at https://github.com/eclipse-jdtls/eclipse.jdt.ls (milestone {tag}).",
    "go": "The Go toolchain (BSD 3-Clause) is shipped unmodified except that its test, api, doc and misc folders are left "
          "out. Its source code is at https://github.com/golang/go (release {tag}).",
    "gopls": "gopls (BSD 3-Clause) is built unmodified from golang.org/x/tools/gopls ({tag}). The Go modules compiled into "
             "it are listed after this entry with their own licences.",
    "dotnet": "The .NET SDK (MIT) is shipped unmodified. Its own third-party notices are in ThirdPartyNotices.txt in the "
              "bin/dotnet folder. Source code: https://github.com/dotnet/dotnet (SDK {tag}).",
    "csharp-ls": "csharp-ls (MIT) is shipped unmodified from its NuGet package (version {tag}). The NuGet packages it is "
                 "built from are listed after this entry with the licence each declares; their files are in bin/csharp-ls.",
    "lemminx": "Eclipse LemMinX is made available under the Eclipse Public License 2.0 and is shipped unmodified. Its source "
               "code is available at https://github.com/eclipse-lemminx/lemminx (binary taken from {repo} release {tag}).",
}
LICENSE_FILE_RX = re.compile(r"^(licen[cs]e|copying|notice)(\.(txt|md|markdown|rst))?$|^licen[cs]e[-_.]", re.I)


def _license_texts(folder):
    texts = []
    try:
        names = sorted(os.listdir(folder))
    except OSError:
        return texts
    for n in names:
        p = os.path.join(folder, n)
        if os.path.isfile(p) and LICENSE_FILE_RX.search(n):
            with open(p, encoding="utf-8", errors="replace") as f:
                texts.append((n, f.read().strip()))
    return texts


def _github_license(repo):
    """(spdx id, licence text) of a GitHub repository, or (None, None)."""
    try:
        import base64
        data = json.loads(fetch(f"https://api.github.com/repos/{repo}/license"))
        return data.get("license", {}).get("spdx_id"), base64.b64decode(data["content"]).decode("utf-8", "replace").strip()
    except Exception:
        pass
    # The API allows 60 unauthenticated calls an hour; raw files are not rate-limited the same way.
    for name in ("LICENSE", "LICENSE.md", "LICENSE.txt", "LICENSE-MIT", "LICENSE-APACHE", "COPYING"):
        try:
            text = fetch(f"https://raw.githubusercontent.com/{repo}/HEAD/{name}").decode("utf-8", "replace").strip()
        except Exception:
            continue
        spdx = ("MIT" if "Permission is hereby granted, free of charge" in text else
                "Apache-2.0" if "Apache License" in text and "Version 2.0" in text else None)
        return spdx, text
    return None, None


def write_notices(out, prefix, rid):
    """THIRD-PARTY-NOTICES.txt: every bundled component with version, licence, source and full licence text."""
    rule = "=" * 100
    entries = []  # (title, license id, source, notes, [(file, text)])

    node_license = os.path.join(out, "node", "LICENSE")
    node_version = "?"
    version_file = os.path.join(out, "node", ".version")
    if os.path.exists(version_file):
        node_version = open(version_file).read().strip()
    # Only ask the executable when it is this machine's: running another platform's node (win-arm64 on x64) makes
    # Windows pop up a "Machine Type Mismatch" dialog instead of failing quietly.
    for f in ("node.exe", os.path.join("bin", "node")) if node_version == "?" and rid == _host_rid() else ():
        exe = os.path.join(out, "node", f)
        if os.path.exists(exe):
            try:
                node_version = subprocess.run([exe, "--version"], capture_output=True, text=True, timeout=30).stdout.strip()
            except Exception:
                pass
    entries.append((f"Node.js {node_version}", "MIT (plus the notices of its bundled dependencies below)",
                    "https://github.com/nodejs/node", "",
                    [("LICENSE", open(node_license, encoding="utf-8", errors="replace").read().strip())] if os.path.exists(node_license) else []))

    for name in sorted(os.listdir(os.path.join(out, "bin"))):
        folder = os.path.join(out, "bin", name)
        meta_path = os.path.join(folder, ".release.json")
        meta = json.load(open(meta_path, encoding="utf-8")) if os.path.exists(meta_path) else {"repo": NATIVE.get(name, ("?",))[0], "tag": "?"}
        texts = []
        for base, dirs, files in os.walk(folder):
            dirs[:] = [d for d in dirs if d != "licenses"]   # gopls's dependency licences are listed separately below
            texts += [(os.path.relpath(os.path.join(base, n), folder), t) for n, t in _license_texts(base) if n in files]
            if len(texts) >= 3:
                break
        spdx, gh_text = _github_license(meta["repo"])
        if not texts and gh_text:
            texts = [(f"LICENSE (from github.com/{meta['repo']})", gh_text)]
        note = NATIVE_NOTES.get(name, "").format(**meta)
        spdx = {"jre": "GPL-2.0-only WITH Classpath-exception-2.0", "jdtls": "EPL-2.0", "go": "BSD-3-Clause",
                "gopls": "BSD-3-Clause", "dotnet": "MIT", "csharp-ls": "MIT"}.get(name, spdx)
        entries.append((f"{name} {meta.get('tag')}", spdx or "see licence text", f"https://github.com/{meta['repo']}", note, texts))
        for path, version in meta.get("deps", []):
            if path == "golang.org/x/tools/gopls":
                continue
            lic_dir = os.path.join(folder, "licenses", path.replace("/", os.sep))
            entries.append((f"{path} {version} (Go module in gopls)", "see licence text", f"https://pkg.go.dev/{path}@{version}",
                            "", _license_texts(lic_dir)))
        if name == "csharp-ls":
            for pkg, version, lic, pkg_texts in _csharp_ls_packages(folder):
                entries.append((f"{pkg} {version} (NuGet package in csharp-ls)", lic,
                                f"https://www.nuget.org/packages/{pkg}/{version}", "", pkg_texts))

    modules = os.path.join(prefix, "node_modules")
    packages = []
    for base, dirs, files in os.walk(modules):
        parent = os.path.basename(os.path.dirname(base))
        grandparent = os.path.basename(os.path.dirname(os.path.dirname(base)))
        is_package = parent == "node_modules" or (parent.startswith("@") and grandparent == "node_modules")
        if not is_package or "package.json" not in files:
            continue
        try:
            meta = json.load(open(os.path.join(base, "package.json"), encoding="utf-8"))
        except Exception:
            continue
        if not meta.get("name") or not meta.get("version"):
            continue
        lic = meta.get("license")
        if isinstance(lic, dict):
            lic = lic.get("type")
        if not lic and isinstance(meta.get("licenses"), list):
            lic = " OR ".join(str(x.get("type")) for x in meta["licenses"] if isinstance(x, dict))
        repo = meta.get("repository")
        repo = repo.get("url") if isinstance(repo, dict) else repo
        packages.append((meta["name"], meta["version"], str(lic) if lic else None,
                         repo or meta.get("homepage") or f"https://www.npmjs.com/package/{meta['name']}", _license_texts(base)))
    seen = set()
    for n, v, lic, repo, texts in sorted(packages, key=lambda p: (p[0].lower(), p[1])):
        if (n, v) in seen:
            continue
        seen.add((n, v))
        if not texts and repo and "github.com" in repo:
            m = re.search(r"github\.com[/:]([^/]+/[^/#]+?)(?:\.git)?(?:[/#]|$)", repo)
            spdx, gh_text = _github_license(m.group(1)) if m else (None, None)
            if gh_text:
                texts = [(f"LICENSE (from github.com/{m.group(1)}; the npm package ships none)", gh_text)]
        entries.append((f"{n} {v} (npm)", lic or "UNKNOWN", repo, "", texts))

    lines = [
        "HIDE IDE - THIRD-PARTY NOTICES FOR BUNDLED LANGUAGE SERVERS",
        "",
        "HIDE ships the following third-party components, unmodified, in its LanguageServers folder so that code",
        "intelligence works without installing anything. Each component is licensed to you under its own licence, reproduced",
        "below; those licences apply to that component only and are not modified by the HIDE Proprietary Software",
        "License. HIDE starts these programs as separate processes and talks to them over the Language Server Protocol.",
        "",
        f"Components: {len(entries)}",
        "",
    ]
    lines += [f"  - {t} [{l}]" for t, l, *_ in entries]
    for title, lic, source, note, texts in entries:
        lines += ["", rule, title, f"License: {lic}", f"Source: {source}"]
        if note:
            lines += ["", note]
        if not texts:
            lines += ["", f"(No licence file is included in this package; it declares the licence \"{lic}\". See {source}.)"]
        for fname, text in texts:
            lines += ["", f"--- {fname} ---", text]
    # NuGet packages carry only a licence id: the standard text of each such licence is reproduced once, at the end.
    spdx_ids = sorted({l for t, l, s, n, x in entries if not x and re.fullmatch(r"[A-Za-z0-9.\-]+", l or "")})
    appendix = []
    for sid in spdx_ids:
        try:
            appendix.append((sid, fetch(f"https://raw.githubusercontent.com/spdx/license-list-data/main/text/{sid}.txt").decode("utf-8").strip()))
        except Exception:
            pass
    if appendix:
        lines += ["", rule, "STANDARD LICENCE TEXTS",
                  "Components above that ship no licence file of their own are licensed under the licence they declare; its text follows."]
        for sid, text in appendix:
            lines += ["", f"--- {sid} ---", text]
    lines.append("")
    path = os.path.join(out, "THIRD-PARTY-NOTICES.txt")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    covered = {sid for sid, _ in appendix}
    missing = [t for t, l, s, n, x in entries if not x and l not in covered]
    log(f"THIRD-PARTY-NOTICES.txt: {len(entries)} components, {os.path.getsize(path) // 1024} KB"
        + (f"; no licence text shipped for {len(missing)}: {', '.join(missing[:8])}{'...' if len(missing) > 8 else ''}" if missing else ""))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--rid", required=True, choices=sorted(RIDS))
    ap.add_argument("--out")
    ap.add_argument("--force", action="store_true")
    a = ap.parse_args()
    out = os.path.abspath(a.out or os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "LanguageServers", a.rid))
    os.makedirs(out, exist_ok=True)
    log(f"{a.rid} -> {out}")

    _, node_exe = fetch_node(out, a.rid, a.force)
    # npm has to run on this machine; for another platform's bundle use the Node that runs this script's host.
    host_rid = {"nt": "win-x64"}.get(os.name, "linux-x64")
    host_node = node_exe if a.rid == host_rid else (shutil.which("node") or sys.exit("[language-servers] Node.js is needed on the build machine to install npm packages for another platform"))
    prefix = npm_install(out, host_node, a.force)
    native = fetch_native(out, a.rid, a.force)
    java = fetch_java(out, a.rid, a.force)
    go = fetch_go(out, a.rid, a.force)
    csharp = fetch_csharp(out, a.rid, a.force)
    write_manifest(out, prefix, native, a.rid, java, go, csharp)
    write_notices(out, prefix, a.rid)


if __name__ == "__main__":
    main()



