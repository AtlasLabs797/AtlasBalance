using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261125090000_OptimizeRevisionRlsPermissionChecks")]
public partial class OptimizeRevisionRlsPermissionChecks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // La policy revision_extracto_estados_write era FOR ALL: PostgreSQL la aplica tambien
        // en SELECT, y Revision hace LEFT JOIN a esta tabla, asi que se evaluaba
        // can_review_extracto(extracto_id) por fila (4 joins + HMAC del contexto) y el
        // count(*) superaba el timeout de 15 s. La escritura se separa por comando y la
        // lectura usa el conjunto de cuentas legibles calculado una sola vez por sentencia
        // (misma forma que extractos_columnas_extra_select, 20260921090000).
        // Las policies de escritura siguen llamando a can_review_extracto: no se duplica
        // su logica de autorizacion. El WITH CHECK de UPDATE no exige deleted_at IS NULL,
        // pero el soft delete por UPDATE sigue dando 42501 (antes y despues de este cambio):
        // PostgreSQL exige que la fila resultante pase la policy SELECT, que filtra
        // deleted_at IS NULL. Revision no hace soft delete de estados; ver REGISTRO_BUGS.
        migrationBuilder.Sql(
            """
            DROP POLICY IF EXISTS revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_write ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_insert ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_update ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_delete ON "REVISION_EXTRACTO_ESTADOS";

            CREATE POLICY revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS"
                FOR SELECT USING (
                    deleted_at IS NULL AND (
                        (SELECT atlas_security.is_admin_or_system())
                        OR extracto_id IN (
                            WITH readable_accounts AS MATERIALIZED (
                                SELECT c.id FROM "CUENTAS" c
                                WHERE atlas_security.can_read_cuenta_by_id(c.id)
                            )
                            SELECT e.id FROM "EXTRACTOS" e
                            WHERE e.deleted_at IS NULL AND e.cuenta_id IN (
                                SELECT id FROM readable_accounts
                            )
                        )
                    )
                );

            CREATE POLICY revision_extracto_estados_insert ON "REVISION_EXTRACTO_ESTADOS"
                FOR INSERT WITH CHECK (atlas_security.can_review_extracto(extracto_id));

            CREATE POLICY revision_extracto_estados_update ON "REVISION_EXTRACTO_ESTADOS"
                FOR UPDATE USING (deleted_at IS NULL AND atlas_security.can_review_extracto(extracto_id))
                WITH CHECK (atlas_security.can_review_extracto(extracto_id));

            CREATE POLICY revision_extracto_estados_delete ON "REVISION_EXTRACTO_ESTADOS"
                FOR DELETE USING (deleted_at IS NULL AND atlas_security.can_review_extracto(extracto_id));

            ANALYZE "CUENTAS";
            ANALYZE "TITULARES";
            ANALYZE "PERMISOS_USUARIO";
            ANALYZE "EXTRACTOS";
            ANALYZE "REVISION_EXTRACTO_ESTADOS";
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DROP POLICY IF EXISTS revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_write ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_insert ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_update ON "REVISION_EXTRACTO_ESTADOS";
            DROP POLICY IF EXISTS revision_extracto_estados_delete ON "REVISION_EXTRACTO_ESTADOS";

            CREATE POLICY revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS"
                FOR SELECT USING (deleted_at IS NULL AND atlas_security.can_read_extracto(extracto_id));

            CREATE POLICY revision_extracto_estados_write ON "REVISION_EXTRACTO_ESTADOS"
                FOR ALL USING (deleted_at IS NULL AND atlas_security.can_review_extracto(extracto_id))
                WITH CHECK (atlas_security.can_review_extracto(extracto_id));
            """);
    }
}
