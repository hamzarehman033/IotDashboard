namespace IotDashboard.Application.Dtos
{
    /// <summary>Per-site counts of AI EHS alert events for the Team Monitoring page.</summary>
    public class AiVisionEventSummaryVM
    {
        public long DeviceId { get; set; }
        public int RestrictedZoneCount { get; set; }
        public int TeamActivityCount { get; set; }
        public DateTime? LastRestrictedZoneAtUtc { get; set; }
        public DateTime? LastTeamActivityAtUtc { get; set; }
    }
}
