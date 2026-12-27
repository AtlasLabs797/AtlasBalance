using AtlasBalance.API.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations;

/// <summary>
/// Mismas reglas de acceso, evaluadas una vez por consulta y no una vez por fila.
/// La validacion HMAC del contexto se repetia miles de veces por consulta: contar
/// los movimientos de una sola cuenta la ejecutaba mas de 7.600 veces.
/// ambitos() es ahora el unico sitio con la regla de lectura y escritura por permiso.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261226130000_EvaluateRlsScopeOncePerQuery")]
public partial class EvaluateRlsScopeOncePerQuery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            CREATE OR REPLACE FUNCTION atlas_security.current_user_id()
            RETURNS uuid
            LANGUAGE sql
            STABLE
            AS $$
                SELECT CASE
                    WHEN current_setting('atlas.user_id', true) ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    THEN current_setting('atlas.user_id', true)::uuid
                    ELSE NULL
                END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.current_integration_token_id()
            RETURNS uuid
            LANGUAGE sql
            STABLE
            AS $$
                SELECT CASE
                    WHEN current_setting('atlas.integration_token_id', true) ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    THEN current_setting('atlas.integration_token_id', true)::uuid
                    ELSE NULL
                END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.ambitos(accion text)
            RETURNS TABLE (cuenta_id uuid, titular_id uuid, pais_id uuid)
            LANGUAGE plpgsql
            STABLE
            ROWS 10
            AS $$
            #variable_conflict use_column
            DECLARE
                v_usuario uuid;
                v_token uuid;
                v_scope text;
                v_dashboard boolean;
                v_escritura boolean;
                v_ve_dashboard boolean;
            BEGIN
                IF atlas_security.is_user_mode() THEN
                    v_usuario := atlas_security.current_user_id();
                    IF v_usuario IS NULL THEN
                        RETURN;
                    END IF;

                    v_scope := current_setting('atlas.request_scope', true);
                    v_dashboard := v_scope = 'dashboard';
                    v_escritura := v_scope IN ('write', 'revision');
                    v_ve_dashboard := v_dashboard AND atlas_security.current_user_is_manager();

                    RETURN QUERY
                    SELECT p.cuenta_id, p.titular_id, p.pais_id
                    FROM "PERMISOS_USUARIO" p
                    WHERE p.usuario_id = v_usuario
                      AND (
                          (
                              accion IN ('lectura', 'lectura_titular', 'visible')
                              AND (
                                  (NOT v_dashboard AND p.puede_ver_cuentas)
                                  OR (
                                      v_dashboard
                                      AND (p.puede_ver_dashboard OR v_ve_dashboard)
                                      AND (
                                          p.puede_ver_cuentas
                                          OR p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                      )
                                  )
                                  OR (
                                      v_escritura
                                      AND (
                                          p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                          OR (p.puede_aprobar_importaciones AND accion <> 'lectura_titular')
                                      )
                                  )
                              )
                          )
                          OR (
                              accion = 'escritura'
                              AND (
                                  p.puede_agregar_lineas
                                  OR p.puede_editar_lineas
                                  OR p.puede_eliminar_lineas
                                  OR p.puede_importar
                                  OR p.puede_aprobar_importaciones
                              )
                          )
                          OR (accion = 'visible' AND v_scope = 'reconcile' AND p.puede_conciliar)
                          OR (accion = 'visible' AND v_scope = 'reconcile-close' AND p.puede_cerrar_conciliacion)
                      );
                ELSIF atlas_security.is_integration_mode() THEN
                    v_token := atlas_security.current_integration_token_id();
                    IF v_token IS NULL THEN
                        RETURN;
                    END IF;

                    RETURN QUERY
                    SELECT p.cuenta_id, p.titular_id, p.pais_id
                    FROM "INTEGRATION_PERMISSIONS" p
                    WHERE p.token_id = v_token
                      AND p.acceso_tipo = CASE WHEN accion = 'escritura' THEN 'escritura' ELSE 'lectura' END;
                END IF;
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.cuentas_legibles()
            RETURNS uuid[]
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN ARRAY(
                    SELECT c.id
                    FROM "CUENTAS" c
                    JOIN "TITULARES" t ON t.id = c.titular_id
                    WHERE c.deleted_at IS NULL
                      AND t.deleted_at IS NULL
                      AND EXISTS (
                          SELECT 1 FROM atlas_security.ambitos('lectura') a
                          WHERE (a.pais_id IS NULL OR a.pais_id = c.pais_id)
                            AND (a.cuenta_id IS NULL OR a.cuenta_id = c.id)
                            AND (a.titular_id IS NULL OR a.titular_id = c.titular_id)
                      ));
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.cuentas_escribibles()
            RETURNS uuid[]
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN ARRAY(
                    SELECT c.id
                    FROM "CUENTAS" c
                    JOIN "TITULARES" t ON t.id = c.titular_id
                    WHERE c.deleted_at IS NULL
                      AND t.deleted_at IS NULL
                      AND EXISTS (
                          SELECT 1 FROM atlas_security.ambitos('escritura') a
                          WHERE (a.pais_id IS NULL OR a.pais_id = c.pais_id)
                            AND (a.cuenta_id IS NULL OR a.cuenta_id = c.id)
                            AND (a.titular_id IS NULL OR a.titular_id = c.titular_id)
                      ));
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_cuenta_by_id(target_cuenta_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR coalesce(target_cuenta_id = ANY (atlas_security.cuentas_legibles()), false);
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_cuenta_by_id(target_cuenta_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR coalesce(target_cuenta_id = ANY (atlas_security.cuentas_escribibles()), false);
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_extracto(target_extracto_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "EXTRACTOS" e
                        WHERE e.id = target_extracto_id
                          AND e.deleted_at IS NULL
                          AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                    );
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_extracto(target_extracto_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "EXTRACTOS" e
                        WHERE e.id = target_extracto_id
                          AND e.deleted_at IS NULL
                          AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                    );
            END
            $$;

            ALTER POLICY permisos_usuario_select ON "PERMISOS_USUARIO" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (SELECT atlas_security.is_auth_flow())
                OR ((SELECT atlas_security.is_user_mode()) AND usuario_id = (SELECT atlas_security.current_user_id()))
            );
            ALTER POLICY permisos_usuario_write ON "PERMISOS_USUARIO" USING ((SELECT atlas_security.is_admin_or_system()));
            ALTER POLICY integration_permissions_select ON "INTEGRATION_PERMISSIONS" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR ((SELECT atlas_security.is_integration_mode()) AND token_id = (SELECT atlas_security.current_integration_token_id()))
            );
            ALTER POLICY integration_permissions_write ON "INTEGRATION_PERMISSIONS" USING ((SELECT atlas_security.is_admin_or_system()));

            ALTER POLICY cuentas_select ON "CUENTAS" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (
                    deleted_at IS NULL
                    AND EXISTS (
                        SELECT 1 FROM atlas_security.ambitos('visible') a
                        WHERE (a.pais_id IS NULL OR a.pais_id = "CUENTAS".pais_id)
                          AND (a.cuenta_id IS NULL OR a.cuenta_id = "CUENTAS".id)
                          AND (a.titular_id IS NULL OR a.titular_id = "CUENTAS".titular_id)
                    )
                )
            );

            ALTER POLICY titulares_select ON "TITULARES" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (
                    deleted_at IS NULL
                    AND EXISTS (
                        SELECT 1 FROM atlas_security.ambitos('lectura_titular') a
                        WHERE (a.titular_id IS NULL OR a.titular_id = "TITULARES".id)
                          AND (a.cuenta_id IS NULL OR EXISTS (
                              SELECT 1 FROM "CUENTAS" c
                              WHERE c.id = a.cuenta_id AND c.titular_id = "TITULARES".id AND c.deleted_at IS NULL
                          ))
                          AND (a.pais_id IS NULL OR EXISTS (
                              SELECT 1 FROM "CUENTAS" c
                              WHERE c.titular_id = "TITULARES".id AND c.deleted_at IS NULL AND c.pais_id = a.pais_id
                          ))
                    )
                )
            );

            ALTER POLICY paises_select ON "PAISES" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (
                    deleted_at IS NULL
                    AND activo = true
                    AND (SELECT atlas_security.is_user_mode())
                    AND id IN (
                        SELECT c.pais_id FROM "CUENTAS" c
                        WHERE c.id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                    )
                )
            );

            ALTER POLICY extractos_select ON "EXTRACTOS" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (deleted_at IS NULL AND cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[]))
            );
            ALTER POLICY extractos_write ON "EXTRACTOS"
                USING (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                )
                WITH CHECK (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                );

            ALTER POLICY extractos_columnas_extra_select ON "EXTRACTOS_COLUMNAS_EXTRA" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (deleted_at IS NULL AND EXISTS (
                    SELECT 1 FROM "EXTRACTOS" e
                    WHERE e.id = extracto_id
                      AND e.deleted_at IS NULL
                      AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                ))
                OR (
                    deleted_at IS NOT NULL
                    AND deleted_by_id = (SELECT atlas_security.current_user_id())
                    AND atlas_security.can_write_extracto(extracto_id)
                )
            );
            ALTER POLICY extractos_columnas_extra_write ON "EXTRACTOS_COLUMNAS_EXTRA" USING (
                deleted_at IS NULL AND (
                    (SELECT atlas_security.is_admin_or_system())
                    OR EXISTS (
                        SELECT 1 FROM "EXTRACTOS" e
                        WHERE e.id = extracto_id
                          AND e.deleted_at IS NULL
                          AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                    )
                )
            )
            WITH CHECK (
                (SELECT atlas_security.is_admin_or_system())
                OR EXISTS (
                    SELECT 1 FROM "EXTRACTOS" e
                    WHERE e.id = extracto_id
                      AND e.deleted_at IS NULL
                      AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                )
            );

            ALTER POLICY extractos_desgloses_select ON "EXTRACTOS_DESGLOSES" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (deleted_at IS NULL AND EXISTS (
                    SELECT 1 FROM "EXTRACTOS" e
                    WHERE e.id = extracto_id
                      AND e.deleted_at IS NULL
                      AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                ))
                OR (
                    deleted_at IS NOT NULL
                    AND deleted_by_id = (SELECT atlas_security.current_user_id())
                    AND atlas_security.can_write_extracto(extracto_id)
                )
            );

            ALTER POLICY revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS" USING (
                deleted_at IS NULL AND (
                    (SELECT atlas_security.is_admin_or_system())
                    OR EXISTS (
                        SELECT 1 FROM "EXTRACTOS" e
                        WHERE e.id = extracto_id
                          AND e.deleted_at IS NULL
                          AND e.cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                    )
                )
            );

            ALTER POLICY importacion_lote_filas_select ON "IMPORTACION_LOTE_FILAS" USING (
                deleted_at IS NULL AND EXISTS (
                    SELECT 1 FROM "IMPORTACION_LOTES" l
                    WHERE l.id = lote_id
                      AND (
                          (SELECT atlas_security.is_admin_or_system())
                          OR l.cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                      )
                )
            );
            ALTER POLICY importacion_lote_filas_insert ON "IMPORTACION_LOTE_FILAS" WITH CHECK (
                EXISTS (
                    SELECT 1 FROM "IMPORTACION_LOTES" l
                    WHERE l.id = lote_id
                      AND (
                          (SELECT atlas_security.is_admin_or_system())
                          OR l.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                      )
                )
            );
            ALTER POLICY importacion_lote_filas_update ON "IMPORTACION_LOTE_FILAS"
                USING (
                    deleted_at IS NULL AND EXISTS (
                        SELECT 1 FROM "IMPORTACION_LOTES" l
                        WHERE l.id = lote_id
                          AND (
                              (SELECT atlas_security.is_admin_or_system())
                              OR l.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                          )
                    )
                )
                WITH CHECK (
                    EXISTS (
                        SELECT 1 FROM "IMPORTACION_LOTES" l
                        WHERE l.id = lote_id
                          AND (
                              (SELECT atlas_security.is_admin_or_system())
                              OR l.cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                          )
                    )
                );

            CREATE OR REPLACE FUNCTION atlas_security.can_read_cuenta(target_cuenta_id uuid, target_titular_id uuid, target_pais_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1 FROM atlas_security.ambitos('lectura') a
                        WHERE (a.pais_id IS NULL OR a.pais_id = target_pais_id)
                          AND (a.cuenta_id IS NULL OR a.cuenta_id = target_cuenta_id)
                          AND (a.titular_id IS NULL OR a.titular_id = target_titular_id)
                    );
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_cuenta(target_cuenta_id uuid, target_titular_id uuid, target_pais_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1 FROM atlas_security.ambitos('escritura') a
                        WHERE (a.pais_id IS NULL OR a.pais_id = target_pais_id)
                          AND (a.cuenta_id IS NULL OR a.cuenta_id = target_cuenta_id)
                          AND (a.titular_id IS NULL OR a.titular_id = target_titular_id)
                    );
            END
            $$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_titular(target_titular_id uuid)
            RETURNS boolean
            LANGUAGE plpgsql
            STABLE
            AS $$
            BEGIN
                RETURN atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1 FROM atlas_security.ambitos('lectura_titular') a
                        WHERE (a.titular_id IS NULL OR a.titular_id = target_titular_id)
                          AND (a.cuenta_id IS NULL OR EXISTS (
                              SELECT 1 FROM "CUENTAS" c
                              WHERE c.id = a.cuenta_id AND c.titular_id = target_titular_id AND c.deleted_at IS NULL
                          ))
                          AND (a.pais_id IS NULL OR EXISTS (
                              SELECT 1 FROM "CUENTAS" c
                              WHERE c.titular_id = target_titular_id AND c.deleted_at IS NULL AND c.pais_id = a.pais_id
                          ))
                    );
            END
            $$;

            ALTER POLICY auditorias_select ON "AUDITORIAS" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR ((SELECT atlas_security.is_user_mode()) AND usuario_id = (SELECT atlas_security.current_user_id()))
                OR (entidad_tipo = 'EXTRACTOS' AND entidad_id IS NOT NULL AND atlas_security.can_read_extracto(entidad_id))
                OR (entidad_tipo = 'CUENTAS' AND entidad_id IS NOT NULL AND atlas_security.can_read_cuenta_by_id(entidad_id))
                OR (entidad_tipo = 'TITULARES' AND entidad_id IS NOT NULL AND atlas_security.can_read_titular(entidad_id))
            );

            ALTER POLICY auditorias_insert ON "AUDITORIAS" WITH CHECK (
                (SELECT atlas_security.is_admin_or_system())
                OR (SELECT atlas_security.is_auth_flow())
                OR ((SELECT atlas_security.is_user_mode()) AND (SELECT atlas_security.current_user_id()) IS NOT NULL)
            );

            ALTER POLICY importacion_lotes_select ON "IMPORTACION_LOTES" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
            );
            ALTER POLICY importacion_lotes_insert ON "IMPORTACION_LOTES" WITH CHECK (
                (SELECT atlas_security.is_admin_or_system())
                OR cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
            );
            ALTER POLICY importacion_lotes_update ON "IMPORTACION_LOTES"
                USING (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                )
                WITH CHECK (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_escribibles())::uuid[])
                );

            ALTER POLICY plazos_fijos_select ON "PLAZOS_FIJOS" USING (
                (SELECT atlas_security.is_admin_or_system())
                OR (deleted_at IS NULL AND cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[]))
            );

            ALTER POLICY conciliaciones_select ON "CONCILIACIONES" USING (
                deleted_at IS NULL AND (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                    OR atlas_security.can_reconcile_cuenta_by_id(cuenta_id)
                    OR atlas_security.can_close_reconciliation_by_id(cuenta_id)
                )
            );
            ALTER POLICY movimientos_esperados_select ON "MOVIMIENTOS_ESPERADOS" USING (
                deleted_at IS NULL AND (
                    (SELECT atlas_security.is_admin_or_system())
                    OR cuenta_id = ANY ((SELECT atlas_security.cuentas_legibles())::uuid[])
                    OR atlas_security.can_reconcile_cuenta_by_id(cuenta_id)
                    OR atlas_security.can_close_reconciliation_by_id(cuenta_id)
                )
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            ALTER POLICY permisos_usuario_select ON "PERMISOS_USUARIO"
            USING ((atlas_security.is_admin_or_system() OR atlas_security.is_auth_flow() OR (atlas_security.is_user_mode() AND (usuario_id = atlas_security.current_user_id()))));

            ALTER POLICY permisos_usuario_write ON "PERMISOS_USUARIO"
            USING (atlas_security.is_admin_or_system())
            WITH CHECK (atlas_security.is_admin_or_system());

            ALTER POLICY integration_permissions_select ON "INTEGRATION_PERMISSIONS"
            USING ((atlas_security.is_admin_or_system() OR (atlas_security.is_integration_mode() AND (token_id = atlas_security.current_integration_token_id()))));

            ALTER POLICY integration_permissions_write ON "INTEGRATION_PERMISSIONS"
            USING (atlas_security.is_admin_or_system())
            WITH CHECK (atlas_security.is_admin_or_system());

            ALTER POLICY cuentas_select ON "CUENTAS"
            USING ((atlas_security.is_admin_or_system() OR ((deleted_at IS NULL) AND (atlas_security.can_read_cuenta(id, titular_id, pais_id) OR atlas_security.can_reconcile_cuenta(id, titular_id, pais_id) OR atlas_security.can_close_reconciliation(id, titular_id, pais_id)))));

            ALTER POLICY titulares_select ON "TITULARES"
            USING ((atlas_security.is_admin_or_system() OR ((deleted_at IS NULL) AND atlas_security.can_read_titular(id))));

            ALTER POLICY paises_select ON "PAISES"
            USING ((atlas_security.is_admin_or_system() OR ((deleted_at IS NULL) AND (activo = true) AND atlas_security.is_user_mode() AND (EXISTS ( SELECT 1
               FROM ("CUENTAS" c
                 JOIN "TITULARES" t ON ((t.id = c.titular_id)))
              WHERE ((c.pais_id = "PAISES".id) AND (c.deleted_at IS NULL) AND (t.deleted_at IS NULL) AND atlas_security.can_read_cuenta(c.id, c.titular_id, c.pais_id)))))));

            ALTER POLICY extractos_select ON "EXTRACTOS"
            USING ((( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR ((deleted_at IS NULL) AND (cuenta_id IN ( SELECT c.id
               FROM "CUENTAS" c
              WHERE atlas_security.can_read_cuenta_by_id(c.id))))));

            ALTER POLICY extractos_write ON "EXTRACTOS"
            USING ((( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR (cuenta_id IN ( SELECT c.id
               FROM "CUENTAS" c
              WHERE atlas_security.can_write_cuenta_by_id(c.id)))))
            WITH CHECK (atlas_security.can_write_cuenta_by_id(cuenta_id));

            ALTER POLICY extractos_columnas_extra_select ON "EXTRACTOS_COLUMNAS_EXTRA"
            USING ((( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR ((deleted_at IS NULL) AND (extracto_id IN ( WITH readable_accounts AS MATERIALIZED (
                     SELECT c.id
                       FROM "CUENTAS" c
                      WHERE atlas_security.can_read_cuenta_by_id(c.id)
                    )
             SELECT e.id
               FROM "EXTRACTOS" e
              WHERE ((e.deleted_at IS NULL) AND (e.cuenta_id IN ( SELECT readable_accounts.id
                       FROM readable_accounts)))))) OR ((deleted_at IS NOT NULL) AND (deleted_by_id = ( SELECT atlas_security.current_user_id() AS current_user_id)) AND atlas_security.can_write_extracto(extracto_id))));

            ALTER POLICY extractos_columnas_extra_write ON "EXTRACTOS_COLUMNAS_EXTRA"
            USING (((deleted_at IS NULL) AND (( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR (extracto_id IN ( WITH writable_accounts AS MATERIALIZED (
                     SELECT c.id
                       FROM "CUENTAS" c
                      WHERE atlas_security.can_write_cuenta_by_id(c.id)
                    )
             SELECT e.id
               FROM "EXTRACTOS" e
              WHERE ((e.deleted_at IS NULL) AND (e.cuenta_id IN ( SELECT writable_accounts.id
                       FROM writable_accounts))))))))
            WITH CHECK (atlas_security.can_write_extracto(extracto_id));

            ALTER POLICY extractos_desgloses_select ON "EXTRACTOS_DESGLOSES"
            USING ((( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR ((deleted_at IS NULL) AND (extracto_id IN ( WITH readable_accounts AS MATERIALIZED (
                     SELECT c.id
                       FROM "CUENTAS" c
                      WHERE atlas_security.can_read_cuenta_by_id(c.id)
                    )
             SELECT e.id
               FROM "EXTRACTOS" e
              WHERE ((e.deleted_at IS NULL) AND (e.cuenta_id IN ( SELECT readable_accounts.id
                       FROM readable_accounts)))))) OR ((deleted_at IS NOT NULL) AND (deleted_by_id = ( SELECT atlas_security.current_user_id() AS current_user_id)) AND atlas_security.can_write_extracto(extracto_id))));

            ALTER POLICY revision_extracto_estados_select ON "REVISION_EXTRACTO_ESTADOS"
            USING (((deleted_at IS NULL) AND (( SELECT atlas_security.is_admin_or_system() AS is_admin_or_system) OR (extracto_id IN ( WITH readable_accounts AS MATERIALIZED (
                     SELECT c.id
                       FROM "CUENTAS" c
                      WHERE atlas_security.can_read_cuenta_by_id(c.id)
                    )
             SELECT e.id
               FROM "EXTRACTOS" e
              WHERE ((e.deleted_at IS NULL) AND (e.cuenta_id IN ( SELECT readable_accounts.id
                       FROM readable_accounts))))))));

            ALTER POLICY importacion_lote_filas_select ON "IMPORTACION_LOTE_FILAS"
            USING (((deleted_at IS NULL) AND (EXISTS ( SELECT 1
               FROM "IMPORTACION_LOTES" l
              WHERE ((l.id = "IMPORTACION_LOTE_FILAS".lote_id) AND atlas_security.can_read_cuenta_by_id(l.cuenta_id))))));

            ALTER POLICY importacion_lote_filas_insert ON "IMPORTACION_LOTE_FILAS"
            WITH CHECK ((EXISTS ( SELECT 1
               FROM "IMPORTACION_LOTES" l
              WHERE ((l.id = "IMPORTACION_LOTE_FILAS".lote_id) AND atlas_security.can_write_cuenta_by_id(l.cuenta_id)))));

            ALTER POLICY importacion_lote_filas_update ON "IMPORTACION_LOTE_FILAS"
            USING (((deleted_at IS NULL) AND (EXISTS ( SELECT 1
               FROM "IMPORTACION_LOTES" l
              WHERE ((l.id = "IMPORTACION_LOTE_FILAS".lote_id) AND atlas_security.can_write_cuenta_by_id(l.cuenta_id))))))
            WITH CHECK ((EXISTS ( SELECT 1
               FROM "IMPORTACION_LOTES" l
              WHERE ((l.id = "IMPORTACION_LOTE_FILAS".lote_id) AND atlas_security.can_write_cuenta_by_id(l.cuenta_id)))));

            ALTER POLICY auditorias_select ON "AUDITORIAS"
            USING ((atlas_security.is_admin_or_system() OR (atlas_security.is_user_mode() AND (usuario_id = atlas_security.current_user_id())) OR ((entidad_tipo = 'EXTRACTOS'::text) AND (entidad_id IS NOT NULL) AND atlas_security.can_read_extracto(entidad_id)) OR ((entidad_tipo = 'CUENTAS'::text) AND (entidad_id IS NOT NULL) AND atlas_security.can_read_cuenta_by_id(entidad_id)) OR ((entidad_tipo = 'TITULARES'::text) AND (entidad_id IS NOT NULL) AND atlas_security.can_read_titular(entidad_id))));

            ALTER POLICY auditorias_insert ON "AUDITORIAS"
            WITH CHECK ((atlas_security.is_admin_or_system() OR atlas_security.is_auth_flow() OR (atlas_security.is_user_mode() AND (atlas_security.current_user_id() IS NOT NULL))));

            ALTER POLICY importacion_lotes_select ON "IMPORTACION_LOTES"
            USING (atlas_security.can_read_cuenta_by_id(cuenta_id));

            ALTER POLICY importacion_lotes_insert ON "IMPORTACION_LOTES"
            WITH CHECK (atlas_security.can_write_cuenta_by_id(cuenta_id));

            ALTER POLICY importacion_lotes_update ON "IMPORTACION_LOTES"
            USING (atlas_security.can_write_cuenta_by_id(cuenta_id))
            WITH CHECK (atlas_security.can_write_cuenta_by_id(cuenta_id));

            ALTER POLICY plazos_fijos_select ON "PLAZOS_FIJOS"
            USING ((atlas_security.is_admin_or_system() OR ((deleted_at IS NULL) AND atlas_security.can_read_cuenta_by_id(cuenta_id))));

            ALTER POLICY conciliaciones_select ON "CONCILIACIONES"
            USING (((deleted_at IS NULL) AND (atlas_security.can_read_cuenta_by_id(cuenta_id) OR atlas_security.can_reconcile_cuenta_by_id(cuenta_id) OR atlas_security.can_close_reconciliation_by_id(cuenta_id))));

            ALTER POLICY movimientos_esperados_select ON "MOVIMIENTOS_ESPERADOS"
            USING (((deleted_at IS NULL) AND (atlas_security.can_read_cuenta_by_id(cuenta_id) OR atlas_security.can_reconcile_cuenta_by_id(cuenta_id) OR atlas_security.can_close_reconciliation_by_id(cuenta_id))));

            CREATE OR REPLACE FUNCTION atlas_security.current_user_id()
             RETURNS uuid
             LANGUAGE sql
             STABLE
            AS $function$
                WITH setting AS (
                    SELECT NULLIF(current_setting('atlas.user_id', true), '') AS value
                )
                SELECT CASE
                    WHEN value ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    THEN value::uuid
                    ELSE NULL
                END
                FROM setting
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.current_integration_token_id()
             RETURNS uuid
             LANGUAGE sql
             STABLE
            AS $function$
                WITH setting AS (
                    SELECT NULLIF(current_setting('atlas.integration_token_id', true), '') AS value
                )
                SELECT CASE
                    WHEN value ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    THEN value::uuid
                    ELSE NULL
                END
                FROM setting
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_cuenta_by_id(target_cuenta_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "CUENTAS" c
                        JOIN "TITULARES" t ON t.id = c.titular_id
                        WHERE c.id = target_cuenta_id
                          AND c.deleted_at IS NULL
                          AND t.deleted_at IS NULL
                          AND atlas_security.can_read_cuenta(c.id, c.titular_id)
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_cuenta_by_id(target_cuenta_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "CUENTAS" c
                        JOIN "TITULARES" t ON t.id = c.titular_id
                        WHERE c.id = target_cuenta_id
                          AND c.deleted_at IS NULL
                          AND t.deleted_at IS NULL
                          AND atlas_security.can_write_cuenta(c.id, c.titular_id)
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_extracto(target_extracto_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "EXTRACTOS" e
                        WHERE e.id = target_extracto_id
                          AND e.deleted_at IS NULL
                          AND atlas_security.can_read_cuenta_by_id(e.cuenta_id)
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_extracto(target_extracto_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR EXISTS (
                        SELECT 1
                        FROM "EXTRACTOS" e
                        WHERE e.id = target_extracto_id
                          AND e.deleted_at IS NULL
                          AND atlas_security.can_write_cuenta_by_id(e.cuenta_id)
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_cuenta(target_cuenta_id uuid, target_titular_id uuid, target_pais_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR (
                        atlas_security.is_user_mode()
                        AND atlas_security.current_user_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "PERMISOS_USUARIO" p
                            WHERE p.usuario_id = atlas_security.current_user_id()
                              AND (p.pais_id IS NULL OR p.pais_id = target_pais_id)
                              AND (p.cuenta_id IS NULL OR p.cuenta_id = target_cuenta_id)
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                              AND (
                                  (
                                      NOT atlas_security.is_dashboard_scope()
                                      AND p.puede_ver_cuentas
                                  )
                                  OR (
                                      atlas_security.is_dashboard_scope()
                                      AND (
                                          p.puede_ver_dashboard
                                          OR atlas_security.current_user_is_manager()
                                      )
                                      AND (
                                          p.puede_ver_cuentas
                                          OR p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                      )
                                  )
                                  OR (
                                      atlas_security.is_write_scope()
                                      AND (
                                          p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                          OR p.puede_aprobar_importaciones
                                      )
                                  )
                              )
                        )
                    )
                    OR (
                        atlas_security.is_integration_mode()
                        AND atlas_security.current_integration_token_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "INTEGRATION_PERMISSIONS" p
                            WHERE p.token_id = atlas_security.current_integration_token_id()
                              AND p.acceso_tipo = 'lectura'
                              AND (p.pais_id IS NULL OR p.pais_id = target_pais_id)
                              AND (p.cuenta_id IS NULL OR p.cuenta_id = target_cuenta_id)
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                        )
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_write_cuenta(target_cuenta_id uuid, target_titular_id uuid, target_pais_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR (
                        atlas_security.is_user_mode()
                        AND atlas_security.current_user_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "PERMISOS_USUARIO" p
                            WHERE p.usuario_id = atlas_security.current_user_id()
                              AND (p.pais_id IS NULL OR p.pais_id = target_pais_id)
                              AND (p.cuenta_id IS NULL OR p.cuenta_id = target_cuenta_id)
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                              AND (
                                  p.puede_agregar_lineas
                                  OR p.puede_editar_lineas
                                  OR p.puede_eliminar_lineas
                                  OR p.puede_importar
                                  OR p.puede_aprobar_importaciones
                              )
                        )
                    )
                    OR (
                        atlas_security.is_integration_mode()
                        AND atlas_security.current_integration_token_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "INTEGRATION_PERMISSIONS" p
                            WHERE p.token_id = atlas_security.current_integration_token_id()
                              AND p.acceso_tipo = 'escritura'
                              AND (p.pais_id IS NULL OR p.pais_id = target_pais_id)
                              AND (p.cuenta_id IS NULL OR p.cuenta_id = target_cuenta_id)
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                        )
                    )
            $function$;

            CREATE OR REPLACE FUNCTION atlas_security.can_read_titular(target_titular_id uuid)
             RETURNS boolean
             LANGUAGE sql
             STABLE
            AS $function$
                SELECT atlas_security.is_admin_or_system()
                    OR (
                        atlas_security.is_user_mode()
                        AND atlas_security.current_user_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "PERMISOS_USUARIO" p
                            WHERE p.usuario_id = atlas_security.current_user_id()
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                              AND (
                                  p.cuenta_id IS NULL
                                  OR p.cuenta_id IN (
                                      SELECT c.id FROM "CUENTAS" c WHERE c.titular_id = target_titular_id AND c.deleted_at IS NULL
                                  )
                              )
                              AND (
                                  p.pais_id IS NULL
                                  OR EXISTS (
                                      SELECT 1 FROM "CUENTAS" c
                                      WHERE c.titular_id = target_titular_id
                                        AND c.deleted_at IS NULL
                                        AND c.pais_id = p.pais_id
                                  )
                              )
                              AND (
                                  (
                                      NOT atlas_security.is_dashboard_scope()
                                      AND p.puede_ver_cuentas
                                  )
                                  OR (
                                      atlas_security.is_dashboard_scope()
                                      AND (
                                          p.puede_ver_dashboard
                                          OR atlas_security.current_user_is_manager()
                                      )
                                      AND (
                                          p.puede_ver_cuentas
                                          OR p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                      )
                                  )
                                  OR (
                                      atlas_security.is_write_scope()
                                      AND (
                                          p.puede_agregar_lineas
                                          OR p.puede_editar_lineas
                                          OR p.puede_eliminar_lineas
                                          OR p.puede_importar
                                      )
                                  )
                              )
                        )
                    )
                    OR (
                        atlas_security.is_integration_mode()
                        AND atlas_security.current_integration_token_id() IS NOT NULL
                        AND EXISTS (
                            SELECT 1
                            FROM "INTEGRATION_PERMISSIONS" p
                            WHERE p.token_id = atlas_security.current_integration_token_id()
                              AND p.acceso_tipo = 'lectura'
                              AND (p.titular_id IS NULL OR p.titular_id = target_titular_id)
                              AND (
                                  p.cuenta_id IS NULL
                                  OR p.cuenta_id IN (
                                      SELECT c.id FROM "CUENTAS" c WHERE c.titular_id = target_titular_id AND c.deleted_at IS NULL
                                  )
                              )
                              AND (
                                  p.pais_id IS NULL
                                  OR EXISTS (
                                      SELECT 1 FROM "CUENTAS" c
                                      WHERE c.titular_id = target_titular_id
                                        AND c.deleted_at IS NULL
                                        AND c.pais_id = p.pais_id
                                  )
                              )
                        )
                    )
            $function$;

            DROP FUNCTION IF EXISTS atlas_security.cuentas_escribibles();

            DROP FUNCTION IF EXISTS atlas_security.cuentas_legibles();

            DROP FUNCTION IF EXISTS atlas_security.ambitos(text);
            """);
    }
}
