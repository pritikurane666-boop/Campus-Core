using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InstitutionErp.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LectureWiseAttendance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_attendances_class_room_id_date",
                table: "attendances");

            migrationBuilder.DropIndex(
                name: "ix_attendances_student_id_date",
                table: "attendances");

            migrationBuilder.AddColumn<int>(
                name: "period_number",
                table: "attendances",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "subject_id",
                table: "attendances",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "timetable_entry_id",
                table: "attendances",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_attendances_class_room_id_date_period_number",
                table: "attendances",
                columns: new[] { "class_room_id", "date", "period_number" });

            migrationBuilder.CreateIndex(
                name: "ix_attendances_student_id_date_period_number",
                table: "attendances",
                columns: new[] { "student_id", "date", "period_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_attendances_subject_id",
                table: "attendances",
                column: "subject_id");

            migrationBuilder.CreateIndex(
                name: "ix_attendances_timetable_entry_id",
                table: "attendances",
                column: "timetable_entry_id");

            migrationBuilder.AddForeignKey(
                name: "fk_attendances_subjects_subject_id",
                table: "attendances",
                column: "subject_id",
                principalTable: "subjects",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_attendances_timetable_entries_timetable_entry_id",
                table: "attendances",
                column: "timetable_entry_id",
                principalTable: "timetable_entries",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_attendances_subjects_subject_id",
                table: "attendances");

            migrationBuilder.DropForeignKey(
                name: "fk_attendances_timetable_entries_timetable_entry_id",
                table: "attendances");

            migrationBuilder.DropIndex(
                name: "ix_attendances_class_room_id_date_period_number",
                table: "attendances");

            migrationBuilder.DropIndex(
                name: "ix_attendances_student_id_date_period_number",
                table: "attendances");

            migrationBuilder.DropIndex(
                name: "ix_attendances_subject_id",
                table: "attendances");

            migrationBuilder.DropIndex(
                name: "ix_attendances_timetable_entry_id",
                table: "attendances");

            migrationBuilder.DropColumn(
                name: "period_number",
                table: "attendances");

            migrationBuilder.DropColumn(
                name: "subject_id",
                table: "attendances");

            migrationBuilder.DropColumn(
                name: "timetable_entry_id",
                table: "attendances");

            migrationBuilder.CreateIndex(
                name: "ix_attendances_class_room_id_date",
                table: "attendances",
                columns: new[] { "class_room_id", "date" });

            migrationBuilder.CreateIndex(
                name: "ix_attendances_student_id_date",
                table: "attendances",
                columns: new[] { "student_id", "date" },
                unique: true);
        }
    }
}
