using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartHome.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddHubTimezoneOffset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TimeZoneOffsetMinutes",
                table: "hub_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TimeZoneOffsetMinutes",
                table: "hub_settings");
        }
    }
}
