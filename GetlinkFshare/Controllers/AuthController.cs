using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using GetlinkFshare.Models;

namespace GetlinkFshare.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly IConfiguration _configuration;

        public AuthController(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        public IActionResult Login([FromBody] LoginRequest loginRequest)
        {
            if (loginRequest is null || string.IsNullOrWhiteSpace(loginRequest.Username) || string.IsNullOrWhiteSpace(loginRequest.Password))
                return Unauthorized("Thiếu thông tin đăng nhập.");

            string? role = null;

            // --- ADMIN hard-code ---
            if (loginRequest.Username == "admin" && loginRequest.Password == "admingetlinkfsharevoz@!")
            {
                role = "Admin";
            }
            // --- USER thường (giữ như cũ) ---
            else if (loginRequest.Username == "user_no12" && loginRequest.Password == "LkxZ581hMXZW")
            {
                role = "User";
            }

            if (role is null)
                return Unauthorized("Tên đăng nhập hoặc mật khẩu không hợp lệ.");

            var tokenResponse = GenerateJwtToken(loginRequest.Username, role);
            return Ok(tokenResponse);
        }

        private LoginResponse GenerateJwtToken(string username, string role)
        {
            var jwtSettings = _configuration.GetSection("Jwt");
            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings["Key"]!));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);
            var expiration = DateTime.UtcNow.AddHours(24);

            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, username),
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, role), // <<-- Gắn role vào token
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            };

            var token = new JwtSecurityToken(
                issuer: jwtSettings["Issuer"],
                audience: jwtSettings["Audience"],
                claims: claims,
                expires: expiration,
                signingCredentials: credentials);

            var tokenHandler = new JwtSecurityTokenHandler();
            return new LoginResponse
            {
                Token = tokenHandler.WriteToken(token),
                Expiration = expiration.ToLocalTime()
            };
        }

        // Optional: endpoint kiểm tra nhanh claim/role hiện tại
        [HttpGet("me")]
        [Authorize]
        public IActionResult Me()
        {
            var name = User.Identity?.Name ?? "(unknown)";
            var roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();
            return Ok(new { name, roles });
        }
    }
}
