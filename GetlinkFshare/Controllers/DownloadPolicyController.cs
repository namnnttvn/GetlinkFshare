using GetlinkFshare.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GetlinkFshare.Controllers
{
    [ApiController]
    [Route("api/admin/download-policy")]
    [Authorize(Roles = "Admin")]
    public class DownloadPolicyController : ControllerBase
    {
        private readonly DownloadPolicy _policy;
        public DownloadPolicyController(DownloadPolicy policy) => _policy = policy;

        public record SetLimitRequest(double? MaxSizeGb, long? MaxSizeBytes);

        [HttpGet]
        public IActionResult Get()
        {
            var bytes = _policy.GetMaxFileSizeBytes();
            var gb = bytes / (1024d * 1024d * 1024d);
            return Ok(new
            {
                maxFileSizeBytes = bytes,
                maxFileSizeGb = gb,
                lastUpdatedUtc = _policy.GetLastUpdatedUtc()
            });
        }

        [HttpPost("max-file-size")]
        public IActionResult Set([FromBody] SetLimitRequest req)
        {
            if (req is null) return BadRequest("Body rỗng.");

            long bytes;
            if (req.MaxSizeBytes.HasValue)
            {
                bytes = req.MaxSizeBytes.Value;
            }
            else if (req.MaxSizeGb.HasValue)
            {
                if (req.MaxSizeGb.Value < 0) return BadRequest("maxSizeGb phải >= 0.");
                bytes = (long)System.Math.Round(req.MaxSizeGb.Value * 1024d * 1024d * 1024d);
            }
            else
            {
                return BadRequest("Hãy truyền maxSizeGb hoặc maxSizeBytes.");
            }

            _policy.SetMaxFileSizeBytes(bytes);
            var gb = bytes / (1024d * 1024d * 1024d);

            return Ok(new
            {
                maxFileSizeBytes = bytes,
                maxFileSizeGb = gb,
                message = bytes == 0 ? "Đã tắt giới hạn kích thước." : "Đã cập nhật giới hạn kích thước."
            });
        }
    }
}
