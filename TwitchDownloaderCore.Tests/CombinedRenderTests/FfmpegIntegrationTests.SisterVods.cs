using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Tools;

namespace TwitchDownloaderCore.Tests.CombinedRenderTests
{
    public sealed partial class FfmpegIntegrationTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("Category", "Integration")]
        public async Task SisterVodMergePreservesOrderDurationAndAudioAcrossFormatChanges(bool differentFormats)
        {
            if (!TryResolveFfmpeg(out var ffmpeg, out var ffprobe))
            {
                _output.WriteLine("FFmpeg or FFprobe unavailable; media integration check not run.");
                return;
            }
            var directory = CreateTestDirectory();
            try
            {
                var first = Path.Combine(directory, "first.mp4");
                var second = Path.Combine(directory, "second.mp4");
                var output = Path.Combine(directory, "joined.mp4");
                await CreateSegment(first, "red", "160x90", "10", "440");
                await CreateSegment(second, "blue", differentFormats ? "128x72" : "160x90", differentFormats ? "15" : "10", "880");
                await SisterVodMerger.MergeAsync(new[] { first, second }, output, ffmpeg, directory, StubTaskProgress.Instance, CancellationToken.None);
                using var probe = await ProbeAsync(ffprobe, output, directory);
                double duration = ParseSeconds(probe.RootElement.GetProperty("format"), "duration");
                Assert.InRange(duration, 1.95, 2.2);
                var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                var video = Assert.Single(streams, stream => stream.GetProperty("codec_type").GetString() == "video");
                Assert.Equal(160, video.GetProperty("width").GetInt32());
                Assert.Equal(90, video.GetProperty("height").GetInt32());
                Assert.Single(streams, stream => stream.GetProperty("codec_type").GetString() == "audio");
                await CheckFrame("0.2", red: true);
                await CheckFrame("1.5", red: false);

                async Task CreateSegment(string path, string color, string size, string rate, string frequency) =>
                    await FfmpegRunner.RunAsync(ffmpeg, new[] { "-y", "-f", "lavfi", "-i", $"color=c={color}:s={size}:r={rate}:d=1",
                        "-f", "lavfi", "-i", $"sine=frequency={frequency}:sample_rate=48000:duration=1", "-c:v", "libx264", "-preset", "ultrafast",
                        "-pix_fmt", "yuv420p", "-c:a", "aac", path }, directory, path + ".log", path, StubTaskProgress.Instance, CancellationToken.None);

                async Task CheckFrame(string timestamp, bool red)
                {
                    var raw = Path.Combine(directory, $"frame{timestamp}.rgb");
                    await FfmpegRunner.RunAsync(ffmpeg, new[] { "-y", "-ss", timestamp, "-i", output, "-frames:v", "1", "-vf", "scale=1:1",
                        "-f", "rawvideo", "-pix_fmt", "rgb24", raw }, directory, raw + ".log", raw, StubTaskProgress.Instance, CancellationToken.None);
                    var bytes = await File.ReadAllBytesAsync(raw);
                    Assert.Equal(3, bytes.Length);
                    Assert.True(red ? bytes[0] > 200 && bytes[2] < 40 : bytes[2] > 200 && bytes[0] < 40);
                }
            }
            finally { DeleteTestDirectory(directory); }
        }

        [Fact]
        [Trait("Category", "Integration")]
        public async Task SisterVodAudioOnlyMergeProducesSummedAudio()
        {
            if (!TryResolveFfmpeg(out var ffmpeg, out var ffprobe))
            {
                _output.WriteLine("FFmpeg or FFprobe unavailable; media integration check not run.");
                return;
            }
            var directory = CreateTestDirectory();
            try
            {
                var inputs = new[] { Path.Combine(directory, "one.m4a"), Path.Combine(directory, "two.m4a") };
                foreach (var path in inputs)
                    await FfmpegRunner.RunAsync(ffmpeg, new[] { "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "aac", path },
                        directory, path + ".log", path, StubTaskProgress.Instance, CancellationToken.None);
                var output = Path.Combine(directory, "joined.m4a");
                await SisterVodMerger.MergeAsync(inputs, output, ffmpeg, directory, StubTaskProgress.Instance, CancellationToken.None);
                using var probe = await ProbeAsync(ffprobe, output, directory);
                Assert.InRange(ParseSeconds(probe.RootElement.GetProperty("format"), "duration"), 1.95, 2.2);
                Assert.Equal("audio", Assert.Single(probe.RootElement.GetProperty("streams").EnumerateArray()).GetProperty("codec_type").GetString());
            }
            finally { DeleteTestDirectory(directory); }
        }

        [Fact]
        public async Task SisterVodCancellationStopsBeforeProducingTheNextVod()
        {
            var directory = CreateTestDirectory();
            using var cancellation = new CancellationTokenSource();
            try
            {
                int calls = 0;
                var primary = new SisterVod(1, "streamer", "title", DateTime.UtcNow, 10, "");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SisterVodMerger.RunAsync(primary,
                    new[] { primary with { Id = 2, CreatedAt = primary.CreatedAt.AddMinutes(1) } }, Path.Combine(directory, "out.mp4"),
                    directory, "ffmpeg", StubTaskProgress.Instance, (_, _, _, token) =>
                    {
                        calls++;
                        cancellation.Cancel();
                        return Task.CompletedTask;
                    }, cancellation.Token));
                Assert.Equal(1, calls);
            }
            finally { DeleteTestDirectory(directory); }
        }
    }
}
