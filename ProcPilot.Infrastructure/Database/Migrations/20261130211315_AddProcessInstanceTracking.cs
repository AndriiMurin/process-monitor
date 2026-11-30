using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProcPilot.Infrastructure.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessInstanceTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "InstanceId",
                table: "ProcessExecutions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsStartTimeEstimated",
                table: "ProcessExecutions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessExecutions_InstanceId",
                table: "ProcessExecutions",
                column: "InstanceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessExecutions_Pid_StartedAt",
                table: "ProcessExecutions",
                columns: new[] { "Pid", "StartedAt" },
                unique: true,
                filter: "InstanceId IS NOT NULL AND IsStartTimeEstimated = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ProcessExecutions_Pid_StartedAt",
                table: "ProcessExecutions");

            migrationBuilder.DropIndex(
                name: "IX_ProcessExecutions_InstanceId",
                table: "ProcessExecutions");

            migrationBuilder.DropColumn(
                name: "InstanceId",
                table: "ProcessExecutions");

            migrationBuilder.DropColumn(
                name: "IsStartTimeEstimated",
                table: "ProcessExecutions");
        }
    }
}
