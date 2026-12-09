using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261125091000_AllowUserAdminNotificationInserts")]
public partial class AllowUserAdminNotificationInserts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // NOTIFICACIONES_ADMIN solo tenia notificaciones_admin_admin (FOR ALL, admin o
        // system). Los avisos que la propia API emite desde una peticion HTTP de un
        // usuario no admin (maker-checker de importacion y conciliacion, exportacion
        // manual) o de un token de integracion (nuevo origen, rate limit) violaban el
        // WITH CHECK con 42501 y hacian fallar la operacion de negocio entera.
        //
        // Se anade una policy solo de INSERT, con lista cerrada de tipos y leida = false.
        // No se concede SELECT/UPDATE/DELETE: el usuario no puede leer ni alterar avisos.
        // Las policies permissive se combinan con OR, asi que admin/system no cambian.
        migrationBuilder.Sql(
            """
            DROP POLICY IF EXISTS notificaciones_admin_insert_user ON "NOTIFICACIONES_ADMIN";
            CREATE POLICY notificaciones_admin_insert_user ON "NOTIFICACIONES_ADMIN"
                FOR INSERT
                WITH CHECK (
                    leida = false
                    AND (
                        (
                            atlas_security.is_user_mode()
                            AND atlas_security.current_user_id() IS NOT NULL
                            AND tipo IN ('maker_checker_importacion', 'maker_checker_conciliacion', 'EXPORTACION')
                        )
                        OR (
                            atlas_security.is_integration_mode()
                            AND atlas_security.current_integration_token_id() IS NOT NULL
                            AND tipo IN ('integration_new_origin', 'integration_rate_limit')
                        )
                    )
                );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP POLICY IF EXISTS notificaciones_admin_insert_user ON "NOTIFICACIONES_ADMIN";
            """);
    }
}
