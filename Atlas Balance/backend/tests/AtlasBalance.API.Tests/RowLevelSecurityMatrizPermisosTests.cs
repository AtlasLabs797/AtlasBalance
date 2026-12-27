using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Text;
using Xunit;

namespace AtlasBalance.API.Tests;

public sealed partial class RowLevelSecurityTests
{
    // La regla de lectura y escritura vive en atlas_security.ambitos(). Esta matriz
    // fija su resultado para cada permiso por separado y en cada request_scope.
    // L = lee la cuenta, E = lee el extracto, W = puede escribir en la cuenta,
    // X = puede escribir en el extracto, T = lee el titular, - = no.
    [Fact]
    public async Task MatrizPermisos_Should_Conservar_El_Alcance_De_Cada_Permiso()
    {
        string[] flags =
        [
            "puede_ver_cuentas", "puede_agregar_lineas", "puede_editar_lineas", "puede_eliminar_lineas",
            "puede_importar", "puede_ver_dashboard", "puede_revisar_lineas", "puede_aprobar_importaciones",
            "puede_conciliar", "puede_cerrar_conciliacion"
        ];
        string[] scopes = ["data", "write", "dashboard", "revision", "reconcile", "reconcile-close"];

        var (migrationConnectionString, runtimeConnectionString) = await CreateRoleConnectionStringsAsync();
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(migrationConnectionString).UseSnakeCaseNamingConvention().Options))
        {
            await db.Database.MigrateAsync();
        }

        await ConfigureRlsRuntimeAsync(migrationConnectionString, runtimeConnectionString);
        await using var connection = new NpgsqlConnection(runtimeConnectionString);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, isAdmin: true, isSystem: true, "system");

        // 0 = la cuenta concedida; 1 = otro titular y otro pais; 2 = borrada; 3 = titular borrado.
        Guid[] paises = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] titulares = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        Guid[] cuentas = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        Guid[] extractos = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        await ExecuteNonQueryAsync(connection,
            """
            INSERT INTO "PAISES" (id, nombre, codigo_iso2, activo, fecha_creacion)
            SELECT id, 'Matriz ' || id, chr(64 + n::int) || (n + 2), true, now() FROM unnest(@paises) WITH ORDINALITY p(id, n);
            INSERT INTO "TITULARES" (id, nombre, tipo, fecha_creacion, deleted_at)
            SELECT id, 'Matriz ' || n, 0, now(), CASE WHEN n = 3 THEN now() END FROM unnest(@titulares) WITH ORDINALITY t(id, n);
            INSERT INTO "CUENTAS" (id, titular_id, pais_id, nombre, divisa, tipo_cuenta, es_efectivo, activa, fecha_creacion, deleted_at)
            SELECT id, (@titulares)[CASE n WHEN 2 THEN 2 WHEN 4 THEN 3 ELSE 1 END], (@paises)[CASE n WHEN 2 THEN 2 ELSE 1 END],
                   'Matriz ' || n, 'EUR', 0, false, true, now(), CASE WHEN n = 3 THEN now() END
            FROM unnest(@cuentas) WITH ORDINALITY c(id, n);
            INSERT INTO "EXTRACTOS" (id, cuenta_id, fecha, monto, saldo, fila_numero, checked, flagged, fecha_creacion)
            SELECT id, (@cuentas)[n], DATE '2026-01-01', 1, 1, 1, false, false, now() FROM unnest(@extractos) WITH ORDINALITY e(id, n);
            """,
            command =>
            {
                command.Parameters.AddWithValue("paises", paises);
                command.Parameters.AddWithValue("titulares", titulares);
                command.Parameters.AddWithValue("cuentas", cuentas);
                command.Parameters.AddWithValue("extractos", extractos);
            });

        async Task<Guid> CrearUsuarioAsync(RolUsuario rol, string flag, Guid? cuenta, Guid? titular, Guid? pais, bool dashboard = false)
        {
            await SetRlsContextAsync(connection, "system", null, null, isAdmin: true, isSystem: true, "system");
            var id = Guid.NewGuid();
            var columnas = string.Join(", ", flags);
            var valores = string.Join(", ", flags.Select(x => x == flag || (dashboard && x == "puede_ver_dashboard") ? "true" : "false"));
            await ExecuteNonQueryAsync(connection,
                $"""
                INSERT INTO "USUARIOS" (id, email, password_hash, nombre_completo, rol, activo, primer_login,
                                        puede_usar_ia, mfa_enabled, failed_login_attempts, security_stamp, fecha_creacion)
                VALUES (@id, @id || '@atlas.local', 'x', 'Matriz', {(int)rol}, true, false, false, false, 0, 'x', now());
                INSERT INTO "PERMISOS_USUARIO" (id, usuario_id, cuenta_id, titular_id, pais_id, {columnas})
                VALUES (gen_random_uuid(), @id, @cuenta, @titular, @pais, {valores});
                """,
                command =>
                {
                    command.Parameters.AddWithValue("id", id);
                    command.Parameters.AddWithValue("cuenta", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)cuenta ?? DBNull.Value);
                    command.Parameters.AddWithValue("titular", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)titular ?? DBNull.Value);
                    command.Parameters.AddWithValue("pais", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)pais ?? DBNull.Value);
                });
            return id;
        }

        async Task<string> LeerAsync(Guid usuario, string scope, int n)
        {
            await SetRlsContextAsync(connection, "user", usuario, null, isAdmin: false, isSystem: false, scope);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT CASE WHEN EXISTS (SELECT 1 FROM "CUENTAS" WHERE id = @c) THEN 'L' ELSE '-' END
                    || CASE WHEN EXISTS (SELECT 1 FROM "EXTRACTOS" WHERE id = @e) THEN 'E' ELSE '-' END
                    || CASE WHEN atlas_security.can_write_cuenta_by_id(@c) THEN 'W' ELSE '-' END
                    || CASE WHEN atlas_security.can_write_extracto(@e) THEN 'X' ELSE '-' END
                    || CASE WHEN atlas_security.can_read_titular(@t) THEN 'T' ELSE '-' END
                """;
            command.Parameters.AddWithValue("c", cuentas[n]);
            command.Parameters.AddWithValue("e", extractos[n]);
            command.Parameters.AddWithValue("t", titulares[n switch { 1 => 1, 3 => 2, _ => 0 }]);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        var matriz = new StringBuilder();
        foreach (var flag in flags)
        {
            var gerente = await CrearUsuarioAsync(RolUsuario.GERENTE, flag, cuentas[0], null, null);
            var fila = new List<string>();
            foreach (var scope in scopes)
            {
                fila.Add(await LeerAsync(gerente, scope, 0));
                (await LeerAsync(gerente, scope, 1)).Should().Be("-----", "{0} en {1} no alcanza otra cuenta", flag, scope);
            }

            var empleado = await CrearUsuarioAsync(RolUsuario.EMPLEADO, flag, cuentas[0], null, null);
            fila.Add(await LeerAsync(empleado, "dashboard", 0));
            var empleadoConDashboard = await CrearUsuarioAsync(RolUsuario.EMPLEADO, flag, cuentas[0], null, null, dashboard: true);
            fila.Add(await LeerAsync(empleadoConDashboard, "dashboard", 0));
            matriz.Append(flag).Append(": ").AppendJoin(' ', fila).Append('\n');
        }

        // Cada dimension por separado (null = todas), sobre las cuatro cuentas.
        (string Nombre, Guid? Cuenta, Guid? Titular, Guid? Pais)[] ambitos =
        [
            ("global", null, null, null), ("cuenta", cuentas[0], null, null), ("titular", null, titulares[0], null),
            ("pais", null, null, paises[0]), ("cuenta y otro titular", cuentas[0], titulares[1], null),
            ("cuenta borrada", cuentas[2], null, null), ("titular borrado", null, titulares[2], null)
        ];
        foreach (var ambito in ambitos)
        {
            foreach (var (flag, scope) in new[] { ("puede_ver_cuentas", "data"), ("puede_editar_lineas", "write") })
            {
                var usuario = await CrearUsuarioAsync(RolUsuario.GERENTE, flag, ambito.Cuenta, ambito.Titular, ambito.Pais);
                var fila = new List<string>();
                for (var n = 0; n < 4; n++)
                {
                    fila.Add(await LeerAsync(usuario, scope, n));
                }

                matriz.Append(ambito.Nombre).Append(' ').Append(scope).Append(": ").AppendJoin(' ', fila).Append('\n');
            }
        }

        matriz.ToString().ReplaceLineEndings("\n").TrimEnd().Should().Be(MatrizEsperada.ReplaceLineEndings("\n"));
    }

    // Columnas: data, write, dashboard, revision, reconcile, reconcile-close (gerente);
    // dashboard de un empleado; dashboard de un empleado con puede_ver_dashboard.
    // Segundo bloque: cuenta concedida, otra cuenta, cuenta borrada, titular borrado.
    private const string MatrizEsperada = """
        puede_ver_cuentas: LE--T LE--T LE--T LE--T LE--T LE--T ----- LE--T
        puede_agregar_lineas: ----- LEWXT LEWXT LEWXT ----- ----- ----- LEWXT
        puede_editar_lineas: ----- LEWXT LEWXT LEWXT ----- ----- ----- LEWXT
        puede_eliminar_lineas: ----- LEWXT LEWXT LEWXT ----- ----- ----- LEWXT
        puede_importar: ----- LEWXT LEWXT LEWXT ----- ----- ----- LEWXT
        puede_ver_dashboard: ----- ----- ----- ----- ----- ----- ----- -----
        puede_revisar_lineas: ----- ----- ----- ----- ----- ----- ----- -----
        puede_aprobar_importaciones: ----- L---- ----- L---- ----- ----- ----- -----
        puede_conciliar: ----- ----- ----- ----- L---- ----- ----- -----
        puede_cerrar_conciliacion: ----- ----- ----- ----- ----- L---- ----- -----
        global data: LE--T LE--T ----T L---T
        global write: LEWXT LEWXT ----T L---T
        cuenta data: LE--T ----- ----T -----
        cuenta write: LEWXT ----- ----T -----
        titular data: LE--T ----- ----T -----
        titular write: LEWXT ----- ----T -----
        pais data: LE--T ----- ----T L---T
        pais write: LEWXT ----- ----T L---T
        cuenta y otro titular data: ----- ----- ----- -----
        cuenta y otro titular write: ----- ----- ----- -----
        cuenta borrada data: ----- ----- ----- -----
        cuenta borrada write: ----- ----- ----- -----
        titular borrado data: ----- ----- ----- L---T
        titular borrado write: ----- ----- ----- L---T
        """;
}
