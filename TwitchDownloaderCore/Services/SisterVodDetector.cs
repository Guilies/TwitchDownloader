using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Services
{
    public static class SisterVodDetector
    {
        public static Task<SisterVod[]> FindAsync(long videoId, VideoInfo video, CancellationToken cancellationToken) =>
            FindAsync(videoId, video, (cursor, token) =>
                TwitchHelper.GetGqlVideos(video.owner.login, cursor, 100, "ARCHIVE", token), cancellationToken);

        internal static async Task<SisterVod[]> FindAsync(long videoId, VideoInfo video,
            Func<string, CancellationToken, Task<GqlVideoSearchResponse>> fetchPage, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(video?.owner?.login) || string.IsNullOrWhiteSpace(video.owner.id))
                throw new InvalidOperationException("The streamer's identity is unavailable; sister VODs could not be checked.");

            var primary = FromVideoInfo(videoId, video);
            var candidates = new List<SisterVod>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = "";
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await fetchPage(cursor, cancellationToken);
                var videos = response?.data?.user?.videos;
                if (videos?.edges == null || videos.pageInfo == null)
                    throw new InvalidOperationException("Twitch returned incomplete archive results; sister VOD detection did not finish.");

                foreach (var edge in videos.edges)
                {
                    var node = edge?.node;
                    if (node != null && long.TryParse(node.id, out long id))
                        candidates.Add(new SisterVod(id, primary.StreamerId, node.title, node.createdAt, node.lengthSeconds, node.previewThumbnailURL));
                }

                if (!videos.pageInfo.hasNextPage)
                    break;
                cursor = videos.edges.LastOrDefault()?.cursor;
                if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                    throw new InvalidOperationException("Twitch returned a non-advancing archive cursor; sister VOD detection did not finish.");
            }

            return FindConnected(primary, candidates);
        }

        public static SisterVod FromVideoInfo(long videoId, VideoInfo video) => new(videoId, video.owner?.id,
            video.title, video.createdAt, video.lengthSeconds, video.thumbnailURLs?.FirstOrDefault());

        internal static SisterVod[] FindConnected(SisterVod primary, IEnumerable<SisterVod> candidates)
        {
            var matching = candidates.Where(v => v.Id > 0 && v.Id != primary.Id && v.LengthSeconds > 0
                    && v.CreatedAt != default && string.Equals(v.StreamerId, primary.StreamerId, StringComparison.Ordinal)
                    && primary.Title != null && string.Equals(v.Title, primary.Title, StringComparison.Ordinal))
                .DistinctBy(v => v.Id).ToArray();
            var connected = new List<SisterVod> { primary };
            bool changed;
            do
            {
                changed = false;
                foreach (var candidate in matching)
                {
                    if (connected.Any(v => v.Id == candidate.Id))
                        continue;
                    if (connected.Any(v => IsReconnect(v, candidate) || IsReconnect(candidate, v)))
                    {
                        connected.Add(candidate);
                        changed = true;
                    }
                }
            } while (changed);

            return connected.Where(v => v.Id != primary.Id).OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).ToArray();
        }

        private static bool IsReconnect(SisterVod earlier, SisterVod later)
        {
            var gap = later.CreatedAt - earlier.EndedAt;
            return earlier.LengthSeconds > 0 && gap >= TimeSpan.Zero && gap <= TimeSpan.FromHours(1);
        }
    }
}
