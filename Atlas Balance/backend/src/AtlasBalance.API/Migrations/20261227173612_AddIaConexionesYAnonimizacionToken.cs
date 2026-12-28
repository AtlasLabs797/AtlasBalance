using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AtlasBalance.API.Migrations
{
    /// <inheritdoc />
    public partial class AddIaConexionesYAnonimizacionToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "anonimizar_nombres",
                table: "INTEGRATION_TOKENS",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "IA_CONEXIONES",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    nombre = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    proveedor = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    credencial_protegida = table.Column<string>(type: "text", nullable: false),
                    refresh_token_protegido = table.Column<string>(type: "text", nullable: true),
                    id_token_protegido = table.Column<string>(type: "text", nullable: true),
                    token_expira_en = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    oauth_client_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    oauth_sub = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    cuenta_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    estado = table.Column<int>(type: "integer", nullable: false),
                    ultimo_error = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    activa = table.Column<bool>(type: "boolean", nullable: false),
                    modelo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    modelos_json = table.Column<string>(type: "jsonb", nullable: false),
                    modelos_actualizados_en = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    fecha_creacion = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    fecha_modificacion = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    creado_por_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ia_conexiones", x => x.id);
                    table.ForeignKey(
                        name: "fk_ia_conexiones_usuarios_creado_por_id",
                        column: x => x.creado_por_id,
                        principalTable: "USUARIOS",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_ia_conexiones_activa",
                table: "IA_CONEXIONES",
                column: "activa",
                unique: true,
                filter: "\"activa\"");

            migrationBuilder.CreateIndex(
                name: "ix_ia_conexiones_creado_por_id",
                table: "IA_CONEXIONES",
                column: "creado_por_id");

            // Las claves de IA vivian en CONFIGURACION, una por proveedor. Pasan ya
            // cifradas (mismo ISecretProtector) a su conexion y se borran del origen:
            // si quedara una copia, eliminar la conexion no eliminaria el secreto.
            migrationBuilder.Sql("""
                INSERT INTO "IA_CONEXIONES"
                    (id, nombre, proveedor, credencial_protegida, estado, activa, modelo, modelos_json, fecha_creacion)
                SELECT gen_random_uuid(), p.nombre, p.proveedor, btrim(k.valor), 0,
                       p.proveedor = activo.proveedor,
                       CASE WHEN p.proveedor = activo.proveedor
                            THEN left(COALESCE(NULLIF(btrim(m.valor), ''), p.modelo), 256) END,
                       '[]'::jsonb, now()
                FROM (VALUES
                        ('openrouter_api_key', 'OPENROUTER', 'OpenRouter', 'openrouter/auto'),
                        ('openai_api_key', 'OPENAI', 'OpenAI', 'gpt-4o-mini'),
                        ('minimax_api_key', 'MINIMAX', 'MiniMax', 'MiniMax-M3.1-Flash')
                     ) AS p(clave, proveedor, nombre, modelo)
                JOIN "CONFIGURACION" k ON k.clave = p.clave AND btrim(k.valor) <> ''
                LEFT JOIN "CONFIGURACION" m ON m.clave = 'ai_model'
                CROSS JOIN (SELECT COALESCE(
                    (SELECT NULLIF(upper(btrim(valor)), '') FROM "CONFIGURACION" WHERE clave = 'ai_provider'),
                    'OPENROUTER') AS proveedor) activo;

                DELETE FROM "CONFIGURACION"
                WHERE clave IN ('openrouter_api_key', 'openai_api_key', 'minimax_api_key', 'ai_provider', 'ai_model');

                -- La tabla guarda credenciales: RLS despues del INSERT, que corre sin
                -- contexto. Un usuario la lee y anota su estado desde el chat; crear y
                -- borrar es de administradores. Una integracion no accede.
                ALTER TABLE "IA_CONEXIONES" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE "IA_CONEXIONES" FORCE ROW LEVEL SECURITY;
                CREATE POLICY ia_conexiones_select ON "IA_CONEXIONES"
                    FOR SELECT USING (
                        atlas_security.is_admin_or_system()
                        OR atlas_security.is_user_mode()
                    );
                CREATE POLICY ia_conexiones_insert ON "IA_CONEXIONES"
                    FOR INSERT WITH CHECK (atlas_security.is_admin_or_system());
                CREATE POLICY ia_conexiones_update ON "IA_CONEXIONES"
                    FOR UPDATE USING (
                        atlas_security.is_admin_or_system()
                        OR atlas_security.is_user_mode()
                    )
                    WITH CHECK (
                        atlas_security.is_admin_or_system()
                        OR atlas_security.is_user_mode()
                    );
                CREATE POLICY ia_conexiones_delete ON "IA_CONEXIONES"
                    FOR DELETE USING (atlas_security.is_admin_or_system());
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Solo vuelve lo que la version anterior sabe usar: una clave por proveedor.
            // Con FORCE RLS el propio migrador leeria cero filas y se perderian las claves.
            migrationBuilder.Sql("""
                ALTER TABLE "IA_CONEXIONES" NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE "IA_CONEXIONES" DISABLE ROW LEVEL SECURITY;

                INSERT INTO "CONFIGURACION" (clave, valor, tipo, es_secreto)
                SELECT DISTINCT ON (proveedor) lower(proveedor) || '_api_key', credencial_protegida, 'string', true
                FROM "IA_CONEXIONES"
                WHERE proveedor IN ('OPENROUTER', 'OPENAI', 'MINIMAX')
                ORDER BY proveedor, activa DESC, fecha_creacion
                ON CONFLICT (clave) DO UPDATE SET valor = EXCLUDED.valor, es_secreto = true;

                INSERT INTO "CONFIGURACION" (clave, valor, tipo, es_secreto)
                SELECT v.clave, v.valor, 'string', false
                FROM "IA_CONEXIONES" c
                CROSS JOIN LATERAL (VALUES ('ai_provider', c.proveedor), ('ai_model', COALESCE(c.modelo, ''))) AS v(clave, valor)
                WHERE c.activa AND c.proveedor IN ('OPENROUTER', 'OPENAI', 'MINIMAX')
                ON CONFLICT (clave) DO UPDATE SET valor = EXCLUDED.valor;
                """);

            migrationBuilder.DropTable(
                name: "IA_CONEXIONES");

            migrationBuilder.DropColumn(
                name: "anonimizar_nombres",
                table: "INTEGRATION_TOKENS");
        }
    }
}
