using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TwitchDownloaderCore.Interfaces;
using TwitchDownloaderCore.Models;

namespace TwitchDownloaderCore.Tools
{
    internal static class SisterVodMerger
    {
        internal static SisterVod[] Plan(SisterVod primary, IEnumerable<SisterVod> selected)
        {
            var sisters = selected.Where(v => v.Id != primary.Id).DistinctBy(v => v.Id).ToArray();
            if (sisters.Any(v => v.Id <= 0 || v.CreatedAt == default
                || !string.Equals(v.StreamerId, primary.StreamerId, StringComparison.Ordinal)
                || !string.Equals(v.Title, primary.Title, StringComparison.Ordinal)))
                throw new ArgumentException("Selected sister VODs must belong to the same streamer and have identical titles.");
            return sisters.Append(primary).OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).ToArray();
        }

        internal static async Task RunAsync(SisterVod primary, IEnumerable<SisterVod> selected,
            string outputPath, string cacheDirectory, string ffmpegPath, ITaskProgress progress,
            Func<SisterVod, string, ITaskProgress, CancellationToken, Task> produceSegment,
            CancellationToken cancellationToken)
        {
            var plan = Plan(primary, selected);
            var directory = Path.Combine(cacheDirectory, $"SisterVods_{primary.Id}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                var paths = new List<string>();
                for (int i = 0; i < plan.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var vod = plan[i];
                    string path = Path.Combine(directory, $"{i:D4}_{vod.Id}{Path.GetExtension(outputPath)}");
                    progress.LogInfo($"Processing VOD {i + 1}/{plan.Length}: {vod.Id} ({vod.CreatedAt:u})");
                    await produceSegment(vod, path, new SegmentProgress(progress, i, plan.Length), cancellationToken);
                    paths.Add(path);
                }

                ReportMergeProgress(progress, "Merging selected VODs", false);
                if (paths.Count == 1)
                    File.Copy(paths[0], outputPath, overwrite: true);
                else
                    await MergeAsync(paths, outputPath, ffmpegPath, directory, progress, cancellationToken);
                ReportMergeProgress(progress, "Complete", true);
            }
            catch
            {
                progress.LogWarning($"Sister VOD processing did not finish. Completed segments and merge logs are retained at {directory}");
                throw;
            }

            try { Directory.Delete(directory, recursive: true); }
            catch (IOException ex) { progress.LogWarning($"Unable to remove sister VOD cache: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { progress.LogWarning($"Unable to remove sister VOD cache: {ex.Message}"); }
        }

        internal static async Task MergeAsync(IReadOnlyList<string> paths, string outputPath, string ffmpegPath,
            string directory, ITaskProgress progress, CancellationToken cancellationToken)
        {
            if (paths.Count < 2)
                throw new ArgumentException("At least two VOD segments are required.", nameof(paths));
            var shapes = new List<MediaShape>();
            for (int i = 0; i < paths.Count; i++)
            {
                var log = Path.Combine(directory, $"probe_{i}.log");
                await FfmpegRunner.RunAsync(ffmpegPath, new[] { "-hide_banner", "-nostdin", "-i", paths[i],
                    "-map", "0:v:0?", "-map", "0:a:0?", "-t", "0", "-f", "null", "-" },
                    directory, log, null, progress, cancellationToken);
                shapes.Add(ParseShape(await File.ReadAllTextAsync(log, cancellationToken)));
            }

            var inputs = paths.ToArray();
            var target = shapes[0];
            if (shapes.Any(shape => shape != target))
            {
                progress.LogInfo("Sister VOD formats differ; normalizing them before merging.");
                bool includeAudio = shapes.Any(shape => shape.HasAudio);
                for (int i = 0; i < paths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReportMergeProgress(progress, $"Preparing VOD {i + 1}/{paths.Count} for merge", false);
                    if (target.HasVideo && !shapes[i].HasVideo)
                        throw new InvalidOperationException("A selected VOD has no video track. Select a video quality available on every VOD.");
                    var normalized = Path.Combine(directory, $"normalized_{i}" + (target.HasVideo ? ".mp4" : ".m4a"));
                    var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", paths[i] };
                    if (includeAudio && !shapes[i].HasAudio)
                        args.AddRange(new[] { "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo" });
                    if (target.HasVideo)
                    {
                        int width = target.Width + target.Width % 2, height = target.Height + target.Height % 2;
                        args.AddRange(new[] { "-map", "0:v:0", "-vf",
                            $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={target.FrameRate}",
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p", "-video_track_timescale", "90000" });
                    }
                    if (includeAudio)
                    {
                        args.AddRange(new[] { "-map", shapes[i].HasAudio ? "0:a:0" : "1:a:0", "-c:a", "aac",
                            "-ar", "48000", "-ac", "2", "-af", "aresample=async=1:first_pts=0" });
                        if (!shapes[i].HasAudio)
                            args.Add("-shortest");
                    }
                    args.AddRange(new[] { "-map_metadata", "-1", "-map_chapters", "-1", normalized });
                    await FfmpegRunner.RunAsync(ffmpegPath, args, directory, Path.Combine(directory, $"normalize_{i}.log"),
                        normalized, progress, cancellationToken);
                    inputs[i] = normalized;
                }
            }

            var list = Path.Combine(directory, "join.ffconcat");
            await File.WriteAllLinesAsync(list, new[] { "ffconcat version 1.0" }.Concat(inputs.Select(path =>
                "file '" + Path.GetFullPath(path).Replace('\\', '/').Replace("'", "'\\''") + "'")), cancellationToken);
            ReportMergeProgress(progress, "Joining selected VODs", false);
            var mergeArgs = new List<string> { "-hide_banner", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", list,
                "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy", "-map_chapters", "-1" };
            if (Path.GetExtension(outputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(outputPath).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
                mergeArgs.AddRange(new[] { "-movflags", "+faststart" });
            mergeArgs.Add(outputPath);
            await FfmpegRunner.RunAsync(ffmpegPath, mergeArgs, directory, Path.Combine(directory, "merge.log"),
                outputPath, progress, cancellationToken);
        }

        private static void ReportMergeProgress(ITaskProgress progress, string action, bool complete)
        {
            progress.SetStatus(action);
            progress.ReportProgress(complete ? 100 : 90);
            if (progress is IDetailedTaskProgress detailed)
                detailed.ReportDetailedProgress(new TaskProgressSnapshot("merge", action, 1, 1, complete ? 100 : 90,
                    complete ? 100 : 0, TimeSpan.Zero, null, "Selected VODs are joined without the offline gaps."));
        }

        private sealed record MediaShape(bool HasVideo, int Width, int Height, string FrameRate, string VideoCodec, string PixelFormat, string TimeBase, string AudioSignature)
        {
            internal bool HasAudio => AudioSignature != "";
        }

        private static MediaShape ParseShape(string log)
        {
            var video = log.Split('\n').FirstOrDefault(line => line.Contains("Video:", StringComparison.Ordinal)) ?? "";
            var audio = log.Split('\n').FirstOrDefault(line => line.Contains("Audio:", StringComparison.Ordinal)) ?? "";
            var size = Regex.Match(video, @"\b(\d{2,5})x(\d{2,5})\b");
            var rate = Regex.Match(video, @"(\d+(?:\.\d+)?) fps");
            if (video != "" && (!size.Success || !rate.Success))
                throw new InvalidOperationException("Unable to determine a VOD's video format for merging.");
            if (video == "" && audio == "")
                throw new InvalidOperationException("A selected VOD has no playable audio or video tracks.");
            return new MediaShape(video != "", size.Success ? int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture) : 0,
                size.Success ? int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture) : 0, rate.Groups[1].Value,
                Regex.Match(video, @"Video: ([^,]+)").Groups[1].Value,
                Regex.Match(video, @"Video: [^,]+, ([^,]+)").Groups[1].Value,
                Regex.Match(video, @"([\d.]+[kM]?) tbn").Groups[1].Value,
                Regex.Match(audio, @"Audio: ([^,]+, \d+ Hz, [^,\r\n]+)").Groups[1].Value);
        }

        private sealed class SegmentProgress : ITaskProgress, IDetailedTaskProgress
        {
            private readonly ITaskProgress _parent;
            private readonly int _index, _count;
            private string _template;
            private readonly object _gate = new();
            private string Prefix => $"VOD {_index + 1}/{_count}: ";
            private int Map(int percent) => (int)((_index + Math.Clamp(percent, 0, 100) / 100d) * 90 / _count);
            internal SegmentProgress(ITaskProgress parent, int index, int count) => (_parent, _index, _count) = (parent, index, count);
            public void SetStatus(string status)
            {
                lock (_gate)
                {
                    _template = null;
                    _parent.SetStatus(Prefix + status);
                }
            }
            public void SetTemplateStatus(string status, int percent) => SetTemplateStatus(status, percent, TimeSpan.Zero, TimeSpan.Zero);
            public void SetTemplateStatus(string status, int percent, TimeSpan time1, TimeSpan time2)
            {
                lock (_gate)
                {
                    _template = status;
                    ReportProgress(percent, time1, time2);
                }
            }
            public void ReportProgress(int percent) => ReportProgress(percent, TimeSpan.Zero, TimeSpan.Zero);
            public void ReportProgress(int percent, TimeSpan time1, TimeSpan time2)
            {
                lock (_gate)
                {
                    if (_template != null)
                        _parent.SetStatus(Prefix + string.Format(_template, percent, time1, time2));
                    _parent.ReportProgress(Map(percent));
                }
            }
            public void ReportDetailedProgress(TaskProgressSnapshot snapshot)
            {
                if (_parent is IDetailedTaskProgress detailed)
                    detailed.ReportDetailedProgress(snapshot with { OverallPercent = Map(snapshot.OverallPercent), Action = Prefix + snapshot.Action });
            }
            public void LogVerbose(string message) => _parent.LogVerbose(message);
            public void LogVerbose(DefaultInterpolatedStringHandler message) => LogVerbose(message.ToStringAndClear());
            public void LogInfo(string message) => _parent.LogInfo(message);
            public void LogInfo(DefaultInterpolatedStringHandler message) => LogInfo(message.ToStringAndClear());
            public void LogWarning(string message) => _parent.LogWarning(message);
            public void LogWarning(DefaultInterpolatedStringHandler message) => LogWarning(message.ToStringAndClear());
            public void LogError(string message) => _parent.LogError(message);
            public void LogError(DefaultInterpolatedStringHandler message) => LogError(message.ToStringAndClear());
            public void LogFfmpeg(string message) => _parent.LogFfmpeg(message);
        }
    }
}
