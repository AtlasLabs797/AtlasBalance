using System.Runtime.CompilerServices;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AtlasBalance.API.Data;

/// <summary>
/// Invalida los caches de dashboard, configuracion, scope de usuario,
/// autenticacion y tokens de integracion despues de un SaveChanges exitoso
/// cuando las entidades tocadas pueden haber cambiado resultados cacheados.
/// No depende de los controllers: cualquier ruta (incluidos jobs de
/// Hangfire) que use <c>SaveChangesAsync</c> del AppDbContext dispara la
/// invalidacion automaticamente.
///
/// Cobertura minima: cambios en <see cref="Extracto"/>,
/// <see cref="Cuenta"/>, <see cref="PlazoFijo"/>, <see cref="Titular"/>,
/// <see cref="Pais"/>, <see cref="PermisoUsuario"/>,
/// <see cref="PreferenciaUsuarioCuenta"/>, <see cref="TipoCambio"/>,
/// <see cref="DivisaActiva"/>, <see cref="Usuario"/>,
/// <see cref="Configuracion"/> o <see cref="IntegrationToken"/>.
/// </summary>
public sealed class DashboardCacheInvalidationInterceptor : SaveChangesInterceptor
{
    // Namespace del cache global de CONFIGURACIONES. Lo invalida este
    // interceptor en cada SaveChanges que toque Configuracion.
    private const string ConfiguracionCacheNamespace = "configuracion";

    private static readonly HashSet<Type> EntidadesQueInvalidanMetricas = new()
    {
        typeof(Extracto),
        typeof(ExtractoColumnaExtra),
        typeof(ExtractoDesglose),
        typeof(Cuenta),
        typeof(PlazoFijo),
        typeof(TipoCambio),
        typeof(DivisaActiva),
        typeof(Configuracion),
    };

    private static readonly HashSet<Type> EntidadesQueInvalidanScope = new()
    {
        typeof(PermisoUsuario),
        typeof(PreferenciaUsuarioCuenta),
        typeof(Usuario),
        typeof(Cuenta),
        typeof(Titular),
        typeof(Pais),
    };

    private static readonly HashSet<Type> EntidadesQueInvalidanReferencia = new()
    {
        typeof(DivisaActiva),
        typeof(Configuracion),
    };

    private static readonly HashSet<Type> EntidadesQueInvalidanConfiguracion = new()
    {
        typeof(Configuracion),
    };

    private static readonly HashSet<Type> EntidadesQueInvalidanAuthCurrent = new()
    {
        typeof(Usuario),
        typeof(PermisoUsuario),
        typeof(PreferenciaUsuarioCuenta),
    };

    private static readonly HashSet<Type> EntidadesQueInvalidanIntegrationToken = new()
    {
        typeof(IntegrationToken),
    };

    private static readonly HashSet<string> ClavesConfiguracionQueInvalidanReferencia = new(StringComparer.OrdinalIgnoreCase)
    {
        "divisa_principal_default",
        "dashboard_color_ingresos",
        "dashboard_color_egresos",
        "dashboard_color_saldo",
    };

    private readonly IDashboardCacheInvalidator _invalidator;
    private readonly ICacheService _cacheService;

    // Lo que hay que invalidar se decide en SavingChanges y se aplica en
    // SavedChanges. El estado pendiente va por contexto (no por instancia del
    // interceptor) porque una misma instancia puede estar registrada en varios
    // DbContext.
    private static readonly ConditionalWeakTable<DbContext, PendingInvalidation> Pendientes = new();

    public DashboardCacheInvalidationInterceptor(
        IDashboardCacheInvalidator invalidator,
        ICacheService cacheService)
    {
        _invalidator = invalidator;
        _cacheService = cacheService;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        Capture(eventData);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        Apply(eventData, result);

        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Apply(eventData, result);

        return base.SavedChanges(eventData, result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        Discard(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        Discard(eventData.Context);
        base.SaveChangesCanceled(eventData);
    }

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return base.SaveChangesCanceledAsync(eventData, cancellationToken);
    }

    /// <summary>
    /// Lee el ChangeTracker antes de que EF ejecute el SaveChanges: en
    /// SavedChanges ya se ha hecho AcceptAllChanges y todas las entradas estan
    /// en Unchanged, asi que mirar alli no invalida nunca.
    /// </summary>
    private static void Capture(DbContextEventData eventData)
    {
        if (eventData.Context is not AppDbContext dbContext)
        {
            return;
        }

        // Cada guardado empieza de cero: EF no avisa con SaveChangesFailed si
        // falla por concurrencia, y lo pendiente se arrastraria al siguiente.
        Pendientes.Remove(dbContext);

        bool invalidateMetrics = false;
        bool invalidateScope = false;
        bool invalidateReference = false;
        bool invalidateConfiguracion = false;
        bool invalidateAuthCurrent = false;
        bool invalidateIntegrationToken = false;

        foreach (var entry in dbContext.ChangeTracker.Entries())
        {
            var state = entry.State;
            if (state is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            var type = entry.Entity.GetType();
            if (EntidadesQueInvalidanMetricas.Contains(type))
            {
                invalidateMetrics = true;
            }

            if (EntidadesQueInvalidanScope.Contains(type))
            {
                invalidateScope = true;
            }

            if (EntidadesQueInvalidanReferencia.Contains(type))
            {
                // Solo algunas claves de Configuracion afectan a la referencia
                // del dashboard. Evitamos invalidar por cambios no relacionados
                // (SMTP, secretos, etc.), pero sin anular lo que ya haya pedido
                // otra entidad del mismo SaveChanges: aqui solo se acumula a
                // true.
                if (type != typeof(Configuracion) ||
                    entry.Entity is not Configuracion cfg ||
                    string.IsNullOrEmpty(cfg.Clave) ||
                    ClavesConfiguracionQueInvalidanReferencia.Contains(cfg.Clave))
                {
                    invalidateReference = true;
                }
            }

            if (EntidadesQueInvalidanConfiguracion.Contains(type))
            {
                // Cualquier cambio en CONFIGURACIONES invalida el cache de
                // todas las claves (esto protege todas las escrituras que
                // pasan por el contexto: servicios, jobs, seeds,
                // migraciones).
                invalidateConfiguracion = true;
            }

            if (EntidadesQueInvalidanAuthCurrent.Contains(type))
            {
                invalidateAuthCurrent = true;
            }

            // El uso (fecha e IP) cambia en cada peticion de integracion: invalidar por
            // eso dejaria la cache de tokens sin efecto.
            if (EntidadesQueInvalidanIntegrationToken.Contains(type) &&
                !AuditSaveChangesInterceptor.EsSoloUsoDeTokenIntegracion(entry))
            {
                invalidateIntegrationToken = true;
            }
        }

        if (!invalidateMetrics &&
            !invalidateScope &&
            !invalidateReference &&
            !invalidateConfiguracion &&
            !invalidateAuthCurrent &&
            !invalidateIntegrationToken)
        {
            return;
        }

        Pendientes.Add(dbContext, new PendingInvalidation
        {
            Metrics = invalidateMetrics,
            Scope = invalidateScope,
            Reference = invalidateReference,
            Configuracion = invalidateConfiguracion,
            AuthCurrent = invalidateAuthCurrent,
            IntegrationToken = invalidateIntegrationToken,
        });
    }

    private void Apply(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is not AppDbContext dbContext)
        {
            return;
        }

        if (!Pendientes.TryGetValue(dbContext, out var pending))
        {
            return;
        }

        // El estado pendiente se consume siempre: si el SaveChanges no escribio
        // nada, no hay nada que invalidar.
        Pendientes.Remove(dbContext);

        if (result <= 0)
        {
            return;
        }

        if (pending.Scope)
        {
            _invalidator.InvalidateDashboardScope();
            _cacheService.Invalidate(new CacheNamespace(UserAccessService.Namespace));
        }

        if (pending.Metrics)
        {
            _invalidator.InvalidateDashboardMetrics();
        }

        if (pending.Reference)
        {
            _invalidator.InvalidateDashboardReference();
        }

        if (pending.Configuracion)
        {
            _cacheService.Invalidate(new CacheNamespace(ConfiguracionCacheNamespace));
        }

        if (pending.AuthCurrent)
        {
            _cacheService.Invalidate(new CacheNamespace(AuthService.AuthCurrentNamespace));
        }

        if (pending.IntegrationToken)
        {
            _cacheService.Invalidate(new CacheNamespace(IntegrationTokenService.Namespace));
        }
    }

    private static void Discard(DbContext? context)
    {
        if (context is not null)
        {
            Pendientes.Remove(context);
        }
    }

    private sealed class PendingInvalidation
    {
        public bool Metrics { get; init; }
        public bool Scope { get; init; }
        public bool Reference { get; init; }
        public bool Configuracion { get; init; }
        public bool AuthCurrent { get; init; }
        public bool IntegrationToken { get; init; }
    }
}
