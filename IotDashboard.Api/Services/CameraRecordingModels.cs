namespace IotDashboard.Api.Services
{
    public class StartRecordingUploadRequest
    {
        public long DeviceId { get; set; }
        public int CameraIndex { get; set; }
        public string ContentType { get; set; } = string.Empty;
    }

    public class CompleteRecordingUploadRequest
    {
        public int CameraIndex { get; set; }
        public string? CameraName { get; set; }
        public int ChunkCount { get; set; }
        public DateTime StartedAtUtc { get; set; }
        public double DurationSeconds { get; set; }
    }

    public class RecordingUploadVM
    {
        public long DeviceId { get; set; }
        public string FileId { get; set; } = string.Empty;
        public int MaxChunkBytes { get; set; }
    }

    public class CameraRecordingVM
    {
        public long DeviceId { get; set; }
        public string FileId { get; set; } = string.Empty;
        public int CameraIndex { get; set; }
        public string CameraName { get; set; } = string.Empty;
        public DateTime? StartedAtUtc { get; set; }
        public double DurationSeconds { get; set; }
        public long SizeBytes { get; set; }
        public string ContentType { get; set; } = string.Empty;
        public string RecordedBy { get; set; } = string.Empty;
    }

    public class RecordingDownloadVM
    {
        public string Url { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public DateTime ExpiresAtUtc { get; set; }
    }
}
