using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartHome.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddTuyaSharingQrSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TuyaSharingAccessToken",
                table: "hub_settings",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TuyaSharingEndpoint",
                table: "hub_settings",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TuyaSharingExpireAtUtc",
                table: "hub_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TuyaSharingRefreshToken",
                table: "hub_settings",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TuyaSharingUid",
                table: "hub_settings",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TuyaSharingUserCode",
                table: "hub_settings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TuyaSharingAccessToken",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaSharingEndpoint",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaSharingExpireAtUtc",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaSharingRefreshToken",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaSharingUid",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "TuyaSharingUserCode",
                table: "hub_settings");
        }
    }
}
