# Assistant chat test log

Run on 2026-09-21 against the real HIDE window (Windows, real mouse and keyboard through the scripts in `Tests/chat-suite`), workspace = a scratch folder recreated before every test, approval mode "Full", effort Pro / Medium, provider = the OpenAI-compatible router `router.juan.web.id/v1`.

Models offered by the router: `claude-sonnet-4-6`, `claude-opus-4-8`, `claude-opus-4-6-thinking`.
Result files: `chat-suite/run1-results` (first full run, 14 tests per model) and `chat-suite/retry-results` (re-run after the fixes below).

## Verdict per point

| # | Point | Result |
|---|---|---|
| 1 | Send chat | **Working.** "Say hi in five words" answered on every model in 6-24 s. |
| 2 | Response quality | **Good** on Sonnet 4.6 and Opus 4.8 (every reply I read was correct, short and stated what it did). Opus 4.6 thinking: good while it had quota, see "Router quota" below. One **bad** reply before the fixes: Assistant said "Done!" for a task that had emptied the file (see bug 3). No "idiot" replies seen. Only some replies were read from screenshots; the pass/fail column is from the file system, not from opinion. |
| 3 | Read, copy, move, rename, delete, create dir and file | **Working** on all three models (T2 and T3a-T3f, 7 tests on 3 models = 21/21 runs passed). |
| 4 | Batch and multiple actions | Create + rename + delete of three files (T4a) passed on all three models. Creating five files (T4b) **failed on all three** in the first run (bug 2) and **passes after the fix** (Sonnet 5/5, Opus 4.8 5/5). |
| 5 | Performance and stability by model | See the table below. Sonnet was fastest and most stable; Opus 4.8 about twice as slow; Opus 4.6 thinking was fine until the router account ran out of credit. |
| 6 | Add, remove, go to, read lines in files | Read lines passed everywhere. Add / remove / replace worked, but "remove line 3" **emptied the file on every model** (bug 3); after the fix and the new line tools Sonnet passes all of insert, delete-range, go-to-line, add and remove. |
| 7 | Walkthrough and fixes | Six bugs found and fixed, listed below. Not everything is re-verified on every model, and that is stated where it applies. |

## Performance and stability

Seconds are per task from pressing Enter until the chat stopped changing (excluding the "hi" test).

| Model | First run (14 tests) | Avg | Median | Slowest | Re-run after fixes (7 tests) |
|---|---|---|---|---|---|
| claude-sonnet-4-6 | 12 pass / 2 fail | 13.7 s | 12 s | 34 s | **7 / 7 pass** (avg 18.5 s) |
| claude-opus-4-8 | 12 pass / 2 fail | 25.5 s | 21 s | 49 s | 5 / 7 pass; the 2 failures happened when the router returned 403 quota errors, not an editing error |
| claude-opus-4-6-thinking | 11 pass / 3 fail | 22.4 s | 15 s | 64 s | 2 / 7 pass; 5 runs answered `403 insufficient_user_quota` |

Stability notes:
- Before the retry fix the router returned an **empty body** now and then for Sonnet and Opus thinking (measured directly: 2 of 3 quick calls). Assistant now retries up to 3 times.
- Opus 4.8 needs about 20-25 s before the first token, so a task that "looks idle" for 15 s is not necessarily finished. The test harness had to wait 45 s for it.
- **Router quota:** near the end of the run the router account showed `insufficient_user_quota` (about $0.10 left, roughly $0.21 needed per request). That stopped Opus 4.8 and Opus thinking tests. This is an account problem, not a Assistant bug. Re-run T6e / T6f on those two models after topping up.

## First full run (before fixes)

| Test | What was asked | Sonnet | Opus 4.8 | Opus thinking |
|---|---|---|---|---|
| T1 | Say hi in five words | pass | pass | pass |
| T2 | Read `one.txt` | pass | pass | pass |
| T3a | Create dir `docs` + file `hello.txt` | pass | pass | pass |
| T3b | Copy | pass | pass | pass |
| T3c | Move | pass | pass | pass |
| T3d | Rename | pass | pass | pass |
| T3e | Delete | pass | pass | pass |
| T3f | Nested dirs `a/b/c` | pass | pass | pass |
| T4a | Create 3 files, rename, delete one | pass | pass | pass |
| T4b | Create 5 files in a folder, list | **fail (4/5)** | **fail (4/5)** | **fail (4/5)** |
| T6a | Read lines 9-11 | pass | pass | pass |
| T6b | Insert a function after line 5 | pass | pass | fail |
| T6c | Remove line 3 | **fail (file empty)** | **fail (file empty)** | **fail (file empty)** |
| T6d | Change a value inside a line | pass | pass | pass |

## Re-run after the fixes

| Test | Sonnet | Opus 4.8 | Opus thinking |
|---|---|---|---|
| T1 hi | pass | pass | pass |
| T4b five files | **pass 5/5** | **pass 5/5** | 403 quota |
| T6b add after line 5 | pass | pass | 403 quota |
| T6c remove line 3 | **pass (19 lines)** | **pass (19 lines)** | 403 quota |
| T6e insert `# header` at top | **pass** | not judged (403 quota on the repeat) | 403 quota |
| T6f delete lines 10-12 | **pass** | not judged (403 quota) | 403 quota |
| T6g go to line 15 | pass | pass | pass |

`T6f` failed once on Sonnet earlier in the re-run because the model used line numbers it remembered from the previous test (the harness restores the file between tests, the chat does not). After that I added rule 8 to the prompt ("re-read with xcu.lines before a line edit"); it passed on the next Sonnet run.

## Bugs found and fixed

1. **Every tool task failed on the router with 400 `tool_result.tool_use_id: Field required`.** Assistant stores tool results as role "tool"; the router turns that into a native tool result that needs an id. Now sent as a user message tagged `[Tool result]`, neighbouring same-role turns merged (`OpenAIInferenceProvider`).
2. **Router errors were hidden and transient failures were fatal.** Any HTTP error showed "couldn't reach the model service - check that it is running". Now the provider retries empty replies, 429 and 5xx up to 3 times with a growing pause, and every other error shows what the service answered (status + message), so the quota problem above is visible.
3. **Data loss: "remove line 3" left `app.py` empty.** The file tool had no line operations and the model fell back to `write` / `edit`; `edit` failed on Windows line endings and an empty `write` wiped the file. Fixed by: a guard that refuses to overwrite a non-empty file with empty content; `edit` / `replace` that also match when the file uses CRLF and the model wrote LF; an error for an empty `old_str`.
4. **Batches stopped after four calls.** A runaway-loop brake capped each tool at 4 calls per task (`MAX_SAME_TOOL_CALLS`), so the fifth `xcu.write` ended the task. Raised to 40; identical repeated calls are still caught by the exact-match guard.
5. **No way to work by line number.** New tools `xcu.lines` (numbered range, or a window around a line = "go to"), `xcu.insert`, `xcu.delete_lines`, `xcu.replace_lines`. They keep the file's line endings and trailing newline and validate the range.
6. **Stale line numbers.** New rule 8 in Assistant's prompt: files change outside the chat; re-read with `xcu.lines` before a line-based edit.

## Also fixed while testing

- Chat status chip was always red, even with a folder open (colors were being overwritten by theme resources).
- Model picker: "+ Add Models..." (import `.gguf` / `.xesc`), opens upward, checkmark on the active model, file-type detection by magic bytes, friendlier model names, no false "ready (Ollama)".

## Not verified / open

- **Opus 4.8 and Opus thinking on T6e / T6f** (insert at top, delete a range) with the new tools: blocked by the router quota, re-run after topping up.
- **Chat auto-scroll:** in several screenshots the chat view was not scrolled to the newest message while the answer was still arriving. Not investigated.
- **The local model** `Spark-X2.5-4B-Q4_K_M.gguf` could not be loaded: its architecture `spark2_5` is unknown to the bundled llama.cpp (LLamaSharp 0.27.0), in the WPF app as well. It needs a llama.cpp build that supports that architecture.
- Approval mode was "Full" for all tests; Manual and Auto approval dialogs were not exercised.
- Only Pro effort was run; Max effort and the "thinking" toggle were not compared.

## Re-running

```powershell
cd Tests\chat-suite
# edit the paths at the top of h.ps1 (Exe) and reset_ws.sh first
powershell -ExecutionPolicy Bypass -File suite.ps1 -Model claude-sonnet-4-6 -Set full   # full | core | code | retry
```

The suite drives the real window with the mouse and keyboard, so leave the machine alone while it runs. `QUIET=45` (environment variable) lengthens the idle wait for slow models.
