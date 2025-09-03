using System;
using System.Threading;

namespace GetlinkFshare.Services
{
    /// <summary>
    /// Chính sách giới hạn tải file (in-memory, có thể chỉnh runtime).
    /// Đặt MaxFileSizeBytes = 0 để bỏ giới hạn.
    /// </summary>
    public class DownloadPolicy
    {
        private long _maxFileSizeBytes = 20L * 1024 * 1024 * 1024; // mặc định 10 GiB
        private DateTime _lastUpdatedUtc = DateTime.UtcNow;

        public long GetMaxFileSizeBytes() => Interlocked.Read(ref _maxFileSizeBytes);
        public DateTime GetLastUpdatedUtc() => _lastUpdatedUtc;

        public void SetMaxFileSizeBytes(long bytes)
        {
            if (bytes < 0) bytes = 0; // 0 = no limit
            Interlocked.Exchange(ref _maxFileSizeBytes, bytes);
            _lastUpdatedUtc = DateTime.UtcNow;
        }
    }
}
