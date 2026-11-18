namespace IotDashboard.Domain.Entities
{
    public class RadarPacket
    {
        public long Id { get; set; }
        public int DeviceNumber { get; set; }
        public string Topic { get; set; } = string.Empty;
        public DateTime ReceivedAtUtc { get; set; }

        public ushort PacketSignature { get; set; }
        public byte ProtocolVersion { get; set; }
        public byte MessageType { get; set; }
        public byte RadarStatus { get; set; }
        public byte Sequence { get; set; }

        public List<RadarTarget> Targets { get; set; } = new();
    }

    public class RadarTarget
    {
        public long Id { get; set; }
        public long RadarPacketId { get; set; }
        public RadarPacket RadarPacket { get; set; } = null!;

        public byte RadarId { get; set; }
        public byte Slot { get; set; }
        public byte AngleDeg { get; set; }
        public ushort DistanceMm { get; set; }
        public byte SpeedCmps { get; set; }
        public bool IsEmpty { get; set; }
    }
}
