using GetlinkFshare.Models;
using GetlinkFshare.Workers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace GetlinkFshare.SignalRHub
{
    [Authorize]
    public class FshareInfoHub : Hub
    {
        private readonly IMemoryCache _cache;

        public FshareInfoHub(IMemoryCache cache)
        {
            _cache = cache;
        }

        /// <summary>
        /// Khi client mới kết nối: gửi dữ liệu mới nhất nếu có.
        /// Luôn gửi dạng mảng DTO: [{ accountId, info }, ...]
        /// </summary>
        public override async Task OnConnectedAsync()
        {
            // Dạng mới trong cache: list tuple (AccountId, Info)
            if (_cache.TryGetValue<IReadOnlyList<(int AccountId, StorageInfo Info)>>(
                    FshareInfoWorker.CacheKey, out var latestList)
                && latestList != null && latestList.Count > 0)
            {
                var payload = latestList
                    .Where(x => x.Info != null)
                    .Select(x => new { accountId = x.AccountId, info = x.Info })
                    .ToArray();

                await Clients.Caller.SendAsync("ReceiveStorageInfo", payload);
            }
            // Fallback dạng cũ: 1 object StorageInfo
            else if (_cache.TryGetValue<StorageInfo>(FshareInfoWorker.CacheKey, out var latestSingle)
                     && latestSingle != null)
            {
                var payload = new[] { new { accountId = 1, info = latestSingle } };
                await Clients.Caller.SendAsync("ReceiveStorageInfo", payload);
            }

            await base.OnConnectedAsync();
        }
    }
}
