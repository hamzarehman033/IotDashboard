using IotDashboard.Api.Services;
using IotDashboard.Api.Util;
using IotDashboard.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IotDashboard.Api.Controllers
{
    /// <summary>
    /// Camera recordings: the browser records a live stream and uploads it in chunks
    /// (start → chunks → complete), then users list, download or delete recordings.
    /// </summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class CameraRecordingController : ControllerBase
    {
        private readonly ICameraRecordingService _recordings;

        public CameraRecordingController(ICameraRecordingService recordings)
        {
            _recordings = recordings;
        }

        [HttpGet]
        public async Task<IActionResult> List(
            [FromQuery] long? deviceId,
            [FromQuery] int? cameraIndex,
            CancellationToken ct = default)
        {
            var res = await _recordings.ListAsync(deviceId, cameraIndex, ct);
            return res.ToResponse();
        }

        [HttpPost("uploads")]
        public async Task<IActionResult> StartUpload([FromBody] StartRecordingUploadRequest request, CancellationToken ct = default)
        {
            var res = await _recordings.StartUploadAsync(request, ct);
            return res.ToResponse();
        }

        /// <summary>Body is the raw chunk bytes (application/octet-stream).</summary>
        [HttpPut("uploads/{deviceId:long}/{fileId}/chunks/{index:int}")]
        public async Task<IActionResult> UploadChunk(long deviceId, string fileId, int index, CancellationToken ct = default)
        {
            var res = await _recordings.UploadChunkAsync(deviceId, fileId, index, Request.Body, ct);
            return res.ToResponse();
        }

        [HttpPost("uploads/{deviceId:long}/{fileId}/complete")]
        public async Task<IActionResult> CompleteUpload(
            long deviceId,
            string fileId,
            [FromBody] CompleteRecordingUploadRequest request,
            CancellationToken ct = default)
        {
            var recordedBy = User.Identity?.Name ?? string.Empty;
            var res = await _recordings.CompleteUploadAsync(deviceId, fileId, request, recordedBy, ct);
            return res.ToResponse();
        }

        [HttpGet("{deviceId:long}/{fileId}/download")]
        public async Task<IActionResult> Download(long deviceId, string fileId, CancellationToken ct = default)
        {
            var res = await _recordings.GetDownloadLinkAsync(deviceId, fileId, ct);
            return res.ToResponse();
        }

        [HttpDelete("{deviceId:long}/{fileId}")]
        [Authorize(Roles = RoleNames.SysAdmin + "," + RoleNames.Admin + "," + RoleNames.Manager)]
        public async Task<IActionResult> Delete(long deviceId, string fileId, CancellationToken ct = default)
        {
            var res = await _recordings.DeleteAsync(deviceId, fileId, ct);
            return res.ToResponse();
        }
    }
}
