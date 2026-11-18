using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IotDashboard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRadarPacketTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RadarPackets",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DeviceNumber = table.Column<int>(type: "integer", nullable: false),
                    Topic = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ReceivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PacketSignature = table.Column<int>(type: "integer", nullable: false),
                    ProtocolVersion = table.Column<byte>(type: "smallint", nullable: false),
                    MessageType = table.Column<byte>(type: "smallint", nullable: false),
                    RadarStatus = table.Column<byte>(type: "smallint", nullable: false),
                    Sequence = table.Column<byte>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RadarPackets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RadarTargets",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RadarPacketId = table.Column<long>(type: "bigint", nullable: false),
                    RadarId = table.Column<byte>(type: "smallint", nullable: false),
                    Slot = table.Column<byte>(type: "smallint", nullable: false),
                    AngleDeg = table.Column<byte>(type: "smallint", nullable: false),
                    DistanceMm = table.Column<int>(type: "integer", nullable: false),
                    SpeedCmps = table.Column<byte>(type: "smallint", nullable: false),
                    IsEmpty = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RadarTargets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RadarTargets_RadarPackets_RadarPacketId",
                        column: x => x.RadarPacketId,
                        principalTable: "RadarPackets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RadarPackets_DeviceNumber_ReceivedAtUtc",
                table: "RadarPackets",
                columns: new[] { "DeviceNumber", "ReceivedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RadarPackets_DeviceNumber_Sequence",
                table: "RadarPackets",
                columns: new[] { "DeviceNumber", "Sequence" });

            migrationBuilder.CreateIndex(
                name: "IX_RadarTargets_RadarPacketId_RadarId_Slot",
                table: "RadarTargets",
                columns: new[] { "RadarPacketId", "RadarId", "Slot" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RadarTargets");

            migrationBuilder.DropTable(
                name: "RadarPackets");
        }
    }
}
