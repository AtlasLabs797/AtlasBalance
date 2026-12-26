using FluentAssertions;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

public class ImportacionServiceTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task GetContextoAsync_Should_Respect_Titular_And_Cuenta_Scoped_ImportPermissions()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titularA = new Titular { Id = Guid.NewGuid(), Nombre = "Titular A", Tipo = TipoTitular.EMPRESA };
        var titularB = new Titular { Id = Guid.NewGuid(), Nombre = "Titular B", Tipo = TipoTitular.EMPRESA };

        var cuentaA1 = new Cuenta { Id = Guid.NewGuid(), TitularId = titularA.Id, Nombre = "Cuenta A1", Divisa = "EUR", Activa = true };
        var cuentaA2 = new Cuenta { Id = Guid.NewGuid(), TitularId = titularA.Id, Nombre = "Cuenta A2", Divisa = "USD", Activa = true };
        var cuentaB1 = new Cuenta { Id = Guid.NewGuid(), TitularId = titularB.Id, Nombre = "Cuenta B1", Divisa = "EUR", Activa = true };
        var cuentaB2 = new Cuenta { Id = Guid.NewGuid(), TitularId = titularB.Id, Nombre = "Cuenta B2", Divisa = "MXN", Activa = true };

        db.Titulares.AddRange(titularA, titularB);
        db.Cuentas.AddRange(cuentaA1, cuentaA2, cuentaB1, cuentaB2);
        db.PermisosUsuario.AddRange(
            new PermisoUsuario
            {
                Id = Guid.NewGuid(),
                UsuarioId = userId,
                TitularId = titularA.Id,
                CuentaId = null,
                PuedeImportar = true
            },
            new PermisoUsuario
            {
                Id = Guid.NewGuid(),
                UsuarioId = userId,
                TitularId = titularB.Id,
                CuentaId = cuentaB1.Id,
                PuedeImportar = true
            });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.GetContextoAsync(userId, RolUsuario.EMPLEADO.ToString(), null, CancellationToken.None);

        result.Cuentas.Select(c => c.Id).Should().BeEquivalentTo([cuentaA1.Id, cuentaA2.Id, cuentaB1.Id]);
        result.Cuentas.Select(c => c.Id).Should().NotContain(cuentaB2.Id);
    }

    [Fact]
    public async Task GetContextoAsync_Should_Filter_By_PaisId()
    {
        await using var db = BuildDbContext();

        var paisAId = Guid.NewGuid();
        var paisBId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Pais", Tipo = TipoTitular.EMPRESA };
        var cuentaA = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Pais A", Divisa = "EUR", PaisId = paisAId, Activa = true };
        var cuentaB = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Pais B", Divisa = "EUR", PaisId = paisBId, Activa = true };
        var cuentaGeneral = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Sin Pais", Divisa = "EUR", Activa = true };

        db.Paises.AddRange(
            new Pais { Id = paisAId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true },
            new Pais { Id = paisBId, Nombre = "Mexico", CodigoIso2 = "MX", Activo = true });
        db.Titulares.Add(titular);
        db.Cuentas.AddRange(cuentaA, cuentaB, cuentaGeneral);
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.GetContextoAsync(Guid.NewGuid(), RolUsuario.ADMIN.ToString(), paisAId, CancellationToken.None);

        result.Cuentas.Select(c => c.Id).Should().ContainSingle().Which.Should().Be(cuentaA.Id);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Cuenta_When_Titular_Is_SoftDeleted()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular
        {
            Id = Guid.NewGuid(),
            Nombre = "Titular eliminado",
            Tipo = TipoTitular.EMPRESA,
            DeletedAt = DateTime.UtcNow
        };
        var cuenta = new Cuenta
        {
            Id = Guid.NewGuid(),
            TitularId = titular.Id,
            Nombre = "Cuenta eliminada",
            Divisa = "EUR",
            Activa = true
        };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tVenta\t100\t100",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };
        var alertas = new RecordingAlertaService();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db), alertas);

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetContextoAsync_Should_Return_TipoCuenta_For_PlazoFijo()
    {
        await using var db = BuildDbContext();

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
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.GetContextoAsync(Guid.NewGuid(), RolUsuario.ADMIN.ToString(), null, CancellationToken.None);

        result.Cuentas.Should().ContainSingle();
        result.Cuentas[0].TipoCuenta.Should().Be(nameof(TipoCuenta.PLAZO_FIJO));
    }

    [Fact]
    public async Task GetContextoAsync_Should_Parse_SnakeCase_Mapeo_From_Active_Formato()
    {
        await using var db = BuildDbContext();

        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var formato = new FormatoImportacion
        {
            Id = Guid.NewGuid(),
            Nombre = "BBVA MXN",
            BancoNombre = "BBVA",
            Divisa = "MXN",
            Activo = true,
            MapeoJson = """
                {"tipo_monto":"dos_columnas","fecha":0,"concepto":1,"egreso":2,"ingreso":3,"saldo":4,"columnas_extra":[{"nombre":"Referencia","indice":5}]}
                """
        };
        var cuenta = new Cuenta
        {
            Id = Guid.NewGuid(),
            TitularId = titular.Id,
            Nombre = "Cuenta Import",
            BancoNombre = "BBVA",
            Divisa = "MXN",
            FormatoId = formato.Id,
            Activa = true
        };

        db.Titulares.Add(titular);
        db.FormatosImportacion.Add(formato);
        db.Cuentas.Add(cuenta);
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.GetContextoAsync(Guid.NewGuid(), RolUsuario.ADMIN.ToString(), null, CancellationToken.None);

        var mapeo = result.Cuentas.Single().FormatoPredefinido;
        mapeo.Should().NotBeNull();
        mapeo!.TipoMonto.Should().Be("dos_columnas");
        mapeo.Ingreso.Should().Be(3);
        mapeo.Egreso.Should().Be(2);
        mapeo.ColumnasExtra.Should().ContainSingle(extra => extra.Nombre == "Referencia" && extra.Indice == 5);
    }

    [Fact]
    public async Task ValidarAsync_Should_Parse_All_Required_Date_Formats_And_ExtraColumns()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta 1\t1200,50\t3000,25\tREF-001",
                "2026-04-02\tVenta 2\t-500.00\t2500.25\tREF-002",
                "03-04-2026\tVenta 3\t10\t2510.25\tREF-003",
                "46025\tVenta 4\t15\t2525.25\tREF-004"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest
                    {
                        Nombre = "referencia",
                        Indice = 4
                    }
                ]
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(4);
        result.FilasError.Should().Be(0);
        result.Filas.Should().OnlyContain(row => row.Valida);
        result.Filas.Should().OnlyContain(row => row.Datos.ContainsKey("extra:referencia"));
    }

    /// <summary>
    /// V-02.07: ParseDate daba por buena cualquier fecha que consiguiera parsear.
    /// El fallback de serial de Excel hacia `double.TryParse` sobre CUALQUIER
    /// numero suelto, asi que un "45" en la columna de fecha se convertia en
    /// 1900-02-14 y entraba en EXTRACTOS sin avisar. El fallback se conserva
    /// -hay extractos reales pegados desde hoja de calculo, y el test de formatos
    /// de arriba fija el serial 46025 -> 2026- pero ahora con cota de anio.
    /// </summary>
    [Fact]
    public async Task ValidarAsync_Should_Reject_Dates_Outside_SaneYearRange()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "45\tSerial absurdo\t10\t100",          // -> 1900-02-14
                "01/01/0202\tAnio con errata\t10\t110",
                "01/04/2026\tFila buena\t10\t120"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest { Fecha = 0, Concepto = 1, Monto = 2, Saldo = 3 }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(1);
        result.FilasError.Should().Be(2);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Overlarge_Cell()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = $"01/04/2026\t{new string('A', 4097)}\t1200,50\t3000,25",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var alertas = new RecordingAlertaService();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db), alertas);

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        await act.Should().ThrowAsync<ImportacionException>()
            .WithMessage("*4096 caracteres*");
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Formatted_Import_For_PlazoFijo()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Plazo", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Deposito", Divisa = "EUR", TipoCuenta = TipoCuenta.PLAZO_FIJO, Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tMovimiento\t100\t100",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ex.Which.Message.Should().Contain("plazo fijo");
    }

    [Fact]
    public async Task RegistrarMovimientoPlazoFijoAsync_Should_Create_Signed_Extracto_And_Update_Balance()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Plazo", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Deposito", Divisa = "EUR", TipoCuenta = TipoCuenta.PLAZO_FIJO, Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Apertura",
            Monto = 1000m,
            Saldo = 1000m,
            FilaNumero = 1
        });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var alertas = new RecordingAlertaService();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db), alertas);

        var result = await service.RegistrarMovimientoPlazoFijoAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionPlazoFijoMovimientoRequest
            {
                CuentaId = cuenta.Id,
                TipoMovimiento = "EGRESO",
                Fecha = new DateOnly(2026, 4, 2),
                Monto = 150m,
                Concepto = "Retirada parcial"
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        result.Monto.Should().Be(-150m);
        result.SaldoAnterior.Should().Be(1000m);
        result.SaldoActual.Should().Be(850m);

        var imported = await db.Extractos.OrderBy(e => e.FilaNumero).LastAsync();
        imported.Monto.Should().Be(-150m);
        imported.Saldo.Should().Be(850m);
        imported.FilaNumero.Should().Be(2);
        imported.Concepto.Should().Be("Retirada parcial");
        alertas.EvaluatedCuentaIds.Should().Equal(cuenta.Id);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Normalize_Ingreso_Egreso_Columns_To_Signed_Monto()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tCobro cliente\t1000,50\t\t5000,50",
                "02/04/2026\tPago proveedor\t\t250,25\t4750,25"
            ]),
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
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);

        var extractos = await db.Extractos
            .OrderByDescending(e => e.FilaNumero)
            .ToListAsync();

        extractos.Select(e => e.Monto).Should().Equal(1000.50m, -250.25m);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Accept_BbvaMx_Signed_Egreso_Column()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta BBVA MX", Divisa = "MXN", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "18/03/2026\tSPEI RECIBIDO\t\t3,150.00\t10,684.25",
                "14/03/2026\tDLO*SPOTIFY\t-74.00\t\t7,534.25",
                "06/03/2026\tDLO*SPOTIFY\t-74.00\t\t7,608.25"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                TipoMonto = "dos_columnas",
                Fecha = 0,
                Concepto = 1,
                Egreso = 2,
                Ingreso = 3,
                Saldo = 4
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(3);

        var extractos = await db.Extractos
            .OrderByDescending(e => e.FilaNumero)
            .ToListAsync();

        extractos.Select(e => e.Monto).Should().Equal(3150.00m, -74.00m, -74.00m);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Ambiguous_Ingreso_Egreso_Rows()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tAmbigua\t100\t50\t5000",
                "02/04/2026\tVacia\t\t\t5000"
            ]),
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
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(0);
        result.Filas[0].Errores.Should().Contain("La fila tiene ingreso y egreso a la vez");
        result.Filas[1].Errores.Should().Contain("La fila no tiene importe");
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Use_Ingreso_Egreso_And_Validate_Monto_When_Three_Columns_Are_Mapped()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tCobro cliente\t1000,50\t\t1000,50\t5000,50",
                "02/04/2026\tPago proveedor\t\t250,25\t250,25\t4750,25"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                TipoMonto = "tres_columnas",
                Fecha = 0,
                Concepto = 1,
                Ingreso = 2,
                Egreso = 3,
                Monto = 4,
                Saldo = 5
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);

        var extractos = await db.Extractos
            .OrderByDescending(e => e.FilaNumero)
            .ToListAsync();

        extractos.Select(e => e.Monto).Should().Equal(1000.50m, -250.25m);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Three_Column_Rows_When_Monto_Does_Not_Match_Ingreso_Egreso()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tCobro raro\t100\t\t99\t5000",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                TipoMonto = "tres_columnas",
                Fecha = 0,
                Concepto = 1,
                Ingreso = 2,
                Egreso = 3,
                Monto = 4,
                Saldo = 5
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(0);
        result.Filas[0].Errores.Should().Contain("Monto no coincide con ingreso/egreso");
    }

    [Theory]
    [InlineData("1.234,56 \u20AC", 1234.56)]
    [InlineData("\u20AC1,234.56", 1234.56)]
    [InlineData("1.234,56\u20AC", 1234.56)]
    [InlineData("1234,56", 1234.56)]
    [InlineData("-1.234,56", -1234.56)]
    [InlineData("1 234,56", 1234.56)]
    [InlineData("1.234", 1234)]
    [InlineData("1,234", 1234)]
    [InlineData("(1.234,56)", -1234.56)]
    public async Task ConfirmarAsync_Should_Parse_Euro_Symbol_Formats(string raw, decimal expected)
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = $"01/04/2026\tMovimiento\t{raw}\t{raw}",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(1);
        var extracto = await db.Extractos.SingleAsync();
        extracto.Monto.Should().Be(expected);
        extracto.Saldo.Should().Be(expected);
    }

    [Fact]
    public async Task ValidarAsync_Should_Parse_Thousands_Separators_Without_Treating_Them_As_Decimals()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026;Cobro ES;1.234;5.678",
                "2026-04-02;Cobro US;1,234;6,789"
            ]),
            Separador = "semicolon",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);

        var extractos = await db.Extractos
            .OrderByDescending(e => e.FilaNumero)
            .ToListAsync();

        extractos.Should().HaveCount(2);
        extractos[0].Monto.Should().Be(1234m);
        extractos[0].Saldo.Should().Be(5678m);
        extractos[1].Monto.Should().Be(1234m);
        extractos[1].Saldo.Should().Be(6789m);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Duplicate_Mapping_Indexes_And_Extra_Names()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var duplicateIndexRequest = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tVenta\t10\t20",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 0,
                Monto = 2,
                Saldo = 3
            }
        };

        var duplicateExtraNameRequest = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tVenta\t10\t20\tA\tB",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest { Nombre = "referencia", Indice = 4 },
                    new MapeoColumnaExtraRequest { Nombre = "Referencia", Indice = 5 }
                ]
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var duplicateIndexAction = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), duplicateIndexRequest, CancellationToken.None);
        var duplicateExtraNameAction = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), duplicateExtraNameRequest, CancellationToken.None);

        await duplicateIndexAction.Should().ThrowAsync<ImportacionException>()
            .Where(ex => ex.StatusCode == StatusCodes.Status400BadRequest && ex.Message.Contains("Índice de columna duplicado"));

        await duplicateExtraNameAction.Should().ThrowAsync<ImportacionException>()
            .Where(ex => ex.StatusCode == StatusCodes.Status400BadRequest && ex.Message.Contains("Clave de columna extra duplicada"));
    }

    [Fact]
    public async Task ValidarAsync_Should_Return_Specific_Messages_For_Empty_And_NonNumeric_Values()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta\tabc\t",
                "\tVenta\t10\txyz"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasError.Should().Be(2);
        result.Filas[0].Errores.Should().Contain("Monto no numerico");
        result.Filas[0].Errores.Should().Contain("Saldo vacío");
        result.Filas[1].Errores.Should().Contain("Fecha vacía");
        result.Filas[1].Errores.Should().Contain("Saldo no numerico");
    }

    [Fact]
    public async Task ValidarAsync_Should_Allow_Concept_Rows_With_Missing_Amount_Date_And_Balance_As_Warnings()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "22/04/2026\tMovimiento completo\t100\t500",
                "\tEGARARECYCLING\t\t"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(2);
        result.FilasError.Should().Be(0);
        result.Filas[1].Valida.Should().BeTrue();
        result.Filas[1].Datos["fecha"].Should().Be("22/04/2026");
        result.Filas[1].Datos["monto"].Should().Be("0");
        result.Filas[1].Datos["saldo"].Should().Be("500");
        result.Filas[1].Advertencias.Should().BeEquivalentTo([
            "Monto vacio; se importara como 0.",
            "Fecha vacia; se usara la fecha anterior (22/04/2026).",
            "Saldo vacio; se usara el saldo anterior (500)."
        ]);
    }

    [Fact]
    public async Task ValidarAsync_Should_Allow_Concept_Rows_With_Missing_Amount_And_Date_When_Balance_Is_Present()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "07/04/2026\tREMESA RECIBOS\t3180,00\t54018,20",
                "\tOlivares Palomares, Sergio\t\t815,00"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(2);
        result.FilasError.Should().Be(0);
        result.Filas[1].Valida.Should().BeTrue();
        result.Filas[1].Datos["fecha"].Should().Be("07/04/2026");
        result.Filas[1].Datos["monto"].Should().Be("0");
        result.Filas[1].Datos["saldo"].Should().Be("815,00");
        result.Filas[1].Advertencias.Should().BeEquivalentTo([
            "Monto vacio; se importara como 0.",
            "Fecha vacia; se usara la fecha anterior (07/04/2026)."
        ]);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Import_Concept_Rows_With_Warning_Fallbacks()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "22/04/2026\tMovimiento completo\t100\t500",
                "\tEGARARECYCLING\t\t"
            ]),
            Separador = "tab",
            FilasAImportar = [1, 2],
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);
        result.FilasConError.Should().Be(0);

        var imported = await db.Extractos.OrderByDescending(e => e.FilaNumero).ToListAsync();
        imported[1].Fecha.Should().Be(new DateOnly(2026, 4, 22));
        imported[1].Concepto.Should().Be("EGARARECYCLING");
        imported[1].Monto.Should().Be(0m);
        imported[1].Saldo.Should().Be(500m);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Import_Concept_Rows_With_Provided_Balance_And_Missing_Amount_Date()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "07/04/2026\tREMESA RECIBOS\t3180,00\t54018,20",
                "\tOlivares Palomares, Sergio\t\t815,00"
            ]),
            Separador = "tab",
            FilasAImportar = [1, 2],
            Mapeo = DefaultMapeo()
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);
        result.FilasConError.Should().Be(0);

        var imported = await db.Extractos.OrderByDescending(e => e.FilaNumero).ToListAsync();
        imported[1].Fecha.Should().Be(new DateOnly(2026, 4, 7));
        imported[1].Concepto.Should().Be("Olivares Palomares, Sergio");
        imported[1].Monto.Should().Be(0m);
        imported[1].Saldo.Should().Be(815m);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Import_Only_Selected_Valid_Rows_And_Audit_The_Batch()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta 1\t1200,50\t3000,25\tREF-001",
                "99/99/2026\tFila rota\t10\t3010,25\tREF-002",
                "2026-04-03\tVenta 3\t15\t3025,25\tREF-003"
            ]),
            Separador = "tab",
            FilasAImportar = [1, 3],
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest
                    {
                        Nombre = "referencia",
                        Indice = 4
                    }
                ]
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var httpContext = new DefaultHttpContext();

        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            httpContext,
            CancellationToken.None);

        result.FilasProcesadas.Should().Be(3);
        result.FilasImportadas.Should().Be(2);
        result.FilasConError.Should().Be(1);

        var extractos = await db.Extractos
            .OrderBy(e => e.FilaNumero)
            .ToListAsync();

        extractos.Should().HaveCount(2);
        extractos.Select(e => e.FilaNumero).Should().Equal(1, 2);

        var extras = await db.ExtractosColumnasExtra
            .OrderBy(e => e.NombreColumna)
            .ToListAsync();

        extras.Should().HaveCount(2);
        extras.Should().OnlyContain(extra => extra.NombreColumna == "referencia");

        var auditRows = await db.Auditorias
            .Where(a => a.EntidadId == cuenta.Id && a.TipoAccion == "importacion_confirmada")
            .ToListAsync();

        auditRows.Should().HaveCount(1);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Be_Idempotent_When_Reimporting_The_Same_File()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta 1\t1200,50\t3000,25",
                "02/04/2026\tPago proveedor\t-200,25\t2800,00"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(2);
        first.FilasDuplicadas.Should().Be(0);
        second.FilasImportadas.Should().Be(0);
        second.FilasDuplicadas.Should().Be(2);

        var extractos = await db.Extractos.OrderBy(e => e.ImportacionFilaOrigen).ToListAsync();
        extractos.Should().HaveCount(2);
        extractos.Should().OnlyContain(e => e.ImportacionFingerprint != null);
        extractos.Should().OnlyContain(e => e.ImportacionLoteHash != null);
        extractos.Select(e => e.ImportacionFilaOrigen).Should().Equal(1, 2);
        extractos.Select(e => e.FechaImportacion).Should().OnlyContain(x => x.HasValue);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Import_Only_New_Rows_When_Reimporting_A_Partial_Selection()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta 1\t100\t100",
                "02/04/2026\tVenta 2\t200\t300",
                "03/04/2026\tVenta 3\t300\t600"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo(),
            FilasAImportar = [1, 3]
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        request.FilasAImportar = [1, 2, 3];
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(2);
        second.FilasImportadas.Should().Be(1);
        second.FilasDuplicadas.Should().Be(2);

        var extractos = await db.Extractos.OrderBy(e => e.ImportacionFilaOrigen).ToListAsync();
        extractos.Should().HaveCount(3);
        extractos.Select(e => e.ImportacionFilaOrigen).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Preserve_Repeated_Rows_But_Not_Duplicate_Them_On_Reimport()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tComision repetida\t-1,20\t998,80",
                "01/04/2026\tComision repetida\t-1,20\t998,80"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(2);
        second.FilasImportadas.Should().Be(0);
        second.FilasDuplicadas.Should().Be(2);

        var extractos = await db.Extractos.OrderBy(e => e.ImportacionFilaOrigen).ToListAsync();
        extractos.Should().HaveCount(2);
        extractos.Select(e => e.ImportacionFilaOrigen).Should().Equal(1, 2);
        extractos.Select(e => e.ImportacionFingerprint).Should().OnlyHaveUniqueItems();
    }

    // H6 (Fase 5 del plan de duplicados): el contador de ocurrencia de la
    // huella se calcula sobre TODAS las filas validas del fichero, no sobre
    // las seleccionadas. Si no, al confirmar despues el fichero completo la
    // primera fila repetida se confunde con la que ya se habia guardado.
    [Fact]
    public async Task ConfirmarAsync_Should_Not_Change_The_Occurrence_When_Only_One_Repeated_Row_Is_Selected()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tComision repetida\t-1,20\t998,80",
                "01/04/2026\tComision repetida\t-1,20\t998,80"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo(),
            // Solo la segunda de las dos filas identicas.
            FilasAImportar = [2]
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);
        first.FilasImportadas.Should().Be(1);

        var firstExtracto = await db.Extractos.SingleAsync();

        // Ahora se confirma el fichero completo: la fila 1 (A) entra y la fila 2
        // (A') ya esta, asi que no se vuelve a guardar.
        request.FilasAImportar = null;
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        second.FilasImportadas.Should().Be(1);
        second.FilasDuplicadas.Should().Be(1);

        var extractos = await db.Extractos.OrderBy(e => e.ImportacionFilaOrigen).ToListAsync();
        extractos.Should().HaveCount(2);
        extractos.Select(e => e.ImportacionFilaOrigen).Should().Equal(1, 2);
        extractos.Select(e => e.Id).Should().Contain(firstExtracto.Id);
        extractos.Select(e => e.ImportacionFingerprint).Should().OnlyHaveUniqueItems();
    }

    // H4 (Fase 3 del plan de duplicados): los duplicados se ven al validar.
    [Fact]
    public async Task ValidarAsync_Should_Return_The_Indices_Of_The_Rows_Already_Imported()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "03/04/2026\tVenta 3\t300\t600",
                "02/04/2026\tVenta 2\t200\t300",
                "01/04/2026\tVenta 1\t100\t100"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);
        confirmacion.FilasImportadas.Should().Be(3);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = request.RawData,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        // Las tres filas del fichero ya estan en la cuenta.
        validacion.IndicesDuplicados.Should().BeEquivalentTo([1, 2, 3]);
        validacion.Advertencias.Should().ContainSingle()
            .Which.Should().Be("3 filas ya estan en la cuenta y se omitiran al importar.");
    }

    [Fact]
    public async Task ValidarAsync_Should_Return_The_Indices_Of_The_Rows_Already_Imported_In_A_Previous_Import()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "02/04/2026\tVenta 2\t200\t300",
                "01/04/2026\tVenta 1\t100\t100"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var primera = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);
        // La cuenta esta vacia: no hay duplicados.
        primera.IndicesDuplicados.Should().BeEmpty();
        primera.Advertencias.Should().BeEmpty();

        var confirmacion = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionConfirmarRequest
            {
                CuentaId = cuentaId,
                RawData = request.RawData,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);
        confirmacion.FilasImportadas.Should().Be(2);

        // El mismo fichero, validado otra vez: todas las filas estan repetidas.
        var segunda = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);
        segunda.IndicesDuplicados.Should().BeEquivalentTo([1, 2]);
        segunda.Advertencias.Should().ContainSingle()
            .Which.Should().Be("2 filas ya estan en la cuenta y se omitiran al importar.");
    }

    // H2 (Fase 4 del plan de duplicados): las lineas sin huella (creadas a
    // mano o importadas antes de la migracion) no se detectan por huella, asi
    // que se comparan por contenido contra las lineas de la cuenta que
    // tampoco tienen huella (D3: sin backfill).
    [Fact]
    public async Task ConfirmarAsync_Should_Not_Import_A_Row_That_Matches_A_Manual_Line_Without_Fingerprint()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        var manual = new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Venta 1",
            Monto = 1200.50m,
            Saldo = 3000.25m,
            FilaNumero = 1
        };
        db.Extractos.Add(manual);
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        // Orden del banco: la linea mas reciente va arriba.
        var rawData = string.Join('\n', [
            "02/04/2026\tPago proveedor\t-200,25\t2800,00",
            "01/04/2026\tVenta 1\t1200,50\t3000,25"
        ]);

        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                RawData = rawData,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.IndicesDuplicados.Should().BeEquivalentTo([2]);
        validacion.Advertencias.Should().ContainSingle()
            .Which.Should().Be("1 filas ya estan en la cuenta y se omitiran al importar.");

        var confirmacion = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionConfirmarRequest
            {
                CuentaId = cuentaId,
                RawData = rawData,
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(1);
        confirmacion.FilasDuplicadas.Should().Be(1);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(2);
        // La linea manual conserva la huella nula: no se le rellena.
        extractos.Single(e => e.Id == manual.Id).ImportacionFingerprint.Should().BeNull();
        // La fila del fichero que coincidia con ella no se inserta.
        extractos.Single(e => e.ImportacionFingerprint != null).ImportacionFilaOrigen.Should().Be(1);
    }

    // Revision post-plan: la columna es numeric(18,4). Un fichero con mas de 4
    // decimales debe casar con la linea manual guardada con 4.
    [Fact]
    public async Task ValidarAsync_Should_Match_A_Manual_Line_When_The_File_Has_More_Than_Four_Decimals()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Venta 1",
            Monto = 1200.1234m,
            Saldo = 3000.5678m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var validacion = await service.ValidarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionValidarRequest
            {
                CuentaId = cuentaId,
                // Con punto: TryParseDecimalSmart solo admite de 1 a 4
                // decimales tras una coma unica.
                RawData = "01/04/2026\tVenta 1\t1200.12341\t3000.56779",
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            CancellationToken.None);

        validacion.IndicesDuplicados.Should().BeEquivalentTo([1]);
    }

    // H2 (Fase 4): el saldo forma parte de la clave de contenido. Una linea
    // tecleada a mano puede tener otro saldo que el del banco: en ese caso no
    // es duplicado y la fila si se importa (plan, 5.2).
    [Fact]
    public async Task ConfirmarAsync_Should_Import_A_Row_When_The_Manual_Line_Has_A_Different_Balance()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Venta 1",
            Monto = 1200.50m,
            Saldo = 9999.99m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "02/04/2026\tPago proveedor\t-200,25\t2800,00",
                "01/04/2026\tVenta 1\t1200,50\t3000,25"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(2);
        confirmacion.FilasDuplicadas.Should().Be(0);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(3);
    }

    // H2 (Fase 4): las ocurrencias se consumen de una en una. Con una sola
    // linea sin huella en la cuenta y dos filas identicas en el fichero, solo
    // la primera del fichero es duplicada y la segunda se importa.
    [Fact]
    public async Task ConfirmarAsync_Should_Import_Only_One_Row_When_A_Manual_Line_Matches_Two_Repeated_Rows()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Comision repetida",
            Monto = -1.20m,
            Saldo = 998.80m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tComision repetida\t-1,20\t998,80",
                "01/04/2026\tComision repetida\t-1,20\t998,80"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(1);
        confirmacion.FilasDuplicadas.Should().Be(1);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(2);
        // La primera fila del fichero es la que consume la linea de la cuenta.
        extractos.Single(e => e.ImportacionFingerprint != null).ImportacionFilaOrigen.Should().Be(2);
    }

    // H2 (Fase 4): una linea sin huella en la papelera no cuenta (filtro
    // global de soft delete): la fila del fichero se importa.
    [Fact]
    public async Task ConfirmarAsync_Should_Import_A_Row_When_The_Manual_Line_Is_SoftDeleted()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Venta 1",
            Monto = 1200.50m,
            Saldo = 3000.25m,
            FilaNumero = 1,
            DeletedAt = DateTime.UtcNow,
            DeletedById = userId
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "02/04/2026\tPago proveedor\t-200,25\t2800,00",
                "01/04/2026\tVenta 1\t1200,50\t3000,25"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(2);
        confirmacion.FilasDuplicadas.Should().Be(0);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(2);
    }

    // -----------------------------------------------------------------------
    // H5 (Fase 6 del plan de duplicados): normalizacion v3 del concepto.
    // -----------------------------------------------------------------------

    // T6.1: el banco escribe el mismo movimiento con otro formato (mayusculas
    // y acentos). Con la v3 es la misma linea y no se duplica.
    [Fact]
    public async Task ConfirmarAsync_Should_Detect_As_Duplicate_A_Row_Whose_Concept_Changes_Case_And_Accents()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var firstRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tComisión mantenimiento\t-100\t900",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };
        var secondRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tCOMISION  MANTENIMIENTO\t-100\t900",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), firstRequest, new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), secondRequest, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(1);
        first.FilasDuplicadas.Should().Be(0);
        second.FilasImportadas.Should().Be(0, "las mayusculas, los acentos y los espacios repetidos no son otro movimiento");
        second.FilasDuplicadas.Should().Be(1);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(1);
    }

    // T6.2: la linea ya estaba guardada con la huella v2 (la historica). Con la
    // doble comparacion v2/v3 sigue reconociendose como duplicada. La huella
    // v2 se calcula aqui a mano con el algoritmo antiguo.
    [Fact]
    public async Task ConfirmarAsync_Should_Detect_As_Duplicate_A_Row_Stored_With_The_Legacy_V2_Fingerprint()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = new DateOnly(2026, 4, 1),
            Concepto = "Comisión mantenimiento",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 1,
            ImportacionFingerprint = CalcularHuellaLegacyV2(cuentaId, "2026-04-01", "-100", "900", "Comisión mantenimiento")
        });
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tComisión mantenimiento\t-100\t900",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(0, "la huella v2 guardada sigue valiendo durante la transicion");
        confirmacion.FilasDuplicadas.Should().Be(1);

        var extractos = await db.Extractos.ToListAsync();
        extractos.Should().HaveCount(1);
    }

    // Las huellas nuevas se insertan con la v3 (prefijo "v3|") y no con la v2.
    // El prefijo no se ve en el hash guardado, asi que se recalcula aqui con el
    // algoritmo v3 para comparar.
    [Fact]
    public async Task ConfirmarAsync_Should_Store_The_New_Fingerprints_With_The_V3_Version()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tVenta 1\t1200,50\t3000,25",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(1);

        var extracto = await db.Extractos.SingleAsync();
        extracto.ImportacionFingerprint.Should().Be(
            CalcularHuellaV3(cuentaId, "2026-04-01", "1200.5", "3000.25", "VENTA 1"));
        extracto.ImportacionFingerprint.Should().NotBe(
            CalcularHuellaLegacyV2(cuentaId, "2026-04-01", "1200.5", "3000.25", "Venta 1"));
    }

    // R2: con un fichero por encima del bloque de consulta (1.000) las listas
    // que van a un Contains se trocean. El resultado tiene que ser el mismo
    // que con una sola consulta: todas las filas repetidas se detectan.
    [Fact]
    public async Task ConfirmarAsync_Should_Detect_All_The_Duplicates_When_The_File_Exceeds_The_Query_Block_Size()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var rawData = BuildRawDataConFechasDistintas(1_200);

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), RequestDeImportacion(cuentaId, rawData), new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), RequestDeImportacion(cuentaId, rawData), new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(1_200);
        second.FilasImportadas.Should().Be(0);
        second.FilasDuplicadas.Should().Be(1_200);

        (await db.Extractos.CountAsync()).Should().Be(1_200);
    }

    // R2: la comparacion por contenido tambien trocea la lista de fechas. Con
    // mas de 1.000 fechas distintas, las lineas sin huella de la cuenta se
    // siguen detectando en todos los bloques.
    [Fact]
    public async Task ConfirmarAsync_Should_Detect_The_Duplicates_By_Content_When_The_Dates_Exceed_The_Query_Block_Size()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var rawData = BuildRawDataConFechasDistintas(1_200);

        // 1.200 lineas escritas a mano (sin huella) con las mismas fechas,
        // importes y saldos que las del fichero.
        var manuales = new List<Extracto>();
        for (var i = 0; i < 1_200; i++)
        {
            manuales.Add(new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = FechaDeFila(i),
                Concepto = $"Movimiento {i}",
                Monto = 100m,
                Saldo = 900m,
                FilaNumero = i + 1
            });
        }

        db.Extractos.AddRange(manuales);
        await db.SaveChangesAsync();

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var confirmacion = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), RequestDeImportacion(cuentaId, rawData), new DefaultHttpContext(), CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(0, "las lineas sin huella se comparan por contenido aunque el fichero sea enorme");
        confirmacion.FilasDuplicadas.Should().Be(1_200);

        (await db.Extractos.CountAsync()).Should().Be(1_200);
    }

    private static ImportacionConfirmarRequest RequestDeImportacion(Guid cuentaId, string rawData) =>
        new()
        {
            CuentaId = cuentaId,
            RawData = rawData,
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

    /// <summary>Fichero con una fecha distinta por fila, para forzar el troceado.</summary>
    private static string BuildRawDataConFechasDistintas(int filas)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < filas; i++)
        {
            sb.Append(FechaDeFila(i).ToString("dd/MM/yyyy"))
              .Append('\t')
              .Append("Movimiento ")
              .Append(i)
              .Append("\t100\t900\n");
        }

        return sb.ToString();
    }

    private static DateOnly FechaDeFila(int indice) => new DateOnly(2026, 1, 1).AddDays(indice);

    /// <summary>
    /// Huella v3 tal y como la calcula el servicio: concepto en mayusculas y
    /// sin diacriticos, prefijo "v3|" y contenido con prefijo "content-v1|".
    /// </summary>
    private static string CalcularHuellaV3(Guid cuentaId, string fecha, string monto, string saldo, string conceptoNormalizado)
    {
        var contenido = $"content-v1|{cuentaId:N}|{fecha}|{monto}|{saldo}|{conceptoNormalizado}";
        return Sha256Hex($"v3|{cuentaId:N}|{Sha256Hex(contenido)}|1");
    }

    /// <summary>
    /// Huella v2 (la historica) tal y como se calculaba antes de la Fase 6:
    /// concepto solo con espacios colapsados, prefijo "v2|".
    /// </summary>
    private static string CalcularHuellaLegacyV2(Guid cuentaId, string fecha, string monto, string saldo, string concepto) =>
        Sha256Hex($"v2|{cuentaId:N}|{Sha256Hex($"content-v1|{cuentaId:N}|{fecha}|{monto}|{saldo}|{concepto}")}|1");

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    [Fact]
    public async Task ConfirmarAsync_Should_Deduplicate_Reimport_When_Source_Row_Indices_Shift()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var firstRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "01/04/2026\tVenta 1\t1200,50\t3000,25",
                "02/04/2026\tPago proveedor\t-200,25\t2800,00"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };
        var shiftedRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', [
                "Fecha\tConcepto\tMonto\tSaldo",
                "01/04/2026\tVenta 1\t1200,50\t3000,25",
                "02/04/2026\tPago proveedor\t-200,25\t2800,00"
            ]),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), firstRequest, new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), shiftedRequest, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(2);
        second.FilasImportadas.Should().Be(0);
        second.FilasDuplicadas.Should().Be(2);
        second.FilasConError.Should().Be(1);

        var extractos = await db.Extractos.OrderBy(e => e.FilaNumero).ToListAsync();
        extractos.Should().HaveCount(2);
        extractos.Select(e => e.ImportacionFingerprint).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Deduplicate_When_Only_Extra_Columns_Change()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var alertas = new RecordingAlertaService();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db), alertas);
        var map = DefaultMapeo();
        map.ColumnasExtra = [new MapeoColumnaExtraRequest { Nombre = "referencia", Indice = 4 }];
        var firstRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tVenta 1\t1200,50\t3000,25\tA-1",
            Separador = "tab",
            Mapeo = map
        };
        var changedExtraRequest = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tVenta 1\t1200,50\t3000,25\tA-1-corregida",
            Separador = "tab",
            Mapeo = map
        };

        var first = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), firstRequest, new DefaultHttpContext(), CancellationToken.None);
        var second = await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), changedExtraRequest, new DefaultHttpContext(), CancellationToken.None);

        first.FilasImportadas.Should().Be(1);
        second.FilasImportadas.Should().Be(0);
        second.FilasDuplicadas.Should().Be(1);
        (await db.Extractos.CountAsync()).Should().Be(1);
        alertas.EvaluatedCuentaIds.Should().Equal(cuentaId);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Evaluate_Saldo_Alert_After_Import()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var alertas = new RecordingAlertaService();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db), alertas);
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tVenta 1\t1200,50\t3000,25",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        await service.ConfirmarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, new DefaultHttpContext(), CancellationToken.None);

        alertas.EvaluatedCuentaIds.Should().Equal(cuentaId);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Preserve_Pasted_Order_When_Viewing_FilaNumero_Descending()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = string.Join('\n', [
                "2026-04-01\tLinea superior\t5\t100",
                "2026-04-03\tLinea inferior\t10\t110"
            ]),
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(2);

        var orderedByFila = await db.Extractos
            .OrderByDescending(e => e.FilaNumero)
            .ToListAsync();

        orderedByFila.Should().HaveCount(2);
        orderedByFila[0].Concepto.Should().Be("Linea superior");
        orderedByFila[0].FilaNumero.Should().Be(2);
        orderedByFila[1].Concepto.Should().Be("Linea inferior");
        orderedByFila[1].FilaNumero.Should().Be(1);
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Not_Reuse_FilaNumero_From_SoftDeleted_Rows()
    {
        await using var db = BuildDbContext();

        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Import", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Import", Divisa = "EUR", Activa = true };
        var deletedExtracto = new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = new DateOnly(2026, 3, 1),
            Concepto = "Eliminado",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 7,
            DeletedAt = DateTime.UtcNow
        };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.Extractos.Add(deletedExtracto);
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuenta.Id,
            TitularId = titular.Id,
            PuedeImportar = true,
            PuedeAprobarImportaciones = true
        });
        await db.SaveChangesAsync();

        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuenta.Id,
            RawData = "01/04/2026\tMovimiento nuevo\t20\t30",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3
            }
        };

        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(1);

        var imported = await db.Extractos
            .SingleAsync(e => e.DeletedAt == null);

        imported.FilaNumero.Should().Be(8);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_RawData_Over_Size_Limit()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = new string('x', (5 * 1024 * 1024) + 1),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_RawData_Over_Row_Limit()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var row = "01/04/2026\tMovimiento\t1\t1";
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = string.Join('\n', Enumerable.Repeat(row, 50_001)),
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [Fact]
    public async Task ValidarAsync_Should_Reject_Too_Many_Extra_Columns()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tMovimiento\t1\t1",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra = Enumerable.Range(0, 65)
                    .Select(i => new MapeoColumnaExtraRequest { Nombre = $"Extra{i}", Indice = i + 4 })
                    .ToList()
            }
        };

        var act = () => service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ex.Which.Message.Should().Contain("64");
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Not_Persist_Blank_Extra_Column_Values()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tMovimiento\t1\t1\tREF-1\t",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest { Nombre = "Referencia", Indice = 4 },
                    new MapeoColumnaExtraRequest { Nombre = "Vacia", Indice = 5 }
                ]
            }
        };

        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(1);
        var extra = await db.ExtractosColumnasExtra.SingleAsync();
        extra.NombreColumna.Should().Be("Referencia");
        extra.Valor.Should().Be("REF-1");
    }

    [Fact]
    public async Task ValidarAsync_Should_Allow_Missing_Trailing_Extra_Columns_As_Blank()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tMovimiento\t1\t1",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest { Nombre = "Referencia opcional", Indice = 4 }
                ]
            }
        };

        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.FilasOk.Should().Be(1);
        result.FilasError.Should().Be(0);
        result.Filas[0].Datos["extra:Referencia opcional"].Should().BeNull();
    }

    [Fact]
    public async Task ConfirmarAsync_Should_Import_When_Trailing_Extra_Columns_Are_Missing()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var request = new ImportacionConfirmarRequest
        {
            CuentaId = cuentaId,
            RawData = "01/04/2026\tMovimiento\t1\t1",
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0,
                Concepto = 1,
                Monto = 2,
                Saldo = 3,
                ColumnasExtra =
                [
                    new MapeoColumnaExtraRequest { Nombre = "Referencia opcional", Indice = 4 }
                ]
            }
        };

        var result = await service.ConfirmarAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            request,
            new DefaultHttpContext(),
            CancellationToken.None);

        result.FilasImportadas.Should().Be(1);
        (await db.Extractos.ToListAsync()).Should().HaveCount(1);
        (await db.ExtractosColumnasExtra.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CrearLoteAsync_Should_Not_Select_Warning_Rows_By_Default_And_Require_OptIn()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "22/04/2026\tMovimiento completo\t100\t500",
                    "\tEGARARECYCLING\t\t"
                ]),
                Separador = "tab",
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        lote.Lote.FilasValidas.Should().Be(2);
        lote.Lote.FilasAdvertencia.Should().Be(1);

        // La fila con advertencias llega marcada como tal en el detalle del
        // lote; la confirmacion sigue exigiendo el opt-in explicito.
        var filas = lote.Validacion.Filas;
        filas.Should().HaveCount(2);
        filas[1].Advertencias.Should().NotBeEmpty();

        var act = () => service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest
            {
                FilasAImportar = [1, 2],
                AceptaAdvertencias = false
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ex.Which.Message.Should().Contain("acepta_advertencias");
    }

    [Fact]
    public async Task ConfirmarLoteAsync_And_RevertirLoteAsync_Should_Link_And_SoftDelete_Imported_Extractos()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db, puedeEliminarLineas: true);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "01/04/2026\tIngreso cliente\t100\t100",
                    "02/04/2026\tPago proveedor\t-25\t75"
                ]),
                Separador = "tab",
                TipoOrigen = "ARCHIVO",
                NombreArchivo = "banco.tsv",
                TamanioBytes = 4096,
                Mapeo = DefaultMapeo()
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        lote.Lote.TipoOrigen.Should().Be("ARCHIVO");
        lote.Lote.NombreArchivo.Should().Be("banco.tsv");
        lote.Lote.TamanioBytes.Should().Be(4096);

        var confirmacion = await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(2);
        var imported = await db.Extractos.IgnoreQueryFilters().Where(x => x.ImportacionLoteId == lote.Lote.Id).ToListAsync();
        imported.Should().HaveCount(2);
        imported.Should().OnlyContain(x => x.ImportacionLoteHash == lote.Lote.LoteHash);

        var revertido = await service.RevertirLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteRevertirRequest { Motivo = "test" },
            new DefaultHttpContext(),
            CancellationToken.None);

        revertido.Estado.Should().Be("revertido");
        var softDeleted = await db.Extractos.IgnoreQueryFilters().Where(x => x.ImportacionLoteId == lote.Lote.Id).ToListAsync();
        softDeleted.Should().OnlyContain(x => x.DeletedAt != null && x.DeletedById == userId);
        var filas = await db.ImportacionLoteFilas.Where(x => x.LoteId == lote.Lote.Id && x.Estado == "revertida").ToListAsync();
        filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task ValidarAsync_Should_Strip_UTF8_BOM_From_First_Line()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var request = new ImportacionValidarRequest
        {
            CuentaId = cuentaId,
            RawData = "\uFEFF01/01/2026\tConcepto\t100,00\t100,00\n02/01/2026\tOtro\t200,00\t300,00",
            Separador = "tab",
            Mapeo = DefaultMapeo()
        };

        var result = await service.ValidarAsync(userId, RolUsuario.EMPLEADO.ToString(), request, CancellationToken.None);

        result.Filas.Should().HaveCount(2);
        result.Filas.Should().OnlyContain(f => f.Valida);
        result.Filas[0].Datos["fecha"].Should().Be("01/01/2026");
    }

    // -----------------------------------------------------------------------
    // H1 (Fase 2 del plan de duplicados): la funcion pura que detecta los
    // descuadres de saldo dentro del fichero. El banco exporta con la linea
    // mas reciente ARRIBA (indice menor), asi que para dos filas de
    // movimiento consecutivas i (arriba) e i+1 (abajo):
    //     saldo[i] == saldo[i+1] + monto[i]
    // -----------------------------------------------------------------------
    [Fact]
    public void DetectarDescuadresInternos_Should_Not_Report_Anything_When_The_Balance_Matches()
    {
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950m),
            FilaDescuadre(2, 100m, 1000m),
            FilaDescuadre(3, 50m, 900m)
        ]);

        descuadres.Should().BeEmpty();
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Report_The_Missing_Amount()
    {
        // Falta la fila del medio (+30): el saldo de la primera fila deberia
        // ser 970 - 50 = 920, pero dice 950.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950m),
            FilaDescuadre(2, 100m, 970m),
            FilaDescuadre(3, 50m, 870m)
        ]);

        descuadres.Should().ContainSingle();
        var descuadre = descuadres[0];
        descuadre.IndiceSuperior.Should().Be(1);
        descuadre.IndiceInferior.Should().Be(2);
        descuadre.SaldoEsperado.Should().Be(920m);
        descuadre.SaldoFichero.Should().Be(950m);
        descuadre.Diferencia.Should().Be(30m, "la diferencia es el importe que falta");
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Break_The_Chain_When_A_Row_Is_Invalid()
    {
        // La fila del medio es invalida: no se sabe su importe, asi que no se
        // compara el par que la cruza.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950m),
            FilaDescuadre(2, 100m, 1000m, valida: false),
            FilaDescuadre(3, 50m, 900m)
        ]);

        descuadres.Should().BeEmpty("una fila invalida rompe la cadena");
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Skip_Informative_Rows_And_Keep_The_Chain()
    {
        // La fila informativa no aporta importe: el saldo no cambia a su paso.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950m),
            FilaDescuadre(2, 0m, 0m, informativa: true),
            FilaDescuadre(3, 100m, 1000m)
        ]);

        descuadres.Should().BeEmpty();
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Skip_A_Row_Whose_Amount_Cannot_Be_Read()
    {
        // Una fila valida sin importe legible no es comparable: se salta y la
        // cadena sigue.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950m),
            FilaDescuadre(2, null, 950m),
            FilaDescuadre(3, 100m, 1000m)
        ]);

        descuadres.Should().BeEmpty();
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Ignore_Differences_Of_One_Thousandth()
    {
        // 950,001 frente a 1000,002 - 50 = 950,002: se diferencian en 0,001.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, -50m, 950.0010m),
            FilaDescuadre(2, 100m, 1000.0020m)
        ]);

        descuadres.Should().BeEmpty("es ruido de redondeo, no una linea que falta");
    }

    [Fact]
    public void DetectarDescuadresInternos_Should_Report_Every_Break_When_The_Signs_Are_Inverted()
    {
        // Los saldos son los correctos, pero los importes tienen el signo
        // cambiado: cada descuadre vale el doble del importe de la fila.
        var descuadres = ImportacionService.DetectarDescuadresInternos([
            FilaDescuadre(1, 50m, 950m),
            FilaDescuadre(2, -100m, 1000m),
            FilaDescuadre(3, -50m, 900m)
        ]);

        descuadres.Should().HaveCount(2);
        descuadres[0].Diferencia.Should().Be(-2m * 50m);
        descuadres[1].Diferencia.Should().Be(-2m * -100m);
    }

    private static (int Indice, bool Valida, IReadOnlyDictionary<string, string?> Datos, bool EsInformativa) FilaDescuadre(
        int indice,
        decimal? monto,
        decimal? saldo,
        bool valida = true,
        bool informativa = false)
    {
        var datos = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["monto"] = monto?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["saldo"] = saldo?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        if (informativa)
        {
            datos["_informativa"] = "1";
        }

        return (indice, valida, datos, informativa);
    }

    // V-03.04: preparar y confirmar son permisos independientes.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Importar_Y_Confirmar_Son_Permisos_Independientes(bool importar, bool aprobar)
    {
        await using var db = BuildDbContext();
        var (creadorId, cuentaId) = await SeedImportableCuentaAsync(db);
        var userId = Guid.NewGuid();
        db.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = userId, CuentaId = cuentaId, PuedeImportar = importar, PuedeAprobarImportaciones = aprobar });
        await db.SaveChangesAsync();
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var rol = RolUsuario.EMPLEADO.ToString();
        var http = new DefaultHttpContext();
        var crear = new ImportacionLoteCrearRequest { CuentaId = cuentaId, RawData = "22/04/2026\tMovimiento\t100\t500", Separador = "tab", Mapeo = DefaultMapeo() };
        var ajeno = await service.CrearLoteAsync(creadorId, rol, crear, http, CancellationToken.None);

        var contexto = (await service.GetContextoAsync(userId, rol, null, CancellationToken.None)).Cuentas.Single();
        contexto.PuedeImportar.Should().Be(importar);
        contexto.PuedeAprobarImportaciones.Should().Be(aprobar);

        // La bandeja solo ofrece lotes que el usuario puede confirmar.
        var pendientes = await service.ListarLotesPendientesAsync(userId, rol, null, 1, 20, CancellationToken.None);
        pendientes.Data.Select(x => x.Id).Should().Equal(aprobar ? [ajeno.Lote.Id] : []);

        var directo = async () => await service.ConfirmarAsync(userId, rol, new ImportacionConfirmarRequest { CuentaId = cuentaId, RawData = "23/04/2026\tDirecto\t100\t600", Separador = "tab", Mapeo = DefaultMapeo(), FilasAImportar = [1] }, http, CancellationToken.None);
        if (!(importar && aprobar))
        {
            (await directo.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        var preparar = async () => await service.CrearLoteAsync(userId, rol, crear, http, CancellationToken.None);
        if (importar)
        {
            await preparar.Should().NotThrowAsync();
        }
        else
        {
            (await preparar.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }

        var confirmar = async () => await service.ConfirmarLoteAsync(userId, rol, ajeno.Lote.Id, new ImportacionLoteConfirmarRequest { AceptaAdvertencias = true }, http, CancellationToken.None);
        if (aprobar)
        {
            (await confirmar()).FilasImportadas.Should().Be(1);
            (await service.ListarLotesPendientesAsync(userId, rol, null, 1, 20, CancellationToken.None)).Data
                .Should().NotContain(x => x.Id == ajeno.Lote.Id, "un lote confirmado ya no esta pendiente");
        }
        else
        {
            var error = (await confirmar.Should().ThrowAsync<ImportacionException>()).Which;
            error.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            error.Message.Should().Contain("confirmar importaciones");
            (await db.Extractos.CountAsync()).Should().Be(0);
        }
    }

    // V-03.04: descarta quien confirma o quien preparo el lote (si aun puede importar).
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, false)]
    public async Task DescartarLoteAsync_Exige_Confirmar_O_Ser_El_Autor(bool importar, bool aprobar, bool propio, bool permitido)
    {
        await using var db = BuildDbContext();
        var (autorId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));
        var rol = RolUsuario.EMPLEADO.ToString();
        var http = new DefaultHttpContext();
        var lote = (await service.CrearLoteAsync(autorId, rol, new ImportacionLoteCrearRequest { CuentaId = cuentaId, RawData = "22/04/2026\tMovimiento\t100\t500", Separador = "tab", Mapeo = DefaultMapeo() }, http, CancellationToken.None)).Lote;

        var userId = propio ? autorId : Guid.NewGuid();
        db.PermisosUsuario.RemoveRange(db.PermisosUsuario.Where(p => p.UsuarioId == userId));
        db.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = userId, CuentaId = cuentaId, PuedeVerCuentas = true, PuedeImportar = importar, PuedeAprobarImportaciones = aprobar });
        await db.SaveChangesAsync();
        // Servicio nuevo: sin el alcance de permisos en cache.
        service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var descartar = async () => await service.DescartarLoteAsync(userId, rol, lote.Id, http, CancellationToken.None);
        if (!permitido)
        {
            (await descartar.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            (await db.ImportacionLotes.SingleAsync()).Estado.Should().Be("validado");
            return;
        }

        (await descartar()).Estado.Should().Be("descartado");
        (await descartar.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        (await db.Auditorias.AnyAsync(a => a.TipoAccion == "importacion_lote_descartado" && a.EntidadId == lote.Id)).Should().BeTrue();

        // Un lote descartado sale de pendientes y ya no se puede confirmar.
        var admin = RolUsuario.ADMIN.ToString();
        (await service.ListarLotesPendientesAsync(Guid.NewGuid(), admin, null, 1, 20, CancellationToken.None)).Data.Should().BeEmpty();
        var confirmar = async () => await service.ConfirmarLoteAsync(Guid.NewGuid(), admin, lote.Id, new ImportacionLoteConfirmarRequest(), http, CancellationToken.None);
        (await confirmar.Should().ThrowAsync<ImportacionException>()).Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        (await db.Extractos.CountAsync()).Should().Be(0);
    }

    private static async Task<(Guid UserId, Guid CuentaId)> SeedImportableCuentaAsync(AppDbContext db, bool puedeEliminarLineas = false)
    {
        var userId = Guid.NewGuid();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Limites", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Limites", Divisa = "EUR", Activa = true };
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

    // -----------------------------------------------------------------------
    // V-02.06 (HIGH-1, bloqueante): cuando el lote se creo con una
    // divisa_esperada distinta de la divisa de la cuenta, el backend exige
    // `force_confirm_divisa_mismatch=true` en la peticion de confirmacion.
    // Las regresiones siguientes blindan ambos extremos del contrato.
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Reject_With_400_When_DivisaMismatch_Without_ForceConfirm()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // El lote se crea con USD pero la cuenta es EUR -> el backend
        // debe guardar divisa_mismatch=true en el resumen y exigir ack.
        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "22/04/2026\tMovimiento completo\t100\t500",
                ]),
                Separador = "tab",
                Mapeo = DefaultMapeo(),
                DivisaEsperada = "USD"
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        lote.Lote.DivisaMismatch.Should().BeTrue();
        lote.Lote.DivisaCuenta.Should().Be("EUR");
        lote.Lote.DivisaEsperada.Should().Be("USD");

        var act = () => service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest
            {
                FilasAImportar = [1],
                AceptaAdvertencias = false,
                ForceConfirmDivisaMismatch = false
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        ex.Which.Code.Should().Be("divisa_mismatch_requires_ack");
        ex.Which.Message.Should().Contain("divisa");
    }

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Accept_When_DivisaMismatch_With_ForceConfirm()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "22/04/2026\tMovimiento completo USD\t100\t500",
                ]),
                Separador = "tab",
                Mapeo = DefaultMapeo(),
                DivisaEsperada = "USD"
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        lote.Lote.DivisaMismatch.Should().BeTrue();

        var confirmacion = await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest
            {
                FilasAImportar = [1],
                AceptaAdvertencias = false,
                ForceConfirmDivisaMismatch = true
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(1);
        var loteRecargado = await db.ImportacionLotes.IgnoreQueryFilters().FirstAsync(x => x.Id == lote.Lote.Id);
        loteRecargado.Estado.Should().Be("confirmado");
    }

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Allow_When_DivisaEsperada_Matches_Cuenta_Without_ForceConfirm()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var service = new ImportacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        // Divisa esperada coincide con la cuenta -> NO debe bloquear.
        var lote = await service.CrearLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            new ImportacionLoteCrearRequest
            {
                CuentaId = cuentaId,
                RawData = string.Join('\n', [
                    "22/04/2026\tMovimiento EUR\t100\t500",
                ]),
                Separador = "tab",
                Mapeo = DefaultMapeo(),
                DivisaEsperada = "EUR"
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        lote.Lote.DivisaMismatch.Should().BeFalse();

        var confirmacion = await service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            lote.Lote.Id,
            new ImportacionLoteConfirmarRequest
            {
                FilasAImportar = [1],
                AceptaAdvertencias = false,
                ForceConfirmDivisaMismatch = false
            },
            new DefaultHttpContext(),
            CancellationToken.None);

        confirmacion.FilasImportadas.Should().Be(1);
    }

    // -----------------------------------------------------------------------
    // V-03.04: TruncarContenidoOriginal recontaba y copiaba la cadena entera
    // por cada caracter quitado (O(n^2)): con un fichero de 5 MB la peticion
    // se colgaba.
    // -----------------------------------------------------------------------

    [Fact]
    public void TruncarContenidoOriginal_Should_Return_Short_Content_Untouched()
    {
        ImportacionService.TruncarContenidoOriginal("01/04/2026\tVenta\t100\t100").Should()
            .Be("01/04/2026\tVenta\t100\t100");
    }

    [Fact]
    public void TruncarContenidoOriginal_Should_Truncate_A_5MB_Ascii_Input_Quickly()
    {
        AssertTruncadoValido(new string('a', 5 * 1024 * 1024));
    }

    [Fact]
    public void TruncarContenidoOriginal_Should_Truncate_A_5MB_Input_With_Accents_And_Emojis_Without_Leaving_Lone_Surrogates()
    {
        var fila = "Añadido 💰 pago\r\n";
        var raw = string.Concat(Enumerable.Repeat(fila, (5 * 1024 * 1024) / 20));

        AssertTruncadoValido(raw);
    }

    private static void AssertTruncadoValido(string raw)
    {
        var cronometro = System.Diagnostics.Stopwatch.StartNew();
        var resultado = ImportacionService.TruncarContenidoOriginal(raw);
        cronometro.Stop();

        cronometro.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(10),
            "el truncado no puede recorrer el fichero entero por cada caracter quitado");

        const string sufijo = "... [truncado a 2048 bytes; ver hash en Notas]";
        resultado.Should().EndWith(sufijo);

        var contenido = resultado[..^sufijo.Length];
        System.Text.Encoding.UTF8.GetByteCount(contenido).Should().BeLessThanOrEqualTo(2048);
        contenido.Should().NotBeEmpty();

        for (var i = 0; i < contenido.Length; i++)
        {
            var caracter = contenido[i];
            if (char.IsHighSurrogate(caracter))
            {
                (i + 1 < contenido.Length && char.IsLowSurrogate(contenido[i + 1])).Should()
                    .BeTrue("no puede quedar un subrogado alto suelto");
                i++;
            }
            else
            {
                char.IsLowSurrogate(caracter).Should().BeFalse("no puede quedar un subrogado bajo suelto");
            }
        }
    }

    // -----------------------------------------------------------------------
    // V-03.04: clasificacion de los fallos al confirmar un lote. Un error
    // interno de la base de datos ya no se responde como si el culpable fuera
    // el fichero del usuario (409 generico).
    // -----------------------------------------------------------------------

    [Fact]
    public void EsErrorDeBaseDeDatos_Should_Ignore_Unique_Violations()
    {
        var postgres = new PostgresException(
            "duplicate key value violates unique constraint",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.UniqueViolation);

        ImportacionService.EsErrorDeBaseDeDatos(new DbUpdateException("23505", postgres)).Should().BeFalse();
    }

    [Fact]
    public void EsErrorDeBaseDeDatos_Should_Detect_Internal_Postgres_And_Npgsql_Errors()
    {
        var postgres = new PostgresException("internal error", "FATAL", "FATAL", "XX000");

        ImportacionService.EsErrorDeBaseDeDatos(new DbUpdateException("fallo", postgres)).Should().BeTrue();
        ImportacionService.EsErrorDeBaseDeDatos(new NpgsqlException("sin conexion")).Should().BeTrue();
        ImportacionService.EsErrorDeBaseDeDatos(new InvalidOperationException("otra causa")).Should().BeFalse();
    }

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Not_Mark_The_Lote_As_Error_When_The_Request_Is_Cancelled()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var loteId = await CrearLoteDePruebaAsync(db, userId, cuentaId);

        using var cts = new CancellationTokenSource();
        var service = new ImportacionService(
            db,
            new ThrowingAuditService(new OperationCanceledException(cts.Token), cts),
            TestUserAccess.Create(db));

        var act = () => service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            loteId,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        // El lote se queda en su estado previo: se puede reconfirmar.
        var reloaded = await db.ImportacionLotes.AsNoTracking().FirstAsync(x => x.Id == loteId);
        reloaded.Estado.Should().Be("validado");
        reloaded.Notas.Should().NotContain("Confirmacion fallida");
    }

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Return_500_When_The_Failure_Is_A_Database_Error()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var loteId = await CrearLoteDePruebaAsync(db, userId, cuentaId);

        var postgres = new PostgresException("internal error", "FATAL", "FATAL", "XX000");
        var service = new ImportacionService(
            db,
            new ThrowingAuditService(new DbUpdateException("fallo", postgres)),
            TestUserAccess.Create(db));

        var act = () => service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            loteId,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        ex.Which.Code.Should().Be("importacion_error_base_datos");
        ex.Which.Message.Should().Contain("No se ha aplicado ningún cambio y tus filas no son la causa");

        var reloaded = await db.ImportacionLotes.AsNoTracking().FirstAsync(x => x.Id == loteId);
        reloaded.Estado.Should().Be("error");
    }

    [Fact]
    public async Task ConfirmarLoteAsync_Should_Keep_409_For_Any_Other_Failure()
    {
        await using var db = BuildDbContext();
        var (userId, cuentaId) = await SeedImportableCuentaAsync(db);
        var loteId = await CrearLoteDePruebaAsync(db, userId, cuentaId);

        var service = new ImportacionService(
            db,
            new ThrowingAuditService(new InvalidOperationException("fallo no relacionado con la base de datos")),
            TestUserAccess.Create(db));

        var act = () => service.ConfirmarLoteAsync(
            userId,
            RolUsuario.EMPLEADO.ToString(),
            loteId,
            new ImportacionLoteConfirmarRequest(),
            new DefaultHttpContext(),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ImportacionException>();
        ex.Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        ex.Which.Code.Should().BeNull();

        var reloaded = await db.ImportacionLotes.AsNoTracking().FirstAsync(x => x.Id == loteId);
        reloaded.Estado.Should().Be("error");
    }

    private static async Task<Guid> CrearLoteDePruebaAsync(AppDbContext db, Guid userId, Guid cuentaId)
    {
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

        return lote.Lote.Id;
    }

    /// <summary>
    /// Simula un fallo en mitad de la confirmacion. Si se le pasa un
    /// CancellationTokenSource, lo cancela antes de lanzar: es el caso de la
    /// peticion abortada.
    /// </summary>
    private sealed class ThrowingAuditService : IAuditService
    {
        private readonly Exception _exception;
        private readonly CancellationTokenSource? _cts;

        public ThrowingAuditService(Exception exception, CancellationTokenSource? cts = null)
        {
            _exception = exception;
            _cts = cts;
        }

        public Task LogAsync(Guid? usuarioId, string tipoAccion, string? entidadTipo, Guid? entidadId, HttpContext httpContext, string? detallesJson, CancellationToken cancellationToken)
        {
            _cts?.Cancel();
            throw _exception;
        }

        public Task LogAsync(Guid? usuarioId, string tipoAccion, string? entidadTipo, Guid? entidadId, string? ipAddress, string? detallesJson, CancellationToken cancellationToken)
        {
            _cts?.Cancel();
            throw _exception;
        }
    }

    private static MapeoColumnasRequest DefaultMapeo() =>
        new()
        {
            Fecha = 0,
            Concepto = 1,
            Monto = 2,
            Saldo = 3
        };

    private sealed class RecordingAlertaService : IAlertaService
    {
        public List<Guid> EvaluatedCuentaIds { get; } = [];

        public Task EvaluateSaldoPostAsync(Guid cuentaId, Guid? actorUserId, CancellationToken cancellationToken)
        {
            EvaluatedCuentaIds.Add(cuentaId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AlertaActivaItemResponse>> GetAlertasActivasAsync(UserAccessScope scope, Guid? paisId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AlertaActivaItemResponse>>([]);
    }
}
