using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartHome.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddElectricityTariff : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CurrencyLabel",
                table: "hub_settings",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<decimal>(
                name: "ElectricityTariff",
                table: "hub_settings",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrencyLabel",
                table: "hub_settings");

            migrationBuilder.DropColumn(
                name: "ElectricityTariff",
                table: "hub_settings");
        }
    }
}
