using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

// Revision (comisiones/seguros) hace LEFT JOIN a REVISION_EXTRACTO_ESTADOS. Con una
// policy FOR ALL, PostgreSQL la evalua tambien en SELECT (can_review_extracto por
// fila) y el count(*) superaba el timeout de 15 s. Las policies se separan por comando.
public sealed partial class RowLevelSecurityTests
{
    private const string RevisionJoinCountSql = """
        SELECT count(*)
        FROM "EXTRACTOS" e
        JOIN "CUENTAS" c ON c.id = e.cuenta_id
        JOIN "TITULARES" t ON t.id = c.titular_id
        LEFT JOIN "REVISION_EXTRACTO_ESTADOS" r ON r.extracto_id = e.id AND r.tipo = 'COMISION'
        WHERE e.deleted_at IS NULL AND e.concepto = 'Synthetic'
        """;

    [Theory(Timeout = 180000)]
    [InlineData(RolUsuario.GERENTE)]
    [InlineData(RolUsuario.EMPLEADO)]
    public async Task RevisionJoin_Should_Complete_Within_RequestBudget_And_Keep_UserScope(RolUsuario role)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(migrationConnection).UseSnakeCaseNamingConvention().Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.MigrateAsync();
        }
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var allowedAccount = Guid.NewGuid();
        var deniedAccount = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        await using var transaction = await connection.BeginTransactionAsync();
        var seedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
        await using (var db = new AppDbContext(seedOptions))
        {
            await db.Database.UseTransactionAsync(transaction);
            db.Usuarios.Add(new Usuario { Id = userId, Email = $"{userId:N}@test.invalid", NombreCompleto = "Revision perf test", PasswordHash = "unused", Rol = role, Activo = true });
            db.Titulares.Add(new Titular { Id = titularId, Nombre = "Revision perf test", Tipo = TipoTitular.EMPRESA });
            db.Cuentas.AddRange(
                new Cuenta { Id = allowedAccount, TitularId = titularId, Nombre = "Allowed", Divisa = "EUR", Activa = true },
                new Cuenta { Id = deniedAccount, TitularId = titularId, Nombre = "Denied", Divisa = "EUR", Activa = true });
            db.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = userId, CuentaId = allowedAccount, PuedeVerCuentas = true, PuedeEditarLineas = true });
            await db.SaveChangesAsync();
        }
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandTimeout = 90;
            seed.CommandText = """
                INSERT INTO "EXTRACTOS" (id, cuenta_id, fecha, concepto, monto, saldo, fila_numero, checked, flagged, fecha_creacion)
                SELECT gen_random_uuid(), c, DATE '2026-09-01', 'Synthetic', -1, n, n, false, false, now()
                FROM unnest(ARRAY[@allowed, @denied]) c CROSS JOIN generate_series(1, 10000) n;
                INSERT INTO "REVISION_EXTRACTO_ESTADOS" (id, extracto_id, tipo, estado, fecha_modificacion)
                SELECT gen_random_uuid(), id, 'COMISION', 'PENDIENTE', now() FROM "EXTRACTOS"
                WHERE cuenta_id IN (@allowed, @denied);
                """;
            seed.Parameters.AddWithValue("allowed", allowedAccount);
            seed.Parameters.AddWithValue("denied", deniedAccount);
            await seed.ExecuteNonQueryAsync();
        }

        // Datos confirmados y ANALYZE como propietario: el planificador de produccion tiene
        // estadisticas (autovacuum y la propia migracion). Sin ellas, con tablas recien
        // creadas y sin analizar, estima 1 fila y elige un nested loop de 10^8 comparaciones.
        await transaction.CommitAsync();
        try
        {
            await using (var owner = new NpgsqlConnection(migrationConnection))
            {
                await owner.OpenAsync();
                await using var analyze = owner.CreateCommand();
                analyze.CommandText = """
                    ANALYZE "CUENTAS"; ANALYZE "TITULARES"; ANALYZE "PERMISOS_USUARIO";
                    ANALYZE "EXTRACTOS"; ANALYZE "REVISION_EXTRACTO_ESTADOS";
                    """;
                await analyze.ExecuteNonQueryAsync();
            }

            await SetRlsContextAsync(connection, "user", userId, null, false, false, "revision");
            await using var query = connection.CreateCommand();
            // Por debajo del limite de 15 s del navegador, con margen para el resto de la peticion.
            query.CommandTimeout = 8;
            query.CommandText = RevisionJoinCountSql;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ((long)(await query.ExecuteScalarAsync())!).Should().Be(10000, "solo la cuenta autorizada es visible");
            System.Console.WriteLine($"RLS revision {role}: {timer.ElapsedMilliseconds} ms");
        }
        finally
        {
            // Los datos se confirmaron para poder analizarlos: se retiran aqui.
            await using var cleanup = new NpgsqlConnection(runtimeConnection);
            await cleanup.OpenAsync();
            await SetRlsContextAsync(cleanup, "system", null, null, true, true, "system");
            await using var delete = cleanup.CreateCommand();
            delete.CommandTimeout = 120;
            delete.CommandText = """
                DELETE FROM "REVISION_EXTRACTO_ESTADOS" WHERE extracto_id IN (SELECT id FROM "EXTRACTOS" WHERE cuenta_id IN (@allowed, @denied));
                DELETE FROM "EXTRACTOS" WHERE cuenta_id IN (@allowed, @denied);
                DELETE FROM "PERMISOS_USUARIO" WHERE usuario_id = @user;
                DELETE FROM "CUENTAS" WHERE id IN (@allowed, @denied);
                DELETE FROM "TITULARES" WHERE id = @titular;
                DELETE FROM "USUARIOS" WHERE id = @user;
                """;
            delete.Parameters.AddWithValue("allowed", allowedAccount);
            delete.Parameters.AddWithValue("denied", deniedAccount);
            delete.Parameters.AddWithValue("user", userId);
            delete.Parameters.AddWithValue("titular", titularId);
            await delete.ExecuteNonQueryAsync();
        }
    }

    [Fact(Timeout = 120000)]
    public async Task RevisionEstados_Should_Split_Policies_And_Keep_Scope_For_Reads_And_Writes()
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(migrationConnection).UseSnakeCaseNamingConvention().Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.MigrateAsync();
        }
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var managerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var extractoA1 = Guid.NewGuid();
        var extractoA2 = Guid.NewGuid();
        var extractoB = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        await using var transaction = await connection.BeginTransactionAsync();
        var seedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
        await using (var db = new AppDbContext(seedOptions))
        {
            await db.Database.UseTransactionAsync(transaction);
            db.Usuarios.AddRange(
                new Usuario { Id = managerId, Email = $"{managerId:N}@test.invalid", NombreCompleto = "Revision manager", PasswordHash = "unused", Rol = RolUsuario.GERENTE, Activo = true },
                new Usuario { Id = outsiderId, Email = $"{outsiderId:N}@test.invalid", NombreCompleto = "Revision outsider", PasswordHash = "unused", Rol = RolUsuario.EMPLEADO, Activo = true });
            db.Titulares.Add(new Titular { Id = titularId, Nombre = "Revision policy test", Tipo = TipoTitular.EMPRESA });
            db.Cuentas.AddRange(
                new Cuenta { Id = accountA, TitularId = titularId, Nombre = "A", Divisa = "EUR", Activa = true },
                new Cuenta { Id = accountB, TitularId = titularId, Nombre = "B", Divisa = "EUR", Activa = true });
            db.PermisosUsuario.AddRange(
                new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = managerId, CuentaId = accountA, PuedeVerCuentas = true, PuedeEditarLineas = true },
                new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = outsiderId, CuentaId = accountB, PuedeVerCuentas = true, PuedeEditarLineas = true });
            await db.SaveChangesAsync();
        }
        await RevisionSqlAsync(connection, $"""
            INSERT INTO "EXTRACTOS" (id, cuenta_id, fecha, concepto, monto, saldo, fila_numero, checked, flagged, fecha_creacion) VALUES
              ('{extractoA1}', '{accountA}', DATE '2026-09-01', 'a1', -1, 1, 1, false, false, now()),
              ('{extractoA2}', '{accountA}', DATE '2026-09-01', 'a2', -1, 1, 2, false, false, now()),
              ('{extractoB}', '{accountB}', DATE '2026-09-01', 'b', -1, 1, 1, false, false, now());
            INSERT INTO "REVISION_EXTRACTO_ESTADOS" (id, extracto_id, tipo, estado, fecha_modificacion) VALUES
              (gen_random_uuid(), '{extractoA1}', 'COMISION', 'PENDIENTE', now()),
              (gen_random_uuid(), '{extractoB}', 'COMISION', 'PENDIENTE', now());
            """);

        // Ya no hay ninguna policy FOR ALL: ninguna se evalua en SELECT por la via de escritura.
        (await ExecuteScalarAsync<long>(connection, """
            SELECT count(*) FROM pg_policy
            WHERE polrelid = 'public."REVISION_EXTRACTO_ESTADOS"'::regclass AND polcmd = '*'
            """)).Should().Be(0);
        (await ExecuteScalarAsync<long>(connection, """
            SELECT count(*) FROM pg_policy
            WHERE polrelid = 'public."REVISION_EXTRACTO_ESTADOS"'::regclass
              AND polname IN ('revision_extracto_estados_select', 'revision_extracto_estados_insert',
                              'revision_extracto_estados_update', 'revision_extracto_estados_delete')
            """)).Should().Be(4);

        // Lecturas: cada usuario ve solo los estados de su alcance.
        await SetRlsContextAsync(connection, "user", managerId, null, false, false, "revision");
        (await ExecuteScalarAsync<long>(connection, $"""SELECT count(*) FROM "REVISION_EXTRACTO_ESTADOS" WHERE extracto_id = '{extractoA1}'""")).Should().Be(1);
        (await ExecuteScalarAsync<long>(connection, "SELECT count(*) FROM \"REVISION_EXTRACTO_ESTADOS\"")).Should().Be(1);
        await SetRlsContextAsync(connection, "user", outsiderId, null, false, false, "revision");
        (await ExecuteScalarAsync<long>(connection, $"""SELECT count(*) FROM "REVISION_EXTRACTO_ESTADOS" WHERE extracto_id = '{extractoA1}'""")).Should().Be(0);
        (await ExecuteScalarAsync<long>(connection, "SELECT count(*) FROM \"REVISION_EXTRACTO_ESTADOS\"")).Should().Be(1);

        // Escrituras del gerente en su alcance (INSERT/UPDATE con RETURNING xmin, como EF).
        await SetRlsContextAsync(connection, "user", managerId, null, false, false, "revision");
        var newId = Guid.NewGuid();
        await RevisionSqlAsync(connection, $"""
            INSERT INTO "REVISION_EXTRACTO_ESTADOS" (id, extracto_id, tipo, estado, fecha_modificacion)
            VALUES ('{newId}', '{extractoA2}', 'SEGURO', 'PENDIENTE', now()) RETURNING xmin
            """);
        (await RevisionSqlAsync(connection, $"""
            UPDATE "REVISION_EXTRACTO_ESTADOS" SET estado = 'CORRECTO' WHERE id = '{newId}' RETURNING xmin
            """)).Should().Be(1);
        // Un UPDATE ... WHERE de soft delete falla con 42501 tanto con la FOR ALL anterior como con
        // las policies separadas (la fila nueva debe seguir pasando la policy SELECT, que exige
        // deleted_at IS NULL): no es una regresion. El borrado fisico en su alcance si funciona.
        await ExpectRevisionDenialAsync(connection, $"""
            UPDATE "REVISION_EXTRACTO_ESTADOS" SET deleted_at = now() WHERE id = '{newId}'
            """);
        (await RevisionSqlAsync(connection, $"""DELETE FROM "REVISION_EXTRACTO_ESTADOS" WHERE id = '{newId}'""")).Should().Be(1);

        // Fuera de alcance: INSERT falla con 42501; UPDATE/DELETE no afectan filas ajenas.
        await ExpectRevisionDenialAsync(connection, $"""
            INSERT INTO "REVISION_EXTRACTO_ESTADOS" (id, extracto_id, tipo, estado, fecha_modificacion)
            VALUES (gen_random_uuid(), '{extractoB}', 'SEGURO', 'PENDIENTE', now())
            """);
        (await RevisionSqlAsync(connection, $"""UPDATE "REVISION_EXTRACTO_ESTADOS" SET estado = 'CORRECTO' WHERE extracto_id = '{extractoB}'""")).Should().Be(0);
        (await RevisionSqlAsync(connection, $"""DELETE FROM "REVISION_EXTRACTO_ESTADOS" WHERE extracto_id = '{extractoB}'""")).Should().Be(0);

        // Fuera del scope 'revision' (can_review_extracto exige is_revision_scope) tampoco se escribe.
        await SetRlsContextAsync(connection, "user", managerId, null, false, false, "write");
        await ExpectRevisionDenialAsync(connection, $"""
            INSERT INTO "REVISION_EXTRACTO_ESTADOS" (id, extracto_id, tipo, estado, fecha_modificacion)
            VALUES (gen_random_uuid(), '{extractoA2}', 'COMISION', 'PENDIENTE', now())
            """);

        await transaction.RollbackAsync();
    }

    private static Task<int> RevisionSqlAsync(NpgsqlConnection connection, string sql) =>
        ExecuteNonQueryAsync(connection, sql, _ => { });

    // Un error aborta la transaccion de Postgres: se aisla con un savepoint.
    private static async Task ExpectRevisionDenialAsync(NpgsqlConnection connection, string sql)
    {
        await RevisionSqlAsync(connection, "SAVEPOINT revision_denial");
        var denied = async () => await RevisionSqlAsync(connection, sql);
        (await denied.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        await RevisionSqlAsync(connection, "ROLLBACK TO SAVEPOINT revision_denial");
    }
}
