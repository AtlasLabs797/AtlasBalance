using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261226120000_AddEstadoDescartadoImportacionLotes")]
public partial class AddEstadoDescartadoImportacionLotes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Un lote preparado por error se puede descartar sin confirmarlo.
        migrationBuilder.Sql(
            """
            ALTER TABLE "IMPORTACION_LOTES" DROP CONSTRAINT IF EXISTS "ck_importacion_lotes_estado";
            ALTER TABLE "IMPORTACION_LOTES" ADD CONSTRAINT "ck_importacion_lotes_estado"
                CHECK ("estado" IN ('validado','validado_con_errores','confirmado','revertido','descartado','error'));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // NOT VALID: los lotes ya descartados se conservan. Convertirlos aqui no es
        // posible sin contexto RLS (FORCE RLS filtraria el UPDATE en silencio).
        migrationBuilder.Sql(
            """
            ALTER TABLE "IMPORTACION_LOTES" DROP CONSTRAINT IF EXISTS "ck_importacion_lotes_estado";
            ALTER TABLE "IMPORTACION_LOTES" ADD CONSTRAINT "ck_importacion_lotes_estado"
                CHECK ("estado" IN ('validado','validado_con_errores','confirmado','revertido','error')) NOT VALID;
            """);
    }
}
