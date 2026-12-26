using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Middleware;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using System.Security.Claims;
using Xunit;

namespace AtlasBalance.API.Tests;

// NOTIFICACIONES_ADMIN solo tenia la policy FOR ALL de admin/system. Los avisos que la API
// emite dentro de una peticion de un usuario no admin (maker-checker de importacion y
// conciliacion, exportacion manual) o de un token de integracion violaban el WITH CHECK
// (42501) y hacian fallar la operacion de negocio entera, p. ej. confirmar un lote.
public sealed partial class RowLevelSecurityTests
{
    private const string PreviousMigrationId = "20261125090000_OptimizeRevisionRlsPermissionChecks";

    [Theory(Timeout = 180000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmarLote_Gerente_Con_Mismo_Creador_Should_Notify_Admin_Only_When_Policy_Exists(bool policyInstalled)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var (managerId, accountId) = await SeedManagerAsync(runtimeConnection, importar: true, conciliar: false);
        const string raw = "01/04/2026\tIngreso cliente\t100\t100";
        var mapeo = new MapeoColumnasRequest { Fecha = 0, Concepto = 1, Monto = 2, Saldo = 3 };

        if (!policyInstalled)
        {
            // Estado previo a la correccion: se revierte solo la migracion nueva (prueba tambien su Down).
            await MigrateAsync(migrationConnection, PreviousMigrationId);
        }

        try
        {
            var (accessor, http) = BuildUserHttp(managerId, RolUsuario.GERENTE, "/api/importacion/lotes/x/confirmar");
            await using var db = BuildRuntimeDb(runtimeConnection, accessor);
            var service = new ImportacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));
            var lote = await service.CrearLoteAsync(
                managerId,
                RolUsuario.GERENTE.ToString(),
                new ImportacionLoteCrearRequest { CuentaId = accountId, RawData = raw, Separador = "tab", Mapeo = mapeo },
                http,
                CancellationToken.None);

            var confirmar = async () => await service.ConfirmarLoteAsync(
                managerId,
                RolUsuario.GERENTE.ToString(),
                lote.Lote.Id,
                new ImportacionLoteConfirmarRequest { AceptaAdvertencias = true },
                http,
                CancellationToken.None);

            if (!policyInstalled)
            {
                // Un fallo de base de datos se distingue de un conflicto de filas (V-03.04).
                var fallo = (await confirmar.Should().ThrowAsync<ImportacionException>()).Which;
                fallo.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
                fallo.Code.Should().Be("importacion_error_base_datos");
                await using var verifyDb = await OpenSystemAsync(runtimeConnection);
                (await ExecuteScalarAsync<long>(verifyDb, $"""SELECT count(*) FROM "EXTRACTOS" WHERE cuenta_id = '{accountId}'""")).Should().Be(0, "el lote entero se pierde");
                (await ExecuteScalarAsync<string>(verifyDb, $"""SELECT estado FROM "IMPORTACION_LOTES" WHERE id = '{lote.Lote.Id}'""")).Should().Be("error");

                // Causa: el INSERT del aviso con el contexto del gerente viola la RLS (42501).
                await SetRlsContextAsync(verifyDb, "user", managerId, null, false, false, "write");
                var insert = async () => await ExecuteNonQueryAsync(verifyDb, """
                    INSERT INTO "NOTIFICACIONES_ADMIN" (id, tipo, mensaje, leida, fecha)
                    VALUES (gen_random_uuid(), 'maker_checker_importacion', 'test', false, now())
                    """, _ => { });
                var pg = (await insert.Should().ThrowAsync<PostgresException>()).Which;
                pg.SqlState.Should().Be("42501");
                pg.MessageText.Should().Contain("NOTIFICACIONES_ADMIN");
                return;
            }

            var response = await confirmar();
            response.FilasImportadas.Should().Be(1);

            await using var system = await OpenSystemAsync(runtimeConnection);
            (await ExecuteScalarAsync<string>(system, $"""SELECT estado FROM "IMPORTACION_LOTES" WHERE id = '{lote.Lote.Id}'""")).Should().Be("confirmado");
            (await ExecuteScalarAsync<long>(system, $"""SELECT count(*) FROM "EXTRACTOS" WHERE cuenta_id = '{accountId}' AND deleted_at IS NULL""")).Should().Be(1);
            (await ExecuteScalarAsync<long>(system, $"""
                SELECT count(*) FROM "NOTIFICACIONES_ADMIN"
                WHERE tipo = 'maker_checker_importacion' AND leida = false
                  AND detalles_json ->> 'lote_id' = '{lote.Lote.Id}'
                """)).Should().Be(1);
        }
        finally
        {
            if (!policyInstalled)
            {
                await MigrateAsync(migrationConnection);
            }
        }
    }

    [Theory(Timeout = 180000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conciliacion_Gerente_Con_Mismo_Creador_Should_Notify_Admin_Only_When_Policy_Exists(bool policyInstalled)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var (managerId, accountId) = await SeedManagerAsync(runtimeConnection, importar: false, conciliar: true);
        var movimientoId = Guid.NewGuid();
        var conciliacionId = Guid.NewGuid();
        await using (var system = await OpenSystemAsync(runtimeConnection))
        {
            await ExecuteNonQueryAsync(system, $"""
                INSERT INTO "MOVIMIENTOS_ESPERADOS" (id, cuenta_id, fecha_esperada, monto, divisa, estado, origen, usuario_creacion_id, fecha_creacion)
                VALUES ('{movimientoId}', '{accountId}', DATE '2026-06-29', 10, 'EUR', 'pendiente', 'manual', '{managerId}', now());
                INSERT INTO "CONCILIACIONES" (id, cuenta_id, movimiento_esperado_id, estado, score, regla, diferencia_dias, fecha_sugerencia, fecha_creacion)
                VALUES ('{conciliacionId}', '{accountId}', '{movimientoId}', 'sugerida', 90, 'deterministica-v1', 0, now(), now());
                """, _ => { });
        }

        if (!policyInstalled)
        {
            await MigrateAsync(migrationConnection, PreviousMigrationId);
        }

        try
        {
        var (accessor, http) = BuildUserHttp(managerId, RolUsuario.GERENTE, $"/api/conciliacion/{conciliacionId}/confirmar");
        await using (var db = BuildRuntimeDb(runtimeConnection, accessor))
        {
            var service = new ConciliacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));
            if (!policyInstalled)
            {
                // SetEstadoAsync no envuelve la excepcion: es el INSERT que genera EF (sin RETURNING; si lo
                // llevara, el usuario, que no tiene SELECT sobre la tabla, tambien recibiria 42501 con la policy).
                var fail = async () => await service.ConfirmarAsync(
                    managerId, RolUsuario.GERENTE.ToString(), conciliacionId,
                    new ConciliacionCambiarEstadoRequest(), http, CancellationToken.None);
                var pg = (await fail.Should().ThrowAsync<DbUpdateException>()).Which
                    .InnerException.Should().BeOfType<PostgresException>().Subject;
                pg.SqlState.Should().Be("42501");
                pg.MessageText.Should().Contain("NOTIFICACIONES_ADMIN");
                return;
            }

            var result = await service.ConfirmarAsync(
                managerId,
                RolUsuario.GERENTE.ToString(),
                conciliacionId,
                new ConciliacionCambiarEstadoRequest(),
                http,
                CancellationToken.None);
            result.Estado.Should().Be("conciliada");
        }

        await using var verify = await OpenSystemAsync(runtimeConnection);
        (await ExecuteScalarAsync<long>(verify, $"""
            SELECT count(*) FROM "NOTIFICACIONES_ADMIN"
            WHERE tipo = 'maker_checker_conciliacion' AND leida = false
              AND detalles_json ->> 'conciliacion_id' = '{conciliacionId}'
            """)).Should().Be(1);
        }
        finally
        {
            if (!policyInstalled)
            {
                await MigrateAsync(migrationConnection);
            }
        }
    }

    // El middleware de integracion publica contexto "integration" y escribe integration_new_origin
    // en el mismo SaveChanges que la fila de auditoria (SaveIntegrationAuditAsync, sin try/catch).
    [Fact(Timeout = 120000)]
    public async Task Integration_Context_Should_Save_NewOrigin_Notification()
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var http = new DefaultHttpContext();
        http.Items[IntegrationHttpContextItemKeys.CurrentIntegrationToken] = new IntegrationToken { Id = Guid.NewGuid() };
        await using var db = BuildRuntimeDb(runtimeConnection, new HttpContextAccessor { HttpContext = http });
        var id = Guid.NewGuid();
        db.NotificacionesAdmin.Add(new NotificacionAdmin { Id = id, Tipo = "integration_new_origin", Mensaje = "test", Leida = false });
        await db.SaveChangesAsync();

        await using var system = await OpenSystemAsync(runtimeConnection);
        (await ExecuteScalarAsync<long>(system, $"""SELECT count(*) FROM "NOTIFICACIONES_ADMIN" WHERE id = '{id}'""")).Should().Be(1);
    }

    [Fact(Timeout = 120000)]
    public async Task AdminNotifications_Should_Allow_Only_Whitelisted_Unread_Inserts_And_No_Reads_Or_Writes_For_Users()
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var managerId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        var existingId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        await ExecuteNonQueryAsync(connection, $"""
            INSERT INTO "NOTIFICACIONES_ADMIN" (id, tipo, mensaje, leida, fecha)
            VALUES ('{existingId}', 'SEGURIDAD', 'existente', false, now())
            """, _ => { });

        // La BD del fixture es compartida: otros tests tambien insertan avisos, asi que se cuenta por un mensaje unico.
        var mensaje = $"test-{Guid.NewGuid():N}";
        string Insert(string tipo, bool leida = false) => $"""
            INSERT INTO "NOTIFICACIONES_ADMIN" (id, tipo, mensaje, leida, fecha)
            VALUES (gen_random_uuid(), '{tipo}', '{mensaje}', {(leida ? "true" : "false")}, now())
            """;

        // Modo usuario: tipos permitidos y no leida.
        await SetRlsContextAsync(connection, "user", managerId, null, false, false, "write");
        foreach (var tipo in new[] { "maker_checker_importacion", "maker_checker_conciliacion", "EXPORTACION" })
        {
            (await ExecuteNonQueryAsync(connection, Insert(tipo), _ => { })).Should().Be(1, tipo);
        }

        // Tipo no permitido, tipo de integracion en modo usuario, o leida = true: 42501.
        await ExpectAdminNotificationDenialAsync(connection, Insert("SEGURIDAD"));
        await ExpectAdminNotificationDenialAsync(connection, Insert("integration_rate_limit"));
        await ExpectAdminNotificationDenialAsync(connection, Insert("maker_checker_importacion", leida: true));

        // El usuario no puede leer, modificar ni borrar: 0 filas (ni siquiera las suyas).
        (await ExecuteScalarAsync<long>(connection, "SELECT count(*) FROM \"NOTIFICACIONES_ADMIN\"")).Should().Be(0);
        (await ExecuteNonQueryAsync(connection, $"""UPDATE "NOTIFICACIONES_ADMIN" SET leida = true WHERE id = '{existingId}'""", _ => { })).Should().Be(0);
        (await ExecuteNonQueryAsync(connection, "UPDATE \"NOTIFICACIONES_ADMIN\" SET leida = true", _ => { })).Should().Be(0);
        (await ExecuteNonQueryAsync(connection, $"""DELETE FROM "NOTIFICACIONES_ADMIN" WHERE id = '{existingId}'""", _ => { })).Should().Be(0);
        (await ExecuteNonQueryAsync(connection, "DELETE FROM \"NOTIFICACIONES_ADMIN\"", _ => { })).Should().Be(0);

        // Modo integracion: solo sus dos tipos.
        await SetRlsContextAsync(connection, "integration", null, tokenId, false, false, "integration");
        foreach (var tipo in new[] { "integration_new_origin", "integration_rate_limit" })
        {
            (await ExecuteNonQueryAsync(connection, Insert(tipo), _ => { })).Should().Be(1, tipo);
        }
        await ExpectAdminNotificationDenialAsync(connection, Insert("maker_checker_importacion"));
        await ExpectAdminNotificationDenialAsync(connection, Insert("SEGURIDAD"));
        (await ExecuteScalarAsync<long>(connection, "SELECT count(*) FROM \"NOTIFICACIONES_ADMIN\"")).Should().Be(0);

        // Contexto con firma invalida, anonimo o sin usuario: nada.
        await SetUnsignedRlsContextAsync(connection, "user", managerId, null, false, false, "write");
        await ExpectAdminNotificationDenialAsync(connection, Insert("maker_checker_importacion"));
        await SetRlsContextAsync(connection, "anonymous", null, null, false, false, "anonymous");
        await ExpectAdminNotificationDenialAsync(connection, Insert("maker_checker_importacion"));
        await SetRlsContextAsync(connection, "user", null, null, false, false, "write");
        await ExpectAdminNotificationDenialAsync(connection, Insert("maker_checker_importacion"));

        // El admin conserva el acceso completo y ve las filas insertadas.
        await SetRlsContextAsync(connection, "user", Guid.NewGuid(), null, true, false, "data");
        (await ExecuteScalarAsync<long>(connection, $"""SELECT count(*) FROM "NOTIFICACIONES_ADMIN" WHERE mensaje = '{mensaje}'""")).Should().Be(5);
        (await ExecuteNonQueryAsync(connection, $"""UPDATE "NOTIFICACIONES_ADMIN" SET leida = true WHERE id = '{existingId}'""", _ => { })).Should().Be(1);
    }

    private static async Task MigrateAsync(string migrationConnection, string? targetMigration = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(migrationConnection).UseSnakeCaseNamingConvention().Options;
        await using var db = new AppDbContext(options);
        if (targetMigration is null)
        {
            await db.Database.MigrateAsync();
        }
        else
        {
            await db.GetService<IMigrator>().MigrateAsync(targetMigration);
        }
    }

    private static async Task<NpgsqlConnection> OpenSystemAsync(string runtimeConnection)
    {
        var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        return connection;
    }

    private static async Task<(Guid UserId, Guid AccountId)> SeedManagerAsync(string runtimeConnection, bool importar, bool conciliar)
    {
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        await using var connection = await OpenSystemAsync(runtimeConnection);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
        await using var db = new AppDbContext(options);
        db.Usuarios.Add(new Usuario { Id = userId, Email = $"{userId:N}@test.invalid", NombreCompleto = "Gerente notificaciones", PasswordHash = "unused", Rol = RolUsuario.GERENTE, Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular notificaciones", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = accountId, TitularId = titularId, Nombre = "Cuenta notificaciones", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = accountId,
            PuedeVerCuentas = true,
            PuedeImportar = importar,
            PuedeAprobarImportaciones = importar,
            PuedeConciliar = conciliar
        });
        await db.SaveChangesAsync();
        return (userId, accountId);
    }

    private static (HttpContextAccessor Accessor, HttpContext Http) BuildUserHttp(Guid userId, RolUsuario role, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = path;
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, role.ToString())],
            "test"));
        return (new HttpContextAccessor { HttpContext = http }, http);
    }

    private static AppDbContext BuildRuntimeDb(string runtimeConnection, IHttpContextAccessor accessor)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(runtimeConnection + ";Include Error Detail=true")
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new RlsDbCommandInterceptor(accessor, new RlsContextSecret(RlsContextSecret)))
            .Options;
        return new AppDbContext(options);
    }

    // Un error aborta la transaccion de Postgres; sin transaccion explicita cada comando es
    // autocommit, asi que no hace falta savepoint.
    private static async Task ExpectAdminNotificationDenialAsync(NpgsqlConnection connection, string sql)
    {
        var denied = async () => await ExecuteNonQueryAsync(connection, sql, _ => { });
        (await denied.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
    }
}
