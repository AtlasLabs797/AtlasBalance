using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261226100000_FixSoftDeleteHijosExtractoRls")]
public partial class FixSoftDeleteHijosExtractoRls : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Un UPDATE con WHERE exige que la fila RESULTANTE pase alguna policy aplicable a
        // SELECT. Desde 20260731091000 todas las de EXTRACTOS_DESGLOSES y
        // EXTRACTOS_COLUMNAS_EXTRA filtran deleted_at IS NULL, tambien para el admin, asi
        // que cualquier borrado logico daba 42501: quitar una linea de un desglose fallaba
        // para todos los roles.
        //
        // La lectura admite ahora la fila borrada solo para admin/system (como en el resto
        // de tablas) y para quien la borra, si puede escribir en el extracto. El USING de
        // escritura sigue exigiendo deleted_at IS NULL: una fila borrada no se puede
        // modificar ni recuperar.
        //
        // La escritura de EXTRACTOS_DESGLOSES se separa por comando y las comprobaciones de
        // admin de CUENTAS, TITULARES y PAISES se envuelven en (SELECT ...): eran FOR ALL y
        // se evaluaban por fila en cada lectura de un no admin.
        migrationBuilder.Sql(
            """
            DROP POLICY IF EXISTS extractos_desgloses_select ON "EXTRACTOS_DESGLOSES";
            DROP POLICY IF EXISTS extractos_desgloses_write ON "EXTRACTOS_DESGLOSES";

            CREATE POLICY extractos_desgloses_select ON "EXTRACTOS_DESGLOSES"
                FOR SELECT USING (
                    (SELECT atlas_security.is_admin_or_system())
                    OR (deleted_at IS NULL AND extracto_id IN (
                        WITH readable_accounts AS MATERIALIZED (
                            SELECT c.id FROM "CUENTAS" c
                            WHERE atlas_security.can_read_cuenta_by_id(c.id)
                        )
                        SELECT e.id FROM "EXTRACTOS" e
                        WHERE e.deleted_at IS NULL AND e.cuenta_id IN (
                            SELECT id FROM readable_accounts
                        )
                    ))
                    OR (
                        deleted_at IS NOT NULL
                        AND deleted_by_id = (SELECT atlas_security.current_user_id())
                        AND atlas_security.can_write_extracto(extracto_id)
                    )
                );

            CREATE POLICY extractos_desgloses_insert ON "EXTRACTOS_DESGLOSES"
                FOR INSERT WITH CHECK (atlas_security.can_write_extracto(extracto_id));

            CREATE POLICY extractos_desgloses_update ON "EXTRACTOS_DESGLOSES"
                FOR UPDATE USING (deleted_at IS NULL AND atlas_security.can_write_extracto(extracto_id))
                WITH CHECK (atlas_security.can_write_extracto(extracto_id));

            CREATE POLICY extractos_desgloses_delete ON "EXTRACTOS_DESGLOSES"
                FOR DELETE USING (deleted_at IS NULL AND atlas_security.can_write_extracto(extracto_id));

            ALTER POLICY extractos_columnas_extra_select ON "EXTRACTOS_COLUMNAS_EXTRA" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (deleted_at IS NULL AND extracto_id IN (
                    WITH readable_accounts AS MATERIALIZED (
                        SELECT c.id FROM "CUENTAS" c
                        WHERE atlas_security.can_read_cuenta_by_id(c.id)
                    )
                    SELECT e.id FROM "EXTRACTOS" e
                    WHERE e.deleted_at IS NULL AND e.cuenta_id IN (
                        SELECT id FROM readable_accounts
                    )
                ))
                OR (
                    deleted_at IS NOT NULL
                    AND deleted_by_id = (SELECT atlas_security.current_user_id())
                    AND atlas_security.can_write_extracto(extracto_id)
                )
            );

            ALTER POLICY cuentas_write ON "CUENTAS" USING ((SELECT atlas_security.is_admin_or_system()));
            ALTER POLICY titulares_write ON "TITULARES" USING ((SELECT atlas_security.is_admin_or_system()));
            ALTER POLICY paises_write ON "PAISES" USING ((SELECT atlas_security.is_admin_or_system()));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            ALTER POLICY cuentas_write ON "CUENTAS" USING (atlas_security.is_admin_or_system());
            ALTER POLICY titulares_write ON "TITULARES" USING (atlas_security.is_admin_or_system());
            ALTER POLICY paises_write ON "PAISES" USING (atlas_security.is_admin_or_system());

            ALTER POLICY extractos_columnas_extra_select ON "EXTRACTOS_COLUMNAS_EXTRA" USING (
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

            DROP POLICY IF EXISTS extractos_desgloses_select ON "EXTRACTOS_DESGLOSES";
            DROP POLICY IF EXISTS extractos_desgloses_insert ON "EXTRACTOS_DESGLOSES";
            DROP POLICY IF EXISTS extractos_desgloses_update ON "EXTRACTOS_DESGLOSES";
            DROP POLICY IF EXISTS extractos_desgloses_delete ON "EXTRACTOS_DESGLOSES";

            CREATE POLICY extractos_desgloses_select ON "EXTRACTOS_DESGLOSES"
                FOR SELECT USING (deleted_at IS NULL AND atlas_security.can_read_extracto(extracto_id));

            CREATE POLICY extractos_desgloses_write ON "EXTRACTOS_DESGLOSES"
                FOR ALL USING (deleted_at IS NULL AND atlas_security.can_write_extracto(extracto_id))
                WITH CHECK (atlas_security.can_write_extracto(extracto_id));
            """);
    }
}
