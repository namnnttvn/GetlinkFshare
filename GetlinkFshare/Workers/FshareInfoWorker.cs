using GetlinkFshare.Models;
using GetlinkFshare.Services;
using GetlinkFshare.SignalRHub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GetlinkFshare.Workers
{
    public class FshareInfoWorker : BackgroundService
    {
        private readonly ILogger<FshareInfoWorker> _logger;
        private readonly PuppeteerService _puppeteerService;
        private readonly IHubContext<FshareInfoHub> _hubContext;
        private readonly IMemoryCache _cache;

        public const string CacheKey = "LatestStorageInfo";

        public FshareInfoWorker(
            ILogger<FshareInfoWorker> logger,
            PuppeteerService puppeteerService,
            IHubContext<FshareInfoHub> hubContext,
            IMemoryCache cache)
        {
            _logger = logger;
            _puppeteerService = puppeteerService;
            _hubContext = hubContext;
            _cache = cache;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Fshare Info Worker: hourly loop started.");

            // Warmup & initial push đã được PuppeteerWarmupService xử lý.
            // Ở đây chỉ chạy mỗi đầu giờ.
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTime.Now;
                var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1);
                var delay = next - now;

                try { await Task.Delay(delay, stoppingToken); }
                catch (TaskCanceledException) { break; }

                await PushOnceAsync(stoppingToken);
            }
        }

        private async Task PushOnceAsync(CancellationToken ct)
        {
            var results = await _puppeteerService.GetStorageInfosAsync();
            if (results == null || results.Count == 0)
            {
                _logger.LogWarning("Hourly: no storage info collected.");
                return;
            }

            var nowUtc = DateTime.UtcNow;
            foreach (var item in results) if (item.Info != null) item.Info.LastUpdated = nowUtc;

            var options = new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromHours(2));
            _cache.Set(CacheKey, results, options);

            var payload = results.Select(x => new { accountId = x.AccountId, info = x.Info }).ToArray();
            await _hubContext.Clients.All.SendAsync("ReceiveStorageInfo", payload, ct);

            _logger.LogInformation("Hourly push: {Count} account(s).", payload.Length);
        }
    }
}
