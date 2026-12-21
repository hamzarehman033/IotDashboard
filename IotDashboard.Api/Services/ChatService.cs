using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using IotDashboard.Application.Dtos;
using IotDashboard.Application.Dtos.Configs;
using IotDashboard.Application.Handlers.Interface;
using IotDashboard.Application.Util;
using IotDashboard.Domain.Entities;
using IotDashboard.Domain.Interfaces;
using IotDashboard.Infrastructure.AuditServices;
using IotDashboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IotDashboard.Api.Services
{
    public class ChatService : IChatService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly HttpClient _http;
        private readonly FoundryConfigs _foundry;
        private readonly IDeviceRepository _devices;
        private readonly IActivityRepository _activities;
        private readonly ITelemetryHandler _telemetry;
        private readonly IDeviceDataCache _deviceDataCache;
        private readonly AppDBContext _db;
        private readonly ICurrentUserService _currentUser;
        private readonly IHostEnvironment _env;
        private readonly ILogger<ChatService> _logger;
        private readonly string _faq;

        /// <summary>Device is offline if last packet is older than this (matches DeviceDataHub).</summary>
        private static readonly TimeSpan OfflineAfterNoPacket = TimeSpan.FromMinutes(10);

        public ChatService(
            HttpClient http,
            IOptions<FoundryConfigs> foundry,
            IDeviceRepository devices,
            IActivityRepository activities,
            ITelemetryHandler telemetry,
            IDeviceDataCache deviceDataCache,
            AppDBContext db,
            ICurrentUserService currentUser,
            IWebHostEnvironment webEnv,
            IHostEnvironment env,
            ILogger<ChatService> logger)
        {
            _http = http;
            _foundry = foundry.Value;
            _devices = devices;
            _activities = activities;
            _telemetry = telemetry;
            _deviceDataCache = deviceDataCache;
            _db = db;
            _currentUser = currentUser;
            _env = env;
            _logger = logger;

            var faqPath = Path.Combine(webEnv.ContentRootPath, "Content", "faq.md");
            _faq = File.Exists(faqPath)
                ? File.ReadAllText(faqPath)
                : "Answer from available tools and the FAQ. Do not invent numbers.";
        }

        public async Task<Response<ChatReplyVM>> AskAsync(ChatRequestVM request, CancellationToken ct = default)
        {
            var message = request?.Message?.Trim();
            if (string.IsNullOrWhiteSpace(message))
                return Fail("Message is required.");

            if (message.Length > _foundry.MaxMessageLength)
                return Fail($"Message must be at most {_foundry.MaxMessageLength} characters.");

            var endpoint = _foundry.Endpoint?.Trim().TrimEnd('/');
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) ||
                endpointUri.Scheme != Uri.UriSchemeHttps ||
                endpointUri.AbsolutePath != "/openai/v1" ||
                !string.IsNullOrEmpty(endpointUri.Query) ||
                !string.IsNullOrEmpty(endpointUri.Fragment) ||
                !string.IsNullOrEmpty(endpointUri.UserInfo))
                return Fail("Set Foundry__Endpoint to the HTTPS OpenAI-compatible endpoint ending in /openai/v1.");

            if (string.IsNullOrWhiteSpace(_foundry.apiKey) ||
                string.IsNullOrWhiteSpace(_foundry.ModelId))
                return Fail("Foundry configuration is incomplete. Set Foundry__ApiKey and Foundry__ModelId.");

            if (_foundry.MaxTokens <= 0 || _foundry.MaxMessageLength <= 0 || _foundry.TimeoutSeconds <= 0)
                return Fail("Foundry MaxTokens, MaxMessageLength, and TimeoutSeconds must be positive.");

            request ??= new ChatRequestVM();
            var messages = BuildMessages(request, message);
            var useTools = LooksLikeLiveDataQuestion(message);


            try
            {
                if (LooksLikeOnlineCountQuestion(message))
                {
                    var countResult = await GetOnlineDeviceCountAsync(ct);
                    if (TryFormatOnlineCountAnswer(countResult, message, out var answer, out var error))
                        return Ok(answer);

                    return Fail(error);
                }

                var first = await CallLlmAsync(messages, includeTools: useTools, ct);
                if (!first.Ok)
                    return Fail(first.Error!);

                // Small models sometimes emit a tool call as plain text JSON instead of tool_calls.
                if ((first.ToolCalls is null || first.ToolCalls.Count == 0) &&
                    TryParseTextToolCall(first.Content, out var textCall))
                {
                    first = LlmCallResult.Success(null, new List<LlmToolCall> { textCall });
                }

                if (first.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in first.ToolCalls)
                    {
                        if (string.IsNullOrWhiteSpace(tc.Id))
                            tc.Id = $"call_{Guid.NewGuid():N}";
                    }

                    var call = first.ToolCalls[0];
                    var toolName = call.Function?.Name;
                    if (LooksLikeLastPacketQuestion(message))
                    {
                        if (first.ToolCalls.Count != 1 ||
                            !string.Equals(toolName, "GetDeviceStatus", StringComparison.OrdinalIgnoreCase))
                        {
                            return Fail("I couldn't identify the device. Please ask using its device name or code.");
                        }

                        var statusResult = await ExecuteToolAsync(
                            toolName,
                            call.Function?.Arguments,
                            request,
                            ct);
                        if (TryFormatLastPacketAnswer(statusResult, out var answer, out var error))
                            return Ok(answer);

                        return Fail(error);
                    }

                    if (!ChatTools.IsKnown(toolName))
                    {
                        // Invented tool (e.g. GetApplicationDescription) — answer from FAQ without tools.
                        messages.Add(new LlmMessage
                        {
                            Role = "assistant",
                            Content = "I should answer from the FAQ in plain text without calling tools."
                        });
                        messages.Add(new LlmMessage
                        {
                            Role = "user",
                            Content = message
                        });
                        var faqOnly = await CallLlmAsync(messages, includeTools: false, ct);
                        if (!faqOnly.Ok)
                            return Fail(faqOnly.Error!);
                        if (string.IsNullOrWhiteSpace(faqOnly.Content) || LooksLikeToolJson(faqOnly.Content))
                            return Ok(GetFaqFallbackAnswer(message));
                        return Ok(ToPlainText(faqOnly.Content));
                    }

                    messages.Add(new LlmMessage
                    {
                        Role = "assistant",
                        Content = first.Content,
                        ToolCalls = first.ToolCalls
                    });
                    foreach (var toolCall in first.ToolCalls)
                    {
                        var name = toolCall.Function?.Name;
                        var toolResult = ChatTools.IsKnown(name)
                            ? await ExecuteToolAsync(name, toolCall.Function?.Arguments, request, ct)
                            : JsonSerializer.Serialize(new { error = "Unsupported tool name." });
                        messages.Add(new LlmMessage
                        {
                            Role = "tool",
                            ToolCallId = toolCall.Id,
                            Name = name,
                            Content = toolResult
                        });
                    }

                    var second = await CallLlmAsync(messages, includeTools: false, ct);
                    if (!second.Ok)
                        return Fail(second.Error!);

                    if (string.IsNullOrWhiteSpace(second.Content) || LooksLikeToolJson(second.Content))
                        return Fail("No answer was returned. Please try again.");

                    return Ok(ToPlainText(second.Content));
                }

                if (LooksLikeLastPacketQuestion(message))
                    return Fail("I couldn't identify the device. Please ask using its device name or code.");

                if (string.IsNullOrWhiteSpace(first.Content) || LooksLikeToolJson(first.Content))
                {
                    if (useTools)
                    {
                        var faqOnly = await CallLlmAsync(messages, includeTools: false, ct);
                        if (faqOnly.Ok && !string.IsNullOrWhiteSpace(faqOnly.Content) && !LooksLikeToolJson(faqOnly.Content))
                            return Ok(ToPlainText(faqOnly.Content));
                    }

                    return Ok(GetFaqFallbackAnswer(message));
                }

                return Ok(ToPlainText(first.Content));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Chat request failed");
                return Fail(MapException(ex, ct));
            }
        }

        private List<LlmMessage> BuildMessages(ChatRequestVM request, string message)
        {
            var contextHint = string.Empty;
            if (request.DeviceId.HasValue || !string.IsNullOrWhiteSpace(request.DeviceName))
            {
                contextHint =
                    $"\nSelected device context: id={request.DeviceId?.ToString() ?? "none"}, name={request.DeviceName ?? "none"}. " +
                    "Use this when calling GetDeviceStatus unless the user explicitly names another device.\n";
            }

            return new List<LlmMessage>
            {
                new()
                {
                    Role = "system",
                    Content =
                        "You are the IoT Dashboard help assistant.\n" +
                        "For how-to and definition questions (including what this application is), answer from the FAQ in plain text.\n" +
                        "For live data only, call exactly one tool from the provided tool list.\n" +
                        "Never invent tool names. Never write tool calls as JSON text in your reply.\n" +
                        "Never invent numbers or status. If a device-specific question has no device selected, ask the user to select a device.\n" +
                        "For last-packet questions, use GetDeviceStatus for the named or selected device and report lastPacketAtUtc in UTC. If it is null, say no packet timestamp is available.\n" +
                        "For device status answers: say the device name, whether it is online or offline, and key fields if present. " +
                        "Do not mention a 10-minute window, online window, Active flag, or isActive.\n" +
                        "Reply in plain text only. Do not use markdown: no **, __, *, #, or backticks.\n" +
                        contextHint + "\n" +
                        _faq
                }
            }
            .Concat(BuildHistory(request))
            .Append(new LlmMessage { Role = "user", Content = message })
            .ToList();
        }

        private static IEnumerable<LlmMessage> BuildHistory(ChatRequestVM request)
        {
            foreach (var h in (request.History ?? new()).TakeLast(6))
            {
                var role = h.Role?.Trim().ToLowerInvariant();
                if ((role == "user" || role == "assistant") && !string.IsNullOrWhiteSpace(h.Content))
                    yield return new LlmMessage { Role = role, Content = h.Content.Trim() };
            }
        }

        private async Task<LlmCallResult> CallLlmAsync(List<LlmMessage> messages, bool includeTools, CancellationToken ct)
        {
            var models = new List<string> { _foundry.ModelId.Trim() };
            if (!string.IsNullOrWhiteSpace(_foundry.FallbackModelId) &&
                !string.Equals(_foundry.FallbackModelId, _foundry.ModelId, StringComparison.OrdinalIgnoreCase))
                models.Add(_foundry.FallbackModelId.Trim());

            LlmCallResult? lastFail = null;
            foreach (var model in models)
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0)
                    {
                        var delayMs = 400 * (1 << (attempt - 1)) + Random.Shared.Next(0, 250);
                        await Task.Delay(delayMs, ct);
                    }

                    var result = await CallLlmOnceAsync(messages, includeTools, model, ct);
                    if (result.Ok)
                        return result;

                    lastFail = result;
                    if (!IsTransientCapacityFailure(result.Error))
                        return result;
                }
            }

            return lastFail ?? LlmCallResult.Fail("Foundry is temporarily unavailable. Please try again shortly.");
        }

        private async Task<LlmCallResult> CallLlmOnceAsync(
            List<LlmMessage> messages,
            bool includeTools,
            string modelId,
            CancellationToken ct)
        {
            var body = new LlmChatRequest
            {
                Model = modelId,
                Messages = messages,
                MaxTokens = _foundry.MaxTokens,
                Temperature = 0.2,
                Tools = includeTools ? ChatTools.All : null,
                ToolChoice = includeTools ? "auto" : null
            };

            try
            {
                var url = _foundry.Endpoint.Trim().TrimEnd('/') +
                    "/chat/completions";
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent.Create(body, options: JsonOptions)
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _foundry.apiKey.Trim());

                using var res = await _http.SendAsync(req, ct);
                var json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                    return LlmCallResult.Fail(MapHttpError(res.StatusCode, json));

                using var doc = JsonDocument.Parse(json);
                var choice = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
                var content = choice.TryGetProperty("content", out var c) && c.ValueKind != JsonValueKind.Null
                    ? c.GetString()
                    : null;

                List<LlmToolCall>? toolCalls = null;
                if (choice.TryGetProperty("tool_calls", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                    toolCalls = JsonSerializer.Deserialize<List<LlmToolCall>>(toolsEl.GetRawText(), JsonOptions);

                return LlmCallResult.Success(content, toolCalls);
            }
            catch (Exception ex) when (IsNetworkFailure(ex) || IsTimeout(ex, ct))
            {
                _logger.LogError(ex, "Unable to reach Foundry");
                return LlmCallResult.Fail(MapException(ex, ct));
            }
        }

        private static bool IsTransientCapacityFailure(string? error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return false;

            return error.Contains("high demand", StringComparison.OrdinalIgnoreCase)
                || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || error.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase)
                || error.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
                || error.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase)
                || error.Contains("try again", StringComparison.OrdinalIgnoreCase);
        }

        private string MapHttpError(System.Net.HttpStatusCode statusCode, string json)
        {
            _logger.LogWarning("Foundry failed: {Status}", (int)statusCode);
            var detail = TryReadLlmError(json);

            return statusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized =>
                    "Invalid Foundry API key. Check Foundry__ApiKey.",
                System.Net.HttpStatusCode.Forbidden =>
                    string.IsNullOrWhiteSpace(detail)
                        ? "Foundry access denied (HTTP 403)."
                        : $"Foundry access denied: {detail}",
                System.Net.HttpStatusCode.TooManyRequests =>
                    string.IsNullOrWhiteSpace(detail)
                        ? "Foundry rate limit reached. Please try again shortly."
                        : detail!,
                System.Net.HttpStatusCode.NotFound =>
                    string.IsNullOrWhiteSpace(detail)
                        ? "Foundry deployment or endpoint was not found. Check Foundry__Endpoint and Foundry__ModelId."
                        : detail!,
                System.Net.HttpStatusCode.BadRequest when LooksLikeKeyOrAuthError(detail) =>
                    "Foundry rejected authentication. Check Foundry__ApiKey.",
                System.Net.HttpStatusCode.BadRequest =>
                    string.IsNullOrWhiteSpace(detail)
                        ? "Foundry rejected the request (HTTP 400)."
                        : detail!,
                System.Net.HttpStatusCode.BadGateway or
                System.Net.HttpStatusCode.ServiceUnavailable or
                System.Net.HttpStatusCode.GatewayTimeout =>
                    string.IsNullOrWhiteSpace(detail)
                        ? "Foundry is temporarily unavailable. Please try again shortly."
                        : detail!,
                _ => string.IsNullOrWhiteSpace(detail)
                    ? $"Foundry request failed (HTTP {(int)statusCode})."
                    : detail!
            };
        }

        private string MapException(Exception ex, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return "The chat request was cancelled.";

            if (IsTimeout(ex, ct))
                return "Timed out while reaching Foundry. Check Foundry__Endpoint and Foundry__TimeoutSeconds.";

            if (IsNetworkFailure(ex))
                return "Cannot reach Foundry (network error). Check outbound access to Foundry__Endpoint.";

            return _env.IsDevelopment()
                ? $"Chat failed: {ex.Message}"
                : "Unable to get an answer right now. Please try again later.";
        }

        private static bool IsTimeout(Exception ex, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return false;

            return ex is TaskCanceledException or TimeoutException
                || ex.InnerException is TaskCanceledException or TimeoutException;
        }

        private static bool IsNetworkFailure(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException or System.Net.Sockets.SocketException or System.Net.Http.HttpIOException)
                    return true;

                var name = current.GetType().FullName ?? string.Empty;
                if (name.Contains("Socket", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Network", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool LooksLikeKeyOrAuthError(string? detail)
        {
            if (string.IsNullOrWhiteSpace(detail))
                return false;

            return detail.Contains("api key", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("invalid key", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string> ExecuteToolAsync(
            string? name,
            string? argumentsJson,
            ChatRequestVM request,
            CancellationToken ct)
        {
            return name?.ToLowerInvariant() switch
            {
                "getdevicecount" => await GetDeviceCountAsync(ct),
                "getonlinedevicecount" => await GetOnlineDeviceCountAsync(ct),
                "getdevicestatus" => await GetDeviceStatusAsync(argumentsJson, request, ct),
                "gettodaysactivities" => await GetTodaysActivitiesAsync(ct),
                _ => JsonSerializer.Serialize(new { error = $"Unknown tool '{name}'." })
            };
        }

        private async Task<string> GetDeviceCountAsync(CancellationToken ct)
        {
            if (!TryCustomer(out var customerId, out var error))
                return error;

            var query = _devices.GetAllAsync();
            var total = await query.CountAsync(ct);
            var active = await query.CountAsync(x => x.IsActive, ct);

            return JsonSerializer.Serialize(new
            {
                customerId,
                totalDevicesListed = total,
                activeDevices = active,
                inactiveDevices = total - active
            });
        }

        private async Task<string> GetOnlineDeviceCountAsync(CancellationToken ct)
        {
            if (!TryCustomer(out var customerId, out var error))
                return error;

            var customerDevices = await _devices.GetAllAsync()
                .Select(x => new { x.Id, x.Name, x.Code })
                .ToListAsync(ct);

            var total = customerDevices.Count;
            var now = DateTime.UtcNow;
            var cutoff = now - OfflineAfterNoPacket;
            var deviceIds = customerDevices.Select(x => checked((int)x.Id)).ToArray();
            // Persisted packet DeviceNumber is assigned from the registered internal device ID.
            var latestByDeviceId = deviceIds.Length == 0
                ? new Dictionary<int, DateTime>()
                : await _db.TelecomTelemetryPackets
                    .AsNoTracking()
                    .Where(x => deviceIds.Contains(x.DeviceNumber) && x.ReceivedAtUtc >= cutoff)
                    .GroupBy(x => x.DeviceNumber)
                    .Select(g => new { DeviceId = g.Key, ReceivedAtUtc = g.Max(x => x.ReceivedAtUtc) })
                    .ToDictionaryAsync(x => x.DeviceId, x => x.ReceivedAtUtc, ct);

            var liveCache = _deviceDataCache.GetAllDeviceData();

            var online = new List<object>();
            var offline = 0;

            foreach (var device in customerDevices)
            {
                var lastPacketAt = GetLastPacketUtc(
                    checked((int)device.Id),
                    liveCache,
                    latestByDeviceId);
                var isOnline = lastPacketAt.HasValue && lastPacketAt.Value >= cutoff;

                if (isOnline)
                {
                    online.Add(new
                    {
                        device.Id,
                        device.Name,
                        device.Code,
                        lastPacketAtUtc = lastPacketAt
                    });
                }
                else
                {
                    offline++;
                }
            }

            return JsonSerializer.Serialize(new
            {
                customerId,
                totalDevices = total,
                onlineDevices = online.Count,
                offlineDevices = offline,
                sampleOnlineDevices = online.Take(20)
            });
        }

        private static DateTime? GetLastPacketUtc(
            int deviceId,
            Dictionary<int, DeviceDataPoint> liveCache,
            Dictionary<int, DateTime> latestByDeviceId)
        {
            DateTime? last = null;

            if (liveCache.TryGetValue(deviceId, out var cached))
                last = cached.ReceivedAt;

            if (latestByDeviceId.TryGetValue(deviceId, out var dbAt) && (!last.HasValue || dbAt > last.Value))
                last = dbAt;

            return last;
        }

        private async Task<string> GetDeviceStatusAsync(string? argumentsJson, ChatRequestVM request, CancellationToken ct)
        {
            if (!TryCustomer(out _, out var error))
                return error;

            long? deviceId = request.DeviceId;
            string? deviceName = request.DeviceName;
            long? requestedDeviceId = null;
            string? requestedDeviceName = null;

            if (!string.IsNullOrWhiteSpace(argumentsJson))
            {
                try
                {
                    using var args = JsonDocument.Parse(argumentsJson);
                    if (args.RootElement.TryGetProperty("deviceId", out var idEl) &&
                        idEl.ValueKind == JsonValueKind.Number &&
                        idEl.TryGetInt64(out var id))
                        requestedDeviceId = id;

                    if (args.RootElement.TryGetProperty("deviceName", out var nameEl) &&
                        nameEl.ValueKind == JsonValueKind.String)
                        requestedDeviceName = nameEl.GetString();
                }
                catch { }
            }

            if (requestedDeviceId.HasValue)
            {
                deviceId = requestedDeviceId;
                deviceName = requestedDeviceName;
            }
            else if (!string.IsNullOrWhiteSpace(requestedDeviceName))
            {
                deviceId = null;
                deviceName = requestedDeviceName;
            }

            Device? device = null;
            if (deviceId.HasValue)
                device = await _devices.GetAllAsync().FirstOrDefaultAsync(x => x.Id == deviceId.Value, ct);

            if (device == null && !string.IsNullOrWhiteSpace(deviceName))
            {
                var name = deviceName.Trim();
                device = await _devices.GetAllAsync()
                    .FirstOrDefaultAsync(x =>
                        x.Name == name ||
                        x.Code == name ||
                        x.Name.ToLower() == name.ToLower() ||
                        x.Code.ToLower() == name.ToLower(), ct);
            }

            if (device == null)
            {
                return JsonSerializer.Serialize(new
                {
                    error = "No device selected. Ask the user to select a device, or provide deviceId / deviceName."
                });
            }

            var telemetryKey = !string.IsNullOrWhiteSpace(device.Code) ? device.Code : device.Id.ToString();
            var latest = await _telemetry.GetLatestByDeviceAsync(telemetryKey, ct);
            if (latest.Status != "Success" && telemetryKey != device.Id.ToString())
                latest = await _telemetry.GetLatestByDeviceAsync(device.Id.ToString(), ct);

            var liveCache = _deviceDataCache.GetAllDeviceData();
            DateTime? lastPacketAt = null;
            if (liveCache.TryGetValue((int)device.Id, out var cached))
                lastPacketAt = cached.ReceivedAt;
            if (latest.Status == "Success" && latest.Data != null &&
                (!lastPacketAt.HasValue || latest.Data.ReceivedAtUtc > lastPacketAt.Value))
                lastPacketAt = latest.Data.ReceivedAtUtc;

            var cutoff = DateTime.UtcNow - OfflineAfterNoPacket;
            var isOnline = lastPacketAt.HasValue && lastPacketAt.Value >= cutoff;

            object? telemetry = null;
            if (latest.Status == "Success" && latest.Data != null)
            {
                telemetry = new
                {
                    latest.Data.ReceivedAtUtc,
                    latest.Data.IsCrcValid,
                    latest.Data.DecodeError,
                    summary = latest.Data.SummaryPayloadJson
                };
            }

            return JsonSerializer.Serialize(new
            {
                deviceId = device.Id,
                name = device.Name,
                code = device.Code,
                configuredStatus = device.Status,
                isOnline,
                lastPacketAtUtc = lastPacketAt,
                aiEhsInstalled = device.AiEhsInstalled,
                aiSecurityInstalled = device.AiSecurityInstalled,
                latestTelemetry = telemetry
            });
        }

        private async Task<string> GetTodaysActivitiesAsync(CancellationToken ct)
        {
            if (!TryCustomer(out var customerId, out var error))
                return error;

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var items = await _activities.GetAllAsync()
                .Where(x => x.IsActive && x.Date == today)
                .OrderBy(x => x.StartTime)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.Description,
                    x.DeviceId,
                    deviceName = x.Device.Name,
                    date = x.Date.ToString("yyyy-MM-dd"),
                    startTime = x.StartTime.ToString("HH:mm"),
                    endTime = x.EndTime.ToString("HH:mm"),
                    x.Team,
                    x.Persons
                })
                .Take(20)
                .ToListAsync(ct);

            return JsonSerializer.Serialize(new
            {
                customerId,
                dateUtc = today.ToString("yyyy-MM-dd"),
                count = items.Count,
                activities = items
            });
        }

        private bool TryCustomer(out long customerId, out string errorJson)
        {
            customerId = _currentUser.GetCustomerId();
            if (customerId <= 0)
            {
                errorJson = JsonSerializer.Serialize(new
                {
                    error = "No valid customer context. Send X-Customer-Id header."
                });
                return false;
            }

            errorJson = string.Empty;
            return true;
        }

        private static string? TryReadLlmError(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("error", out var error))
                    return null;

                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString();

                if (error.TryGetProperty("message", out var msg))
                    return msg.GetString();
            }
            catch { }
            return null;
        }

        private static string ToPlainText(string text) =>
            text.Replace("**", string.Empty).Replace("__", string.Empty).Trim();

        private static bool LooksLikeLiveDataQuestion(string message)
        {
            var m = message.ToLowerInvariant();
            return m.Contains("how many")
                || m.Contains("online")
                || m.Contains("offline")
                || m.Contains("status of")
                || m.Contains("device status")
                || m.Contains("listed")
                || m.Contains("activit")
                || m.Contains("scheduled today")
                || m.Contains("devices are")
                || LooksLikeLastPacketQuestion(message);
        }

        private static bool LooksLikeLastPacketQuestion(string message)
        {
            return message.Contains("last packet", StringComparison.OrdinalIgnoreCase)
                || message.Contains("last telemetry", StringComparison.OrdinalIgnoreCase)
                || message.Contains("last seen", StringComparison.OrdinalIgnoreCase)
                || message.Contains("last communication", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeOnlineCountQuestion(string message)
        {
            var asksForCount = message.Contains("how many", StringComparison.OrdinalIgnoreCase)
                || message.Contains("count", StringComparison.OrdinalIgnoreCase)
                || message.Contains("number of", StringComparison.OrdinalIgnoreCase)
                || message.Contains("total", StringComparison.OrdinalIgnoreCase);
            var asksForList = message.Contains("which", StringComparison.OrdinalIgnoreCase)
                || message.Contains("list", StringComparison.OrdinalIgnoreCase)
                || message.Contains("names", StringComparison.OrdinalIgnoreCase);

            return asksForCount &&
                !asksForList &&
                (message.Contains("online", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("offline", StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryFormatOnlineCountAnswer(
            string toolResult,
            string message,
            out string answer,
            out string error)
        {
            answer = string.Empty;
            error = string.Empty;
            using var document = JsonDocument.Parse(toolResult);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
            {
                error = errorElement.GetString() ?? "Unable to retrieve online/offline device counts.";
                return false;
            }

            var online = root.GetProperty("onlineDevices").GetInt32();
            var offline = root.GetProperty("offlineDevices").GetInt32();
            var total = root.GetProperty("totalDevices").GetInt32();
            var noun = message.Contains("site", StringComparison.OrdinalIgnoreCase) ? "sites" : "devices";

            answer = $"Online: {online} {noun}. Offline: {offline} {noun}. Total: {total} {noun}.";
            return true;
        }

        private static bool TryFormatLastPacketAnswer(
            string toolResult,
            out string answer,
            out string error)
        {
            answer = string.Empty;
            error = string.Empty;

            using var document = JsonDocument.Parse(toolResult);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
            {
                error = errorElement.GetString() ?? "Unable to retrieve the last packet timestamp.";
                return false;
            }

            var deviceName = root.GetProperty("name").GetString();
            var deviceCode = root.GetProperty("code").GetString();
            var deviceLabel = !string.IsNullOrWhiteSpace(deviceCode)
                ? $"device {deviceCode}"
                : $"device {deviceName}";

            if (!root.TryGetProperty("lastPacketAtUtc", out var timestampElement) ||
                timestampElement.ValueKind == JsonValueKind.Null)
            {
                answer = $"No packet timestamp is available for {deviceLabel}.";
                return true;
            }

            var timestamp = timestampElement.GetString();
            if (!DateTimeOffset.TryParse(
                    timestamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var timestampUtc))
            {
                error = "The last packet timestamp could not be interpreted.";
                return false;
            }

            answer = $"The last packet for {deviceLabel} was received at {timestampUtc:yyyy-MM-dd HH:mm:ss} UTC.";
            return true;
        }

        private static bool LooksLikeToolJson(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var t = text.Trim();
            return (t.StartsWith('{') && t.Contains("\"name\"", StringComparison.Ordinal) &&
                    (t.Contains("\"arguments\"", StringComparison.Ordinal) || t.Contains("\"parameters\"", StringComparison.Ordinal)))
                || t.Contains("\"tool_calls\"", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseTextToolCall(string? content, out LlmToolCall toolCall)
        {
            toolCall = new LlmToolCall();
            if (!LooksLikeToolJson(content))
                return false;

            try
            {
                using var doc = JsonDocument.Parse(content!);
                var root = doc.RootElement;
                if (!root.TryGetProperty("name", out var nameEl))
                    return false;

                var name = nameEl.GetString();
                if (string.IsNullOrWhiteSpace(name))
                    return false;

                var args = "{}";
                if (root.TryGetProperty("arguments", out var argsEl))
                {
                    args = argsEl.ValueKind == JsonValueKind.String
                        ? (argsEl.GetString() ?? "{}")
                        : argsEl.GetRawText();
                }

                toolCall = new LlmToolCall
                {
                    Id = $"call_{Guid.NewGuid():N}",
                    Type = "function",
                    Function = new LlmFunctionCall { Name = name, Arguments = args }
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string GetFaqFallbackAnswer(string message)
        {
            var m = message.ToLowerInvariant();
            if (m.Contains("what is this application") || m.Contains("what is the application") ||
                m.Contains("what does this app") || (m.Contains("application") && m.Contains("what")))
            {
                return
                    "This application is an IoT dashboard for remote monitoring of telecom sites (RMS). " +
                    "Users can manage customers, tenants, locations, and devices; view live and historical telemetry " +
                    "(power, battery, solar, grid, generator, environment, alarms); download status reports; " +
                    "manage scheduled field activities; and view optional AI camera vision events for EHS and Security.";
            }

            return
                "I can help with how-to questions from the product FAQ, and live questions about device counts, " +
                "online status, a selected device status, or today's activities. Please rephrase your question.";
        }

        private static Response<ChatReplyVM> Ok(string answer) => new()
        {
            Status = "Success",
            Data = new ChatReplyVM { Answer = answer }
        };

        private static Response<ChatReplyVM> Fail(string message) => new()
        {
            Status = "Error",
            Message = new List<string> { message }
        };

        private sealed class LlmCallResult
        {
            public bool Ok { get; init; }
            public string? Content { get; init; }
            public List<LlmToolCall>? ToolCalls { get; init; }
            public string? Error { get; init; }

            public static LlmCallResult Success(string? content, List<LlmToolCall>? toolCalls) => new()
            {
                Ok = true,
                Content = content,
                ToolCalls = toolCalls
            };

            public static LlmCallResult Fail(string error) => new()
            {
                Ok = false,
                Error = error
            };
        }

        private sealed class LlmChatRequest
        {
            [JsonPropertyName("model")]
            public string Model { get; set; } = string.Empty;

            [JsonPropertyName("messages")]
            public List<LlmMessage> Messages { get; set; } = new();

            [JsonPropertyName("max_tokens")]
            public int MaxTokens { get; set; }

            [JsonPropertyName("temperature")]
            public double Temperature { get; set; }

            [JsonPropertyName("tools")]
            public List<LlmTool>? Tools { get; set; }

            [JsonPropertyName("tool_choice")]
            public string? ToolChoice { get; set; }
        }

        private sealed class LlmMessage
        {
            [JsonPropertyName("role")]
            public string Role { get; set; } = string.Empty;

            [JsonPropertyName("content")]
            public string? Content { get; set; }

            [JsonPropertyName("name")]
            public string? Name { get; set; }

            [JsonPropertyName("tool_call_id")]
            public string? ToolCallId { get; set; }

            [JsonPropertyName("tool_calls")]
            public List<LlmToolCall>? ToolCalls { get; set; }
        }

        private sealed class LlmToolCall
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("type")]
            public string Type { get; set; } = "function";

            [JsonPropertyName("function")]
            public LlmFunctionCall? Function { get; set; }
        }

        private sealed class LlmFunctionCall
        {
            [JsonPropertyName("name")]
            public string Name { get; set; } = string.Empty;

            [JsonPropertyName("arguments")]
            public string Arguments { get; set; } = "{}";
        }

        private sealed class LlmTool
        {
            [JsonPropertyName("type")]
            public string Type { get; set; } = "function";

            [JsonPropertyName("function")]
            public LlmFunctionDef Function { get; set; } = new();
        }

        private sealed class LlmFunctionDef
        {
            [JsonPropertyName("name")]
            public string Name { get; set; } = string.Empty;

            [JsonPropertyName("description")]
            public string Description { get; set; } = string.Empty;

            [JsonPropertyName("parameters")]
            public object Parameters { get; set; } = new { type = "object", properties = new { } };
        }

        private static class ChatTools
        {
            private static readonly HashSet<string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
            {
                "GetDeviceCount",
                "GetOnlineDeviceCount",
                "GetDeviceStatus",
                "GetTodaysActivities"
            };

            public static bool IsKnown(string? name) =>
                !string.IsNullOrWhiteSpace(name) && KnownNames.Contains(name);

            public static readonly List<LlmTool> All = new()
            {
                new()
                {
                    Function = new LlmFunctionDef
                    {
                        Name = "GetDeviceCount",
                        Description =
                            "How many devices are listed for the current customer (total, active, inactive). " +
                            "Use for 'How many devices are listed?'"
                    }
                },
                new()
                {
                    Function = new LlmFunctionDef
                    {
                        Name = "GetOnlineDeviceCount",
                        Description =
                            "How many devices are currently online vs offline for the current customer. " +
                            "Use for 'How many devices are online?' Answer with the counts only; do not explain timing windows."
                    }
                },
                new()
                {
                    Function = new LlmFunctionDef
                    {
                        Name = "GetDeviceStatus",
                        Description =
                            "Whether one device is online or offline, its last packet timestamp in UTC, and basic device fields. " +
                            "Use for 'What is the status of a device?' or 'When did device 001 last send a packet?'. " +
                            "Use an explicitly named device code/name from the question; otherwise prefer the selected device.",
                        Parameters = new
                        {
                            type = "object",
                            properties = new
                            {
                                deviceId = new { type = "integer", description = "Device database id if known" },
                                deviceName = new { type = "string", description = "Device name or code if known" }
                            }
                        }
                    }
                },
                new()
                {
                    Function = new LlmFunctionDef
                    {
                        Name = "GetTodaysActivities",
                        Description =
                            "Activities scheduled for today (UTC date) for the current customer. " +
                            "Use for 'What activities are scheduled today?'"
                    }
                }
            };
        }
    }
}
