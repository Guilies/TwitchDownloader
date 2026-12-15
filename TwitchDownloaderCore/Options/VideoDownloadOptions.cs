using System;
using System.IO;
using TwitchDownloaderCore.Models;

namespace TwitchDownloaderCore.Options
{
    public class VideoDownloadOptions
    {
        public long Id { get; set; }
        // Explicitly selected sister VODs. Trims apply only to Id; sisters are included in full.
        public SisterVod[] SisterVods { get; set; } = Array.Empty<SisterVod>();
        public string Quality { get; set; }
        public string Filename { get; set; }
        public bool TrimBeginning { get; set; }
        public TimeSpan TrimBeginningTime { get; set; }
        public bool TrimEnding { get; set; }
        public TimeSpan TrimEndingTime { get; set; }
        public int DownloadThreads { get; set; }
        public int ThrottleKib { get; set; }
        public string Oauth { get; set; }
        public string FfmpegPath { get; set; }
        public string TempFolder { get; set; }
        public Func<DirectoryInfo[], DirectoryInfo[]> CacheCleanerCallback { get; set; }
        public Func<FileInfo, FileInfo> FileCollisionCallback { get; set; } = info => info;
        public VideoTrimMode TrimMode { get; set; }
        public bool DelayDownload { get; set; }

        internal VideoDownloadOptions ForSegment(long id, string filename)
        {
            var copy = (VideoDownloadOptions)MemberwiseClone();
            copy.Id = id;
            copy.Filename = filename;
            copy.SisterVods = Array.Empty<SisterVod>();
            copy.TrimBeginning = id == Id && TrimBeginning;
            copy.TrimEnding = id == Id && TrimEnding;
            copy.DelayDownload = false;
            copy.FileCollisionCallback = info => info;
            copy.CacheCleanerCallback = _ => Array.Empty<DirectoryInfo>();
            return copy;
        }
    }
}
