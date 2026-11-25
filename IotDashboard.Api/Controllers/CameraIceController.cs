using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IotDashboard.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/camera/ice")]
public sealed class CameraIceController(IConfiguration configuration, ILogger<CameraIceController> logger) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Get()
    {
        var servers = new List<object> { new { urls = "stun:stun.l.google.com:19302" } };
        var turn = configuration.GetSection("CameraTurn");
        var policy = turn["RelayOnly"];
        bool.TryParse(policy, out var relayOnly);
        if (policy != null && !bool.TryParse(policy, out _))
            logger.LogWarning("Invalid CameraTurn RelayOnly setting. Using the default all policy.");

        var urlSection = turn.GetSection("Urls");
        var urls = urlSection.GetChildren().Select(item => item.Value?.Trim()).ToArray();
        var secret = turn["SharedSecret"];
        var username = turn["Username"];
        var password = turn["Password"];
        var hasSecret = !string.IsNullOrWhiteSpace(secret);
        var hasUsername = !string.IsNullOrWhiteSpace(username);
        var hasPassword = !string.IsNullOrWhiteSpace(password);
        var hasProviderCredentials = hasUsername && hasPassword;

        if (urls.Length > 0 || urlSection.Value != null || hasSecret || hasUsername || hasPassword || relayOnly)
        {
            var validCredentials = hasSecret ? !hasUsername && !hasPassword : hasProviderCredentials;
            if (urlSection.Value != null || urls.Length == 0 || !urls.All(IsTurnUrl) || !validCredentials)
            {
                logger.LogWarning("Camera TURN settings are incomplete or invalid. Configure TURN URLs and either a shared secret or a provider username and password.");
                if (relayOnly)
                {
                    var problem = new ProblemDetails { Status = 503, Title = "Relay-only camera service has no valid TURN configuration." };
                    problem.Extensions["iceTransportPolicy"] = "relay";
                    return StatusCode(503, problem);
                }
            }
            else
            {
                if (hasSecret)
                {
                    var expires = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
                    username = $"{expires}:{Guid.NewGuid():N}";
                    var signature = HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret!), Encoding.UTF8.GetBytes(username));
                    password = Convert.ToBase64String(signature);
                }

                servers.Add(new { urls, username, credential = password });
            }
        }

        return Ok(new { iceServers = servers, iceTransportPolicy = relayOnly ? "relay" : "all" });
    }

    private static bool IsTurnUrl(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace))
            return false;

        int separator = value.IndexOf(':');
        if (separator < 0 || (value[..separator] != "turn" && value[..separator] != "turns"))
            return false;

        // TURN URIs use host[:port] without "//". Parse the authority (including IPv6) with Uri.
        var authority = value[(separator + 1)..];
        return authority.IndexOfAny(['/', '\\', '#', '@']) == -1
            && Uri.TryCreate("http://" + authority, UriKind.Absolute, out var parsed)
            && parsed.Host.Length > 0 && parsed.Port > 0
            && parsed.Query is "" or "?transport=udp" or "?transport=tcp";
    }
}
