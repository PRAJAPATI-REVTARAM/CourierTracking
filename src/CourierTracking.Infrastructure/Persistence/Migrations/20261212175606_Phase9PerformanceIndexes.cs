using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourierTracking.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase9PerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Shipments_BookedUtc",
                table: "Shipments");

            migrationBuilder.DropIndex(
                name: "IX_Shipments_DeliveredUtc",
                table: "Shipments");

            migrationBuilder.CreateIndex(
                name: "IX_TrackingEvents_OccurredUtc",
                table: "TrackingEvents",
                column: "OccurredUtc")
                .Annotation("SqlServer:Include", new[] { "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_BookedUtc",
                table: "Shipments",
                column: "BookedUtc")
                .Annotation("SqlServer:Include", new[] { "BranchId", "DestinationCity" });

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_DeliveredUtc",
                table: "Shipments",
                column: "DeliveredUtc")
                .Annotation("SqlServer:Include", new[] { "BranchId", "BookedUtc", "ExpectedDeliveryDate" });

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_Open",
                table: "Shipments",
                columns: new[] { "ExpectedDeliveryDate", "BookedUtc" },
                filter: "[Status] <> N'Delivered' AND [Status] <> N'Cancelled' AND [Status] <> N'Returned'")
                .Annotation("SqlServer:Include", new[] { "Status", "BranchId", "HandlingBranchId", "PaymentMode", "CodAmount" });

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_ReferenceNumber",
                table: "Shipments",
                column: "ReferenceNumber",
                filter: "[ReferenceNumber] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrackingEvents_OccurredUtc",
                table: "TrackingEvents");

            migrationBuilder.DropIndex(
                name: "IX_Shipments_BookedUtc",
                table: "Shipments");

            migrationBuilder.DropIndex(
                name: "IX_Shipments_DeliveredUtc",
                table: "Shipments");

            migrationBuilder.DropIndex(
                name: "IX_Shipments_Open",
                table: "Shipments");

            migrationBuilder.DropIndex(
                name: "IX_Shipments_ReferenceNumber",
                table: "Shipments");

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_BookedUtc",
                table: "Shipments",
                column: "BookedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Shipments_DeliveredUtc",
                table: "Shipments",
                column: "DeliveredUtc");
        }
    }
}
