using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AssetManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFormatVariants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AlignRotX",
                table: "AssetFiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "AlignRotY",
                table: "AssetFiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "AlignRotZ",
                table: "AssetFiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "VariantOfFileId",
                table: "AssetFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AssetFiles_VariantOfFileId",
                table: "AssetFiles",
                column: "VariantOfFileId");

            migrationBuilder.AddForeignKey(
                name: "FK_AssetFiles_AssetFiles_VariantOfFileId",
                table: "AssetFiles",
                column: "VariantOfFileId",
                principalTable: "AssetFiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AssetFiles_AssetFiles_VariantOfFileId",
                table: "AssetFiles");

            migrationBuilder.DropIndex(
                name: "IX_AssetFiles_VariantOfFileId",
                table: "AssetFiles");

            migrationBuilder.DropColumn(
                name: "AlignRotX",
                table: "AssetFiles");

            migrationBuilder.DropColumn(
                name: "AlignRotY",
                table: "AssetFiles");

            migrationBuilder.DropColumn(
                name: "AlignRotZ",
                table: "AssetFiles");

            migrationBuilder.DropColumn(
                name: "VariantOfFileId",
                table: "AssetFiles");
        }
    }
}
