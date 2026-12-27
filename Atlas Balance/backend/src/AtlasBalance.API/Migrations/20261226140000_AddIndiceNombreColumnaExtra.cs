using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261226140000_AddIndiceNombreColumnaExtra")]
public partial class AddIndiceNombreColumnaExtra : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // El listado de movimientos pide los nombres distintos de columna extra:
        // con este indice salta de un nombre al siguiente sin leer todas las filas.
        migrationBuilder.CreateIndex(
            name: "ix_extractos_columnas_extra_nombre_columna",
            table: "EXTRACTOS_COLUMNAS_EXTRA",
            column: "nombre_columna",
            filter: "\"deleted_at\" IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_extractos_columnas_extra_nombre_columna",
            table: "EXTRACTOS_COLUMNAS_EXTRA");
    }
}
