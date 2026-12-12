using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RouterBalancing.Core.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddClientKeyRateWindows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClientKeyRateWindows",
                columns: table => new
                {
                    ClientKeyId = table.Column<long>(type: "INTEGER", nullable: false),
                    WindowStartedAtTicks = table.Column<long>(type: "INTEGER", nullable: false),
                    Requests = table.Column<long>(type: "INTEGER", nullable: false),
                    Tokens = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientKeyRateWindows", x => x.ClientKeyId);
                    table.ForeignKey(
                        name: "FK_ClientKeyRateWindows_ClientKeys_ClientKeyId",
                        column: x => x.ClientKeyId,
                        principalTable: "ClientKeys",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientKeyRateWindows");
        }
    }
}
