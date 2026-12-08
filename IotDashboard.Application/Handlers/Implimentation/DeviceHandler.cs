using FluentValidation;
using IotDashboard.Application.Dtos;
using IotDashboard.Application.Dtos.Configs;
using Microsoft.Extensions.Options;
using IotDashboard.Application.Handlers.Interface;
using IotDashboard.Application.Mappers;
using IotDashboard.Application.Validators;
using IotDashboard.Domain.Entities;
using IotDashboard.Domain.Interfaces;
using IotDashboard.Infrastructure.AuditServices;
using IotDashboard.Infrastructure.ExternalServices.Mqtt;
using IotDashboard.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using FluentValidation.Results;
using IotDashboard.Application.Util;
using Microsoft.Extensions.Logging;

namespace IotDashboard.Application.Handlers.Implimentation
{
    public class DeviceHandler : BaseHandler<DeviceVM, Device>, IDeviceHandler
    {
        private readonly IDeviceRepository _deviceRepository;
        private readonly ILocationRepository _locationRepository;
        private readonly IMqttClientService _mqttClientService;
        private readonly ICurrentUserService _currentUserService;
        private readonly IValidator<DeviceInfrastructurePatchVM> _infrastructurePatchValidator;
        private readonly AppDBContext _dbContext;
        private readonly ILogger<DeviceHandler> _logger;
        private readonly CameraConfigs _cameraConfigs;

        public DeviceHandler(
            IDeviceRepository deviceRepository,
            ILocationRepository locationRepository,
            IMqttClientService mqttClientService,
            ICurrentUserService currentUserService,
            AppDBContext dbContext,
            IValidator<DeviceVM> validator,
            IValidator<DeviceInfrastructurePatchVM> infrastructurePatchValidator,
            FilterValidator<DeviceVM> filterValidator,
            IHttpContextAccessor httpContextAccessor,
            ILogger<DeviceHandler> logger,
            IOptions<CameraConfigs> cameraOptions)
            : base(deviceRepository, DeviceMapper.Mapper.Value, validator, filterValidator, httpContextAccessor)
        {
            _deviceRepository = deviceRepository;
            _locationRepository = locationRepository;
            _mqttClientService = mqttClientService;
            _currentUserService = currentUserService;
            _dbContext = dbContext;
            _infrastructurePatchValidator = infrastructurePatchValidator;
            _logger = logger;
            _cameraConfigs = cameraOptions.Value;
        }

        public Response<CameraSettingsVM> GetCameraSettings()
        {
            return new Response<CameraSettingsVM>
            {
                Status = _success,
                Data = new CameraSettingsVM { MaxCamerasPerDevice = _cameraConfigs.EffectiveMaxPerDevice }
            };
        }

        public override async Task<Response<PagerModel<DeviceVM>>> GetAllAsync(int pageSize = 10, int currentPage = 1, IEnumerable<FilterVM> filters = null)
        {
            var response = await base.GetAllAsync(pageSize, currentPage, filters);

            if (response.Data?.PageData == null || !response.Data.PageData.Any())
            {
                return response;
            }

            var locationIds = response.Data.PageData
                .SelectMany(x => new[] { x.RegionId, x.SubRegionId, x.ZoneId })
                .Distinct()
                .ToList();

            var locationById = await _locationRepository.GetAllAsync()
                .Where(x => locationIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name);

            foreach (var device in response.Data.PageData)
            {
                device.RegionName = locationById.TryGetValue(device.RegionId, out var regionName)
                    ? regionName
                    : string.Empty;
                device.SubRegionName = locationById.TryGetValue(device.SubRegionId, out var subRegionName)
                    ? subRegionName
                    : string.Empty;
                device.ZoneName = locationById.TryGetValue(device.ZoneId, out var zoneName)
                    ? zoneName
                    : string.Empty;
            }

            var deviceIds = response.Data.PageData.Select(x => x.Id).ToList();
            var tenantLinks = await _deviceRepository
                .GetAllAsync()
                .IgnoreQueryFilters()
                .Where(x => deviceIds.Contains(x.Id))
                .SelectMany(x => x.DeviceTenants.Select(dt => new { x.Id, dt.TenantId }))
                .ToListAsync();

            var tenantMap = tenantLinks
                .GroupBy(x => x.Id)
                .ToDictionary(x => x.Key, x => x.Select(y => y.TenantId).Distinct().ToList());

            foreach (var device in response.Data.PageData)
            {
                device.TenantIds = tenantMap.TryGetValue(device.Id, out var tenants)
                    ? tenants
                    : new List<long>();
            }

            return response;
        }

        public override async Task<Response<DeviceVM>> GetByIdAsync(long Id)
        {
            var response = await base.GetByIdAsync(Id);

            if (response.Data == null)
            {
                return response;
            }

            var locationIds = new[]
            {
                response.Data.RegionId,
                response.Data.SubRegionId,
                response.Data.ZoneId
            }
            .Distinct()
            .ToList();

            var locationById = await _locationRepository.GetAllAsync()
                .Where(x => locationIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name);

            response.Data.RegionName = locationById.TryGetValue(response.Data.RegionId, out var regionName)
                ? regionName
                : string.Empty;
            response.Data.SubRegionName = locationById.TryGetValue(response.Data.SubRegionId, out var subRegionName)
                ? subRegionName
                : string.Empty;
            response.Data.ZoneName = locationById.TryGetValue(response.Data.ZoneId, out var zoneName)
                ? zoneName
                : string.Empty;

            response.Data.TenantIds = await _deviceRepository
                .GetAllAsync()
                .IgnoreQueryFilters()
                .Where(x => x.Id == Id)
                .SelectMany(x => x.DeviceTenants.Select(dt => dt.TenantId))
                .Distinct()
                .ToListAsync();

            return response;
        }

        public override async Task<Response<DeviceVM>> CreateAsync(DeviceVM model)
        {
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                return ErrorResponse("X-Customer-Id header is required");
            }

            model.MqttHost = NormalizeMqttHost(model.MqttHost);

            // Deleted sites are soft-deleted but still hold their code in the unique index.
            var codeTaken = await _dbContext.Set<Device>().AnyAsync(x => x.Code == model.Code);
            if (codeTaken)
            {
                return ErrorResponse($"Site code '{model.Code}' is already in use (it may belong to a deleted site)");
            }

            if (!string.IsNullOrWhiteSpace(model.MqttClientId)
                && await _deviceRepository.GetAllAsync().AnyAsync(x => x.MqttClientId == model.MqttClientId))
            {
                return ErrorResponse("MqttClientId is already in use by another device");
            }

            var response = await base.CreateAsync(model);
            if (response.Data == null)
            {
                return response;
            }

            var syncResult = await SyncDeviceTenantsAsync(response.Data.Id, model.TenantIds);
            if (!string.IsNullOrEmpty(syncResult))
            {
                await RemoveCreatedDeviceAsync(response.Data.Id);
                return ErrorResponse(syncResult);
            }

            response.Data.TenantIds = await GetDeviceTenantIdsAsync(response.Data.Id);

            var mqttError = await SyncMqttAsync(response.Data.Id);
            if (mqttError != null)
            {
                // Don't keep a half-created site, so the user can fix the form and retry.
                await RemoveCreatedDeviceAsync(response.Data.Id);
                return ErrorResponse(mqttError);
            }

            return response;
        }

        private async Task RemoveCreatedDeviceAsync(long deviceId)
        {
            _dbContext.ChangeTracker.Clear();
            // Hard delete; DeviceTenants rows cascade.
            await _dbContext.Set<Device>()
                .IgnoreQueryFilters()
                .Where(x => x.Id == deviceId)
                .ExecuteDeleteAsync();
        }

        // Brokers expect a bare host; strip schemes like http:// or mqtt:// and trailing slashes.
        private static string? NormalizeMqttHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return host;

            var value = host.Trim();
            var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0)
            {
                var scheme = value[..schemeEnd].ToLowerInvariant();
                if (scheme is "http" or "https" or "mqtt" or "mqtts" or "tcp" or "ssl")
                {
                    value = value[(schemeEnd + 3)..];
                }
            }
            return value.TrimEnd('/');
        }

        public override async Task<Response<DeviceVM>> UpdateAsync(long id, DeviceVM model)
        {
            model.Id = id;
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                return ErrorResponse("X-Customer-Id header is required");
            }

            var device = await _deviceRepository.GetAllAsync().FirstOrDefaultAsync(x => x.Id == id);
            if (device == null)
            {
                return ErrorResponse("Device not found for the provided device id");
            }

            var deviceClientCheck = await _deviceRepository.GetAllAsync().FirstOrDefaultAsync(x => model.MqttClientId == x.MqttClientId);
            if (deviceClientCheck != null && deviceClientCheck.Id != id)
            {
                return ErrorResponse("MqttClientId is already in use by another device");
            }

            model.MqttHost = NormalizeMqttHost(model.MqttHost);
            var updateModel = _mapper.Map<DeviceUpdateVM>(model);
            _mapper.Map(updateModel, device);
            device.IsActive = true;
            await _dbContext.SaveChangesAsync();

            var response = new Response<DeviceVM>
            {
                Status = _success,
                Data = _mapper.Map<DeviceVM>(device)
            };

            var syncResult = await SyncDeviceTenantsAsync(id, updateModel.TenantIds);
            if (!string.IsNullOrEmpty(syncResult))
            {
                return ErrorResponse(syncResult);
            }

            response.Data.TenantIds = await GetDeviceTenantIdsAsync(id);

            var mqttError = await SyncMqttAsync(id);
            if (mqttError != null)
            {
                return ErrorResponse(mqttError);
            }

            return response;
        }

        public override async Task<Response<DeviceVM>> DeleteAsync(long Id)
        {
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                return ErrorResponse("X-Customer-Id header is required");
            }

            var device = await _deviceRepository
                .GetAllAsync()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == Id);

            var response = await base.DeleteAsync(Id);
            if (response.Status != _success)
            {
                return response;
            }

            try
            {
                await DisconnectMqttAsync(Id, device);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MQTT disconnect failed after deleting device {DeviceId}", Id);
            }

            return response;
        }

        public async Task<Response<DeviceVM>> PatchInfrastructureByDeviceIdAsync(long deviceId, DeviceInfrastructurePatchVM model)
        {
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                return ErrorResponse("X-Customer-Id header is required");
            }

            ValidationResult validationResult = await _infrastructurePatchValidator.ValidateAsync(model);
            if (!validationResult.IsValid)
            {
                return new Response<DeviceVM>
                {
                    Status = _error,
                    Message = validationResult.ToErrorMessage()
                };
            }

            var device = await _deviceRepository
                .GetAllAsync()
                .FirstOrDefaultAsync(x => x.Id == deviceId);

            if (device == null)
            {
                return ErrorResponse("Device not found for the provided device id");
            }

            if (model.PowerSources is not null)
            {
                device.PowerSources = model.PowerSources
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            if (!device.PowerSources.Any(x => string.Equals(x, "CP", StringComparison.OrdinalIgnoreCase)))
            {
                device.PowerSources.Add("CP");
            }
            if (model.RectifierBrand is not null) device.RectifierBrand = model.RectifierBrand;
            if (model.RectifierQty.HasValue) device.RectifierQty = model.RectifierQty.Value;
            if (model.RectifierCapacity is not null) device.RectifierCapacity = model.RectifierCapacity;
            if (model.BatteryBrand is not null) device.BatteryBrand = model.BatteryBrand;
            if (model.BatteryQty.HasValue) device.BatteryQty = model.BatteryQty.Value;
            if (model.BatteryCapacity is not null) device.BatteryCapacity = model.BatteryCapacity;
            if (model.SolarBrand is not null) device.SolarBrand = model.SolarBrand;
            if (model.SolarQty.HasValue) device.SolarQty = model.SolarQty.Value;
            if (model.SolarCapacity is not null) device.SolarCapacity = model.SolarCapacity;
            if (model.GeneratorBrand is not null) device.GeneratorBrand = model.GeneratorBrand;
            if (model.GeneratorQty.HasValue) device.GeneratorQty = model.GeneratorQty.Value;
            if (model.GeneratorCapacity is not null) device.GeneratorCapacity = model.GeneratorCapacity;
            if (model.RmsSerialNumber is not null) device.RmsSerialNumber = model.RmsSerialNumber;
            if (model.SimCardNumber is not null) device.SimCardNumber = model.SimCardNumber;
            if (model.Cameras is not null)
            {
                device.Cameras = model.Cameras;
                device.CamerasInstalledCount = model.Cameras.Count;
            }
            else if (model.CamerasInstalledCount.HasValue)
            {
                device.CamerasInstalledCount = model.CamerasInstalledCount.Value;
                // Indexes are 1-based; fill the first free ones.
                var usedIndexes = device.Cameras.Select(x => x.CameraIndex).ToHashSet();
                byte index = 1;
                while (device.Cameras.Count < device.CamerasInstalledCount)
                {
                    while (usedIndexes.Contains(index)) index++;
                    device.Cameras.Add(new CameraItem { CameraIndex = index, Name = $"Camera {index}", IsEnabled = true });
                    usedIndexes.Add(index);
                }

                if (device.Cameras.Count > device.CamerasInstalledCount)
                {
                    device.Cameras = device.Cameras
                        .OrderBy(x => x.CameraIndex)
                        .Take(device.CamerasInstalledCount)
                        .ToList();
                }
            }
            if (model.AiEhsInstalled.HasValue) device.AiEhsInstalled = model.AiEhsInstalled.Value;
            if (model.AiSecurityInstalled.HasValue) device.AiSecurityInstalled = model.AiSecurityInstalled.Value;

            var updated = await _deviceRepository.UpdateAsync(device);

            return new Response<DeviceVM>
            {
                Status = _success,
                Data = DeviceMapper.Mapper.Value.Map<DeviceVM>(updated)
            };
        }

        public async Task<Response<bool>> SubscribeMqttAsync(long deviceId)
        {
            var response = new Response<bool> { Status = _error };
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                response.Message.Add("X-Customer-Id header is required");
                return response;
            }

            var device = await _deviceRepository
                .GetAllAsync()
                .FirstOrDefaultAsync(x => x.Id == deviceId);

            if (device == null)
            {
                response.Message.Add("Device not found for the provided device id");
                return response;
            }

            if (string.IsNullOrWhiteSpace(device.MqttHost) || string.IsNullOrWhiteSpace(device.MqttClientId))
            {
                response.Message.Add("Device MQTT configuration is incomplete");
                return response;
            }

            var topics = GetConfiguredTopics(device);
            if (topics.Count == 0)
            {
                response.Message.Add("No MQTT topics configured for this device");
                return response;
            }

            try
            {
                await ConnectAndSubscribeAsync(device, topics);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Manual MQTT subscribe failed for device {DeviceId}", deviceId);
                response.Message.Add($"MQTT subscribe failed: {ex.Message}");
                return response;
            }

            response.Status = _success;
            response.Data = true;
            response.Message.Add("Device subscribed to MQTT topics successfully");
            return response;
        }

        public async Task<Response<bool>> UnsubscribeMqttAsync(long deviceId)
        {
            var response = new Response<bool> { Status = _error };
            var customerId = _currentUserService.GetCustomerId();
            if (customerId <= 0)
            {
                response.Message.Add("X-Customer-Id header is required");
                return response;
            }

            var device = await _deviceRepository
                .GetAllAsync()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == deviceId);

            if (device == null)
            {
                response.Message.Add("Device not found for the provided device id");
                return response;
            }

            try
            {
                await DisconnectMqttAsync(deviceId, device);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Manual MQTT unsubscribe failed for device {DeviceId}", deviceId);
                response.Message.Add($"MQTT unsubscribe failed: {ex.Message}");
                return response;
            }

            response.Status = _success;
            response.Data = true;
            response.Message.Add("Device unsubscribed from MQTT topics successfully");
            return response;
        }

        public async Task<Response<bool>> SendCommandAsync(long deviceId, SendDeviceCommandRequest model, CancellationToken cancellationToken = default)
        {
            var customerId = _currentUserService.GetCustomerId();

            if (deviceId <= 0 || deviceId > int.MaxValue)
            {
                return ErrorResponse<bool>("A valid device id is required");
            }

            if (model.TargetId is not ushort targetId || model.Action is not byte action ||
                model.Channel is not byte channel || model.DurationSeconds is not ushort durationSeconds)
            {
                return ErrorResponse<bool>("TargetId, Action, Channel, and DurationSeconds are required and must fit their protocol fields");
            }

            if (!DeviceCommandPacketEncoder.IsSupportedCommand(targetId, action))
            {
                return ErrorResponse<bool>("The target/action pair is not supported by the device command registry");
            }

            if (action == 3 && durationSeconds == 0)
            {
                return ErrorResponse<bool>("Pulse commands require a nonzero duration");
            }

            var device = await _deviceRepository.GetAllAsync()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == deviceId && x.CustomerId == customerId && x.IsActive, cancellationToken);
            if (device == null)
            {
                return ErrorResponse<bool>("Active device not found for the provided device id");
            }

            var topic = device.PublishTopic?.Trim();
            if (string.IsNullOrWhiteSpace(topic) || topic.Length > 255 || topic.IndexOfAny(new[] { '+', '#', '\0' }) >= 0)
            {
                return ErrorResponse<bool>("A valid MQTT publish topic without wildcards is required for this device");
            }

            if (!_mqttClientService.IsConnected((int)deviceId))
            {
                return ErrorResponse<bool>("Device MQTT client is not connected. Subscribe the device before sending commands");
            }

            var (payload, requestId) = DeviceCommandPacketEncoder.Encode(targetId, action, channel, durationSeconds);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await _mqttClientService.PublishAsync((int)deviceId, topic, payload, timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return ErrorResponse<bool>("MQTT publish timed out. Device execution is unconfirmed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish command for target {TargetId}, action {Action}, device {DeviceId}, request {RequestId}", targetId, action, deviceId, requestId);
                return ErrorResponse<bool>("Device command could not be published. Check the MQTT connection and broker permissions");
            }

            _logger.LogInformation("Published device command for target {TargetId}, action {Action}, device {DeviceId}, request {RequestId}", targetId, action, deviceId, requestId);
            return new Response<bool>
            {
                Status = _success,
                Data = true,
                Message = new List<string> { $"Device command request {requestId} accepted by MQTT broker. Device execution is not yet confirmed" }
            };
        }

        private async Task<string?> SyncMqttAsync(long deviceId)
            {
                var device = await _deviceRepository
                    .GetAllAsync()
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == deviceId);

                if (device == null)
                {
                    return null;
                }

                var topics = GetConfiguredTopics(device);

                // Always reconnect so host/topic/credential updates take effect.
                await DisconnectMqttAsync(deviceId, device);

                if (!device.IsActive
                    || string.IsNullOrWhiteSpace(device.MqttHost)
                    || string.IsNullOrWhiteSpace(device.MqttClientId)
                    || topics.Count == 0)
                {
                    return null;
                }

            try
            {
                await ConnectAndSubscribeAsync(device, topics);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MQTT sync failed for device {DeviceId}", deviceId);
                return $"MQTT connection failed. Check host, port, credentials, TLS, and topics. Details: {ex.Message}";
            }
        }

        private async Task ConnectAndSubscribeAsync(Device device, List<string> topics)
        {
            var timeout = TimeSpan.FromSeconds(10);

            try
            {
                // Run connect then subscribe as a single operation and enforce an overall timeout.
                var combinedTask = Task.Run(async () =>
                {
                    await _mqttClientService.ConnectAsync(
                        (int)device.Id,
                        device.MqttHost,
                        device.MqttPort,
                        device.MqttClientId,
                        device.MqttUsername,
                        device.MqttPassword,
                        device.UseTls,
                        device.KeepAliveSeconds);

                    await _mqttClientService.SubscribeToTopicsAsync((int)device.Id, topics.ToArray());
                });

                var timeoutTask = Task.Delay(timeout);
                var finished = await Task.WhenAny(combinedTask, timeoutTask);

                if (finished != combinedTask)
                {
                    _logger.LogError("MQTT connect/subscribe timed out for device {DeviceId} after {TimeoutSeconds}s", device.Id, timeout.TotalSeconds);
                    throw new TimeoutException($"MQTT connect/subscribe timed out after {timeout.TotalSeconds} seconds");
                }

                // Ensure any exceptions from the combined task propagate
                await combinedTask;
            }
            catch (TimeoutException)
            {
                // Let callers handle timeout specifically
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MQTT connect/subscribe failed for device {DeviceId}", device.Id);
                throw;
            }
        }

        private async Task DisconnectMqttAsync(long deviceId, Device? device)
        {
            var topics = device != null ? GetConfiguredTopics(device) : new List<string>();
            if (topics.Count > 0 && _mqttClientService.IsConnected((int)deviceId))
            {
                try
                {
                    await _mqttClientService.UnsubscribeFromTopicsAsync((int)deviceId, topics.ToArray());
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "MQTT unsubscribe failed for device {DeviceId}; continuing disconnect", deviceId);
                }
            }

            await _mqttClientService.DisconnectAsync((int)deviceId);
        }

        private static List<string> GetConfiguredTopics(Device device)
        {
            return new[] { device.RmsSubscribeTopic, device.AiSubscribeTopic }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private async Task<List<long>> GetDeviceTenantIdsAsync(long deviceId)
        {
            return await _deviceRepository
                .GetAllAsync()
                .IgnoreQueryFilters()
                .Where(x => x.Id == deviceId)
                .SelectMany(x => x.DeviceTenants.Select(dt => dt.TenantId))
                .Distinct()
                .ToListAsync();
        }

        private async Task<string?> SyncDeviceTenantsAsync(long deviceId, IEnumerable<long>? tenantIds)
        {
            var customerId = _currentUserService.GetCustomerId();
            var requestedTenantIds = (tenantIds ?? Enumerable.Empty<long>())
                .Where(x => x > 0)
                .Distinct()
                .ToList();

            var existingTenantIds = await _deviceRepository
                .GetAllAsync()
                .IgnoreQueryFilters()
                .Where(x => x.Id == deviceId)
                .SelectMany(x => x.DeviceTenants.Select(dt => dt.TenantId))
                .Distinct()
                .ToListAsync();

            var matchedTenantIds = await _dbContext.Tenants
                .Where(x => x.CustomerId == customerId && requestedTenantIds.Contains(x.Id) && x.IsActive)
                .Select(x => x.Id)
                .ToListAsync();

            if (matchedTenantIds.Count != requestedTenantIds.Count)
            {
                return "One or more tenant ids are invalid for this customer";
            }

            var toRemove = existingTenantIds.Except(requestedTenantIds).ToList();
            var toAdd = requestedTenantIds.Except(existingTenantIds).ToList();

            if (toRemove.Count > 0)
            {
                var removeLinks = await _dbContext.DeviceTenants
                    .Where(x => x.DeviceId == deviceId && toRemove.Contains(x.TenantId))
                    .ToListAsync();
                _dbContext.DeviceTenants.RemoveRange(removeLinks);
            }

            if (toAdd.Count > 0)
            {
                var addLinks = toAdd.Select(tenantId => new DeviceTenant
                {
                    DeviceId = deviceId,
                    TenantId = tenantId
                });

                await _dbContext.DeviceTenants.AddRangeAsync(addLinks);
            }

            if (toRemove.Count > 0 || toAdd.Count > 0)
            {
                await _dbContext.SaveChangesAsync();
            }

            return null;
        }

        private Response<DeviceVM> ErrorResponse(string message)
        {
            return ErrorResponse<DeviceVM>(message);
        }

        private Response<T> ErrorResponse<T>(string message)
        {
            return new Response<T>
            {
                Status = _error,
                Message = new List<string> { message }
            };
        }
    }
}
