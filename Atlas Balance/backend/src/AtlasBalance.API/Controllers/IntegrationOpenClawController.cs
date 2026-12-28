using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Middleware;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AtlasBalance.API.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/integration/openclaw")]
public sealed class IntegrationOpenClawController : ControllerBase
{
    /// <summary>
    /// Tope de <c>pagina</c>. V-02.07: solo habia <c>Math.Max(1, pagina)</c>, sin
    /// limite por arriba. Como la aritmetica de C# no va en modo checked,
    /// <c>pagina=int.MaxValue</c> hacia que <c>(pagina - 1) * limite</c> desbordara
    /// a negativo y Postgres rechazara el OFFSET: un 500 con una sola peticion.
    /// Con 100.000 paginas de 1.000 filas el offset maximo es 99.999.000, lejos
    /// del limite de int y muy por encima de cualquier paginado real.
    /// </summary>
    private const int MaxPagina = 100_000;

    private readonly AppDbContext _dbContext;
    private readonly IIntegrationAuthorizationService _integrationAuthorizationService;
    private readonly ITiposCambioService _tiposCambioService;

    // Token de la peticion en curso: decide si los nombres salen seudonimizados.
    private IntegrationToken? _tokenActual;

    public IntegrationOpenClawController(
        AppDbContext dbContext,
        IIntegrationAuthorizationService integrationAuthorizationService,
        ITiposCambioService tiposCambioService)
    {
        _dbContext = dbContext;
        _integrationAuthorizationService = integrationAuthorizationService;
        _tiposCambioService = tiposCambioService;
    }

    [HttpGet("titulares")]
    public async Task<IActionResult> Titulares(
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var cuentas = await GetScopedAccountsAsync(scope, null, null, cancellationToken);
        var titulares = cuentas
            .GroupBy(x => new { x.TitularId, x.TitularNombre, x.TitularTipo })
            // V-02.07: ordenar por el seudonimo opaco (no por el nombre real) para
            // no filtrar el orden alfabetico que el formato opaco pretende ocultar.
            .OrderBy(x => NombreTitular(x.Key.TitularId, x.Key.TitularNombre))
            .ThenBy(x => x.Key.TitularId)
            .Select(group => new
            {
                id = group.Key.TitularId,
                nombre = NombreTitular(group.Key.TitularId, group.Key.TitularNombre),
                tipo = group.Key.TitularTipo,
                cuentas = group
                    // V-02.07: idem, ordenar por el seudonimo de cuenta.
                    .OrderBy(x => NombreCuenta(x.CuentaId, x.CuentaNombre))
                    .ThenBy(x => x.CuentaId)
                    .Select(x => new
                    {
                        id = x.CuentaId,
                        nombre = NombreCuenta(x.CuentaId, x.CuentaNombre),
                        divisa = x.Divisa,
                        es_efectivo = x.EsEfectivo,
                        activa = x.Activa
                    })
                    .ToList()
            })
            .ToList();

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(new
            {
                titulares = titulares.Select(x => new
                {
                    x.id,
                    x.nombre,
                    cuentas = x.cuentas.Select(c => new
                    {
                        c.id,
                        c.nombre,
                        c.divisa
                    }).ToList()
                }).ToList()
            }));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            titulares,
            total_titulares = titulares.Count,
            total_cuentas = cuentas.Count
        }));
    }

    [HttpGet("saldos")]
    public async Task<IActionResult> Saldos(
        [FromQuery] string? format = null,
        [FromQuery] string? divisa = null,
        [FromQuery(Name = "titular_id")] Guid? titularId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var cuentas = await GetScopedAccountsAsync(scope, titularId, null, cancellationToken);
        if (titularId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a ese titular");
        }

        var normalizedDivisa = NormalizeDivisa(divisa);
        if (!string.IsNullOrWhiteSpace(normalizedDivisa))
        {
            cuentas = cuentas
                .Where(x => x.Divisa.Equals(normalizedDivisa, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var cuentaIds = cuentas.Select(x => x.CuentaId).ToHashSet();
        var latestByCuenta = await GetLatestExtractsByCuentaAsync(cuentaIds, cancellationToken);
        var monthTotals = await GetMonthTotalsByCuentaAsync(cuentaIds, cancellationToken);
        var alertas = await GetResolvedAlertsByCuentaAsync(cuentaIds, cancellationToken);
        var principalCurrency = await ResolvePrincipalCurrencyAsync(cancellationToken);
        var rateSnapshot = await BuildRateSnapshotAsync(principalCurrency, cuentas.Select(x => x.Divisa).Distinct(), cancellationToken);

        var cuentasData = new List<object>(cuentas.Count);
        decimal totalConvertido = 0m;

        // V-02.06 (MED-12): consolidar la conversion de saldos en una sola
        // llamada a BulkConvertAsync, agregados por divisa, en lugar de N
        // awaits individuales por cuenta. Las mismas garantias de
        // tolerancia a tasas faltantes que el dashboard.
        var saldosPorDivisaParaConvertir = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var cuenta in cuentas)
        {
            latestByCuenta.TryGetValue(cuenta.CuentaId, out var latest);
            monthTotals.TryGetValue(cuenta.CuentaId, out var totals);
            alertas.TryGetValue(cuenta.CuentaId, out var alerta);

            var saldoActual = latest?.Saldo ?? 0m;
            saldosPorDivisaParaConvertir[cuenta.Divisa] = saldosPorDivisaParaConvertir.GetValueOrDefault(cuenta.Divisa, 0m) + saldoActual;

            cuentasData.Add(new
            {
                id = cuenta.CuentaId,
                titular = new
                {
                    id = cuenta.TitularId,
                    nombre = NombreTitular(cuenta.TitularId, cuenta.TitularNombre),
                    tipo = cuenta.TitularTipo
                },
                nombre = NombreCuenta(cuenta.CuentaId, cuenta.CuentaNombre),
                es_efectivo = cuenta.EsEfectivo,
                divisa = cuenta.Divisa,
                saldo_actual = Decimal.Round(saldoActual, 2),
                ingresos_mes = Decimal.Round(totals?.Ingresos ?? 0m, 2),
                egresos_mes = Decimal.Round(Math.Abs(totals?.Egresos ?? 0m), 2),
                saldo_minimo_configurado = alerta?.SaldoMinimo,
                estado_alerta = ResolveAlertState(saldoActual, alerta),
                fecha_ultimo_movimiento = latest?.Fecha.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
            });
        }

        if (saldosPorDivisaParaConvertir.Count > 0)
        {
            var bulkSaldos = await _tiposCambioService.BulkConvertAsync(saldosPorDivisaParaConvertir, principalCurrency, cancellationToken);
            foreach (var (_, monto) in bulkSaldos)
            {
                totalConvertido += monto ?? 0m;
            }
        }

        // Lote 5 (B-1): las divisas sin tipo de cambio utilizable no aportan al
        // total convertido. El total no cambia; se listan para que el
        // consumidor sepa que el total no las incluye.
        var divisasSinTipoCambio = await ResolveDivisasSinTipoCambioAsync(
            principalCurrency,
            cuentas.Select(x => x.Divisa),
            cancellationToken);

        var totalesPorDivisa = cuentas
            .GroupBy(x => x.Divisa)
            .ToDictionary(
                x => x.Key,
                x => Decimal.Round(x.Sum(c =>
                    latestByCuenta.TryGetValue(c.CuentaId, out var latest) ? latest.Saldo : 0m), 2));

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(new
            {
                totales_por_divisa = totalesPorDivisa,
                total_convertido = new
                {
                    divisa = principalCurrency,
                    monto = Decimal.Round(totalConvertido, 2)
                },
                divisas_sin_tipo_cambio = divisasSinTipoCambio
            }));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            totales_por_divisa = totalesPorDivisa,
            total_convertido = new
            {
                divisa_principal = principalCurrency,
                monto = Decimal.Round(totalConvertido, 2)
            },
            divisas_sin_tipo_cambio = divisasSinTipoCambio,
            tipo_cambio = rateSnapshot,
            cuentas = cuentasData,
            generado_en = DateTime.UtcNow
        }));
    }

    [HttpGet("extractos")]
    public async Task<IActionResult> Extractos(
        [FromQuery] string? format = null,
        [FromQuery(Name = "cuenta_id")] Guid? cuentaId = null,
        [FromQuery(Name = "titular_id")] Guid? titularId = null,
        [FromQuery(Name = "fecha_desde")] DateOnly? fechaDesde = null,
        [FromQuery(Name = "fecha_hasta")] DateOnly? fechaHasta = null,
        [FromQuery(Name = "limite")] int limite = 100,
        [FromQuery(Name = "pagina")] int pagina = 1,
        [FromQuery(Name = "ordenar_por")] string ordenarPor = "fecha",
        [FromQuery(Name = "orden")] string orden = "desc",
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (fechaDesde.HasValue && fechaHasta.HasValue && fechaDesde.Value > fechaHasta.Value)
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: fecha_desde no puede ser mayor que fecha_hasta");
        }

        limite = Math.Clamp(limite, 1, 1000);
        pagina = Math.Clamp(pagina, 1, MaxPagina);

        var cuentas = await GetScopedAccountsAsync(scope, titularId, cuentaId, cancellationToken);
        if (titularId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a ese titular");
        }

        if (cuentaId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a esa cuenta");
        }

        var cuentaIds = cuentas.Select(x => x.CuentaId).ToHashSet();
        var query = _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId));

        if (fechaDesde.HasValue)
        {
            query = query.Where(x => x.Fecha >= fechaDesde.Value);
        }

        if (fechaHasta.HasValue)
        {
            query = query.Where(x => x.Fecha <= fechaHasta.Value);
        }

        var desc = string.Equals(orden, "desc", StringComparison.OrdinalIgnoreCase);
        var sort = (ordenarPor ?? "fecha").Trim().ToLowerInvariant();

        if (sort is not ("fecha" or "monto" or "saldo"))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: ordenar_por debe ser fecha, monto o saldo");
        }

        query = (sort, desc) switch
        {
            ("fecha", false) => query.OrderBy(x => x.Fecha).ThenBy(x => x.FilaNumero),
            ("fecha", true) => query.OrderByDescending(x => x.Fecha).ThenByDescending(x => x.FilaNumero),
            ("monto", false) => query.OrderBy(x => x.Monto).ThenBy(x => x.Fecha).ThenBy(x => x.FilaNumero),
            ("monto", true) => query.OrderByDescending(x => x.Monto).ThenByDescending(x => x.Fecha).ThenByDescending(x => x.FilaNumero),
            ("saldo", false) => query.OrderBy(x => x.Saldo).ThenBy(x => x.Fecha).ThenBy(x => x.FilaNumero),
            _ => query.OrderByDescending(x => x.Saldo).ThenByDescending(x => x.Fecha).ThenByDescending(x => x.FilaNumero)
        };

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .Skip((pagina - 1) * limite)
            .Take(limite)
            .ToListAsync(cancellationToken);

        var cuentasById = cuentas.ToDictionary(x => x.CuentaId);

        var extractos = rows.Select(x =>
        {
            var cuenta = cuentasById[x.CuentaId];
            return new
            {
                id = x.Id,
                cuenta = new
                {
                    id = cuenta.CuentaId,
                    nombre = NombreCuenta(cuenta.CuentaId, cuenta.CuentaNombre),
                    divisa = cuenta.Divisa
                },
                titular = new
                {
                    id = cuenta.TitularId,
                    nombre = NombreTitular(cuenta.TitularId, cuenta.TitularNombre)
                },
                fecha = x.Fecha,
                concepto = x.Concepto,
                // V-02.07: `comentarios` es texto libre interno y puede contener
                // nombres de empleados o notas sobre el cliente, asi que sale de
                // la empresa sin seudonimizar (no es seudonimizable: es prosa).
                // La auditoria de RLS del 2026-07-31 lo levanto como candidato a
                // retirarse junto con `usuario_creacion`; se decide mantenerlo
                // porque Agent Harness es un consumidor de confianza y el campo se
                // expuso de forma deliberada. Queda documentado como dato que
                // cruza la frontera, no como descuido. Si algun dia Agent Harness deja
                // de ser de confianza, este es el primer campo a quitar.
                comentarios = x.Comentarios,
                monto = Decimal.Round(x.Monto, 2),
                tipo_movimiento = ResolveMovementType(x.Monto),
                saldo = Decimal.Round(x.Saldo, 2),
                fila_numero = x.FilaNumero,
                @checked = x.Checked,
                flagged = x.Flagged,
                // V-02-07: se retira usuario_creacion (nombre de empleado interno); un sistema externo no lo necesita.
                fecha_creacion = x.FechaCreacion
            };
        }).ToList();

        var summaryRows = _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId));
        if (fechaDesde.HasValue)
        {
            summaryRows = summaryRows.Where(x => x.Fecha >= fechaDesde.Value);
        }

        if (fechaHasta.HasValue)
        {
            summaryRows = summaryRows.Where(x => x.Fecha <= fechaHasta.Value);
        }

        var resumen = await summaryRows
            .GroupBy(_ => 1)
            .Select(g => new
            {
                total_ingresos = Decimal.Round(g.Where(x => x.Monto > 0).Sum(x => x.Monto), 2),
                total_egresos = Decimal.Round(g.Where(x => x.Monto < 0).Sum(x => x.Monto), 2),
                saldo_neto = Decimal.Round(g.Sum(x => x.Monto), 2)
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? new
            {
                total_ingresos = 0m,
                total_egresos = 0m,
                saldo_neto = 0m
            };

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(new
            {
                total_registros = total,
                pagina,
                registros_por_pagina = limite,
                paginas_totales = (int)Math.Ceiling(total / (double)limite),
                extractos = extractos.Select(x => new
                {
                    x.id,
                    cuenta = x.cuenta.nombre,
                    titular = x.titular.nombre,
                    x.fecha,
                    x.concepto,
                    x.monto,
                    x.tipo_movimiento,
                    x.saldo
                }).ToList()
            }));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            total_registros = total,
            pagina,
            registros_por_pagina = limite,
            paginas_totales = (int)Math.Ceiling(total / (double)limite),
            extractos,
            resumen
        }));
    }

    [HttpGet("grafica-evolucion")]
    public async Task<IActionResult> GraficaEvolucion(
        [FromQuery] string? format = null,
        [FromQuery] string periodo = "1m",
        [FromQuery(Name = "titular_id")] Guid? titularId = null,
        [FromQuery(Name = "cuenta_id")] Guid? cuentaId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var normalizedPeriodo = PeriodoHelper.Normalize(periodo, null);
        if (normalizedPeriodo is null)
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: periodo debe ser 1m, 3m, 6m, 9m, 12m, 18m o 24m");
        }

        var cuentas = await GetScopedAccountsAsync(scope, titularId, cuentaId, cancellationToken);
        if (titularId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a ese titular");
        }

        if (cuentaId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a esa cuenta");
        }

        var principalCurrency = await ResolvePrincipalCurrencyAsync(cancellationToken);
        var cuentaIds = cuentas.Select(x => x.CuentaId).ToHashSet();
        var isDaily = normalizedPeriodo == "1m";
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var start = PeriodoHelper.GetStart(normalizedPeriodo, today);
        var buckets = BuildBuckets(start, today, isDaily);
        var currencyByCuenta = cuentas.ToDictionary(x => x.CuentaId, x => x.Divisa);

        // Convencion de saldo (V-02-04): snapshot "a fecha de corte" ordena por Fecha DESC
        // primario (fila con fecha mas reciente antes del corte). Coincide con
        // DashboardService.GetEvolucionAsync. El saldo "ahora" usa FilaNumero primario
        // (ver GetLatestExtractsByCuentaAsync).
        // Subconsulta escalar por cuenta: PostgreSQL lee una fila por el indice. Con
        // GroupBy o SelectMany + Take(1), EF numera todas las filas del historico.
        var baselineRows = (await _dbContext.Cuentas
            .AsNoTracking()
            .Where(c => cuentaIds.Contains(c.Id))
            .Select(c => new
            {
                CuentaId = c.Id,
                Saldo = _dbContext.Extractos
                    .Where(x => x.CuentaId == c.Id && x.Fecha < start)
                    .OrderByDescending(x => x.Fecha)
                    .ThenByDescending(x => x.FilaNumero)
                    .Select(x => (decimal?)x.Saldo)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken))
            .Where(x => x.Saldo.HasValue)
            .Select(x => new { x.CuentaId, Saldo = x.Saldo!.Value })
            .ToList();

        var currentSaldo = baselineRows.ToDictionary(x => x.CuentaId, x => x.Saldo);
        foreach (var cuentaIdValue in cuentaIds)
        {
            currentSaldo.TryAdd(cuentaIdValue, 0m);
        }

        var saldoInicial = await ConvertSaldoTotalAsync(currentSaldo, currencyByCuenta, principalCurrency, cancellationToken);

        var extracts = await _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId) && x.Fecha >= start && x.Fecha <= today)
            .OrderBy(x => x.Fecha)
            .ThenBy(x => x.FilaNumero)
            .Select(x => new EvolucionExtractRow
            {
                CuentaId = x.CuentaId,
                Fecha = x.Fecha,
                Monto = x.Monto,
                Saldo = x.Saldo
            })
            .ToListAsync(cancellationToken);

        // La tasa se resuelve una vez por divisa distinta de los extractos que el
        // bucle de buckets consume, y se multiplica dentro del bucle. Se usa el
        // mismo ConvertAsync (mismo valor, sin redondeo, y la misma excepcion si
        // falta la tasa). Los importes a cero no consultan tasa, igual que antes.
        var tasaPorDivisa = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in extracts)
        {
            if (buckets.Count == 0 || item.Fecha > buckets[^1].End || item.Monto == 0m)
            {
                continue;
            }

            if (!currencyByCuenta.TryGetValue(item.CuentaId, out var currency) ||
                tasaPorDivisa.ContainsKey(currency))
            {
                continue;
            }

            tasaPorDivisa[currency] = await _tiposCambioService.ConvertAsync(1m, currency, principalCurrency, cancellationToken);
        }

        var points = new List<EvolucionPoint>(buckets.Count);
        var index = 0;

        foreach (var bucket in buckets)
        {
            decimal ingresos = 0m;
            decimal egresos = 0m;

            while (index < extracts.Count && extracts[index].Fecha <= bucket.End)
            {
                var item = extracts[index];
                currentSaldo[item.CuentaId] = item.Saldo;

                if (currencyByCuenta.TryGetValue(item.CuentaId, out var currency))
                {
                    var converted = item.Monto == 0m ? 0m : item.Monto * tasaPorDivisa[currency];
                    if (converted >= 0m)
                    {
                        ingresos += converted;
                    }
                    else
                    {
                        egresos += converted;
                    }
                }

                index++;
            }

            var saldoTotal = await ConvertSaldoTotalAsync(currentSaldo, currencyByCuenta, principalCurrency, cancellationToken);
            points.Add(new EvolucionPoint
            {
                Fecha = bucket.End,
                Saldo = Decimal.Round(saldoTotal, 2),
                Ingresos = Decimal.Round(ingresos, 2),
                Egresos = Decimal.Round(egresos, 2),
                Neto = Decimal.Round(ingresos + egresos, 2)
            });
        }

        var saldoFinal = points.LastOrDefault()?.Saldo ?? saldoInicial;
        var saldos = points.Count > 0 ? points.Select(x => x.Saldo).ToList() : [saldoInicial];
        var totalIngresos = points.Sum(x => x.Ingresos);
        var totalEgresos = points.Sum(x => x.Egresos);
        var variacionNeta = saldoFinal - saldoInicial;
        var variacionPorcentaje = saldoInicial == 0m
            ? 0m
            : Decimal.Round((variacionNeta / Math.Abs(saldoInicial)) * 100m, 2);

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(new
            {
                periodo = normalizedPeriodo,
                tipo_agregacion = isDaily ? "diario" : "semanal",
                puntos_datos = points.Select(x => new
                {
                    fecha = x.Fecha,
                    saldo = x.Saldo,
                    ingresos = x.Ingresos,
                    egresos = x.Egresos,
                    neto = x.Neto
                }).ToList()
            }));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            periodo = normalizedPeriodo,
            tipo_agregacion = isDaily ? "diario" : "semanal",
            moneda_principal = principalCurrency,
            puntos_datos = points.Select(x => new
            {
                fecha = x.Fecha,
                saldo = x.Saldo,
                ingresos = x.Ingresos,
                egresos = x.Egresos,
                neto = x.Neto
            }).ToList(),
            estadisticas = new
            {
                saldo_inicial = Decimal.Round(saldoInicial, 2),
                saldo_final = Decimal.Round(saldoFinal, 2),
                saldo_promedio = Decimal.Round(saldos.Average(), 2),
                saldo_minimo = Decimal.Round(saldos.Min(), 2),
                saldo_maximo = Decimal.Round(saldos.Max(), 2),
                total_ingresos = Decimal.Round(totalIngresos, 2),
                total_egresos = Decimal.Round(totalEgresos, 2),
                variacion_neta = Decimal.Round(variacionNeta, 2),
                variacion_porcentaje = variacionPorcentaje
            }
        }));
    }

    [HttpGet("alertas")]
    public async Task<IActionResult> Alertas(
        [FromQuery] string? format = null,
        [FromQuery] string estado = "activa",
        [FromQuery(Name = "titular_id")] Guid? titularId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        var normalizedEstado = (estado ?? "activa").Trim().ToLowerInvariant();
        if (normalizedEstado != "activa" && normalizedEstado != "inactiva" && normalizedEstado != "todos")
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: estado debe ser activa, inactiva o todos");
        }

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var cuentas = await GetScopedAccountsAsync(scope, titularId, null, cancellationToken);
        if (titularId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a ese titular");
        }

        var cuentaIds = cuentas.Select(x => x.CuentaId).ToHashSet();
        var latestByCuenta = await GetLatestExtractsByCuentaAsync(cuentaIds, cancellationToken);
        var alertas = await GetResolvedAlertsByCuentaAsync(cuentaIds, cancellationToken);

        var data = cuentas
            .Select(cuenta =>
            {
                latestByCuenta.TryGetValue(cuenta.CuentaId, out var latest);
                alertas.TryGetValue(cuenta.CuentaId, out var alerta);
                var saldoActual = latest?.Saldo ?? 0m;
                var estadoAlerta = ResolveAlertState(saldoActual, alerta);

                return new
                {
                    cuenta_id = cuenta.CuentaId,
                    cuenta_nombre = NombreCuenta(cuenta.CuentaId, cuenta.CuentaNombre),
                    titular_id = cuenta.TitularId,
                    titular_nombre = NombreTitular(cuenta.TitularId, cuenta.TitularNombre),
                    divisa = cuenta.Divisa,
                    saldo_actual = Decimal.Round(saldoActual, 2),
                    saldo_minimo = alerta?.SaldoMinimo,
                    estado = estadoAlerta,
                    activa = alerta?.Activa ?? false
                };
            })
            .Where(x => normalizedEstado switch
            {
                "activa" => x.activa,
                "inactiva" => !x.activa && x.saldo_minimo.HasValue,
                _ => x.saldo_minimo.HasValue
            })
            .ToList();

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(data.Select(x => new
            {
                cuenta = x.cuenta_nombre,
                x.saldo_actual,
                x.saldo_minimo,
                x.estado
            }).ToList()));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            alertas = data,
            total = data.Count,
            total_activadas = data.Count(x => x.estado == "activada")
        }));
    }

    [HttpGet("auditoria")]
    public async Task<IActionResult> Auditoria(
        [FromQuery] string? format = null,
        [FromQuery(Name = "cuenta_id")] Guid? cuentaId = null,
        [FromQuery(Name = "titular_id")] Guid? titularId = null,
        [FromQuery(Name = "fecha_desde")] DateOnly? fechaDesde = null,
        [FromQuery(Name = "fecha_hasta")] DateOnly? fechaHasta = null,
        [FromQuery(Name = "tipo_accion")] string tipoAccion = "all",
        [FromQuery(Name = "limite")] int limite = 100,
        [FromQuery(Name = "pagina")] int pagina = 1,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFormat(format, out var isSimple))
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: El parametro format debe ser 'full' o 'simple'");
        }

        if (!cuentaId.HasValue && !titularId.HasValue)
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: Debe indicar cuenta_id o titular_id");
        }

        if (fechaDesde.HasValue && fechaHasta.HasValue && fechaDesde.Value > fechaHasta.Value)
        {
            return IntegrationError(StatusCodes.Status400BadRequest, "BAD_REQUEST: fecha_desde no puede ser mayor que fecha_hasta");
        }

        var normalizedTipoAccion = (tipoAccion ?? "all").Trim();
        limite = Math.Clamp(limite, 1, 1000);
        pagina = Math.Clamp(pagina, 1, MaxPagina);

        var (_, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var cuentas = await GetScopedAccountsAsync(scope, titularId, cuentaId, cancellationToken);
        if (titularId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a ese titular");
        }

        if (cuentaId.HasValue && cuentas.Count == 0)
        {
            return IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: Sin permisos para acceder a esa cuenta");
        }

        var cuentaIds = cuentas.Select(x => x.CuentaId).ToHashSet();
        var extractosScope = _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId))
            .Select(x => new { x.Id, x.CuentaId });
        var extractoIds = extractosScope.Select(x => x.Id);

        var query = _dbContext.Auditorias
            .AsNoTracking()
            .Where(x =>
                (x.EntidadTipo == "EXTRACTOS" && x.EntidadId.HasValue && extractoIds.Contains(x.EntidadId.Value)) ||
                (x.EntidadTipo == "CUENTAS" && x.EntidadId.HasValue && cuentaIds.Contains(x.EntidadId.Value)));

        if (!string.Equals(normalizedTipoAccion, "all", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(x => x.TipoAccion == normalizedTipoAccion);
        }

        if (fechaDesde.HasValue)
        {
            var from = fechaDesde.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(x => x.Timestamp >= from);
        }

        if (fechaHasta.HasValue)
        {
            var untilExclusive = fechaHasta.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(x => x.Timestamp < untilExclusive);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.Timestamp)
            .Skip((pagina - 1) * limite)
            .Take(limite)
            .ToListAsync(cancellationToken);

        var pageExtractoIds = rows
            .Where(x => x.EntidadTipo == "EXTRACTOS" && x.EntidadId.HasValue)
            .Select(x => x.EntidadId!.Value)
            .Distinct()
            .ToList();
        var extractoMap = pageExtractoIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await extractosScope
                .Where(x => pageExtractoIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.CuentaId, cancellationToken);
        var cuentaById = cuentas.ToDictionary(x => x.CuentaId);
        var data = rows.Select(x =>
        {
            Guid? resolvedCuentaId = null;
            if (x.EntidadTipo == "CUENTAS" && x.EntidadId.HasValue)
            {
                resolvedCuentaId = x.EntidadId.Value;
            }
            else if (x.EntidadTipo == "EXTRACTOS" && x.EntidadId.HasValue && extractoMap.TryGetValue(x.EntidadId.Value, out var cuentaIdValue))
            {
                resolvedCuentaId = cuentaIdValue;
            }

            cuentaById.TryGetValue(resolvedCuentaId ?? Guid.Empty, out var cuenta);

            return new
            {
                id = x.Id,
                timestamp = x.Timestamp,
                tipo_accion = x.TipoAccion,
                entidad_tipo = x.EntidadTipo,
                entidad_id = x.EntidadId,
                cuenta_id = resolvedCuentaId,
                cuenta_nombre = cuenta is null ? null : NombreCuenta(cuenta.CuentaId, cuenta.CuentaNombre),
                titular_id = cuenta?.TitularId,
                titular_nombre = cuenta is null ? null : NombreTitular(cuenta.TitularId, cuenta.TitularNombre),
                celda_referencia = x.CeldaReferencia,
                columna_nombre = x.ColumnaNombre,
                valor_anterior = x.ValorAnterior,
                valor_nuevo = x.ValorNuevo
            };
        }).ToList();

        if (isSimple)
        {
            return Ok(IntegrationApiResponses.Success(new
            {
                total_registros = total,
                pagina,
                registros = data.Select(x => new
                {
                    x.timestamp,
                    x.tipo_accion,
                    cuenta = x.cuenta_nombre,
                    x.celda_referencia,
                    x.valor_nuevo
                }).ToList()
            }));
        }

        return Ok(IntegrationApiResponses.Success(new
        {
            total_registros = total,
            pagina,
            registros_por_pagina = limite,
            paginas_totales = (int)Math.Ceiling(total / (double)limite),
            auditoria = data
        }));
    }

    // V-02.07: tope maximo de ids por lote entre titular_ids y cuenta_ids en
    // resolver-nombres. El tope no impide una re-identificacion masiva a base
    // de llamadas repetidas (cada una por debajo del limite), pero la hace
    // visible en la auditoria: el registro explicito de mas abajo deja el
    // NUMERO de ids resueltos por cada llamada, asi que un patron de muchas
    // llamadas pequenas queda igual de rastreable que un intento de lote unico.
    private const int MaxResolverNombresBatchSize = 200;

    [HttpPost("resolver-nombres")]
    public async Task<IActionResult> ResolverNombres(
        [FromBody] ResolverNombresRequest? request,
        CancellationToken cancellationToken)
    {
        var (token, scope, error) = await ResolveReadScopeAsync(cancellationToken);
        if (error is not null)
        {
            return error;
        }

        var titularIds = request?.TitularIds ?? [];
        var cuentaIds = request?.CuentaIds ?? [];

        if (titularIds.Count + cuentaIds.Count > MaxResolverNombresBatchSize)
        {
            return IntegrationError(
                StatusCodes.Status400BadRequest,
                $"BAD_REQUEST: El lote no puede superar {MaxResolverNombresBatchSize} ids entre titular_ids y cuenta_ids");
        }

        var titularIdSet = titularIds.ToHashSet();
        var cuentaIdSet = cuentaIds.ToHashSet();

        // V-02.07: se reutiliza GetScopedAccountsAsync (sin filtro de titular_id ni
        // cuenta_id), exactamente como hacen Titulares/Saldos/Alertas, para obtener
        // el universo completo de titulares y cuentas al que este token tiene
        // acceso de lectura. Un id pedido que no aparezca en ese universo
        // sencillamente no sale en la respuesta: no se distingue "no existe" de
        // "fuera de scope" para no convertir el endpoint en un oraculo de existencia.
        var cuentasEnScope = titularIdSet.Count > 0 || cuentaIdSet.Count > 0
            ? await GetScopedAccountsAsync(scope, null, null, cancellationToken)
            : [];

        var titularesResueltos = cuentasEnScope
            .Where(x => titularIdSet.Contains(x.TitularId))
            .GroupBy(x => new { x.TitularId, x.TitularNombre })
            .Select(g => new ResolverNombresTitularItemResponse
            {
                Id = g.Key.TitularId,
                Seudonimo = IntegrationPseudonyms.ForTitular(g.Key.TitularId),
                Nombre = g.Key.TitularNombre
            })
            .ToList();

        var cuentasResueltas = cuentasEnScope
            .Where(x => cuentaIdSet.Contains(x.CuentaId))
            .Select(x => new ResolverNombresCuentaItemResponse
            {
                Id = x.CuentaId,
                Seudonimo = IntegrationPseudonyms.ForCuenta(x.CuentaId),
                Nombre = x.CuentaNombre
            })
            .ToList();

        // V-02.07: IntegrationAuthMiddleware audita automaticamente cada request de
        // integracion (SaveIntegrationAuditAsync), pero solo serializa la query
        // string (context.Request.Query / RedactQueryValue), nunca el body de un
        // POST. Como aqui el body es precisamente lo sensible, se deja un registro
        // explicito en la auditoria general con el NUMERO de ids resueltos, nunca
        // los nombres ni los ids en si.
        _dbContext.Auditorias.Add(new Auditoria
        {
            Id = Guid.NewGuid(),
            TipoAccion = "integration_resolver_nombres",
            EntidadTipo = "INTEGRATION_TOKEN",
            EntidadId = token?.Id,
            DetallesJson = JsonSerializer.Serialize(new
            {
                titulares_resueltos = titularesResueltos.Count,
                cuentas_resueltas = cuentasResueltas.Count
            }),
            Timestamp = DateTime.UtcNow,
            IpAddress = HttpContext.Connection.RemoteIpAddress
        });
        // AUDITORIAS no admite INSERT en contexto de integracion (42501). Lo unico
        // pendiente de guardar aqui es esta fila, que escribe el propio servidor.
        using (RlsDbCommandInterceptor.SystemContextScope.Enter())
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return Ok(IntegrationApiResponses.Success(new ResolverNombresResponse
        {
            Titulares = titularesResueltos,
            Cuentas = cuentasResueltas
        }));
    }

    private async Task<(IntegrationToken? Token, IntegrationAccessScope Scope, IActionResult? Error)> ResolveReadScopeAsync(CancellationToken cancellationToken)
    {
        if (!TryGetToken(out var token))
        {
            return (null, new IntegrationAccessScope(), IntegrationError(StatusCodes.Status401Unauthorized, "UNAUTHORIZED: Token de integracion no autenticado"));
        }

        _tokenActual = token;

        var scope = await _integrationAuthorizationService.GetScopeAsync(token.Id, cancellationToken, "lectura");
        if (!scope.HasPermissions)
        {
            return (token, scope, IntegrationError(StatusCodes.Status403Forbidden, "FORBIDDEN: El token no tiene permisos de lectura para estos datos"));
        }

        return (token, scope, null);
    }

    private async Task<List<ScopedCuentaInfo>> GetScopedAccountsAsync(
        IntegrationAccessScope scope,
        Guid? titularId,
        Guid? cuentaId,
        CancellationToken cancellationToken)
    {
        var cuentasQuery = _integrationAuthorizationService.ApplyCuentaScope(_dbContext.Cuentas.AsNoTracking(), scope);
        if (titularId.HasValue)
        {
            cuentasQuery = cuentasQuery.Where(x => x.TitularId == titularId.Value);
        }

        if (cuentaId.HasValue)
        {
            cuentasQuery = cuentasQuery.Where(x => x.Id == cuentaId.Value);
        }

        // V-02.07: se ordena por Id (deterministico, traducible a SQL) en vez de
        // por Nombre real. El orden expuesto hacia la integracion se recalcula
        // mas abajo en base al seudonimo opaco, para no filtrar el orden
        // alfabetico real a los endpoints (Saldos, Alertas, etc.) que consumen
        // esta lista tal cual, sin reordenarla explicitamente.
        var cuentas = await cuentasQuery
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var titularIds = cuentas.Select(x => x.TitularId).Distinct().ToList();
        var titulares = await _integrationAuthorizationService
            .ApplyTitularScope(_dbContext.Titulares.AsNoTracking(), scope)
            .Where(x => titularIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var items = cuentas
            .Where(x => titulares.ContainsKey(x.TitularId))
            .Select(x =>
            {
                var titular = titulares[x.TitularId];
                return new ScopedCuentaInfo
                {
                    CuentaId = x.Id,
                    CuentaNombre = x.Nombre,
                    // V-02-07: sin excepcion, es un token de integracion externo.
                    Divisa = x.Divisa,
                    EsEfectivo = x.EsEfectivo,
                    Activa = x.Activa,
                    TitularId = titular.Id,
                    TitularNombre = titular.Nombre,
                    TitularTipo = titular.Tipo.ToString()
                };
            })
            .ToList();

        // V-02.07: reordenar por el seudonimo opaco de cuenta antes de devolver,
        // ya que este es el orden final que ven varios endpoints de lectura. Sin
        // anonimizar el orden es por nombre real y despues Id.
        return items
            .OrderBy(x => NombreCuenta(x.CuentaId, x.CuentaNombre))
            .ThenBy(x => x.CuentaId)
            .ToList();
    }

    private async Task<Dictionary<Guid, LatestExtractInfo>> GetLatestExtractsByCuentaAsync(
        IReadOnlyCollection<Guid> cuentaIds,
        CancellationToken cancellationToken)
    {
        if (cuentaIds.Count == 0)
        {
            return [];
        }

        var rows = await _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId))
            .GroupBy(x => x.CuentaId)
            .Select(g => g
                .OrderByDescending(x => x.FilaNumero)
                .ThenByDescending(x => x.Fecha)
                .Select(x => new LatestExtractInfo
                {
                    CuentaId = x.CuentaId,
                    Saldo = x.Saldo,
                    Fecha = x.Fecha,
                    FilaNumero = x.FilaNumero
                })
                .First())
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(x => x.CuentaId);
    }

    private async Task<Dictionary<Guid, MonthTotalsInfo>> GetMonthTotalsByCuentaAsync(
        IReadOnlyCollection<Guid> cuentaIds,
        CancellationToken cancellationToken)
    {
        if (cuentaIds.Count == 0)
        {
            return [];
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        var rows = await _dbContext.Extractos
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.CuentaId) && x.Fecha >= monthStart && x.Fecha <= today)
            .GroupBy(x => x.CuentaId)
            .Select(x => new MonthTotalsInfo
            {
                CuentaId = x.Key,
                Ingresos = x.Where(item => item.Monto > 0m).Sum(item => item.Monto),
                Egresos = x.Where(item => item.Monto < 0m).Sum(item => item.Monto)
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(x => x.CuentaId);
    }

    private async Task<Dictionary<Guid, ResolvedAlertInfo>> GetResolvedAlertsByCuentaAsync(
        IReadOnlyCollection<Guid> cuentaIds,
        CancellationToken cancellationToken)
    {
        if (cuentaIds.Count == 0)
        {
            return [];
        }

        var alerts = await _dbContext.AlertasSaldo
            .AsNoTracking()
            .Where(x => x.CuentaId == null || (x.CuentaId.HasValue && cuentaIds.Contains(x.CuentaId.Value)))
            .OrderByDescending(x => x.FechaCreacion)
            .ToListAsync(cancellationToken);

        var global = alerts.FirstOrDefault(x => x.CuentaId == null);
        var byCuenta = alerts
            .Where(x => x.CuentaId.HasValue)
            .GroupBy(x => x.CuentaId!.Value)
            .ToDictionary(x => x.Key, x => x.First());

        var result = new Dictionary<Guid, ResolvedAlertInfo>();
        foreach (var cuentaIdValue in cuentaIds)
        {
            var alert = byCuenta.GetValueOrDefault(cuentaIdValue) ?? global;
            if (alert is null)
            {
                continue;
            }

            result[cuentaIdValue] = new ResolvedAlertInfo
            {
                Activa = alert.Activa,
                SaldoMinimo = alert.SaldoMinimo
            };
        }

        return result;
    }

    private async Task<string> ResolvePrincipalCurrencyAsync(CancellationToken cancellationToken)
    {
        var activeBase = await _dbContext.DivisasActivas
            .AsNoTracking()
            .Where(x => x.Activa && x.EsBase)
            .OrderBy(x => x.Codigo)
            .Select(x => x.Codigo)
            .FirstOrDefaultAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(activeBase))
        {
            return activeBase.Trim().ToUpperInvariant();
        }

        var configValue = await _dbContext.Configuraciones
            .AsNoTracking()
            .Where(x => x.Clave == "divisa_principal_default")
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);

        return NormalizeDivisa(configValue) ?? "EUR";
    }

    private async Task<Dictionary<string, object?>> BuildRateSnapshotAsync(
        string principalCurrency,
        IEnumerable<string> currencies,
        CancellationToken cancellationToken)
    {
        var distinctCurrencies = currencies
            .Select(NormalizeDivisa)
            .Where(x => !string.IsNullOrWhiteSpace(x) && !x.Equals(principalCurrency, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        var rates = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (distinctCurrencies.Count == 0)
        {
            rates["fecha_actualizacion"] = null;
            return rates;
        }

        var rateRows = await _dbContext.TiposCambio
            .AsNoTracking()
            .Where(x =>
                (x.DivisaOrigen == principalCurrency && distinctCurrencies.Contains(x.DivisaDestino)) ||
                (x.DivisaDestino == principalCurrency && distinctCurrencies.Contains(x.DivisaOrigen)))
            .ToListAsync(cancellationToken);

        var distinctList = distinctCurrencies.ToList();
        if (distinctList.Count > 0)
        {
            // V-02-05 (MED-12): una sola llamada bulk en lugar de N awaits.
            var onePerCurrency = distinctList.ToDictionary(c => c, _ => 1m, StringComparer.OrdinalIgnoreCase);
            var bulk = await _tiposCambioService.BulkConvertAsync(onePerCurrency, principalCurrency, cancellationToken);
            foreach (var (currency, rate) in bulk)
            {
                rates[$"{principalCurrency}_{currency}"] = rate.HasValue ? Decimal.Round(rate.Value, 8) : 0m;
            }
        }

        rates["fecha_actualizacion"] = rateRows.Count == 0 ? null : rateRows.Max(x => x.FechaActualizacion);
        return rates;
    }

    /// <summary>
    /// Lote 5 (B-1): codigos de divisa del ambito que no tienen tipo de cambio
    /// utilizable hacia la divisa principal. Esas divisas no aportan al total
    /// convertido, asi que se listan para que el consumidor sepa que el total
    /// no las incluye. Solo se consultan las divisas de las cuentas visibles
    /// para el token: no se filtra por mas datos de los que permite el scope.
    /// </summary>
    private async Task<List<string>> ResolveDivisasSinTipoCambioAsync(
        string principalCurrency,
        IEnumerable<string> currencies,
        CancellationToken cancellationToken)
    {
        var distinctCurrencies = currencies
            .Select(NormalizeDivisa)
            .Where(x => !string.IsNullOrWhiteSpace(x) && !x.Equals(principalCurrency, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        if (distinctCurrencies.Count == 0)
        {
            return [];
        }

        // Sonda de 1m por divisa: el resultado es la propia tasa hacia la
        // divisa principal. Sin tasa, BulkConvertAsync devuelve null.
        var probe = distinctCurrencies.ToDictionary(c => c, _ => 1m, StringComparer.OrdinalIgnoreCase);
        var bulk = await _tiposCambioService.BulkConvertAsync(probe, principalCurrency, cancellationToken);

        return distinctCurrencies
            .Where(c => !bulk.TryGetValue(c, out var rate) || !rate.HasValue || rate.Value <= 0m)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<decimal> ConvertSaldoTotalAsync(
        IReadOnlyDictionary<Guid, decimal> saldos,
        IReadOnlyDictionary<Guid, string> currencyByCuenta,
        string principalCurrency,
        CancellationToken cancellationToken)
    {
        // V-02-05 (MED-12): agrupar por divisa y convertir en bulk.
        var saldosPorDivisa = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in saldos)
        {
            if (!currencyByCuenta.TryGetValue(entry.Key, out var currency))
            {
                continue;
            }
            saldosPorDivisa[currency] = saldosPorDivisa.GetValueOrDefault(currency, 0m) + entry.Value;
        }
        var bulk = await _tiposCambioService.BulkConvertAsync(saldosPorDivisa, principalCurrency, cancellationToken);
        decimal total = 0m;
        foreach (var (_, monto) in bulk)
        {
            total += monto ?? 0m;
        }
        return total;
    }

    // Conmutable por token: por defecto seudonimo opaco; con el flag desactivado
    // el nombre real. Se usa tambien como clave de ordenacion, para no filtrar
    // el orden alfabetico real cuando el token si anonimiza.
    private bool AnonimizarNombres => _tokenActual?.AnonimizarNombres ?? true;

    private string NombreTitular(Guid id, string nombreReal)
        => AnonimizarNombres ? IntegrationPseudonyms.ForTitular(id) : nombreReal;

    private string NombreCuenta(Guid id, string nombreReal)
        => AnonimizarNombres ? IntegrationPseudonyms.ForCuenta(id) : nombreReal;

    private bool TryGetToken(out IntegrationToken token)
    {
        token = null!;
        if (!HttpContext.Items.TryGetValue(IntegrationHttpContextItemKeys.CurrentIntegrationToken, out var item))
        {
            return false;
        }

        token = item as IntegrationToken ?? null!;
        return token is not null;
    }

    private IActionResult IntegrationError(int statusCode, string error)
    {
        return StatusCode(statusCode, IntegrationApiResponses.Failure(error));
    }

    private static bool TryResolveFormat(string? format, out bool isSimple)
    {
        var normalized = (format ?? "full").Trim().ToLowerInvariant();
        isSimple = normalized == "simple";
        return normalized is "full" or "simple";
    }

    private static string ResolveMovementType(decimal monto) => monto >= 0m ? "INGRESO" : "EGRESO";

    private static string ResolveAlertState(decimal saldoActual, ResolvedAlertInfo? alerta)
    {
        if (alerta is null)
        {
            return "sin_configuracion";
        }

        if (!alerta.Activa)
        {
            return "inactiva";
        }

        return saldoActual < alerta.SaldoMinimo ? "activada" : "ok";
    }

    private static List<DateRange> BuildBuckets(DateOnly start, DateOnly end, bool daily)
    {
        var ranges = new List<DateRange>();
        if (daily)
        {
            var cursor = start;
            while (cursor <= end)
            {
                ranges.Add(new DateRange(cursor, cursor));
                cursor = cursor.AddDays(1);
            }

            return ranges;
        }

        var weeklyStart = AlignToMonday(start);
        while (weeklyStart <= end)
        {
            var bucketEnd = weeklyStart.AddDays(6);
            if (bucketEnd > end)
            {
                bucketEnd = end;
            }

            ranges.Add(new DateRange(weeklyStart, bucketEnd));
            weeklyStart = weeklyStart.AddDays(7);
        }

        return ranges;
    }

    private static DateOnly AlignToMonday(DateOnly date)
    {
        var dayOfWeek = (int)date.DayOfWeek;
        var offset = dayOfWeek == 0 ? 6 : dayOfWeek - 1;
        return date.AddDays(-offset);
    }

    private static string? NormalizeDivisa(string? divisa)
    {
        if (string.IsNullOrWhiteSpace(divisa))
        {
            return null;
        }

        return divisa.Trim().ToUpperInvariant();
    }

    private sealed class ScopedCuentaInfo
    {
        public Guid CuentaId { get; set; }
        public string CuentaNombre { get; set; } = string.Empty;
        // V-02-07: IBAN y numero de cuenta ya no se proyectan hacia la integracion
        // externa. No se enmascaran: no salen.
        public string Divisa { get; set; } = "EUR";
        public bool EsEfectivo { get; set; }
        public bool Activa { get; set; }
        public Guid TitularId { get; set; }
        public string TitularNombre { get; set; } = string.Empty;
        public string TitularTipo { get; set; } = string.Empty;
    }

    private sealed class LatestExtractInfo
    {
        public Guid CuentaId { get; set; }
        public decimal Saldo { get; set; }
        public DateOnly Fecha { get; set; }
        public int FilaNumero { get; set; }
    }

    private sealed class MonthTotalsInfo
    {
        public Guid CuentaId { get; set; }
        public decimal Ingresos { get; set; }
        public decimal Egresos { get; set; }
    }

    private sealed class ResolvedAlertInfo
    {
        public bool Activa { get; set; }
        public decimal SaldoMinimo { get; set; }
    }

    private sealed class EvolucionExtractRow
    {
        public Guid CuentaId { get; set; }
        public DateOnly Fecha { get; set; }
        public decimal Monto { get; set; }
        public decimal Saldo { get; set; }
    }

    private sealed class EvolucionPoint
    {
        public DateOnly Fecha { get; set; }
        public decimal Saldo { get; set; }
        public decimal Ingresos { get; set; }
        public decimal Egresos { get; set; }
        public decimal Neto { get; set; }
    }

    private readonly record struct DateRange(DateOnly Start, DateOnly End);
}
