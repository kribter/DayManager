using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DayManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMultiUserAccountAndUserId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "work_segments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "UserRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "usage_sessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "promises",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "memories",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "items",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "daily_contexts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "chat_messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "app_rules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "action_logs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "Achievements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "user_accounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PasswordSalt = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    SessionTokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    SessionExpiresAt = table.Column<long>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DeletedAt = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_accounts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Achievements_AchievedAt",
                table: "Achievements",
                column: "AchievedAt");

            migrationBuilder.CreateIndex(
                name: "IX_user_accounts_SessionTokenHash",
                table: "user_accounts",
                column: "SessionTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_user_accounts_Username",
                table: "user_accounts",
                column: "Username",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_accounts");

            migrationBuilder.DropIndex(
                name: "IX_Achievements_AchievedAt",
                table: "Achievements");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "work_segments");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "UserRules");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "usage_sessions");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "memories");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "items");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "daily_contexts");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "chat_messages");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "app_rules");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "action_logs");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "Achievements");
        }
    }
}
