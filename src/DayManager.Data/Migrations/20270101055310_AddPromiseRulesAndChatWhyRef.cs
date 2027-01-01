using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DayManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPromiseRulesAndChatWhyRef : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActionRule",
                table: "promises",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "BoundaryRule",
                table: "promises",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveErrors",
                table: "promises",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveIgnored",
                table: "promises",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsRecurring",
                table: "promises",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "LastTriggeredAt",
                table: "promises",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleExpr",
                table: "promises",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TriggerRule",
                table: "promises",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "Urgency",
                table: "promises",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "AttachmentSummary",
                table: "chat_messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhyRefJson",
                table: "chat_messages",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActionRule",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "BoundaryRule",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "ConsecutiveErrors",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "ConsecutiveIgnored",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "IsRecurring",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "LastTriggeredAt",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "ScheduleExpr",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "TriggerRule",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "Urgency",
                table: "promises");

            migrationBuilder.DropColumn(
                name: "AttachmentSummary",
                table: "chat_messages");

            migrationBuilder.DropColumn(
                name: "WhyRefJson",
                table: "chat_messages");
        }
    }
}
