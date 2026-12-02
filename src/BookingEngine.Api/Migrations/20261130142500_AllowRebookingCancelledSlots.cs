using BookingEngine.Api.Common.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BookingEngine.Api.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261130142500_AllowRebookingCancelledSlots")]
    public partial class AllowRebookingCancelledSlots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_bookings_tenant_id_resource_id_start_utc_end_utc",
                table: "bookings");

            migrationBuilder.CreateIndex(
                name: "ix_bookings_tenant_id_resource_id_start_utc_end_utc",
                table: "bookings",
                columns: new[] { "tenant_id", "resource_id", "start_utc", "end_utc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_bookings_tenant_id_resource_id_start_utc_end_utc",
                table: "bookings");

            migrationBuilder.CreateIndex(
                name: "ix_bookings_tenant_id_resource_id_start_utc_end_utc",
                table: "bookings",
                columns: new[] { "tenant_id", "resource_id", "start_utc", "end_utc" },
                unique: true);
        }
    }
}