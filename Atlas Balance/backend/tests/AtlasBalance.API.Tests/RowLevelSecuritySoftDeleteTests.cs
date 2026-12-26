using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

// Un UPDATE con WHERE exige que la fila RESULTANTE pase tambien alguna policy de
// lectura. Si todas filtran deleted_at IS NULL, el borrado logico da 42501. Los tests InMemory no evaluan RLS y no lo detectan.
public sealed partial class RowLevelSecurityTests
{
    [Fact(Timeout = 120000)]
    public async Task SoftDelete_Con_Permiso_Funciona_Y_La_Fila_Borrada_Queda_Inaccesible()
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
        var extracto = Guid.NewGuid();
        var desglose = Guid.NewGuid();
        var columna = Guid.NewGuid();
        var desgloseAdmin = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var coworkerId = Guid.NewGuid();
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
                new Usuario { Id = managerId, Email = $"{managerId:N}@test.invalid", NombreCompleto = "Soft delete manager", PasswordHash = "unused", Rol = RolUsuario.GERENTE, Activo = true },
                new Usuario { Id = outsiderId, Email = $"{outsiderId:N}@test.invalid", NombreCompleto = "Soft delete outsider", PasswordHash = "unused", Rol = RolUsuario.GERENTE, Activo = true },
                new Usuario { Id = coworkerId, Email = $"{coworkerId:N}@test.invalid", NombreCompleto = "Soft delete coworker", PasswordHash = "unused", Rol = RolUsuario.GERENTE, Activo = true },
                new Usuario { Id = adminId, Email = $"{adminId:N}@test.invalid", NombreCompleto = "Soft delete admin", PasswordHash = "unused", Rol = RolUsuario.ADMIN, Activo = true });
            db.Titulares.Add(new Titular { Id = titularId, Nombre = "Soft delete test", Tipo = TipoTitular.EMPRESA });
            db.Cuentas.AddRange(
                new Cuenta { Id = accountA, TitularId = titularId, Nombre = "A", Divisa = "EUR", Activa = true },
                new Cuenta { Id = accountB, TitularId = titularId, Nombre = "B", Divisa = "EUR", Activa = true });
            db.PermisosUsuario.AddRange(
                new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = managerId, CuentaId = accountA, PuedeVerCuentas = true, PuedeEditarLineas = true, PuedeEliminarLineas = true },
                new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = coworkerId, CuentaId = accountA, PuedeVerCuentas = true, PuedeEditarLineas = true, PuedeEliminarLineas = true },
                new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = outsiderId, CuentaId = accountB, PuedeVerCuentas = true, PuedeEditarLineas = true, PuedeEliminarLineas = true });
            db.Extractos.Add(new Extracto { Id = extracto, CuentaId = accountA, Fecha = new DateOnly(2026, 9, 1), Concepto = "x", Monto = -10, Saldo = 0, FilaNumero = 1 });
            db.ExtractosDesgloses.Add(new ExtractoDesglose { Id = desglose, ExtractoId = extracto, Orden = 1, TerceroNombre = "t", Importe = -10 });
            db.ExtractosDesgloses.Add(new ExtractoDesglose { Id = desgloseAdmin, ExtractoId = extracto, Orden = 2, TerceroNombre = "t2", Importe = -5 });
            db.ExtractosColumnasExtra.Add(new ExtractoColumnaExtra { Id = columna, ExtractoId = extracto, NombreColumna = "c", Valor = "v" });
            await db.SaveChangesAsync();
        }

        string SoftDelete(string table, Guid id, Guid actor) =>
            $"""UPDATE "{table}" SET deleted_at = now(), deleted_by_id = '{actor}' WHERE id = '{id}' RETURNING id""";
        (string Table, Guid Id)[] filas =
            [("EXTRACTOS_DESGLOSES", desglose), ("EXTRACTOS_COLUMNAS_EXTRA", columna)];

        // Fuera de alcance: no afecta a ninguna fila.
        await SetRlsContextAsync(connection, "user", outsiderId, null, false, false, "write");
        foreach (var (table, id) in filas)
        {
            (await RevisionSqlAsync(connection, SoftDelete(table, id, outsiderId))).Should().Be(0, table);
        }

        await SetRlsContextAsync(connection, "user", adminId, null, true, false, "write");
        (await RevisionSqlAsync(connection, SoftDelete("EXTRACTOS_DESGLOSES", desgloseAdmin, adminId))).Should().Be(1, "el admin tambien borra");

        await SetRlsContextAsync(connection, "user", managerId, null, false, false, "write");
        var fallos = new List<string>();
        foreach (var (table, id) in filas)
        {
            await RevisionSqlAsync(connection, "SAVEPOINT soft_delete");
            try
            {
                (await RevisionSqlAsync(connection, SoftDelete(table, id, managerId))).Should().Be(1, table);
            }
            catch (PostgresException ex)
            {
                fallos.Add($"{table}: {ex.SqlState}");
                await RevisionSqlAsync(connection, "ROLLBACK TO SAVEPOINT soft_delete");
            }
        }

        string.Join(", ", fallos).Should().BeEmpty();

        // La fila borrada no se puede modificar ni recuperar, ni siquiera por quien la borro.
        foreach (var table in new[] { "EXTRACTOS_DESGLOSES", "EXTRACTOS_COLUMNAS_EXTRA" })
        {
            (await RevisionSqlAsync(connection, $"""UPDATE "{table}" SET deleted_at = NULL WHERE extracto_id = '{extracto}'"""))
                .Should().Be(0, table);
        }

        // Y el resto de usuarios no la ve, aunque tenga el mismo permiso sobre la cuenta.
        await SetRlsContextAsync(connection, "user", coworkerId, null, false, false, "write");
        foreach (var table in new[] { "EXTRACTOS_DESGLOSES", "EXTRACTOS_COLUMNAS_EXTRA" })
        {
            (await ExecuteScalarAsync<long>(connection, $"""SELECT count(*) FROM "{table}" WHERE extracto_id = '{extracto}'"""))
                .Should().Be(0, table);
        }

        await transaction.RollbackAsync();
    }
}
