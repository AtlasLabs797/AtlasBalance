using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AtlasBalance.API.Tests;

// V-03.04: preparar (`puede_importar`) y confirmar (`puede_aprobar_importaciones`) son
// permisos independientes. Con el rol runtime y FORCE RLS reales.
public sealed partial class RowLevelSecurityTests
{
    private const string AntesDeAprobadorMigrationId = "20261226100000_FixSoftDeleteHijosExtractoRls";

    [Theory(Timeout = 180000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lote_Preparado_Por_Uno_Y_Confirmado_Por_Otro(bool migracionAplicada)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var (importadorId, accountId) = await SeedManagerAsync(runtimeConnection, importar: true, conciliar: false);
        var aprobadorId = Guid.NewGuid();
        await using (var system = await OpenSystemAsync(runtimeConnection))
        {
            await using var seed = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(system).UseSnakeCaseNamingConvention().Options);
            (await seed.PermisosUsuario.SingleAsync(p => p.UsuarioId == importadorId)).PuedeAprobarImportaciones = false;
            seed.Usuarios.Add(new Usuario { Id = aprobadorId, Email = $"{aprobadorId:N}@test.invalid", NombreCompleto = "Aprobador", PasswordHash = "unused", Rol = RolUsuario.EMPLEADO, Activo = true });
            seed.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = aprobadorId, CuentaId = accountId, PuedeVerCuentas = true, PuedeAprobarImportaciones = true });
            // Fila borrada con el numero mas alto: el aprobador tambien debe verla al numerar.
            seed.Extractos.Add(new Extracto { Id = Guid.NewGuid(), CuentaId = accountId, Fecha = new DateOnly(2026, 3, 1), Monto = 1m, Saldo = 1m, FilaNumero = 7, DeletedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        if (!migracionAplicada)
        {
            // Estado previo: prueba el Down y reproduce el fallo del aprobador.
            await MigrateAsync(migrationConnection, AntesDeAprobadorMigrationId);
        }

        try
        {
            var crear = new ImportacionLoteCrearRequest
            {
                CuentaId = accountId,
                RawData = "01/04/2026\tIngreso cliente\t100\t100\tREF-1",
                Separador = "tab",
                Mapeo = new MapeoColumnasRequest { Fecha = 0, Concepto = 1, Monto = 2, Saldo = 3, ColumnasExtra = [new MapeoColumnaExtraRequest { Nombre = "Referencia", Indice = 4 }] }
            };
            var rol = RolUsuario.EMPLEADO.ToString();
            Guid loteId;

            var (importadorAccessor, importadorHttp) = BuildUserHttp(importadorId, RolUsuario.EMPLEADO, "/api/importacion/lotes");
            await using (var db = BuildRuntimeDb(runtimeConnection, importadorAccessor))
            {
                var service = new ImportacionService(db, TestAuditService.Create(db, importadorAccessor), TestUserAccess.Create(db));
                loteId = (await service.CrearLoteAsync(importadorId, rol, crear, importadorHttp, CancellationToken.None)).Lote.Id;
                var confirmarImportador = async () => await service.ConfirmarLoteAsync(importadorId, rol, loteId, new ImportacionLoteConfirmarRequest { AceptaAdvertencias = true }, importadorHttp, CancellationToken.None);
                (await confirmarImportador.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            }

            // Lectura normal (GET): el aprobador encuentra el lote en su bandeja.
            var (lecturaAccessor, lecturaHttp) = BuildUserHttp(aprobadorId, RolUsuario.EMPLEADO, "/api/importacion/lotes/pendientes");
            lecturaHttp.Request.Method = "GET";
            await using (var db = BuildRuntimeDb(runtimeConnection, lecturaAccessor))
            {
                var service = new ImportacionService(db, TestAuditService.Create(db, lecturaAccessor), TestUserAccess.Create(db));
                (await service.ListarLotesPendientesAsync(aprobadorId, rol, null, 1, 20, CancellationToken.None)).Data.Select(x => x.Id).Should().Equal(loteId);
                (await service.ObtenerLoteAsync(aprobadorId, rol, loteId, CancellationToken.None)).Validacion.Filas.Should().HaveCount(1);
            }

            var (accessor, http) = BuildUserHttp(aprobadorId, RolUsuario.EMPLEADO, $"/api/importacion/lotes/{loteId}/confirmar");
            await using (var db = BuildRuntimeDb(runtimeConnection, accessor))
            {
                var service = new ImportacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));
                var preparar = async () => await service.CrearLoteAsync(aprobadorId, rol, crear, http, CancellationToken.None);
                (await preparar.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

                var confirmar = async () => await service.ConfirmarLoteAsync(aprobadorId, rol, loteId, new ImportacionLoteConfirmarRequest { AceptaAdvertencias = true }, http, CancellationToken.None);
                if (!migracionAplicada)
                {
                    await confirmar.Should().ThrowAsync<Exception>("sin la migracion la RLS rechaza la escritura del aprobador");
                }
                else
                {
                    var respuesta = await confirmar();
                    respuesta.FilasImportadas.Should().Be(1);
                    respuesta.Advertencias.Should().BeEmpty("lo confirma otra persona");
                }
            }

            await using var verify = await OpenSystemAsync(runtimeConnection);
            (await ExecuteScalarAsync<long>(verify, $"""SELECT count(*) FROM "EXTRACTOS" WHERE cuenta_id = '{accountId}' AND deleted_at IS NULL""")).Should().Be(migracionAplicada ? 1 : 0);
            if (migracionAplicada)
            {
                (await ExecuteScalarAsync<int>(verify, $"""SELECT fila_numero FROM "EXTRACTOS" WHERE importacion_lote_id = '{loteId}'""")).Should().Be(8);
                (await ExecuteScalarAsync<long>(verify, $"""SELECT count(*) FROM "EXTRACTOS_COLUMNAS_EXTRA" x JOIN "EXTRACTOS" e ON e.id = x.extracto_id WHERE e.importacion_lote_id = '{loteId}'""")).Should().Be(1);
                (await ExecuteScalarAsync<string>(verify, $"""SELECT estado || ':' || confirmado_por_id FROM "IMPORTACION_LOTES" WHERE id = '{loteId}'""")).Should().Be($"confirmado:{aprobadorId}");
                (await ExecuteScalarAsync<string>(verify, $"""SELECT estado FROM "IMPORTACION_LOTE_FILAS" WHERE lote_id = '{loteId}'""")).Should().Be("confirmada");
            }
        }
        finally
        {
            if (!migracionAplicada)
            {
                await MigrateAsync(migrationConnection);
            }
        }
    }

    [Theory(Timeout = 180000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lote_Se_Puede_Descartar_Con_Rls(bool aprobador)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);
        // Up/Down/Up del CHECK de estado.
        await MigrateAsync(migrationConnection, "20261226110000_AllowImportApproverRlsWrites");
        await MigrateAsync(migrationConnection);

        var (autorId, accountId) = await SeedManagerAsync(runtimeConnection, importar: true, conciliar: false);
        var aprobadorId = Guid.NewGuid();
        await using (var system = await OpenSystemAsync(runtimeConnection))
        {
            await using var seed = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(system).UseSnakeCaseNamingConvention().Options);
            (await seed.PermisosUsuario.SingleAsync(p => p.UsuarioId == autorId)).PuedeAprobarImportaciones = false;
            seed.Usuarios.Add(new Usuario { Id = aprobadorId, Email = $"{aprobadorId:N}@test.invalid", NombreCompleto = "Aprobador", PasswordHash = "unused", Rol = RolUsuario.EMPLEADO, Activo = true });
            seed.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = aprobadorId, CuentaId = accountId, PuedeVerCuentas = true, PuedeAprobarImportaciones = true });
            await seed.SaveChangesAsync();
        }

        var rol = RolUsuario.EMPLEADO.ToString();
        Guid loteId;
        var (autorAccessor, autorHttp) = BuildUserHttp(autorId, RolUsuario.EMPLEADO, "/api/importacion/lotes");
        await using (var db = BuildRuntimeDb(runtimeConnection, autorAccessor))
        {
            var service = new ImportacionService(db, TestAuditService.Create(db, autorAccessor), TestUserAccess.Create(db));
            loteId = (await service.CrearLoteAsync(autorId, rol, new ImportacionLoteCrearRequest
            {
                CuentaId = accountId,
                RawData = "01/04/2026\tIngreso cliente\t100\t100",
                Separador = "tab",
                Mapeo = new MapeoColumnasRequest { Fecha = 0, Concepto = 1, Monto = 2, Saldo = 3 }
            }, autorHttp, CancellationToken.None)).Lote.Id;
        }

        var userId = aprobador ? aprobadorId : autorId;
        var (accessor, http) = BuildUserHttp(userId, RolUsuario.EMPLEADO, $"/api/importacion/lotes/{loteId}/descartar");
        await using (var db = BuildRuntimeDb(runtimeConnection, accessor))
        {
            var service = new ImportacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));
            (await service.DescartarLoteAsync(userId, rol, loteId, http, CancellationToken.None)).Estado.Should().Be("descartado");
        }

        await using var verify = await OpenSystemAsync(runtimeConnection);
        (await ExecuteScalarAsync<string>(verify, $"""SELECT estado FROM "IMPORTACION_LOTES" WHERE id = '{loteId}'""")).Should().Be("descartado");
    }

    // Tener solo la casilla, sin "Ver cuentas", no abre la lectura de la cuenta (ni al
    // importador ni al aprobador). La pantalla lo explica en su estado vacio.
    [Theory(Timeout = 180000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Importacion_Sin_Ver_Cuentas_No_Muestra_Ninguna_Cuenta(bool importar)
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);
        var (userId, _) = await SeedManagerAsync(runtimeConnection, importar, conciliar: false);
        await using (var system = await OpenSystemAsync(runtimeConnection))
        {
            await ExecuteNonQueryAsync(system, $"""UPDATE "PERMISOS_USUARIO" SET puede_ver_cuentas = false, puede_aprobar_importaciones = {(importar ? "false" : "true")} WHERE usuario_id = '{userId}'""", _ => { });
        }

        var (accessor, http) = BuildUserHttp(userId, RolUsuario.EMPLEADO, "/api/importacion/contexto");
        http.Request.Method = "GET";
        await using var db = BuildRuntimeDb(runtimeConnection, accessor);
        var service = new ImportacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));
        (await service.GetContextoAsync(userId, RolUsuario.EMPLEADO.ToString(), null, CancellationToken.None)).Cuentas.Should().BeEmpty();
    }
}
