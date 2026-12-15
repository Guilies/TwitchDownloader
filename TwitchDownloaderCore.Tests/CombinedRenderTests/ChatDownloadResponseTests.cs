using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Options;
using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Tests.CombinedRenderTests
{
    public sealed class ChatDownloadResponseTests
    {
        private const string EmptyChat = "{\"data\":{\"video\":{\"comments\":{\"edges\":[],\"pageInfo\":{\"hasNextPage\":false}}}}}";

        [Theory]
        [InlineData("null")]
        [InlineData("{\"data\":null}")]
        [InlineData("{\"data\":{\"video\":null}}")]
        [InlineData("{\"data\":{\"video\":{\"comments\":null}}}")]
        public async Task RetriesMissingChatDataAndAcceptsAnEmptyFinalPage(string firstResponse)
        {
            int calls = 0;
            using var client = TwitchGqlClientTests.Client((_, _) => Task.FromResult(
                TwitchGqlClientTests.Response(++calls == 1 ? firstResponse : EmptyChat)));
            var downloader = new ChatDownloader(new ChatDownloadOptions(), StubTaskProgress.Instance, null, client);
            var comments = await downloader.DownloadSection(0..10, "2923691306", DateTime.UtcNow,
                false, new Progress<int>(), CancellationToken.None);
            Assert.Empty(comments);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task EmptyPageWithMorePagesFailsClearlyInsteadOfCrashingOrLooping()
        {
            using var client = TwitchGqlClientTests.Client((_, _) => Task.FromResult(
                TwitchGqlClientTests.Response(EmptyChat.Replace("false", "true"))));
            var downloader = new ChatDownloader(new ChatDownloadOptions(), StubTaskProgress.Instance, null, client);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadSection(
                0..10, "2923691306", DateTime.UtcNow, false, new Progress<int>(), CancellationToken.None));
            Assert.Contains("cursor", error.Message);
        }

        [Fact]
        public async Task FailedChatRangeCancelsAndDrainsOtherRanges()
        {
            int started = 0;
            bool siblingStopped = false;
            var bothStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = TwitchGqlClientTests.Client(async (request, token) =>
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                if (Interlocked.Increment(ref started) == 2)
                    bothStarted.SetResult(true);
                await bothStarted.Task.WaitAsync(token);
                if (body.Contains("\"contentOffsetSeconds\":0"))
                    return TwitchGqlClientTests.Response("{\"errors\":[{\"message\":\"Unauthorized\"}]}");
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                    throw new InvalidOperationException("unreachable");
                }
                finally
                {
                    siblingStopped = true;
                }
            });
            var metadata = new GqlVideoResponse
            {
                data = new VideoData { video = new VideoInfo { lengthSeconds = 100, createdAt = DateTime.UtcNow } }
            };
            var chapters = new GqlVideoChapterResponse
            {
                data = new ChapterData { video = new ChapterVideo { moments = new VideoMomentConnection { edges = new() } } }
            };
            var plan = new ResolvedVideoDownloadPlan(metadata, chapters, Array.Empty<string>(), null!);
            var options = new ChatDownloadOptions { Id = "2923691306", DownloadThreads = 2, TrimEnding = true, TrimEndingTime = 10 };
            var downloader = new ChatDownloader(options, StubTaskProgress.Instance, plan, client);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadChatRootAsync(cancellation.Token));
            Assert.Contains("Unauthorized", error.Message);
            Assert.True(siblingStopped);
            Assert.False(cancellation.IsCancellationRequested);
        }
    }
}
