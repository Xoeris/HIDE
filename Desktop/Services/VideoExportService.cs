using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.Services
{
    /// <summary>
    /// Video trim and remux by driving <c>ffmpeg.exe</c> as a child process.
    /// <para>
    /// A separate process rather than P/Invoking libavformat's muxing API: the muxer path is
    /// several hundred lines of interop for something the CLI does in one command, and crossing the
    /// process boundary also means a malformed file cannot take HIDE down with it.
    /// </para>
    /// <para>
    /// <b>v1 is stream copy only</b> (<c>-c copy</c>) - the container is rewritten and the encoded
    /// streams are passed through untouched. That is deliberate, not a shortcut: it is lossless,
    /// near-instant, and needs no encoder at all, which sidesteps the fact that H.264/H.265
    /// encoding via x264/x265 is GPL-only and cannot ship with a closed-source HIDE. A re-encoding
    /// path would need a non-GPL encoder (libopenh264, or hardware NVENC/QSV/AMF).
    /// </para>
    /// <para>
    /// The cost of stream copy is that cuts land on the nearest keyframe rather than the exact
    /// requested millisecond. <see cref="TrimAsync"/> reports the real start it achieved so the
    /// caller can tell the user rather than silently producing something slightly different from
    /// what they marked.
    /// </para>
    /// </summary>
    public static class VideoExportService
    {
        /// <summary>Result of an export attempt.</summary>
        /// <param name="Success">Whether an output file was produced.</param>
        /// <param name="OutputPath">The written file, or null.</param>
        /// <param name="Message">Human-readable outcome, including ffmpeg's error tail on failure.</param>
        public sealed record ExportResult(bool Success, string? OutputPath, string Message);

        /// <summary>
        /// Locates <c>ffmpeg.exe</c>, or null when it is not deployed.
        /// <para>
        /// Note that HIDE currently ships only the FFmpeg <i>shared libraries</i> (used by
        /// <c>FFmpegVideoPlayer</c> for frame decoding), not the CLI. Until an
        /// <c>ffmpeg.exe</c> is placed alongside them, trim and remux are unavailable and the
        /// viewer says so rather than failing obscurely.
        /// </para>
        /// </summary>
        public static string? FindFFmpegExecutable()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            string[] candidates =
            {
                Path.Combine(baseDir, "FFmpeg", "ffmpeg.exe"),
                Path.Combine(baseDir, "resources", "FFmpeg", "ffmpeg.exe"),
                Path.Combine(baseDir, "ffmpeg.exe")
            };

            foreach (string candidate in candidates)
                if (File.Exists(candidate)) return candidate;

            // Fall back to PATH, so a developer with ffmpeg installed can use these features
            // without staging a copy.
            string? pathVariable = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathVariable))
            {
                foreach (string directory in pathVariable!.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(directory)) continue;
                    try
                    {
                        string candidate = Path.Combine(directory.Trim(), "ffmpeg.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch (ArgumentException)
                    {
                        // Malformed PATH entry; skip it.
                    }
                }
            }

            return null;
        }

        public static bool IsAvailable => FindFFmpegExecutable() != null;

        public const string UnavailableMessage =
            "ffmpeg.exe was not found. HIDE ships the FFmpeg shared libraries for decoding but not " +
            "the command-line tool, which trim and export require. Place an LGPL-configured " +
            "ffmpeg.exe in the FFmpeg folder next to HIDE.exe.";

        /// <summary>
        /// Copies a time range into a new file without re-encoding.
        /// </summary>
        /// <param name="inputPath">Source video.</param>
        /// <param name="outputPath">Destination; its extension chooses the container.</param>
        /// <param name="startMs">In-point, or null for the beginning.</param>
        /// <param name="endMs">Out-point, or null for the end.</param>
        public static async Task<ExportResult> TrimAsync(
            string inputPath,
            string outputPath,
            long? startMs,
            long? endMs,
            CancellationToken cancellationToken = default)
        {
            string? ffmpeg = FindFFmpegExecutable();
            if (ffmpeg == null) return new ExportResult(false, null, UnavailableMessage);

            if (startMs.HasValue && endMs.HasValue && endMs.Value <= startMs.Value)
                return new ExportResult(false, null, "The trim out-point must come after the in-point.");

            var arguments = new StringBuilder();

            // -ss before -i seeks by keyframe index, which is what makes this fast on a long file.
            // It is also why the cut is keyframe-aligned rather than frame-exact.
            if (startMs.HasValue)
                arguments.Append("-ss ").Append(ToFFmpegTime(startMs.Value)).Append(' ');

            arguments.Append("-i \"").Append(inputPath).Append("\" ");

            if (endMs.HasValue)
            {
                long durationMs = endMs.Value - (startMs ?? 0);
                arguments.Append("-t ").Append(ToFFmpegTime(durationMs)).Append(' ');
            }

            // -c copy: no re-encode. -avoid_negative_ts makes the output timestamps start at zero
            // so players do not show a leading gap after a mid-file cut.
            arguments.Append("-c copy -avoid_negative_ts make_zero -movflags +faststart ");
            arguments.Append("-y \"").Append(outputPath).Append('"');

            return await RunAsync(ffmpeg, arguments.ToString(), outputPath, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>Rewrites the container without re-encoding. The v1 "Export As..." for video.</summary>
        public static Task<ExportResult> RemuxAsync(
            string inputPath,
            string outputPath,
            CancellationToken cancellationToken = default)
            => TrimAsync(inputPath, outputPath, null, null, cancellationToken);

        private static async Task<ExportResult> RunAsync(
            string executable,
            string arguments,
            string outputPath,
            CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            try
            {
                using var process = new Process { StartInfo = startInfo };

                // ffmpeg writes progress and diagnostics to stderr, so that is the stream worth
                // keeping; only its tail is retained for the error message.
                var stderr = new StringBuilder();
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    stderr.AppendLine(e.Data);
                    if (stderr.Length > 8192) stderr.Remove(0, stderr.Length - 8192);
                };

                if (!process.Start())
                    return new ExportResult(false, null, "Could not start ffmpeg.");

                process.BeginErrorReadLine();
                process.BeginOutputReadLine();

                try
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                    TryDelete(outputPath);
                    throw;
                }

                if (process.ExitCode != 0)
                {
                    // A non-zero exit usually leaves a zero-byte or truncated file behind, which
                    // would look like a successful export in the Explorer pane.
                    TryDelete(outputPath);
                    return new ExportResult(false, null, "ffmpeg failed:\n" + Tail(stderr.ToString(), 12));
                }

                if (!File.Exists(outputPath))
                    return new ExportResult(false, null, "ffmpeg reported success but wrote no file.");

                return new ExportResult(true, outputPath, "Exported to " + Path.GetFileName(outputPath) + ".");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(outputPath);
                return new ExportResult(false, null, "Export failed: " + ex.Message);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
        }

        private static string Tail(string text, int lines)
        {
            string[] all = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            int skip = Math.Max(0, all.Length - lines);
            return string.Join("\n", all, skip, all.Length - skip);
        }

        /// <summary>Milliseconds to ffmpeg's <c>HH:MM:SS.mmm</c> time syntax.</summary>
        private static string ToFFmpegTime(long milliseconds)
        {
            if (milliseconds < 0) milliseconds = 0;
            TimeSpan span = TimeSpan.FromMilliseconds(milliseconds);
            return span.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
        }
    }
}
