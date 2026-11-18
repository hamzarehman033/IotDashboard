using IotDashboard.Domain.Entities;
using IotDashboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IotDashboard.Api.Services
{
    public interface IRadarPersistenceService
    {
        Task PersistAsync(
            int deviceNumber,
            string topic,
            RadarPacket packet,
            DateTime receivedAtUtc,
            CancellationToken cancellationToken = default);
    }

    public class RadarPersistenceService : IRadarPersistenceService
    {
        private const byte MessageTypeRadar = 3;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<RadarPersistenceService> _logger;

        public RadarPersistenceService(
            IServiceScopeFactory scopeFactory,
            ILogger<RadarPersistenceService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        public async Task PersistAsync(
            int deviceNumber,
            string topic,
            RadarPacket packet,
            DateTime receivedAtUtc,
            CancellationToken cancellationToken = default)
        {
            if (packet.MessageType != MessageTypeRadar)
            {
                _logger.LogWarning(
                    "Skipping Radar packet persist for incorrect MessageType {MessageType}. DeviceNumber={DeviceNumber}, Topic={Topic}",
                    packet.MessageType,
                    deviceNumber,
                    topic);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDBContext>();

            var entity = new RadarPacket
            {
                DeviceNumber = deviceNumber,
                Topic = topic,
                ReceivedAtUtc = receivedAtUtc,
                PacketSignature = packet.PacketSignature,
                ProtocolVersion = packet.ProtocolVersion,
                MessageType = packet.MessageType,
                RadarStatus = packet.RadarStatus,
                Sequence = packet.Sequence,
                Targets = packet.Targets.ToList()
            };

            await dbContext.RadarPackets.AddAsync(entity, cancellationToken);

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Radar packet persisted. DeviceNumber={DeviceNumber}, Sequence={Sequence}, TargetCount={TargetCount}",
                    deviceNumber,
                    packet.Sequence,
                    packet.Targets.Count(t => !t.IsEmpty));
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to persist Radar packet for DeviceNumber={DeviceNumber}, Topic={Topic}",
                    deviceNumber,
                    topic);
            }
        }
    }
}
