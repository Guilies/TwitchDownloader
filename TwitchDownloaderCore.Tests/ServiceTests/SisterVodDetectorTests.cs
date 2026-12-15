using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Options;
using TwitchDownloaderCore.Services;
using TwitchDownloaderCore.Tools;
using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Tests.ServiceTests
{
    public sealed class SisterVodDetectorTests
    {
        private static readonly DateTime Start = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        private static SisterVod Vod(long id, double minutes, int durationMinutes = 30) =>
            new(id, "streamer", "Same exact title", Start.AddMinutes(minutes), durationMinutes * 60, "https://example.test/thumbnail.jpg");

        [Theory]
        [InlineData(30, true)]
        [InlineData(30.01, true)]
        [InlineData(90, true)]
        [InlineData(90.01, false)]
        [InlineData(29.99, false)]
        public void RequiresNonOverlappingRestartWithinOneHour(double nextStart, bool matches)
        {
            var result = SisterVodDetector.FindConnected(Vod(1, 0), new[] { Vod(2, nextStart) });
            Assert.Equal(matches, result.Length == 1);
        }

        [Fact]
        public void MatchesExactTitleAndStreamerAndSkipsInvalidCandidates()
        {
            var primary = Vod(1, 0);
            var result = SisterVodDetector.FindConnected(primary, new[]
            {
                Vod(2, 40), Vod(3, 40) with { StreamerId = "someone else" },
                Vod(4, 40) with { Title = "same exact title" }, Vod(5, 40) with { Title = "Same exact title " },
                Vod(6, 40) with { LengthSeconds = 0 }, Vod(0, 40), Vod(7, 40) with { CreatedAt = default }, primary
            });
            Assert.Equal(2, Assert.Single(result).Id);
        }

        [Fact]
        public void FindsEarlierAndLaterReconnectsAcrossAChainAndDeduplicatesIds()
        {
            var result = SisterVodDetector.FindConnected(Vod(3, 100), new[]
            {
                Vod(6, 1500), Vod(4, 145), Vod(1, 0), Vod(2, 50), Vod(5, 220), Vod(1, 0)
            });
            Assert.Equal(new long[] { 1, 2, 4, 5 }, result.Select(v => v.Id));
        }

        [Fact]
        public async Task SearchesAllArchivePagesSoOlderReconnectsAreNotMissed()
        {
            var metadata = new VideoInfo
            {
                owner = new VideoOwner { id = "streamer", login = "streamer_login" },
                title = "Same exact title", lengthSeconds = 1800, createdAt = Start.AddMinutes(100)
            };
            var seen = new List<string>();
            Task<GqlVideoSearchResponse> Fetch(string cursor, CancellationToken token)
            {
                seen.Add(cursor);
                return Task.FromResult(cursor switch
                {
                    "" => Page(Vod(4, 145), true, "page2"),
                    "page2" => Page(Vod(2, 50), true, "page3"),
                    _ => Page(Vod(1, 0), false, "end")
                });
            }
            var result = await SisterVodDetector.FindAsync(3, metadata, Fetch, CancellationToken.None);
            Assert.Equal(new long[] { 1, 2, 4 }, result.Select(v => v.Id));
            Assert.Equal(new[] { "", "page2", "page3" }, seen);
        }

        [Fact]
        public async Task RepeatedPaginationCursorFailsClearly()
        {
            var metadata = Metadata();
            await Assert.ThrowsAsync<InvalidOperationException>(() => SisterVodDetector.FindAsync(1, metadata,
                (_, _) => Task.FromResult(Page(Vod(2, 40), true, "same")), CancellationToken.None));
        }

        [Fact]
        public async Task CancelledSearchDoesNotRequestAnotherPage()
        {
            int calls = 0;
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SisterVodDetector.FindAsync(1, Metadata(),
                (_, _) =>
                {
                    calls++;
                    cancellation.Cancel();
                    return Task.FromResult(Page(Vod(2, 40), true, "page2"));
                }, cancellation.Token));
            Assert.Equal(1, calls);
        }

        [Fact]
        public void MergePlanUsesOnlySelectedSistersAndOrdersChronologically()
        {
            var result = SisterVodMerger.Plan(Vod(3, 100), new[] { Vod(4, 145), Vod(1, 0), Vod(4, 145) });
            Assert.Equal(new long[] { 1, 3, 4 }, result.Select(v => v.Id));
            Assert.DoesNotContain(result, v => v.Id == 2);
        }

        [Fact]
        public void MergePlanRejectsOtherStreamersOrTitles()
        {
            Assert.Throws<ArgumentException>(() => SisterVodMerger.Plan(Vod(1, 0), new[] { Vod(2, 40) with { StreamerId = "other" } }));
            Assert.Throws<ArgumentException>(() => SisterVodMerger.Plan(Vod(1, 0), new[] { Vod(2, 40) with { Title = "other" } }));
        }

        [Fact]
        public void SegmentOptionsPreservePrimaryTrimsAndIncludeSistersInFullWithoutRecursion()
        {
            var vod = new VideoDownloadOptions
            {
                Id = 1, Filename = "output.mp4", SisterVods = new[] { Vod(2, 40) },
                TrimBeginning = true, TrimBeginningTime = TimeSpan.FromSeconds(3),
                TrimEnding = true, TrimEndingTime = TimeSpan.FromSeconds(12), Quality = "1080p60", Oauth = "test"
            };
            var original = vod.ForSegment(1, "original.mp4");
            var sister = vod.ForSegment(2, "sister.mp4");
            Assert.True(original.TrimBeginning && original.TrimEnding);
            Assert.Equal(TimeSpan.FromSeconds(3), original.TrimBeginningTime);
            Assert.False(sister.TrimBeginning || sister.TrimEnding);
            Assert.Equal("1080p60", sister.Quality);
            Assert.Equal("test", sister.Oauth);
            Assert.Empty(original.SisterVods);
            Assert.Empty(sister.SisterVods);
            Assert.Single(vod.SisterVods);
            Assert.Equal("output.mp4", vod.Filename);

            var combined = new CombinedRenderOptions
            {
                Id = 1, TrimBeginning = true, TrimEnding = true, SisterVods = vod.SisterVods,
                OutputFile = "final.mp4", Framerate = 60, ChatWidthUnits = 3,
                Encoder = CombinedRenderEncoder.AutoHardware, RenderProfile = CombinedRenderSpeedProfile.Fast
            };
            var combinedSister = combined.ForSegment(2, "sister.mp4");
            Assert.False(combinedSister.TrimBeginning || combinedSister.TrimEnding);
            Assert.True(combined.ForSegment(1, "primary.mp4").TrimBeginning);
            Assert.Equal(60, combinedSister.Framerate);
            Assert.Equal(3, combinedSister.ChatWidthUnits);
            Assert.Equal(CombinedRenderEncoder.AutoHardware, combinedSister.Encoder);
            Assert.Equal(CombinedRenderSpeedProfile.Fast, combinedSister.RenderProfile);
            Assert.Empty(combinedSister.SisterVods);
            Assert.Equal("final.mp4", combined.OutputFile);
        }

        private static VideoInfo Metadata() => new()
        {
            owner = new VideoOwner { id = "streamer", login = "streamer_login" },
            title = "Same exact title", lengthSeconds = 1800, createdAt = Start
        };

        private static GqlVideoSearchResponse Page(SisterVod vod, bool hasNext, string cursor) => new()
        {
            data = new VideoSearchData
            {
                user = new VideoUser
                {
                    videos = new Videos
                    {
                        edges = new() { new() { cursor = cursor, node = new VideoNode
                        {
                            id = vod.Id.ToString(), title = vod.Title, createdAt = vod.CreatedAt,
                            lengthSeconds = vod.LengthSeconds, previewThumbnailURL = vod.ThumbnailUrl
                        } } },
                        pageInfo = new PageInfo { hasNextPage = hasNext }
                    }
                }
            }
        };
    }
}
