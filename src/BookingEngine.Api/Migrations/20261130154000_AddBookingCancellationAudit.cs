using BookingEngine.Api.Common.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BookingEngine.Api.Migrations
{
    [DbContext(typeof(AppDbContext))]
    [Migration("20261130154000_AddBookingCancellationAudit")]
    public partial class AddBookingCancellationAudit : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "cancelled_at_utc",
                table: "bookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "cancelled_by_user_id",
                table: "bookings",
                type: "uuid",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cancelled_at_utc",
                table: "bookings");

            migrationBuilder.DropColumn(
                name: "cancelled_by_user_id",
                table: "bookings");
        }
    }
}