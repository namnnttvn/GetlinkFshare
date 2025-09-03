using GetlinkFshare.Services;
using GetlinkFshare.SignalRHub;
using GetlinkFshare.Workers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GetlinkFshare.Services
{
    public class PuppeteerWarmupService : IHostedService
    {
        private readonly PuppeteerService _puppeteer;
        private readonly ILogger<PuppeteerWarmupService> _logger;
        private readonly IMemoryCache _cache;
        private readonly IHubContext<FshareInfoHub> _hub;

        public PuppeteerWarmupService(
            PuppeteerService puppeteer,
            ILogger<PuppeteerWarmupService> logger,
            IMemoryCache cache,
            IHubContext<FshareInfoHub> hub)
        {
            _puppeteer = puppeteer;
            _logger = logger;
            _cache = cache;
            _hub = hub;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Warmup bắt đầu...");

            // 1) Đăng nhập toàn bộ account (set IsAllLoginReady)
            await _puppeteer.WarmupAllAccountsAsync(cancellationToken);

            // 2) Lấy info cho TẤT CẢ account đang READY (set IsAllGetInfoReady + snapshot)
            var results = await _puppeteer.GetStorageInfosAsync();

            // 3) Gắn timestamp + cache + GỬI 1 LẦN
            var nowUtc = DateTime.UtcNow;
            foreach (var r in results) if (r.Info != null) r.Info.LastUpdated = nowUtc;

            var cacheEntryOptions = new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromHours(2));
            _cache.Set(FshareInfoWorker.CacheKey, results, cacheEntryOptions);

            var payload = results.Select(x => new { accountId = x.AccountId, info = x.Info }).ToArray();
            await _hub.Clients.All.SendAsync("ReceiveStorageInfo", payload, cancellationToken);

            _logger.LogInformation("Warmup hoàn tất. Ready={Ready}, Pushed={Count}",
                _puppeteer.LastReadyAccountIds.Count, payload.Length);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
