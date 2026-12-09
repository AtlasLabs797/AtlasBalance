using FluentAssertions;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// LOTE 5 del informe de revision integral (2026-11-16).
/// Cubre, con el provider InMemory, la parte de servicio de:
/// B-3 (la deduplicacion por huella ignora las filas con soft delete),
/// B-4 (reversion atomica, validacion de estado e invalidacion de conciliaciones),
/// B-9 (el saldo anterior del movimiento de plazo fijo ignora las filas borradas)
/// y B-13 (un importe con parte entera "0" no se interpreta como miles).
///
/// La atomicidad de la reversion (B-4) solo se puede comprobar contra
/// PostgreSQL real: en InMemory no hay transacciones. Ese caso vive en
/// ImportacionLote5PostgresTests.
/// </summary>
public class ImportacionLote5Tests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(options);
    }

    // -----------------------------------------------------------------------
    // B-3: tras revertir un lote, las filas borradas no pueden contar como
    // duplicados: el lote se tiene que poder reimportar.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ConfirmarLoteAsync_Tras_Revertir_El_Lote_Anterior_Deberia_Permitir_Reimportar()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db, puedeEliminarLineas: true);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var raw = "01/04/2026\tIngreso cliente\t100\t100";

        var primerLote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        var primeraConfirmacion = await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            primerLote.Lote.Id,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        primeraConfirmacion.FilasImportadas.Should().Be(1);

        await service.RevertirLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            primerLote.Lote.Id,
            new ImportacionLoteRevertirRequest { Motivo = "prueba" },
            new DefaultHttpContext(),
            CancellationToken.None);

        // Mismo contenido, lote nuevo (el lote revertido ya esta cerrado).
        var segundoLote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        var segundaConfirmacion = await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            segundoLote.Lote.Id,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        segundaConfirmacion.FilasImportadas.Should().Be(1, "las filas con soft delete no son duplicados");
        segundaConfirmacion.FilasDuplicadas.Should().Be(0);

        var vivos = await db.Extractos.Where(e => e.DeletedAt == null).ToListAsync();
        vivos.Should().HaveCount(1);
    }

    // -----------------------------------------------------------------------
    // B-4: solo un lote confirmado es reversible. El resto es un error de
    // dominio (409), no un 500.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task RevertirLoteAsync_Deberia_Rechazar_Un_Lote_No_Confirmado()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db, puedeEliminarLineas: true);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = "01/04/2026\tIngreso cliente\t100\t100",
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        var act = () => service.RevertirLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteRevertirRequest { Motivo = "prueba" },
            new DefaultHttpContext(),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        ex.Which.Message.Should().Contain("validado");

        var loteRecargado = await db.ImportacionLotes.FirstAsync(x => x.Id == lote.Lote.Id);
        loteRecargado.Estado.Should().Be("validado");
    }

    // -----------------------------------------------------------------------
    // B-4: al revertir un lote se invalidan las conciliaciones de los
    // extractos que se borran (estado "excepcion" del dominio) y el
    // movimiento esperado vuelve a la cola de sugerencias.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task RevertirLoteAsync_Deberia_Invalidar_Las_Conciliaciones_De_Los_Extractos_Borrados()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db, puedeEliminarLineas: true);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = "01/04/2026\tIngreso cliente\t100\t100",
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        var extracto = await db.Extractos.FirstAsync(x => x.ImportacionLoteId == lote.Lote.Id);

        var movimiento = new MovimientoEsperado
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            FechaEsperada = new DateOnly(2026, 4, 1),
            Monto = 100m,
            Divisa = "EUR",
            Estado = "sugerida"
        };
        var conciliacion = new Conciliacion
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            MovimientoEsperadoId = movimiento.Id,
            ExtractoId = extracto.Id,
            Estado = "sugerida"
        };
        db.MovimientosEsperados.Add(movimiento);
        db.Conciliaciones.Add(conciliacion);
        await db.SaveChangesAsync();

        await service.RevertirLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteRevertirRequest { Motivo = "prueba" },
            new DefaultHttpContext(),
            CancellationToken.None);

        var conciliacionRecargada = await db.Conciliaciones.FirstAsync(x => x.Id == conciliacion.Id);
        conciliacionRecargada.Estado.Should().Be("excepcion");
        conciliacionRecargada.Observacion.Should().Contain("revertido");

        var movimientoRecargado = await db.MovimientosEsperados.FirstAsync(x => x.Id == movimiento.Id);
        movimientoRecargado.Estado.Should().Be("pendiente");
    }

    // -----------------------------------------------------------------------
    // B-9: el saldo anterior de un movimiento de plazo fijo se calcula sobre
    // los extractos vivos, no sobre los que estan borrados (soft delete).
    // -----------------------------------------------------------------------
    [Fact]
    public async Task RegistrarMovimientoPlazoFijoAsync_No_Debe_Usar_El_Saldo_De_Extractos_Borrados()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Plazo", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta
        {
            Id = Guid.NewGuid(),
            TitularId = titular.Id,
            Nombre = "Deposito",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.PLAZO_FIJO,
            Activa = true
        };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = new DateOnly(2026, 3, 1),
            Concepto = "Apertura",
            Monto = 1000m,
            Saldo = 100m,
            FilaNumero = 1
        });
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = new DateOnly(2026, 3, 2),
            Concepto = "Revertido",
            Monto = 900m,
            Saldo = 999m,
            FilaNumero = 2,
            DeletedAt = DateTime.UtcNow
        });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            PuedeImportar = true
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.RegistrarMovimientoPlazoFijoAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionPlazoFijoMovimientoRequest
            {
                CuentaId = cuenta.Id,
                TipoMovimiento = "INGRESO",
                Fecha = new DateOnly(2026, 4, 2),
                Monto = 50m,
                Concepto = "Aportacion"
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        result.SaldoAnterior.Should().Be(100m, "un extracto con soft delete no es el saldo vigente");
        result.SaldoActual.Should().Be(150m);
    }

    // -----------------------------------------------------------------------
    // B-13: si la parte entera es 0, el numero no se trata como miles.
    // "0,500" es 0,5 (coma decimal), no 500.
    // -----------------------------------------------------------------------
    [Theory]
    [InlineData("0,500", 0.5)]
    [InlineData("0,50", 0.5)]
    [InlineData("1,500", 1500)]
    [InlineData("12,345", 12345)]
    [InlineData("1.234", 1234)]
    public async Task ConfirmarAsync_No_Debe_Interpretar_Una_Parte_Entera_Cero_Como_Miles(string raw, decimal expected)
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionConfirmarRequest
            {
                CuentaId = cuentaId,
                RawData = $"01/04/2026\tMovimiento\t{raw}\t{raw}",
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(1);

        var extracto = await db.Extractos.SingleAsync();
        extracto.Monto.Should().Be(expected);
        extracto.Saldo.Should().Be(expected);
    }

    // -----------------------------------------------------------------------
    // B-17: el orden de las filas pegadas se detecta por las fechas. La app
    // numera las filas de abajo arriba (la linea superior del pegado es la
    // ultima del lote y de ahi sale el "saldo actual"), asi que espera que la
    // linea mas reciente este ARRIBA. Si el fichero viene del mas antiguo al
    // mas reciente, el saldo actual seria el de la fila mas antigua: se avisa.
    // -----------------------------------------------------------------------
    [Fact]
    public async Task ValidarAsync_Debe_Avisar_Si_Las_Filas_Vienen_Del_Mas_Antiguo_Al_Mas_Reciente()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // 01/04 (mas antigua) arriba, 03/04 (mas reciente) abajo.
        var raw = "01/04/2026\tIngreso cliente\t100\t100\n03/04/2026\tPago proveedor\t50\t50";

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Contain("mas antiguo a mas reciente");
    }

    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_Si_Las_Filas_Vienen_Del_Mas_Reciente_Al_Mas_Antiguo()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // Orden esperado: la linea mas reciente arriba del todo.
        // H1 (Fase 2): el importe va con signo (un pago es -50) para que la
        // columna de saldo sea coherente con los movimientos.
        var raw = "03/04/2026\tPago proveedor\t-50\t50\n01/04/2026\tIngreso cliente\t100\t100";

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_Si_El_Fichero_Tiene_Una_Sola_Fecha()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // H1 (Fase 2): con una sola fecha no se puede saber el orden. Los
        // importes van con signo para que el saldo cuadre entre las filas.
        var raw = "01/04/2026\tIngreso cliente\t50\t100\n01/04/2026\tPago proveedor\t50\t50";

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty("con una sola fecha no se puede saber el orden");
    }

    // -----------------------------------------------------------------------
    // H1 (Fase 2 del plan de duplicados): CONTINUIDAD DEL SALDO.
    //
    // El banco exporta con la linea mas reciente ARRIBA (indice menor), asi
    // que para dos filas de movimiento consecutivas i (arriba) e i+1 (abajo)
    // se cumple saldo[i] == saldo[i+1] + monto[i]. Si falta una linea en
    // medio, la diferencia es justo el importe de la linea que falta.
    //
    // Los importes van CON signo: el app importa el importe tal cual, asi que
    // un pago sin signo ya se importaria mal.
    // -----------------------------------------------------------------------

    // T2.1: fichero cuadrado (3-4 filas): sin avisos de saldo.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_Si_El_Saldo_Cuadra_Entre_Las_Filas()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // Del mas reciente al mas antiguo. 950 = 1000 - 50, 1000 = 900 + 100.
        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t-50\t950",
            "02/04/2026\tVenta 2\t100\t1000",
            "01/04/2026\tVenta 1\t50\t900"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty("el saldo cuadra en todas las filas");
    }

    // T2.2: falta la fila del medio: un aviso con la diferencia igual al
    // importe omitido.
    [Fact]
    public async Task ValidarAsync_Debe_Avisar_De_Una_Linea_Omitida_Con_El_Importe_Que_Falta()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // El fichero original tendria cuatro filas; aqui falta la del medio
        // (02/04, +30). El saldo de la primera fila deberia ser 970 - 50 =
        // 920, pero el fichero dice 950: faltan 30.
        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t-50\t950",
            "01/04/2026\tVenta 1\t100\t970",
            "31/03/2026\tVenta 0\t50\t870"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Contain("Posible linea omitida entre las filas 1 y 2");
        validacion.Advertencias[0].Should().Contain("diferencia 30");
    }

    // T2.3: una fila informativa (concepto sin fecha ni importe) en medio: sin
    // aviso. No aporta importe, asi que el saldo no cambia a su paso.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_Si_El_Fichero_Tiene_Una_Fila_Informativa_En_Medio()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // 870 + 100 = 970 y 970 - 50 = 920. La fila informativa no mueve el
        // saldo.
        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t-50\t920",
            "02/04/2026\tVenta 2\t100\t970",
            "\tConcepto suelto\t\t",
            "01/04/2026\tVenta 1\t50\t870"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty("una fila informativa no cambia el saldo");
    }

    // T2.4: mas de 10 descuadres: un unico mensaje resumen.
    [Fact]
    public async Task ValidarAsync_Debe_Avisar_Una_Sola_Vez_Cuando_Hay_Muchos_Descuadres()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // 13 filas con el saldo a cero: no cuadra ningun par (12 descuadres).
        // Del mas reciente al mas antiguo, como en los extractos del banco.
        var raw = string.Join('\n', Enumerable.Range(1, 13).Reverse().Select(dia =>
            $"{dia:D2}/04/2026\tMovimiento\t100\t0"));

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Contain("El saldo no cuadra en 12 puntos del fichero");
    }

    // T2.5: fichero con el orden invertido: sale el aviso de orden y NO los
    // de descuadre (serian ruido del mismo problema).
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Descuadres_Si_Ya_Ha_Avisado_Del_Orden()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // Del mas antiguo al mas reciente y, ademas, sin cuadrar: si el aviso
        // de orden no suprimiera los descuadres, saldrian dos avisos.
        var raw = string.Join('\n', [
            "01/04/2026\tVenta 1\t50\t870",
            "03/04/2026\tVenta 3\t-50\t950"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Contain("mas antiguo a mas reciente");
        validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("linea omitida"));
    }

    // T2.6: el mapeo dos_columnas (ingreso/egreso) cuadra igual que una
    // columna.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Descuadres_Con_El_Mapeo_Dos_Columnas()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t\t50\t950",
            "02/04/2026\tVenta 2\t100\t\t1000",
            "01/04/2026\tVenta 1\t50\t\t900"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = new MapeoColumnasRequest
                {
                    TipoMonto = "dos_columnas",
                    Fecha = 0,
                    Concepto = 1,
                    Ingreso = 2,
                    Egreso = 3,
                    Saldo = 4
                }
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    // T2.7: la primera linea nueva tiene que encajar con el saldo actual de
    // la cuenta.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Frontera_Si_La_Primera_Linea_Nueva_Cuadra()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 3, 1), 0m, 1000m, 1);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // La fila mas antigua del fichero (+50) deja 1050 = 1000 + 50.
        var raw = string.Join('\n', [
            "02/04/2026\tVenta 2\t-50\t1000",
            "01/04/2026\tVenta 1\t50\t1050"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidarAsync_Debe_Avisar_De_Frontera_Si_La_Primera_Linea_Nueva_No_Cuadra()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 3, 1), 0m, 1000m, 1);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // La fila mas antigua del fichero dice 1100, pero 1000 + 50 = 1050.
        var raw = string.Join('\n', [
            "02/04/2026\tVenta 2\t-50\t1050",
            "01/04/2026\tVenta 1\t50\t1100"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Contain("La primera linea nueva no encaja con el saldo actual de la cuenta");
        validacion.Advertencias[0].Should().Contain("saldo actual 1000");
        validacion.Advertencias[0].Should().Contain("deberia dar 1050");
    }

    // T2.8: cuenta vacia: no hay contra que comparar, y no se asume saldo 0.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Frontera_Si_La_Cuenta_Esta_Vacia()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // El mismo fichero que en el caso anterior: sin extractos previos no
        // hay frontera que comprobar.
        var raw = string.Join('\n', [
            "02/04/2026\tVenta 2\t-50\t1050",
            "01/04/2026\tVenta 1\t50\t1100"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    // T2.9: fichero solapado: la frontera usa la primera fila NO duplicada y
    // no da falso positivo.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Frontera_En_Un_Fichero_Solapado()
    {
        // Caso 1: la ultima fila del fichero ya esta en la cuenta. La cuenta
        // esta en 710 (el ultimo extracto vivo) y la fila nueva (+30) deja
        // 740 = 710 + 30.
        {
            await using var db = BuildDbContext();
            var (userId, cuentaId) = await SeedCuentaAsync(db);
            await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 4, 6), -20m, 710m, 1, "Venta 2");
            var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

            var raw = string.Join('\n', [
                "07/04/2026\tVenta 3\t30\t740",
                "06/04/2026\tVenta 2\t-20\t710"
            ]);

            var validacion = await service.ValidarAsync(
                userId,
                RolUsuario.EMPLEADO.ToString(),
                new ImportacionValidarRequest
                {
                    CuentaId = cuentaId,
                    RawData = raw,
                    Separador = "tab",
                    Mapeo = DefaultMapeo()
                },
                CancellationToken.None);

            validacion.IndicesDuplicados.Should().BeEquivalentTo([2]);
            validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("La primera linea nueva"));
            validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("linea omitida"));
            validacion.Advertencias.Should().ContainSingle()
                .Which.Should().Contain("1 filas ya estan en la cuenta");
        }

        // Caso 2: las dos ultimas filas del fichero ya estan en la cuenta.
        {
            await using var db = BuildDbContext();
            var (userId, cuentaId) = await SeedCuentaAsync(db);
            await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 4, 6), -20m, 710m, 2, "Venta 2");
            await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 4, 5), 30m, 730m, 1, "Venta 1");
            var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

            var raw = string.Join('\n', [
                "07/04/2026\tVenta 3\t30\t740",
                "06/04/2026\tVenta 2\t-20\t710",
                "05/04/2026\tVenta 1\t30\t730"
            ]);

            var validacion = await service.ValidarAsync(
                userId,
                RolUsuario.EMPLEADO.ToString(),
                new ImportacionValidarRequest
                {
                    CuentaId = cuentaId,
                    RawData = raw,
                    Separador = "tab",
                    Mapeo = DefaultMapeo()
                },
                CancellationToken.None);

            validacion.IndicesDuplicados.Should().BeEquivalentTo([2, 3]);
            validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("La primera linea nueva"));
            validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("linea omitida"));
            validacion.Advertencias.Should().ContainSingle()
                .Which.Should().Contain("2 filas ya estan en la cuenta");
        }
    }

    // Revision post-plan: el detalle de un lote YA confirmado no debe decir que
    // sus filas "se omitiran al importar" (estan en la cuenta porque las
    // importo ese mismo lote).
    [Fact]
    public async Task ObtenerLoteAsync_De_Un_Lote_Confirmado_No_Debe_Marcar_Duplicados()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "02/04/2026\tVenta 2\t-20\t80",
                    "01/04/2026\tVenta 1\t100\t100"
                ]),
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        var detalle = await service.ObtenerLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            CancellationToken.None);

        db.Extractos.Count(x => x.CuentaId == cuentaId).Should().Be(2);
        detalle.Validacion.IndicesDuplicados.Should().BeEmpty();
        detalle.Validacion.Advertencias.Should().NotContain(aviso => aviso.Contains("ya estan en la cuenta"));
    }

    // T2.10: fichero con fechas anteriores al ultimo extracto: la frontera no
    // aplica.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_De_Frontera_Si_El_Fichero_Trae_Historico_Anterior()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        await SeedExtractoAsync(db, cuentaId, new DateOnly(2026, 4, 10), -20m, 1000m, 1);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var raw = string.Join('\n', [
            "05/04/2026\tVenta 3\t-50\t1050",
            "04/04/2026\tVenta 2\t50\t1100"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    // T2.11: redondeo: saldos con 4 decimales que difieren en 0,001: sin
    // aviso.
    [Fact]
    public async Task ValidarAsync_No_Debe_Avisar_Si_La_Diferencia_Es_Solo_Redondeo()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // 950,001 frente a 1000,002 - 50 = 950,002: se diferencian en 0,001.
        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t-50\t950.0010",
            "02/04/2026\tVenta 2\t100\t1000.0020"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().BeEmpty();
    }

    // H1 (Fase 2): la marca de fila informativa viaja en el lote persistido
    // (DatosJson). Sin ella, la vista previa del lote no podria distinguir la
    // fila informativa de un movimiento normal.
    [Fact]
    public async Task CrearLoteAsync_Debe_Marcar_La_Fila_Informativa_Y_No_Avisar_De_Descuadres()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t-50\t920",
            "02/04/2026\tVenta 2\t100\t970",
            "\tConcepto suelto\t\t",
            "01/04/2026\tVenta 1\t50\t870"
        ]);

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        // La vista previa del lote aplica las mismas reglas que ValidarAsync.
        lote.Validacion.Advertencias.Should().BeEmpty("la fila informativa no cambia el saldo");

        var filaInformativa = await db.ImportacionLoteFilas
            .Where(x => x.LoteId == lote.Lote.Id && x.Indice == 3)
            .SingleAsync();

        filaInformativa.DatosJson.Should().Contain("_informativa");
    }

    // Los importes con el signo cambiado: el aviso lo dice.
    [Fact]
    public async Task ValidarAsync_Debe_Avisar_Si_Los_Importes_Tienen_El_Signo_Invertido()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // Los saldos son los correctos, pero los importes tienen el signo
        // cambiado: cada descuadre vale el doble del importe de la fila.
        var raw = string.Join('\n', [
            "03/04/2026\tVenta 3\t50\t950",
            "02/04/2026\tVenta 2\t-100\t1000",
            "01/04/2026\tVenta 1\t-50\t900"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = raw,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.Advertencias.Should().ContainSingle();
        validacion.Advertencias[0].Should().Be("Parece que los importes tienen el signo invertido");
    }

    private static async Task SeedExtractoAsync(
        AppDbContext db,
        Guid cuentaId,
        DateOnly fecha,
        decimal monto,
        decimal saldo,
        int filaNumero,
        string? concepto = null)
    {
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = fecha,
            Concepto = concepto,
            Monto = monto,
            Saldo = saldo,
            FilaNumero = filaNumero
        });
        await db.SaveChangesAsync();
    }

    private static async Task<(Guid UserId, Guid CuentaId)> SeedCuentaAsync(AppDbContext db, bool puedeEliminarLineas = false)
    {
        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Lote 5", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Lote 5", Divisa = "EUR", Activa = true };
        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true,
            // S-3: solo los tests que revierten un lote necesitan este
            // permiso (la reversion borra masivamente los extractos).
            PuedeEliminarLineas = puedeEliminarLineas
        });
        await db.SaveChangesAsync();
        return (userId, cuenta.Id);
    }

    private static MapeoColumnasRequest DefaultMapeo() =>
        new()
        {
            Fecha = 0,
            Concepto = 1,
            Monto = 2,
            Saldo = 3
        };
}
