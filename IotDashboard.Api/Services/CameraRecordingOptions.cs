namespace IotDashboard.Api.Services
{
    /// <summary>Settings for saving camera recordings in Azure Blob Storage.</summary>
    public class CameraRecordingOptions
    {
        public const string SectionName = "RecordingStorage";

        /// <summary>Kept in user-secrets / App Service settings, never in appsettings.json.</summary>
        public string ConnectionString { get; set; } = string.Empty;
        public string ContainerName { get; set; } = "camera-recordings";

        /// <summary>Max size of one upload chunk. IIS rejects request bodies over ~30 MB.</summary>
        public int MaxChunkBytes { get; set; } = 8 * 1024 * 1024;
        public int MaxChunks { get; set; } = 200;
        public int DownloadLinkMinutes { get; set; } = 10;
    }
}
