using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartHome.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddTuyaCloudSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TuyaClientId",
                table: "hub_settings",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TuyaClientSecret",
                table: "hub_settings",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TuyaEnabled",
                table: "hub_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TuyaRegion",
                table: "hub_settings",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "TuyaUserUid",
                table: "hub_settings",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TuyaClientId",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaClientSecret",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaEnabled",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaRegion",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaUserUid",
                table: "hub_settings");
        }
    }
}
