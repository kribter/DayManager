using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DayManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMemoryLifecycleAndPromiseRef : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsSilenced",
                table: "promises",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "MemoryRefId",
                table: "promises",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Category",
                table: "memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "ExpiresAt",
                table: "memories",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LastMentionedAt",
                table: "memories",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Lifecycle",
                table: "memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RejectCount",
                table: "memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "UserEdited",
                table: "memories",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsSilenced",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "MemoryRefId",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "LastMentionedAt",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "Lifecycle",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "RejectCount",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "UserEdited",
                table: "memories");
        }
    }
}
