using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IotDashboard.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/camera/ice")]
public sealed class CameraIceController(IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Get()
    {
        var servers = new List<object> { new { urls = "stun:stun.l.google.com:19302" } };
        var turn = configuration.GetSection("CameraTurn");
        var urls = turn.GetSection("Urls").Get<string[]>() ?? Array.Empty<string>();
        var secret = turn["SharedSecret"];
        var relayOnly = turn.GetValue<bool>("RelayOnly");

        if (urls.Length > 0 || !string.IsNullOrWhiteSpace(secret) || relayOnly)
        {
            if (urls.Length == 0 || string.IsNullOrWhiteSpace(secret) || urls.Any(url =>
                string.IsNullOrWhiteSpace(url) || !(url.StartsWith("turn:") || url.StartsWith("turns:"))))
            {
                return Problem("Camera TURN configuration is incomplete.", statusCode: 503);
            }

            var expires = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
            var username = $"{expires}:{Guid.NewGuid():N}";
            var signature = HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(username));
            servers.Add(new { urls, username, credential = Convert.ToBase64String(signature) });
        }

        return Ok(new { iceServers = servers, iceTransportPolicy = relayOnly ? "relay" : "all" });
    }
}
