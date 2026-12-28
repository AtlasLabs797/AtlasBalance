using FluentAssertions;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AtlasBalance.API.Tests;

public class AlertaServiceTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AppDbContext(options);
    }

    [Fact]
    public async Task EvaluateSaldoPostAsync_Should_Prioritize_AccountAlert_And_Update_LastAlert()
    {
        await using var db = BuildDbContext();

        var actorId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var globalAlertId = Guid.NewGuid();
        var cuentaAlertId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = actorId,
            Email = "actor@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Actor Test",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });

        db.UsuarioEmails.Add(new UsuarioEmail
        {
            Id = Guid.NewGuid(),
            UsuarioId = actorId,
            Email = "actor.extra@test.local"
        });

        db.Titulares.Add(new Titular
        {
            Id = titularId,
            Nombre = "Titular Uno",
            Tipo = TipoTitular.EMPRESA
        });

        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Operativa",
            Divisa = "EUR",
            Activa = true
        });

        db.AlertasSaldo.AddRange(
            new AlertaSaldo
            {
                Id = globalAlertId,
                CuentaId = null,
                SaldoMinimo = 100m,
                Activa = true,
                FechaCreacion = DateTime.UtcNow.AddMinutes(-10)
            },
            new AlertaSaldo
            {
                Id = cuentaAlertId,
                CuentaId = cuentaId,
                SaldoMinimo = 250m,
                Activa = true,
                FechaCreacion = DateTime.UtcNow.AddMinutes(-5)
            });

        db.AlertaDestinatarios.Add(new AlertaDestinatario
        {
            Id = Guid.NewGuid(),
            AlertaId = cuentaAlertId,
            UsuarioId = actorId
        });

        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow),
            Concepto = "Pago urgente",
            Monto = -20m,
            Saldo = 200m,
            FilaNumero = 1
        });

        await db.SaveChangesAsync();

        var emailService = new RecordingEmailService();
        var auditService = new RecordingAuditService();
        var sut = new AlertaService(db, emailService, auditService, NullLogger<AlertaService>.Instance);

        await sut.EvaluateSaldoPostAsync(cuentaId, actorId, CancellationToken.None);

        emailService.Messages.Should().ContainSingle();
        emailService.Messages[0].CuentaId.Should().Be(cuentaId);
        emailService.Messages[0].SaldoMinimo.Should().Be(250m);
        emailService.Messages[0].Recipients.Should().BeEquivalentTo(["actor@test.local", "actor.extra@test.local"]);

        var cuentaAlert = await db.AlertasSaldo.SingleAsync(x => x.Id == cuentaAlertId);
        var globalAlert = await db.AlertasSaldo.SingleAsync(x => x.Id == globalAlertId);

        cuentaAlert.FechaUltimaAlerta.Should().NotBeNull();
        globalAlert.FechaUltimaAlerta.Should().BeNull();

        auditService.Entries.Should().ContainSingle(x =>
            x.TipoAccion == AuditActions.AlertaSaldoDisparada &&
            x.EntidadId == cuentaAlertId &&
            x.UsuarioId == actorId);
    }

    [Fact]
    public async Task EvaluateSaldoPostAsync_Should_Not_Send_Duplicate_Inside_Configured_Cooldown()
    {
        await using var db = BuildDbContext();

        var actorId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var alertaId = Guid.NewGuid();
        var previousAlertDate = DateTime.UtcNow.AddHours(-2);

        db.Configuraciones.Add(new Configuracion
        {
            Clave = "alerta_saldo_cooldown_horas",
            Valor = "24",
            Tipo = "number",
            Descripcion = "Cooldown de saldo bajo"
        });
        db.Usuarios.Add(new Usuario
        {
            Id = actorId,
            Email = "actor@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Actor Test",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular
        {
            Id = titularId,
            Nombre = "Titular Uno",
            Tipo = TipoTitular.EMPRESA
        });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Operativa",
            Divisa = "EUR",
            Activa = true
        });
        db.AlertasSaldo.Add(new AlertaSaldo
        {
            Id = alertaId,
            CuentaId = cuentaId,
            SaldoMinimo = 250m,
            Activa = true,
            FechaCreacion = DateTime.UtcNow.AddDays(-1),
            FechaUltimaAlerta = previousAlertDate
        });
        db.AlertaDestinatarios.Add(new AlertaDestinatario
        {
            Id = Guid.NewGuid(),
            AlertaId = alertaId,
            UsuarioId = actorId
        });
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow),
            Concepto = "Pago urgente",
            Monto = -20m,
            Saldo = 200m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var emailService = new RecordingEmailService();
        var auditService = new RecordingAuditService();
        var sut = new AlertaService(db, emailService, auditService, NullLogger<AlertaService>.Instance);

        await sut.EvaluateSaldoPostAsync(cuentaId, actorId, CancellationToken.None);

        emailService.Messages.Should().BeEmpty();
        auditService.Entries.Should().BeEmpty();
        (await db.AlertasSaldo.SingleAsync(x => x.Id == alertaId))
            .FechaUltimaAlerta.Should().Be(previousAlertDate);
    }

    [Fact]
    public async Task EvaluateSaldoPostAsync_Should_Update_LastAlert_Even_When_Email_Fails()
    {
        await using var db = BuildDbContext();

        var actorId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var alertaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = actorId,
            Email = "actor@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Actor Test",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Uno", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Operativa", Divisa = "EUR", Activa = true });
        db.AlertasSaldo.Add(new AlertaSaldo
        {
            Id = alertaId,
            CuentaId = cuentaId,
            SaldoMinimo = 250m,
            Activa = true,
            FechaCreacion = DateTime.UtcNow.AddDays(-1)
        });
        db.AlertaDestinatarios.Add(new AlertaDestinatario { Id = Guid.NewGuid(), AlertaId = alertaId, UsuarioId = actorId });
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow),
            Concepto = "Pago urgente",
            Monto = -20m,
            Saldo = 200m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var emailService = new RecordingEmailService { FailSaldoBajo = true };
        var auditService = new RecordingAuditService();
        var sut = new AlertaService(db, emailService, auditService, NullLogger<AlertaService>.Instance);

        await sut.EvaluateSaldoPostAsync(cuentaId, actorId, CancellationToken.None);

        (await db.AlertasSaldo.SingleAsync(x => x.Id == alertaId)).FechaUltimaAlerta.Should().NotBeNull();
        auditService.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAlertasActivasAsync_Should_Ignore_InactiveAccounts_And_Apply_GlobalFallback()
    {
        await using var db = BuildDbContext();

        var titularActivoId = Guid.NewGuid();
        var titularInactivoId = Guid.NewGuid();
        var cuentaActivaId = Guid.NewGuid();
        var cuentaInactivaId = Guid.NewGuid();
        var alertaGlobalId = Guid.NewGuid();

        db.Titulares.AddRange(
            new Titular { Id = titularActivoId, Nombre = "Titular Activo", Tipo = TipoTitular.EMPRESA },
            new Titular { Id = titularInactivoId, Nombre = "Titular Inactivo", Tipo = TipoTitular.EMPRESA });

        db.Cuentas.AddRange(
            new Cuenta
            {
                Id = cuentaActivaId,
                TitularId = titularActivoId,
                Nombre = "Cuenta Visible",
                Divisa = "EUR",
                Activa = true
            },
            new Cuenta
            {
                Id = cuentaInactivaId,
                TitularId = titularInactivoId,
                Nombre = "Cuenta Inactiva",
                Divisa = "EUR",
                Activa = false
            });

        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaActivaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow),
                Monto = -50m,
                Saldo = 90m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaInactivaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow),
                Monto = -10m,
                Saldo = 10m,
                FilaNumero = 1
            });

        db.AlertasSaldo.Add(new AlertaSaldo
        {
            Id = alertaGlobalId,
            CuentaId = null,
            SaldoMinimo = 100m,
            Activa = true,
            FechaCreacion = DateTime.UtcNow
        });

        await db.SaveChangesAsync();

        var sut = new AlertaService(
            db,
            new RecordingEmailService(),
            new RecordingAuditService(),
            NullLogger<AlertaService>.Instance);

        var result = await sut.GetAlertasActivasAsync(
            new UserAccessScope
            {
                UserId = Guid.NewGuid(),
                IsAdmin = true,
                HasPermissions = true,
                HasGlobalAccess = true
            },
            null,
            CancellationToken.None);

        result.Should().ContainSingle();
        result[0].CuentaId.Should().Be(cuentaActivaId);
        result[0].AlertaId.Should().Be(alertaGlobalId);
        result[0].SaldoActual.Should().Be(90m);
    }

    [Fact]
    public async Task GetAlertasActivasAsync_Should_Include_PlazosFijos_Vencidos_Dentro_Del_Alcance()
    {
        await using var db = BuildDbContext();
        var hoy = FechasOperativas.HoyLocal();
        var titularId = Guid.NewGuid();
        var usuarioId = Guid.NewGuid();
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular", Tipo = TipoTitular.EMPRESA });
        Guid Plazo(string nombre, DateOnly vencimiento, EstadoPlazoFijo estado = EstadoPlazoFijo.ACTIVO, bool activa = true)
        {
            var id = Guid.NewGuid();
            db.Cuentas.Add(new Cuenta { Id = id, TitularId = titularId, Nombre = nombre, Divisa = "EUR", TipoCuenta = TipoCuenta.PLAZO_FIJO, Activa = activa });
            db.PlazosFijos.Add(new PlazoFijo { Id = Guid.NewGuid(), CuentaId = id, FechaInicio = hoy.AddMonths(-6), FechaVencimiento = vencimiento, Estado = estado });
            return id;
        }
        var visible = Plazo("A vencido", hoy);
        Plazo("B vencido", hoy.AddDays(-3));
        Plazo("C vigente", hoy.AddDays(1));
        Plazo("D cancelado", hoy.AddDays(-3), EstadoPlazoFijo.CANCELADO);
        Plazo("E inactiva", hoy.AddDays(-3), activa: false);
        db.PermisosUsuario.Add(new PermisoUsuario { Id = Guid.NewGuid(), UsuarioId = usuarioId, CuentaId = visible, PuedeVerCuentas = true });
        await db.SaveChangesAsync();
        var sut = new AlertaService(db, new RecordingEmailService(), new RecordingAuditService(), NullLogger<AlertaService>.Instance);

        var admin = await sut.GetAlertasActivasAsync(
            new UserAccessScope { UserId = Guid.NewGuid(), IsAdmin = true, HasPermissions = true, HasGlobalAccess = true }, null, CancellationToken.None);
        var limitado = await sut.GetAlertasActivasAsync(
            new UserAccessScope { UserId = usuarioId, HasPermissions = true }, null, CancellationToken.None);

        admin.Select(x => x.CuentaNombre).Should().Equal("A vencido", "B vencido");
        admin.Should().OnlyContain(x => x.Tipo == AlertaActivaItemResponse.TipoPlazoFijoVencido);
        limitado.Should().ContainSingle().Which.FechaVencimiento.Should().Be(hoy);
    }

    [Fact]
    public async Task GetAlertasActivasAsync_Should_Filter_By_PaisId()
    {
        await using var db = BuildDbContext();
        var paisAId = Guid.NewGuid();
        var paisBId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaAId = Guid.NewGuid();
        var cuentaBId = Guid.NewGuid();
        var alertaGlobalId = Guid.NewGuid();

        db.Paises.AddRange(
            new Pais { Id = paisAId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true },
            new Pais { Id = paisBId, Nombre = "Mexico", CodigoIso2 = "MX", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Pais", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaAId, TitularId = titularId, Nombre = "Cuenta ES", Divisa = "EUR", PaisId = paisAId, Activa = true },
            new Cuenta { Id = cuentaBId, TitularId = titularId, Nombre = "Cuenta MX", Divisa = "MXN", PaisId = paisBId, Activa = true });
        db.Extractos.AddRange(
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaAId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow), Monto = -10m, Saldo = 40m, FilaNumero = 1 },
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaBId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow), Monto = -10m, Saldo = 30m, FilaNumero = 1 });
        db.AlertasSaldo.Add(new AlertaSaldo
        {
            Id = alertaGlobalId,
            CuentaId = null,
            SaldoMinimo = 100m,
            Activa = true,
            FechaCreacion = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var sut = new AlertaService(db, new RecordingEmailService(), new RecordingAuditService(), NullLogger<AlertaService>.Instance);

        var result = await sut.GetAlertasActivasAsync(
            new UserAccessScope { UserId = Guid.NewGuid(), IsAdmin = true, HasPermissions = true, HasGlobalAccess = true },
            paisAId,
            CancellationToken.None);

        result.Should().ContainSingle();
        result.Single().CuentaId.Should().Be(cuentaAId);
        result.Single().AlertaId.Should().Be(alertaGlobalId);
    }

    [Fact]
    public async Task GetAlertasActivasAsync_Should_Apply_Account_Then_TipoTitular_Then_Global_Priority()
    {
        await using var db = BuildDbContext();
        var titularAutonomoId = Guid.NewGuid();
        var titularEmpresaId = Guid.NewGuid();
        var cuentaAutonomoId = Guid.NewGuid();
        var cuentaEmpresaId = Guid.NewGuid();
        var alertaGlobalId = Guid.NewGuid();
        var alertaTipoId = Guid.NewGuid();
        var alertaCuentaId = Guid.NewGuid();

        db.Titulares.AddRange(
            new Titular { Id = titularAutonomoId, Nombre = "Autonomo", Tipo = TipoTitular.AUTONOMO },
            new Titular { Id = titularEmpresaId, Nombre = "Empresa", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaAutonomoId, TitularId = titularAutonomoId, Nombre = "Cuenta Autonomo", Divisa = "EUR", Activa = true },
            new Cuenta { Id = cuentaEmpresaId, TitularId = titularEmpresaId, Nombre = "Cuenta Empresa", Divisa = "EUR", Activa = true });
        db.Extractos.AddRange(
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaAutonomoId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow), Monto = -1m, Saldo = 75m, FilaNumero = 1 },
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaEmpresaId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow), Monto = -1m, Saldo = 40m, FilaNumero = 1 });
        db.AlertasSaldo.AddRange(
            new AlertaSaldo { Id = alertaGlobalId, SaldoMinimo = 50m, Activa = true, FechaCreacion = DateTime.UtcNow.AddMinutes(-3) },
            new AlertaSaldo { Id = alertaTipoId, TipoTitular = TipoTitular.AUTONOMO, SaldoMinimo = 100m, Activa = true, FechaCreacion = DateTime.UtcNow.AddMinutes(-2) },
            new AlertaSaldo { Id = alertaCuentaId, CuentaId = cuentaEmpresaId, SaldoMinimo = 30m, Activa = true, FechaCreacion = DateTime.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();

        var sut = new AlertaService(db, new RecordingEmailService(), new RecordingAuditService(), NullLogger<AlertaService>.Instance);

        var result = await sut.GetAlertasActivasAsync(
            new UserAccessScope { UserId = Guid.NewGuid(), IsAdmin = true, HasPermissions = true, HasGlobalAccess = true },
            null,
            CancellationToken.None);

        result.Should().ContainSingle();
        result.Single().CuentaId.Should().Be(cuentaAutonomoId);
        result.Single().AlertaId.Should().Be(alertaTipoId);
        result.Single().TipoTitular.Should().Be(nameof(TipoTitular.AUTONOMO));
    }

    private sealed class RecordingEmailService : IEmailService
    {
        public Task SendAccountLockedAsync(IReadOnlyList<string> recipients, DateTime lockedAtUtc, int lockMinutes, string? ipSummary, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public List<EmailMessage> Messages { get; } = [];
        public bool FailSaldoBajo { get; init; }

        public Task SendSaldoBajoAlertAsync(
            IReadOnlyList<string> recipients,
            string titularNombre,
            string cuentaNombre,
            Guid cuentaId,
            string divisa,
            decimal saldoActual,
            decimal saldoMinimo,
            string? conceptoUltimoMovimiento,
            CancellationToken cancellationToken)
        {
            if (FailSaldoBajo)
            {
                throw new InvalidOperationException("SMTP roto en test");
            }

            Messages.Add(new EmailMessage(
                [.. recipients],
                titularNombre,
                cuentaNombre,
                cuentaId,
                divisa,
                saldoActual,
                saldoMinimo,
                conceptoUltimoMovimiento));

            return Task.CompletedTask;
        }

        public Task SendTestEmailAsync(string recipient, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        // V-02.07: canal de alertas de seguridad. Estas pruebas son de alertas
        // de saldo y no lo ejercitan.
        public Task SendSecurityAlertAsync(
            IReadOnlyList<string> recipients,
            string regla,
            string severidad,
            string resumen,
            IReadOnlyList<string> detalles,
            CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task SendPlazoFijoVencimientoAsync(
            IReadOnlyList<string> recipients,
            string titularNombre,
            string cuentaNombre,
            Guid cuentaId,
            DateOnly fechaVencimiento,
            EstadoPlazoFijo estado,
            CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed record EmailMessage(
        IReadOnlyList<string> Recipients,
        string TitularNombre,
        string CuentaNombre,
        Guid CuentaId,
        string Divisa,
        decimal SaldoActual,
        decimal SaldoMinimo,
        string? ConceptoUltimoMovimiento);

    private sealed class RecordingAuditService : IAuditService
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task LogAsync(
            Guid? usuarioId,
            string tipoAccion,
            string? entidadTipo,
            Guid? entidadId,
            HttpContext httpContext,
            string? detallesJson,
            CancellationToken cancellationToken)
            => LogAsync(usuarioId, tipoAccion, entidadTipo, entidadId, httpContext.Connection.RemoteIpAddress?.ToString(), detallesJson, cancellationToken);

        public Task LogAsync(
            Guid? usuarioId,
            string tipoAccion,
            string? entidadTipo,
            Guid? entidadId,
            string? ipAddress,
            string? detallesJson,
            CancellationToken cancellationToken)
        {
            Entries.Add(new AuditEntry(usuarioId, tipoAccion, entidadTipo, entidadId, ipAddress, detallesJson));
            return Task.CompletedTask;
        }
    }

    private sealed record AuditEntry(
        Guid? UsuarioId,
        string TipoAccion,
        string? EntidadTipo,
        Guid? EntidadId,
        string? IpAddress,
        string? DetallesJson);
}
