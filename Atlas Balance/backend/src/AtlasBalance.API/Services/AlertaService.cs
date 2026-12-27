using System.Globalization;
using System.Text.Json;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using Microsoft.EntityFrameworkCore;

namespace AtlasBalance.API.Services;

public interface IAlertaService
{
    Task EvaluateSaldoPostAsync(Guid cuentaId, Guid? actorUserId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AlertaActivaItemResponse>> GetAlertasActivasAsync(UserAccessScope scope, Guid? paisId, CancellationToken cancellationToken);
}

public sealed class AlertaService : IAlertaService
{
    private readonly AppDbContext _dbContext;
    private readonly IEmailService _emailService;
    private readonly IAuditService _auditService;
    private readonly ILogger<AlertaService> _logger;

    public AlertaService(AppDbContext dbContext, IEmailService emailService, IAuditService auditService, ILogger<AlertaService> logger)
    {
        _dbContext = dbContext;
        _emailService = emailService;
        _auditService = auditService;
        _logger = logger;
    }

    public async Task EvaluateSaldoPostAsync(Guid cuentaId, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var cuenta = await (
                from c in _dbContext.Cuentas
                join t in _dbContext.Titulares on c.TitularId equals t.Id
                where c.Id == cuentaId && c.Activa
                select new
                {
                    c.Id,
                    c.Nombre,
                    c.Divisa,
                    TitularId = t.Id,
                    TitularNombre = t.Nombre,
                    TitularTipo = t.Tipo
                })
            .FirstOrDefaultAsync(cancellationToken);

        if (cuenta is null)
        {
            return;
        }

        var saldoActual = await _dbContext.Extractos
            .Where(x => x.CuentaId == cuentaId)
            .OrderByDescending(x => x.FilaNumero)
            .ThenByDescending(x => x.Fecha)
            .Select(x => (decimal?)x.Saldo)
            .FirstOrDefaultAsync(cancellationToken);

        if (!saldoActual.HasValue)
        {
            return;
        }

        var alertas = await _dbContext.AlertasSaldo
            .Where(x => x.Activa && (x.CuentaId == cuentaId || (x.CuentaId == null && (x.TipoTitular == null || x.TipoTitular == cuenta.TitularTipo))))
            .OrderByDescending(x => x.CuentaId == cuentaId)
            .ThenByDescending(x => x.TipoTitular == cuenta.TitularTipo)
            .ThenByDescending(x => x.FechaCreacion)
            .ToListAsync(cancellationToken);

        var alertaAplicable = alertas.FirstOrDefault();
        if (alertaAplicable is null)
        {
            return;
        }

        if (saldoActual.Value >= alertaAplicable.SaldoMinimo)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var cooldownHours = await GetSaldoBajoCooldownHoursAsync(cancellationToken);
        // V-02-05 (HIGH-11): cooldown por (cuenta, alcance) para que alertas de distinto
        // alcance (CUENTA / TIPO_TITULAR / GLOBAL) no se bloqueen entre si.
        var alcance = alertaAplicable.CuentaId.HasValue ? "CUENTA"
            : alertaAplicable.TipoTitular.HasValue ? "TIPO_TITULAR"
            : "GLOBAL";
        var cooldownKey = $"alerta_saldo_last_sent_utc:{cuenta.Id:N}:{alcance}";
        // V-02-05 (HIGH-11): lock por (cuenta, alcance) para evitar que dos
        // EvaluateSaldoPostAsync concurrentes disparen email doble en importacion
        // masiva.
        var lockKey = $"alerta_saldo_lock:{cuenta.Id:N}:{alcance}";
        var esPostgres = string.Equals(
            _dbContext.Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.Ordinal);

        // V-03.02 (B-8): pg_advisory_xact_lock es un lock DE TRANSACCION. Sin una
        // transaccion explicita el SELECT corre en autocommit, el lock se libera al
        // terminar la sentencia y dos importaciones simultaneas pasan las dos el
        // lock: las dos envian el email de alerta. La transaccion cubre la zona
        // critica (lock -> comprobacion del cooldown -> escritura del cooldown ->
        // commit) y el lock se libera con el commit.
        // El envio del email y la auditoria quedan FUERA de la transaccion: un SMTP
        // lento mantendria el lock retenido.
        List<string> recipients;
        string? ultimoConcepto;

        await using (var tx = esPostgres && _dbContext.Database.CurrentTransaction is null
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null)
        {
            if (esPostgres)
            {
                await _dbContext.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock(hashtext({0}))", new object[] { lockKey }, cancellationToken);
            }

            var lastSentAt = await GetCuentaCooldownAsync(cooldownKey, cancellationToken);
            if (!lastSentAt.HasValue && alertaAplicable.CuentaId == cuenta.Id)
            {
                lastSentAt = alertaAplicable.FechaUltimaAlerta;
            }

            if (lastSentAt.HasValue && lastSentAt.Value > now.AddHours(-cooldownHours))
            {
                _logger.LogInformation(
                    "No se envia alerta por saldo bajo duplicada. alerta_id={AlertaId}, cuenta_id={CuentaId}, alcance={Alcance}, cooldown_horas={CooldownHours}",
                    alertaAplicable.Id,
                    cuenta.Id,
                    alcance,
                    cooldownHours);
                return;
            }

            ultimoConcepto = await _dbContext.Extractos
                .Where(x => x.CuentaId == cuentaId)
                .OrderByDescending(x => x.FilaNumero)
                .ThenByDescending(x => x.Fecha)
                .Select(x => x.Concepto)
                .FirstOrDefaultAsync(cancellationToken);

            var destinatarioUserIds = await _dbContext.AlertaDestinatarios
                .Where(x => x.AlertaId == alertaAplicable.Id)
                .Select(x => x.UsuarioId)
                .Distinct()
                .ToListAsync(cancellationToken);

            recipients = await ResolveRecipientEmailsAsync(destinatarioUserIds, cancellationToken);
            if (recipients.Count == 0)
            {
                _logger.LogWarning(
                    "No se envia email de alerta por saldo bajo: alerta_id={AlertaId} sin destinatarios validos",
                    alertaAplicable.Id);
                return;
            }

            // Se registra el intento (cooldown) antes de enviar: si el SMTP esta caido, el
            // fallo no debe dejar el cooldown sin marcar, o la alerta se reintentaria en
            // cada ciclo de evaluacion en lugar de esperar el cooldown configurado.
            alertaAplicable.FechaUltimaAlerta = now;
            await UpsertCuentaCooldownAsync(cooldownKey, now, cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);

            if (tx is not null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        }

        // Fin de la zona critica: el lock ya esta liberado con el commit.
        try
        {
            await _emailService.SendSaldoBajoAlertAsync(
                recipients,
                cuenta.TitularNombre,
                cuenta.Nombre,
                cuenta.Id,
                cuenta.Divisa,
                saldoActual.Value,
                alertaAplicable.SaldoMinimo,
                ultimoConcepto,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Fallo al enviar email de alerta por saldo bajo. alerta_id={AlertaId}, cuenta_id={CuentaId}",
                alertaAplicable.Id,
                cuenta.Id);
            return;
        }

        await _auditService.LogAsync(
            actorUserId,
            AuditActions.AlertaSaldoDisparada,
            "ALERTAS_SALDO",
            alertaAplicable.Id,
            ipAddress: null,
            detallesJson: JsonSerializer.Serialize(new
            {
                cuenta_id = cuenta.Id,
                cuenta_nombre = cuenta.Nombre,
                titular_id = cuenta.TitularId,
                titular_nombre = cuenta.TitularNombre,
                tipo_titular = cuenta.TitularTipo.ToString(),
                saldo_actual = saldoActual.Value,
                saldo_minimo = alertaAplicable.SaldoMinimo,
                alcance = alertaAplicable.CuentaId.HasValue ? "CUENTA" : alertaAplicable.TipoTitular.HasValue ? "TIPO_TITULAR" : "GLOBAL",
                destinatarios = recipients.Count
            }),
            cancellationToken);
    }

    public async Task<IReadOnlyList<AlertaActivaItemResponse>> GetAlertasActivasAsync(UserAccessScope scope, Guid? paisId, CancellationToken cancellationToken)
    {
        var cuentasQuery = _dbContext.Cuentas.Where(c => c.Activa).ApplyPaisScope(paisId);
        if (!scope.IsAdmin)
        {
            if (!scope.HasPermissions)
            {
                return [];
            }

            if (!scope.HasGlobalAccess)
            {
                cuentasQuery = cuentasQuery.Where(c =>
                    _dbContext.PermisosUsuario.Any(p =>
                        p.UsuarioId == scope.UserId &&
                        p.PuedeVerCuentas &&
                        (p.PaisId == null || p.PaisId == c.PaisId) &&
                        (p.TitularId == null || p.TitularId == c.TitularId) &&
                        (p.CuentaId == null || p.CuentaId == c.Id)));
            }
        }

        var cuentas = await (
                from c in cuentasQuery
                join t in _dbContext.Titulares on c.TitularId equals t.Id
                select new
                {
                    c.Id,
                    c.Nombre,
                    c.Divisa,
                    TitularId = t.Id,
                    TitularNombre = t.Nombre,
                    TitularTipo = t.Tipo
                })
            .ToListAsync(cancellationToken);

        if (cuentas.Count == 0)
        {
            return [];
        }

        var cuentaIds = cuentas.Select(x => x.Id).ToList();
        // Subconsulta escalar por cuenta: PostgreSQL lee una fila por el indice. Con
        // GroupBy o SelectMany + Take(1), EF numera todas las filas del historico.
        var latestRows = (await _dbContext.Cuentas
            .AsNoTracking()
            .Where(c => cuentaIds.Contains(c.Id))
            .Select(c => new
            {
                CuentaId = c.Id,
                Saldo = _dbContext.Extractos
                    .Where(x => x.CuentaId == c.Id)
                    .OrderByDescending(x => x.FilaNumero)
                    .ThenByDescending(x => x.Fecha)
                    .Select(x => (decimal?)x.Saldo)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken))
            .Where(x => x.Saldo.HasValue)
            .Select(x => new { x.CuentaId, Saldo = x.Saldo!.Value })
            .ToList();

        var saldoByCuenta = latestRows.ToDictionary(x => x.CuentaId, x => x.Saldo);

        var alertas = await _dbContext.AlertasSaldo
            .Where(x => x.Activa && (x.CuentaId == null || cuentaIds.Contains(x.CuentaId.Value)))
            .OrderByDescending(x => x.CuentaId.HasValue)
            .ThenByDescending(x => x.TipoTitular.HasValue)
            .ThenByDescending(x => x.FechaCreacion)
            .ToListAsync(cancellationToken);

        var globalAlert = alertas.FirstOrDefault(x => x.CuentaId == null && x.TipoTitular == null);
        var alertByTipoTitular = alertas
            .Where(x => x.CuentaId == null && x.TipoTitular.HasValue)
            .GroupBy(x => x.TipoTitular!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        var alertByCuenta = alertas
            .Where(x => x.CuentaId.HasValue)
            .GroupBy(x => x.CuentaId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var result = new List<AlertaActivaItemResponse>();
        foreach (var cuenta in cuentas)
        {
            if (!saldoByCuenta.TryGetValue(cuenta.Id, out var saldoActual))
            {
                continue;
            }

            AlertaSaldo? alertaAplicable = null;
            if (alertByCuenta.TryGetValue(cuenta.Id, out var alertaCuenta))
            {
                alertaAplicable = alertaCuenta;
            }
            else if (alertByTipoTitular.TryGetValue(cuenta.TitularTipo, out var alertaTipo))
            {
                alertaAplicable = alertaTipo;
            }
            else if (globalAlert is not null)
            {
                alertaAplicable = globalAlert;
            }

            if (alertaAplicable is null || saldoActual >= alertaAplicable.SaldoMinimo)
            {
                continue;
            }

            result.Add(new AlertaActivaItemResponse
            {
                AlertaId = alertaAplicable.Id,
                CuentaId = cuenta.Id,
                TitularId = cuenta.TitularId,
                CuentaNombre = cuenta.Nombre,
                TitularNombre = cuenta.TitularNombre,
                TipoTitular = cuenta.TitularTipo.ToString(),
                Divisa = cuenta.Divisa,
                SaldoActual = saldoActual,
                SaldoMinimo = alertaAplicable.SaldoMinimo
            });
        }

        // Por fecha y no por Estado: el job diario puede no haber corrido todavia.
        var hoy = FechasOperativas.HoyLocal();
        var cuentaById = cuentas.ToDictionary(x => x.Id);
        var plazosVencidos = await _dbContext.PlazosFijos
            .AsNoTracking()
            .Where(p => cuentaIds.Contains(p.CuentaId) &&
                        p.FechaVencimiento <= hoy &&
                        p.Estado != EstadoPlazoFijo.CANCELADO &&
                        p.Estado != EstadoPlazoFijo.RENOVADO)
            .Select(p => new { p.Id, p.CuentaId, p.FechaVencimiento })
            .ToListAsync(cancellationToken);
        foreach (var plazo in plazosVencidos)
        {
            var cuenta = cuentaById[plazo.CuentaId];
            result.Add(new AlertaActivaItemResponse
            {
                Tipo = AlertaActivaItemResponse.TipoPlazoFijoVencido,
                FechaVencimiento = plazo.FechaVencimiento,
                AlertaId = plazo.Id,
                CuentaId = cuenta.Id,
                TitularId = cuenta.TitularId,
                CuentaNombre = cuenta.Nombre,
                TitularNombre = cuenta.TitularNombre,
                TipoTitular = cuenta.TitularTipo.ToString(),
                Divisa = cuenta.Divisa,
                SaldoActual = saldoByCuenta.GetValueOrDefault(cuenta.Id)
            });
        }

        return result
            .OrderBy(x => x.TitularNombre)
            .ThenBy(x => x.CuentaNombre)
            .ToList();
    }

    private async Task<List<string>> ResolveRecipientEmailsAsync(IReadOnlyList<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        // V-02-05 (MED-18): un solo round-trip con UNION ALL en lugar de 2 queries.
        // Login + emails adicionales en una sola SQL.
        var combined = await (
            from u in _dbContext.Usuarios.AsNoTracking()
            where userIds.Contains(u.Id) && u.Activo
            select new { u.Id, Email = u.Email.ToLower() }
        ).Concat(
            from e in _dbContext.UsuarioEmails.AsNoTracking()
            where userIds.Contains(e.UsuarioId)
            select new { Id = e.UsuarioId, Email = e.Email.ToLower() }
        ).ToListAsync(cancellationToken);

        return combined
            .Select(x => x.Email)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x)
            .ToList();
    }

    private async Task<int> GetSaldoBajoCooldownHoursAsync(CancellationToken cancellationToken)
    {
        var raw = await _dbContext.Configuraciones
            .Where(x => x.Clave == "alerta_saldo_cooldown_horas")
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);

        return int.TryParse(raw, out var parsed)
            ? Math.Clamp(parsed, 1, 720)
            : 24;
    }

    private async Task<DateTime?> GetCuentaCooldownAsync(string key, CancellationToken cancellationToken)
    {
        var raw = await _dbContext.Configuraciones
            .AsNoTracking()
            .Where(x => x.Clave == key)
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);

        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private async Task UpsertCuentaCooldownAsync(string key, DateTime utcNow, CancellationToken cancellationToken)
    {
        var value = utcNow.ToString("O", CultureInfo.InvariantCulture);
        var row = await _dbContext.Configuraciones.FirstOrDefaultAsync(x => x.Clave == key, cancellationToken);
        if (row is null)
        {
            _dbContext.Configuraciones.Add(new Configuracion
            {
                Clave = key,
                Valor = value,
                Tipo = "datetime",
                Descripcion = "Ultimo envio de alerta de saldo bajo por cuenta",
                FechaModificacion = utcNow
            });
            return;
        }

        row.Valor = value;
        row.FechaModificacion = utcNow;
    }
}
