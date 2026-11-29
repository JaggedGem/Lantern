using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lantern.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFileNameIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_TransferFiles_FileName",
                table: "TransferFiles",
                column: "FileName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TransferFiles_FileName",
                table: "TransferFiles");
        }
    }
}
