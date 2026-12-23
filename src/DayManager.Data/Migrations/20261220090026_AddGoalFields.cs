using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DayManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGoalFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GoalMilestonesJson",
                table: "projects",
                type: "TEXT",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "GoalNextStepItemId",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GoalNextStepJson",
                table: "projects",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GoalWalkedJson",
                table: "projects",
                type: "TEXT",
                maxLength: 16000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GoalMilestonesJson",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "GoalNextStepItemId",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "GoalNextStepJson",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "GoalWalkedJson",
                table: "projects");
        }
    }
}
