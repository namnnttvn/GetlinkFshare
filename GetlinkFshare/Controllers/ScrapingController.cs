using GetlinkFshare.Exceptions;
using GetlinkFshare.Models;
using GetlinkFshare.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using System.Net;
using System.Text.RegularExpressions;

namespace GetlinkFshare.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ScrapingController : ControllerBase
    {
        private static readonly Regex FshareFileUrlRegex = new(@"^https:\/\/(?:www\.)?fshare\.vn\/file\/[A-Za-z0-9]+(?:[\/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly PuppeteerService _puppeteerService;
        private readonly ILogger<ScrapingController> _logger;
        private readonly IMemoryCache _cache;
        private readonly DownloadPolicy _downloadPolicy;
        public ScrapingController(PuppeteerService puppeteerService, ILogger<ScrapingController> logger, IMemoryCache cache, DownloadPolicy downloadPolicy)
        {
            _puppeteerService = puppeteerService;
            _logger = logger;
            _cache = cache;
            _downloadPolicy = downloadPolicy;
        }


        [HttpGet("prepare-download")]
        [Authorize]
        public async Task<IActionResult> PrepareDownload( [FromQuery] string fshareUrl, [FromQuery] string? filePassword = null,  [FromQuery] int accountId = 1)
        {
            var url = (fshareUrl ?? string.Empty).Trim();

            // Chỉ cho phép đúng mẫu https://(www.)?fshare.vn/file/<Mã>[optional stuff]
            if (!FshareFileUrlRegex.IsMatch(url))
                return BadRequest("URL Fshare không hợp lệ. Yêu cầu dạng: https://www.fshare.vn/file/<Mã>");

            if (accountId <= 0)
                return BadRequest("accountId không hợp lệ.");

            try
            {
                var downloadInfo = await _puppeteerService.GetDownloadInfoAsync(
                    fshareUrl: url,
                    accountId: accountId,
                    filePassword: filePassword);

                if (downloadInfo == null)
                    return StatusCode(500, "Không thể lấy thông tin tải file từ Fshare.");

                var token = Guid.NewGuid().ToString();
                var cacheEntryOptions = new MemoryCacheEntryOptions()
                    .SetSlidingExpiration(TimeSpan.FromHours(2));

                _cache.Set(token, downloadInfo, cacheEntryOptions);

                var proxyUrl = Url.Action("ExecuteDownload", "Scraping", new { token }, Request.Scheme);

                return Ok(new { proxyUrl, fileName = downloadInfo.FileName });
            }
            catch (PasswordRequiredException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (PasswordIncorrectException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PrepareDownload failed for {Url} (accountId={AccountId})", url, accountId);
                return StatusCode(500, "Có lỗi khi xử lý link Fshare.");
            }
        }



        [HttpGet("execute-download")]
        [AllowAnonymous]
        public async Task ExecuteDownload([FromQuery] string token)
        {
            if (string.IsNullOrEmpty(token) || !_cache.TryGetValue(token, out DownloadInfo downloadInfo))
            {
                Response.StatusCode = StatusCodes.Status400BadRequest;
                await Response.WriteAsync("Link tải không hợp lệ hoặc đã hết hạn.");
                return;
            }

            // Chỉ coi là browser khi request là điều hướng thật (Fetch Metadata)
            static bool LooksLikeBrowser(HttpRequest req)
            {
                var mode = req.Headers["Sec-Fetch-Mode"].ToString();
                var site = req.Headers["Sec-Fetch-Site"].ToString();
                var dest = req.Headers["Sec-Fetch-Dest"].ToString();
                return mode.Equals("navigate", StringComparison.OrdinalIgnoreCase) &&
                       (site.Equals("same-origin", StringComparison.OrdinalIgnoreCase) ||
                        site.Equals("same-site", StringComparison.OrdinalIgnoreCase)) &&
                       (dest.Equals("document", StringComparison.OrdinalIgnoreCase) ||
                        dest.Equals("empty", StringComparison.OrdinalIgnoreCase));
            }

            var fromBrowser = LooksLikeBrowser(Request);
            var hasRange = Request.Headers.TryGetValue("Range", out var clientRange);

            // Cookies Fshare cho upstream
            var jar = new CookieContainer();
            foreach (var c in downloadInfo.Cookies)
            {
                var ck = new Cookie
                {
                    Name = c.Name,
                    Value = c.Value,
                    Domain = c.Domain,
                    Path = c.Path,
                    Secure = c.Secure ?? false,
                    HttpOnly = c.HttpOnly ?? false
                };
                if (c.Expires.HasValue && c.Expires.Value > 0)
                    ck.Expires = DateTimeOffset.FromUnixTimeSeconds((long)c.Expires.Value).DateTime;
                jar.Add(ck);
            }

            using var handler = new HttpClientHandler { CookieContainer = jar, UseCookies = true };
            using var client = new HttpClient(handler);

            // 1 lần GET lên upstream, chỉ đọc headers trước
            using var req = new HttpRequestMessage(HttpMethod.Get, downloadInfo.DirectLink);
            req.Headers.UserAgent.ParseAdd(downloadInfo.UserAgent);
            req.Headers.Referrer = new Uri(downloadInfo.RefererUrl);
            if (hasRange) req.Headers.TryAddWithoutValidation("Range", clientRange.ToString());

            using var up = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);

            
            var limitBytes = _downloadPolicy.GetMaxFileSizeBytes();


            long? totalLen = null;
            if (hasRange)
            {
                // 206 Partial Content: tổng size nằm trong Content-Range
                var cr = up.Content.Headers.ContentRange;
                if (cr != null && cr.HasLength) totalLen = cr.Length;
                // nếu upstream không trả Length (hiếm), bỏ qua rule (không biết tổng)
            }
            else
            {
                // 200 OK: tổng size nằm trong Content-Length (nếu có)
                totalLen = up.Content.Headers.ContentLength;
            }

            if (totalLen.HasValue && totalLen.Value > limitBytes)
            {
                var fileGb = Math.Round(totalLen.Value / (1024.0 * 1024.0 * 1024.0), 2);
                var limitGb = Math.Round(limitBytes / (1024.0 * 1024.0 * 1024.0), 2);

                _logger.LogWarning("Từ chối do file quá lớn: {FileName} ({Size} GB > limit {Limit} GB)",
                    downloadInfo.FileName, fileGb, limitGb);

                Response.StatusCode = StatusCodes.Status400BadRequest;
                await Response.WriteAsync($"File quá lớn ({fileGb} GB). Chỉ hỗ trợ file dưới {limitGb} GB.");
                return; // không stream
            }

            // Forward status code upstream
            Response.StatusCode = (int)up.StatusCode;

            // Whitelist headers forward
            var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Content-Type", "Content-Range", "Accept-Ranges", "ETag",
                "Last-Modified", "Date", "Content-Disposition"
            };
            if (!fromBrowser) allow.Add("Content-Length"); // DM cần Content-Length nếu upstream có

            foreach (var h in up.Headers)
            {
                if (string.Equals(h.Key, HeaderNames.ContentDisposition, StringComparison.OrdinalIgnoreCase)) continue;
                Response.Headers[h.Key] = h.Value.ToArray();
            }
            foreach (var h in up.Content.Headers)
            {
                if (string.Equals(h.Key, HeaderNames.ContentDisposition, StringComparison.OrdinalIgnoreCase)) continue;
                Response.Headers[h.Key] = h.Value.ToArray();
            }

            // 3) Luôn tự set Content-Disposition (RFC 6266)
            var fileName = string.IsNullOrWhiteSpace(downloadInfo.FileName) ? "download" : downloadInfo.FileName;
            var fallback = Regex.Replace(fileName, @"[^\u0020-\u007E]", "_")
                                .Replace("\"", "_").Replace("\\", "_");
            Response.Headers[HeaderNames.ContentDisposition] =
                $"attachment; filename=\"{fallback}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";

            // Fallback Content-Type an toàn
            if (!Response.Headers.ContainsKey("Content-Type"))
                Response.Headers["Content-Type"] = "application/octet-stream";

            // Browser: bỏ Content-Length để tránh mismatch
            if (fromBrowser)
            {
                Response.Headers.Remove("Content-Length");
                Response.ContentLength = null;
            }

            // Stream body thuần
            try
            {
                var src = await up.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
                await src.CopyToAsync(Response.Body, HttpContext.RequestAborted);
            }
            catch { /* client hủy / upstream ngắt — tuỳ log */ }
        }








    }

}
