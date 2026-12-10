S="C:/Users/Acelbyte/AppData/Local/Temp/claude/D--Home-Projects-Users-Acelbyte-Categories-Programmings/fa344233-fb15-4074-bd5c-41c5da9eff0a/scratchpad"
taskkill //F //IM HIDE.exe >/dev/null 2>&1
rm -rf "$S/ws"; mkdir -p "$S/ws/dirA" "$S/ws/dirB" "$S/ws/dirC"
for f in one two three four; do echo "$f" > "$S/ws/$f.txt"; done; echo x > "$S/ws/dirA/inA.txt"
