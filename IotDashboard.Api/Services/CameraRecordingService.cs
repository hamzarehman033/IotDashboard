using System.Text;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using IotDashboard.Application.Dtos;
using IotDashboard.Infrastructure.AuditServices;
using IotDashboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IotDashboard.Api.Services
{
    public interface ICameraRecordingService
    {
        Task<Response<RecordingUploadVM>> StartUploadAsync(StartRecordingUploadRequest request, CancellationToken ct);
        Task<Response<bool>> UploadChunkAsync(long deviceId, string fileId, int index, Stream body, CancellationToken ct);
        Task<Response<CameraRecordingVM>> CompleteUploadAsync(long deviceId, string fileId, CompleteRecordingUploadRequest request, string recordedBy, CancellationToken ct);
        Task<Response<List<CameraRecordingVM>>> ListAsync(long? deviceId, int? cameraIndex, CancellationToken ct);
        Task<Response<RecordingDownloadVM>> GetDownloadLinkAsync(long deviceId, string fileId, CancellationToken ct);
        Task<Response<bool>> DeleteAsync(long deviceId, string fileId, CancellationToken ct);
    }

    /// <summary>
    /// Stores recordings as blobs under "c{customerId}/d{deviceId}/{fileId}".
    /// Recording details live in blob metadata, so no database table is needed.
    /// </summary>
    public partial class CameraRecordingService : ICameraRecordingService
    {
        private static readonly Dictionary<string, string> ExtensionByContentType = new(StringComparer.OrdinalIgnoreCase)
        {
            ["video/webm"] = "webm",
            ["video/mp4"] = "mp4",
        };

        private static int _containerChecked;

        private readonly CameraRecordingOptions _options;
        private readonly AppDBContext _dbContext;
        private readonly ICurrentUserService _currentUser;
        private readonly ILogger<CameraRecordingService> _logger;
        private readonly BlobContainerClient? _container;

        public CameraRecordingService(
            IOptions<CameraRecordingOptions> options,
            AppDBContext dbContext,
            ICurrentUserService currentUser,
            ILogger<CameraRecordingService> logger)
        {
            _options = options.Value;
            _dbContext = dbContext;
            _currentUser = currentUser;
            _logger = logger;

            if (!string.IsNullOrWhiteSpace(_options.ConnectionString))
            {
                try
                {
                    _container = new BlobContainerClient(_options.ConnectionString, _options.ContainerName);
                }
                catch (FormatException)
                {
                    // Treated as "not configured" instead of failing every request.
                    _logger.LogError("RecordingStorage:ConnectionString is not a valid storage connection string.");
                }
            }
        }

        public async Task<Response<RecordingUploadVM>> StartUploadAsync(StartRecordingUploadRequest request, CancellationToken ct)
        {
            var check = await CheckAccessAsync<RecordingUploadVM>(request.DeviceId, ct);
            if (check.Error != null) return check.Error;

            var contentType = request.ContentType.Split(';')[0].Trim();
            if (!ExtensionByContentType.TryGetValue(contentType, out var extension))
            {
                return Fail<RecordingUploadVM>("Only video/webm or video/mp4 recordings are allowed.");
            }

            if (request.CameraIndex <= 0)
            {
                return Fail<RecordingUploadVM>("Invalid camera.");
            }

            await EnsureContainerAsync(ct);
            return Ok(new RecordingUploadVM
            {
                DeviceId = request.DeviceId,
                FileId = $"{Guid.NewGuid():N}.{extension}",
                MaxChunkBytes = _options.MaxChunkBytes
            });
        }

        public async Task<Response<bool>> UploadChunkAsync(long deviceId, string fileId, int index, Stream body, CancellationToken ct)
        {
            var check = await CheckAccessAsync<bool>(deviceId, ct, fileId);
            if (check.Error != null) return check.Error;

            if (index < 0 || index >= _options.MaxChunks)
            {
                return Fail<bool>("Recording is too long.");
            }

            // Buffer the chunk so the SDK can retry, and enforce the size limit.
            using var buffer = new MemoryStream();
            var bytes = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(bytes, ct)) > 0)
            {
                buffer.Write(bytes, 0, read);
                if (buffer.Length > _options.MaxChunkBytes)
                {
                    return Fail<bool>("Chunk is too large.");
                }
            }

            if (buffer.Length == 0)
            {
                return Fail<bool>("Chunk is empty.");
            }

            buffer.Position = 0;
            var blob = BlockBlob(check.CustomerId, deviceId, fileId);
            await blob.StageBlockAsync(BlockId(index), buffer, cancellationToken: ct);
            return Ok(true);
        }

        public async Task<Response<CameraRecordingVM>> CompleteUploadAsync(
            long deviceId, string fileId, CompleteRecordingUploadRequest request, string recordedBy, CancellationToken ct)
        {
            var check = await CheckAccessAsync<CameraRecordingVM>(deviceId, ct, fileId);
            if (check.Error != null) return check.Error;

            if (request.ChunkCount <= 0 || request.ChunkCount > _options.MaxChunks)
            {
                return Fail<CameraRecordingVM>("Invalid chunk count.");
            }

            var extension = Path.GetExtension(fileId).TrimStart('.');
            var contentType = ExtensionByContentType.First(x => x.Value == extension).Key;
            var metadata = new Dictionary<string, string>
            {
                ["customerid"] = check.CustomerId.ToString(),
                ["deviceid"] = deviceId.ToString(),
                ["cameraindex"] = request.CameraIndex.ToString(),
                // Metadata must be ASCII, so free text is URL-encoded.
                ["cameraname"] = Uri.EscapeDataString(request.CameraName?.Trim() ?? string.Empty),
                ["startedatutc"] = request.StartedAtUtc.ToUniversalTime().ToString("O"),
                ["durationseconds"] = Math.Max(0, request.DurationSeconds).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                ["recordedby"] = Uri.EscapeDataString(recordedBy),
            };

            var blob = BlockBlob(check.CustomerId, deviceId, fileId);
            var blockIds = Enumerable.Range(0, request.ChunkCount).Select(BlockId).ToList();

            try
            {
                await blob.CommitBlockListAsync(
                    blockIds,
                    new CommitBlockListOptions
                    {
                        HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
                        Metadata = metadata
                    },
                    ct);
            }
            catch (Azure.RequestFailedException ex)
            {
                _logger.LogWarning(ex, "Failed to commit recording {FileId} for device {DeviceId}", fileId, deviceId);
                return Fail<CameraRecordingVM>("Upload is incomplete. Please try again.");
            }

            var properties = await blob.GetPropertiesAsync(cancellationToken: ct);
            return Ok(ToViewModel(deviceId, fileId, properties.Value.Metadata, properties.Value.ContentLength, contentType));
        }

        public async Task<Response<List<CameraRecordingVM>>> ListAsync(long? deviceId, int? cameraIndex, CancellationToken ct)
        {
            var check = await CheckAccessAsync<List<CameraRecordingVM>>(deviceId, ct);
            if (check.Error != null) return check.Error;

            var prefix = deviceId.HasValue ? $"c{check.CustomerId}/d{deviceId}/" : $"c{check.CustomerId}/";
            var list = new List<CameraRecordingVM>();

            try
            {
                await foreach (var item in _container!.GetBlobsAsync(BlobTraits.Metadata, BlobStates.None, prefix, ct))
                {
                    var parts = item.Name.Split('/');
                    if (parts.Length != 3 || !long.TryParse(parts[1].TrimStart('d'), out var itemDeviceId))
                    {
                        continue;
                    }

                    var vm = ToViewModel(itemDeviceId, parts[2], item.Metadata, item.Properties.ContentLength ?? 0, item.Properties.ContentType);
                    if (cameraIndex.HasValue && vm.CameraIndex != cameraIndex.Value)
                    {
                        continue;
                    }

                    list.Add(vm);
                }
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404)
            {
                // Container not created yet: no recordings.
            }

            return Ok(list.OrderByDescending(x => x.StartedAtUtc).ToList());
        }

        public async Task<Response<RecordingDownloadVM>> GetDownloadLinkAsync(long deviceId, string fileId, CancellationToken ct)
        {
            var check = await CheckAccessAsync<RecordingDownloadVM>(deviceId, ct, fileId);
            if (check.Error != null) return check.Error;

            var blob = _container!.GetBlobClient(BlobName(check.CustomerId, deviceId, fileId));
            BlobProperties properties;
            try
            {
                properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;
            }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404)
            {
                return Fail<RecordingDownloadVM>("Recording not found.");
            }

            if (!blob.CanGenerateSasUri)
            {
                return Fail<RecordingDownloadVM>("Recording storage cannot create download links.");
            }

            var vm = ToViewModel(deviceId, fileId, properties.Metadata, properties.ContentLength, properties.ContentType);
            var fileName = BuildFileName(check.DeviceName, vm, Path.GetExtension(fileId));
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(_options.DownloadLinkMinutes);

            // Short-lived read-only link; the browser downloads straight from Azure.
            var sas = new BlobSasBuilder(BlobSasPermissions.Read, expiresAt)
            {
                BlobContainerName = _container.Name,
                BlobName = blob.Name,
                Resource = "b",
                ContentDisposition = $"attachment; filename=\"{fileName}\""
            };

            return Ok(new RecordingDownloadVM
            {
                Url = blob.GenerateSasUri(sas).ToString(),
                FileName = fileName,
                ExpiresAtUtc = expiresAt.UtcDateTime
            });
        }

        public async Task<Response<bool>> DeleteAsync(long deviceId, string fileId, CancellationToken ct)
        {
            var check = await CheckAccessAsync<bool>(deviceId, ct, fileId);
            if (check.Error != null) return check.Error;

            var deleted = await _container!.GetBlobClient(BlobName(check.CustomerId, deviceId, fileId))
                .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
            return deleted.Value ? Ok(true) : Fail<bool>("Recording not found.");
        }

        // ── Helpers ──

        private async Task<(Response<T>? Error, long CustomerId, string DeviceName)> CheckAccessAsync<T>(
            long? deviceId, CancellationToken ct, string? fileId = null)
        {
            if (_container == null)
            {
                return (Fail<T>("Recording storage is not configured."), 0, string.Empty);
            }

            var customerId = _currentUser.GetCustomerId();
            if (customerId <= 0)
            {
                return (Fail<T>("Select a customer first."), 0, string.Empty);
            }

            if (fileId != null && !FileIdPattern().IsMatch(fileId))
            {
                return (Fail<T>("Invalid recording id."), 0, string.Empty);
            }

            if (!deviceId.HasValue)
            {
                return (null, customerId, string.Empty);
            }

            // Devices are filtered to the current customer by the global query filter.
            var deviceName = await _dbContext.Devices
                .AsNoTracking()
                .Where(x => x.Id == deviceId.Value && x.IsActive)
                .Select(x => x.Name)
                .FirstOrDefaultAsync(ct);

            return deviceName == null
                ? (Fail<T>("Site not found."), 0, string.Empty)
                : (null, customerId, deviceName);
        }

        private async Task EnsureContainerAsync(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _containerChecked, 1, 0) == 0)
            {
                await _container!.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
            }
        }

        private BlockBlobClient BlockBlob(long customerId, long deviceId, string fileId) =>
            _container!.GetBlockBlobClient(BlobName(customerId, deviceId, fileId));

        private static string BlobName(long customerId, long deviceId, string fileId) => $"c{customerId}/d{deviceId}/{fileId}";

        /// <summary>Block ids must be base64 and the same length for every block.</summary>
        private static string BlockId(int index) => Convert.ToBase64String(Encoding.ASCII.GetBytes(index.ToString("D6")));

        private static CameraRecordingVM ToViewModel(
            long deviceId, string fileId, IDictionary<string, string> metadata, long size, string? contentType)
        {
            string Get(string key) => metadata.TryGetValue(key, out var value) ? value : string.Empty;

            return new CameraRecordingVM
            {
                DeviceId = deviceId,
                FileId = fileId,
                CameraIndex = int.TryParse(Get("cameraindex"), out var camera) ? camera : 0,
                CameraName = Uri.UnescapeDataString(Get("cameraname")),
                StartedAtUtc = DateTime.TryParse(Get("startedatutc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var started) ? started : null,
                DurationSeconds = double.TryParse(Get("durationseconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var duration) ? duration : 0,
                SizeBytes = size,
                ContentType = contentType ?? string.Empty,
                RecordedBy = Uri.UnescapeDataString(Get("recordedby")),
            };
        }

        private static string BuildFileName(string deviceName, CameraRecordingVM vm, string extension)
        {
            var started = (vm.StartedAtUtc ?? DateTime.UtcNow).ToString("yyyy-MM-dd_HH-mm-ss");
            var name = $"{deviceName}_cam{vm.CameraIndex}_{started}_UTC";
            var safe = UnsafeFileNameChars().Replace(name, "_");
            return safe + extension;
        }

        private static Response<T> Ok<T>(T data) => new() { Status = "Success", Data = data };

        private static Response<T> Fail<T>(string message) => new()
        {
            Status = "Error",
            Message = new List<string> { message },
            Data = default!
        };

        [GeneratedRegex("^[0-9a-f]{32}\\.(webm|mp4)$")]
        private static partial Regex FileIdPattern();

        [GeneratedRegex("[^A-Za-z0-9_.-]+")]
        private static partial Regex UnsafeFileNameChars();
    }
}
