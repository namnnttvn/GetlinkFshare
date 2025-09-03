using PuppeteerSharp;

namespace GetlinkFshare.Models
{
    public class DownloadInfo
    {
        public string OriginalFshareUrl { get; set; } = default!;
        public string DirectLink { get; set; } = default!;
        public CookieParam[] Cookies { get; set; } = Array.Empty<CookieParam>();
        public string UserAgent { get; set; } = default!;
        public string RefererUrl { get; set; } = default!;
        public string FileName { get; set; } = default!;

        // --- Thêm để forward header ---
        //public string? ContentType { get; set; }
        //public string? ETag { get; set; }
        //public string? LastModified { get; set; }
        //public string? AcceptRanges { get; set; }
    }
}
