using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FarmStats.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAnimalAcquisition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AnimalAcquisitions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AnimalId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcquisitionType = table.Column<int>(type: "integer", nullable: false),
                    AcquisitionDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Source = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnimalAcquisitions", x => x.Id);
                    table.CheckConstraint("CK_AnimalAcquisitions_AcquisitionType_Allowed", "\"AcquisitionType\" IN (0, 1, 2, 3, 4)");
                    table.CheckConstraint("CK_AnimalAcquisitions_Notes_NotEmpty", "length(btrim(\"Notes\")) > 0");
                    table.CheckConstraint("CK_AnimalAcquisitions_Source_NotEmpty", "length(btrim(\"Source\")) > 0");
                    table.ForeignKey(
                        name: "FK_AnimalAcquisitions_Animals_AnimalId",
                        column: x => x.AnimalId,
                        principalTable: "Animals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AnimalAcquisitions_AnimalId",
                table: "AnimalAcquisitions",
                column: "AnimalId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AnimalAcquisitions");
        }
    }
}
