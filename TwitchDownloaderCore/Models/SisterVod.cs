using System;

namespace TwitchDownloaderCore.Models
{
    public sealed record SisterVod(long Id, string StreamerId, string Title, DateTime CreatedAt,
        int LengthSeconds, string ThumbnailUrl)
    {
        public DateTime EndedAt => CreatedAt.AddSeconds(LengthSeconds);
    }
}
