using GetlinkFshare.Services;
using GetlinkFshare.SignalRHub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;

namespace GetlinkFshare.Controllers
{
    [ApiController]
    [Route("api/admin/accounts")]
    [Authorize(Roles = "Admin")]
    public class AdminAccountsController : ControllerBase
    {
        private readonly PuppeteerService _puppeteer;
        private readonly IMemoryCache _cache;
        private readonly IHubContext<FshareInfoHub> _hub;

        public AdminAccountsController(PuppeteerService puppeteer, IMemoryCache cache, IHubContext<FshareInfoHub> hub)
        {
            _puppeteer = puppeteer;
            _cache = cache;
            _hub = hub;
        }

        public record AddWithCredsRequest(string Username, string Password, string? LoginUrl, bool ForceNew = true, bool KeepOverride = false);

        /// <summary>
        /// Thêm một account hoạt động (login + lấy info + broadcast) bằng cred truyền vào.
        /// Nếu accountId đang READY -> trả 409.
        /// </summary>
        [HttpPost("{accountId:int}/add-creds")]
        public async Task<IActionResult> AddWithCreds(int accountId, [FromBody] AddWithCredsRequest req, CancellationToken ct)
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return BadRequest("Thiếu Username/Password.");

            if (_puppeteer.IsAccountReady(accountId))
                return Conflict(new { accountId, error = "Account is already READY." });

            var loginUrl = string.IsNullOrWhiteSpace(req.LoginUrl) ? "https://www.fshare.vn/site/login" : req.LoginUrl.Trim();
            _puppeteer.SetCredOverride(accountId, loginUrl, req.Username.Trim(), req.Password);

            try
            {
                var ok = await _puppeteer.AddOrRefreshAccountAsync(accountId, _cache, _hub, ct, forceNew: req.ForceNew);
                if (!req.KeepOverride) _puppeteer.ClearCredOverride(accountId);

                return ok ? Ok(new { accountId, status = "added" })
                          : StatusCode(500, new { accountId, status = "failed" });
            }
            catch (InvalidOperationException ioex) // bị chặn do READY
            {
                if (!req.KeepOverride) _puppeteer.ClearCredOverride(accountId);
                return Conflict(new { accountId, error = ioex.Message });
            }
        }

        /// <summary>
        /// Thêm account dựa theo appsettings (không truyền cred).
        /// Nếu accountId đang READY -> trả 409.
        /// </summary>
        [HttpPost("{accountId:int}/add")]
        public async Task<IActionResult> AddFromConfig(int accountId, CancellationToken ct)
        {
            if (_puppeteer.IsAccountReady(accountId))
                return Conflict(new { accountId, error = "Account is already READY." });

            try
            {
                var ok = await _puppeteer.AddOrRefreshAccountAsync(accountId, _cache, _hub, ct, forceNew: false);
                return ok ? Ok(new { accountId, status = "added" })
                          : StatusCode(500, new { accountId, status = "failed" });
            }
            catch (InvalidOperationException ioex)
            {
                return Conflict(new { accountId, error = ioex.Message });
            }
        }
        [HttpPost("{accountId:int}/close-notready")]
        public async Task<ActionResult<bool>> CloseBrowserIfNotReadyAsync(
            int accountId,
            [FromQuery] bool deleteProfile = false)
        {
            var closed = await _puppeteer.CloseBrowserIfNotReadyAsync(accountId, deleteProfile);
            return Ok(closed);
        }
    }
}
