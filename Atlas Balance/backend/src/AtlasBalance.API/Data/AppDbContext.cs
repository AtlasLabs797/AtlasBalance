using System.Linq.Expressions;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.EntityFrameworkCore;

namespace AtlasBalance.API.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    // V-03.02 (M-9): modelo, snapshot y esquema real alineados por la migracion
    // 20261122223119_CloseM9SnapshotDrift. Ya no se ignora
    // PendingModelChangesWarning: si vuelve a haber deriva, Migrate() falla y
    // SnapshotModelDriftTests lo detecta antes.

    public DbSet<Usuario> Usuarios => Set<Usuario>();
    public DbSet<UsuarioEmail> UsuarioEmails => Set<UsuarioEmail>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<MfaTrustedDevice> MfaTrustedDevices => Set<MfaTrustedDevice>();
    public DbSet<Pais> Paises => Set<Pais>();
    public DbSet<Titular> Titulares => Set<Titular>();
    public DbSet<Cuenta> Cuentas => Set<Cuenta>();
    public DbSet<PlazoFijo> PlazosFijos => Set<PlazoFijo>();
    public DbSet<FormatoImportacion> FormatosImportacion => Set<FormatoImportacion>();
    public DbSet<Extracto> Extractos => Set<Extracto>();
    public DbSet<ImportacionLote> ImportacionLotes => Set<ImportacionLote>();
    public DbSet<ImportacionLoteFila> ImportacionLoteFilas => Set<ImportacionLoteFila>();
    public DbSet<ExtractoColumnaExtra> ExtractosColumnasExtra => Set<ExtractoColumnaExtra>();
    public DbSet<ExtractoDesglose> ExtractosDesgloses => Set<ExtractoDesglose>();
    public DbSet<RevisionExtractoEstado> RevisionExtractoEstados => Set<RevisionExtractoEstado>();
    public DbSet<PermisoUsuario> PermisosUsuario => Set<PermisoUsuario>();
    public DbSet<PreferenciaUsuarioCuenta> PreferenciasUsuarioCuenta => Set<PreferenciaUsuarioCuenta>();
    public DbSet<AlertaSaldo> AlertasSaldo => Set<AlertaSaldo>();
    public DbSet<AlertaDestinatario> AlertaDestinatarios => Set<AlertaDestinatario>();
    public DbSet<Auditoria> Auditorias => Set<Auditoria>();
    public DbSet<IaUsoUsuario> IaUsoUsuarios => Set<IaUsoUsuario>();
    public DbSet<IaConexion> IaConexiones => Set<IaConexion>();
    public DbSet<IntegrationToken> IntegrationTokens => Set<IntegrationToken>();
    public DbSet<IntegrationPermission> IntegrationPermissions => Set<IntegrationPermission>();
    public DbSet<AuditoriaIntegracion> AuditoriaIntegraciones => Set<AuditoriaIntegracion>();
    public DbSet<TipoCambio> TiposCambio => Set<TipoCambio>();
    public DbSet<MovimientoEsperado> MovimientosEsperados => Set<MovimientoEsperado>();
    public DbSet<Conciliacion> Conciliaciones => Set<Conciliacion>();
    public DbSet<DivisaActiva> DivisasActivas => Set<DivisaActiva>();
    public DbSet<Configuracion> Configuraciones => Set<Configuracion>();
    public DbSet<Backup> Backups => Set<Backup>();
    public DbSet<BackupOperation> BackupOperations => Set<BackupOperation>();
    public DbSet<BackupCloudConnection> BackupCloudConnections => Set<BackupCloudConnection>();
    public DbSet<BackupCloudCopy> BackupCloudCopies => Set<BackupCloudCopy>();
    public DbSet<Exportacion> Exportaciones => Set<Exportacion>();
    public DbSet<NotificacionAdmin> NotificacionesAdmin => Set<NotificacionAdmin>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasPostgresExtension("pgcrypto");
        modelBuilder.HasPostgresEnum<RolUsuario>();
        modelBuilder.HasPostgresEnum<TipoTitular>();
        modelBuilder.HasPostgresEnum<TipoCuenta>();
        modelBuilder.HasPostgresEnum<EstadoPlazoFijo>();
        modelBuilder.HasPostgresEnum<EstadoTokenIntegracion>();
        modelBuilder.HasPostgresEnum<FuenteTipoCambio>();
        modelBuilder.HasPostgresEnum<EstadoProceso>();
        modelBuilder.HasPostgresEnum<TipoProceso>();

        modelBuilder.Entity<Usuario>(entity =>
        {
            entity.ToTable("USUARIOS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Email).IsUnique();
            entity.HasIndex(e => e.Rol);
            entity.HasIndex(e => e.Activo);
            entity.HasIndex(e => e.PuedeUsarIa);
            entity.HasIndex(e => e.MfaEnabled);
            entity.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.SecurityStamp).HasMaxLength(64).IsRequired();
            entity.Property(e => e.MfaSecret).HasMaxLength(2048);
        });

        modelBuilder.Entity<UsuarioEmail>(entity =>
        {
            entity.ToTable("USUARIO_EMAILS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UsuarioId);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("REFRESH_TOKENS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UsuarioId);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.ExpiraEn);
            entity.Property(e => e.SecurityStamp).HasMaxLength(128);
            entity.Property(e => e.IpAddress).HasColumnType("inet");
            // V-02.07: id de sesion de login, estable entre rotaciones del token.
            entity.Property(e => e.SessionId).HasMaxLength(AuditRequestContext.MaxSessionIdLength);
            entity.HasIndex(e => e.SessionId);
            entity.HasQueryFilter(e => e.Usuario != null && e.Usuario.DeletedAt == null);
            entity.HasOne(e => e.Usuario).WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MfaTrustedDevice>(entity =>
        {
            entity.ToTable("MFA_TRUSTED_DEVICES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(e => e.SecurityStamp).HasMaxLength(128).IsRequired();
            entity.Property(e => e.UserAgentSummary).HasMaxLength(256);
            entity.Property(e => e.IpAddressSummary).HasMaxLength(128);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.UsuarioId);
            entity.HasIndex(e => e.ExpiresAt);
            entity.HasIndex(e => e.RevokedAt);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne(e => e.Usuario).WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Pais>(entity =>
        {
            entity.ToTable("PAISES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.Nombre).HasMaxLength(128).IsRequired();
            entity.Property(e => e.CodigoIso2).HasMaxLength(2);
            entity.HasIndex(e => e.Nombre).IsUnique();
            entity.HasIndex(e => e.CodigoIso2)
                .IsUnique()
                .HasFilter("\"codigo_iso2\" IS NOT NULL");
            entity.HasIndex(e => e.Activo);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Titular>(entity =>
        {
            entity.ToTable("TITULARES");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Nombre);
            entity.HasIndex(e => e.Tipo);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Cuenta>(entity =>
        {
            entity.ToTable("CUENTAS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TitularId);
            entity.HasIndex(e => e.Divisa);
            entity.HasIndex(e => e.PaisId);
            entity.HasIndex(e => e.EsEfectivo);
            entity.HasIndex(e => e.TipoCuenta);
            entity.HasIndex(e => e.Activa);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne(e => e.Titular).WithMany().HasForeignKey(e => e.TitularId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<FormatoImportacion>().WithMany().HasForeignKey(e => e.FormatoId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Pais).WithMany().HasForeignKey(e => e.PaisId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PlazoFijo>(entity =>
        {
            entity.ToTable("PLAZOS_FIJOS");
            entity.HasKey(e => e.Id);
            // V-02-05 (HIGH-6): xmin como token de concurrencia. RenovarAsync y
            // ProcesarVencimientosAsync colisionaban silenciosamente (last-write-wins).
            // El handler global DbUpdateConcurrencyException -> 409 ya existe en Program.cs.
            // V-03.01: equivalente a UseXminAsConcurrencyToken(), eliminado en Npgsql EF 10.
            entity.Property<uint>("xmin")
                .HasColumnType("xid")
                .IsRowVersion();
            entity.Property(e => e.InteresPrevisto).HasPrecision(18, 2);
            entity.HasIndex(e => e.CuentaId)
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL");
            entity.HasIndex(e => e.FechaVencimiento);
            entity.HasIndex(e => e.Estado);
            entity.HasIndex(e => e.CuentaReferenciaId);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne(e => e.Cuenta).WithOne().HasForeignKey<PlazoFijo>(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CuentaReferencia).WithMany().HasForeignKey(e => e.CuentaReferenciaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FormatoImportacion>(entity =>
        {
            entity.ToTable("FORMATOS_IMPORTACION");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MapeoJson).HasColumnType("jsonb");
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreadorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Extracto>(entity =>
        {
            entity.ToTable("EXTRACTOS");
            entity.HasKey(e => e.Id);
            // V-02-03 (H6): concurrencia optimista via xmin de Postgres.
            // Devuelve 409 DbUpdateConcurrencyException ante updates perdidos.
            // V-03.01: equivalente a UseXminAsConcurrencyToken(), eliminado en Npgsql EF 10.
            entity.Property<uint>("xmin")
                .HasColumnType("xid")
                .IsRowVersion();
            entity.Property(e => e.Monto).HasPrecision(18, 4);
            entity.Property(e => e.Saldo).HasPrecision(18, 4);
            entity.Property(e => e.ImportacionFingerprint).HasMaxLength(64);
            entity.Property(e => e.ImportacionLoteHash).HasMaxLength(64);
            entity.HasIndex(e => new { e.CuentaId, e.FilaNumero })
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL");
            // B-3: el UNIQUE de huella no filtraba deleted_at, asi que tras
            // revertir un lote (soft delete) no se podia reimportar la misma
            // huella. Indice UNIQUE parcial: la unicidad se exige solo entre
            // extractos activos.
            entity.HasIndex(e => new { e.CuentaId, e.ImportacionFingerprint })
                .IsUnique()
                .HasDatabaseName("ix_extractos_cuenta_id_importacion_fingerprint")
                .HasFilter("\"deleted_at\" IS NULL AND \"importacion_fingerprint\" IS NOT NULL");
            entity.HasIndex(e => e.ImportacionLoteHash);
            entity.HasIndex(e => e.ImportacionLoteId);
            // V-02-03 (H5): indice cubriente para busqueda de conciliacion.
            entity.HasIndex(e => new { e.CuentaId, e.Fecha, e.Monto });
            entity.HasIndex(e => new { e.CuentaId, e.Fecha });
            entity.HasIndex(e => new { e.CuentaId, e.DeletedAt });
            entity.HasIndex(e => e.Fecha);
            entity.HasIndex(e => e.Flagged);
            entity.HasIndex(e => e.Checked);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ImportacionLote>().WithMany().HasForeignKey(e => e.ImportacionLoteId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.CheckedById).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.FlaggedById).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioModificacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ImportacionLote>(entity =>
        {
            entity.ToTable("IMPORTACION_LOTES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TipoOrigen).HasMaxLength(16).IsRequired();
            entity.Property(e => e.NombreArchivo).HasMaxLength(260);
            entity.Property(e => e.Sha256).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Separador).HasMaxLength(16).IsRequired();
            entity.Property(e => e.MapeoJson).HasColumnType("jsonb");
            entity.Property(e => e.ResumenJson).HasColumnType("jsonb");
            entity.Property(e => e.LoteHash).HasMaxLength(64).IsRequired();
            entity.Property(e => e.IdempotencyKey).HasMaxLength(128);
            entity.Property(e => e.ConfirmacionIdempotencyKey).HasMaxLength(128);
            entity.Property(e => e.ConfirmacionResponseJson).HasColumnType("jsonb");
            entity.Property(e => e.Estado).HasMaxLength(24).IsRequired();
            entity.HasIndex(e => e.CuentaId);
            entity.HasIndex(e => e.LoteHash);
            entity.HasIndex(e => e.Sha256);
            entity.HasIndex(e => e.Estado);
            entity.HasIndex(e => e.FechaCreacion);
            entity.HasIndex(e => new { e.UsuarioCreadorId, e.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"idempotency_key\" IS NOT NULL");
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreadorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.ConfirmadoPorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.RevertidoPorId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ImportacionLoteFila>(entity =>
        {
            entity.ToTable("IMPORTACION_LOTE_FILAS");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Estado).HasMaxLength(24).IsRequired();
            entity.Property(e => e.DatosJson).HasColumnType("jsonb");
            entity.Property(e => e.ErroresJson).HasColumnType("jsonb");
            entity.Property(e => e.AdvertenciasJson).HasColumnType("jsonb");
            entity.Property(e => e.Fingerprint).HasMaxLength(64);
            // V-02-05 (MED-22): ISoftDelete explicito.
            entity.HasIndex(e => new { e.LoteId, e.Indice }).IsUnique().HasFilter("\"deleted_at\" IS NULL");
            entity.HasIndex(e => e.Fingerprint);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
            // V-02-03 (MEDIUM): cascade a restrict para que un borrado
            // accidental de lote (saltandose el soft-delete) no queme las filas
            // hijas todavia necesarias para auditoria.
            entity.HasOne<ImportacionLote>().WithMany().HasForeignKey(e => e.LoteId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExtractoColumnaExtra>(entity =>
        {
            entity.ToTable("EXTRACTOS_COLUMNAS_EXTRA");
            entity.HasKey(e => e.Id);
            // V-02-05 (MED-22): ISoftDelete.
            entity.HasIndex(e => new { e.ExtractoId, e.NombreColumna }).IsUnique().HasFilter("\"deleted_at\" IS NULL");
            // M-9: indice simple por FK; el compuesto es parcial y no sirve para el chequeo de la FK.
            entity.HasIndex(e => e.ExtractoId);
            entity.HasIndex(e => e.DeletedAt);
            // Nombres distintos del listado de movimientos (ExtractosController).
            entity.HasIndex(e => e.NombreColumna).HasFilter("\"deleted_at\" IS NULL");
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
            // V-02-03 (MEDIUM): cascade a restrict por la misma razon.
            entity.HasOne<Extracto>().WithMany().HasForeignKey(e => e.ExtractoId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExtractoDesglose>(entity =>
        {
            entity.ToTable("EXTRACTOS_DESGLOSES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TerceroNombre).HasMaxLength(256).IsRequired();
            entity.Property(e => e.Importe).HasPrecision(18, 4);
            entity.HasIndex(e => e.ExtractoId);
            entity.HasIndex(e => new { e.ExtractoId, e.Orden })
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL");
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Extracto>().WithMany().HasForeignKey(e => e.ExtractoId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioModificacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RevisionExtractoEstado>(entity =>
        {
            entity.ToTable("REVISION_EXTRACTO_ESTADOS");
            entity.HasKey(e => e.Id);
            // V-02-03 (H6): concurrencia optimista xmin.
            // V-03.01: equivalente a UseXminAsConcurrencyToken(), eliminado en Npgsql EF 10.
            entity.Property<uint>("xmin")
                .HasColumnType("xid")
                .IsRowVersion();
            entity.Property(e => e.Tipo).HasMaxLength(24).IsRequired();
            entity.Property(e => e.Estado).HasMaxLength(24).IsRequired();
            // V-02-05 (MED-22): ISoftDelete.
            entity.HasIndex(e => new { e.ExtractoId, e.Tipo }).IsUnique().HasFilter("\"deleted_at\" IS NULL");
            entity.HasIndex(e => e.Tipo);
            entity.HasIndex(e => e.Estado);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
            // V-02.08: referencia al extracto positivo emparejado como devolucion.
            // Restrict, mismo criterio que extracto_id: los extractos son soft-delete.
            // Indice unico parcial: un abono solo puede estar emparejado con una
            // comision activa; es la garantia real contra la carrera de dos
            // usuarios verificando el mismo abono a la vez.
            entity.HasIndex(e => e.ExtractoDevolucionId)
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL AND \"extracto_devolucion_id\" IS NOT NULL");
            entity.HasOne<Extracto>().WithMany().HasForeignKey(e => e.ExtractoDevolucionId).OnDelete(DeleteBehavior.Restrict);
            // V-02-03 (MEDIUM): cambiar cascade a restrict para no quemar historial
            // cuando se borra un extracto (que ya es soft-delete).
            entity.HasOne<Extracto>().WithMany().HasForeignKey(e => e.ExtractoId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioModificacionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PermisoUsuario>(entity =>
        {
            entity.ToTable("PERMISOS_USUARIO");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UsuarioId);
            entity.HasIndex(e => new { e.UsuarioId, e.CuentaId });
            entity.HasIndex(e => new { e.UsuarioId, e.PaisId });
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Titular>().WithMany().HasForeignKey(e => e.TitularId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Pais>().WithMany().HasForeignKey(e => e.PaisId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PreferenciaUsuarioCuenta>(entity =>
        {
            entity.ToTable("PREFERENCIAS_USUARIO_CUENTA");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UsuarioId);
            entity.HasIndex(e => new { e.UsuarioId, e.PaisId, e.TitularId, e.CuentaId });
            entity.Property(e => e.ColumnasVisibles).HasColumnType("jsonb");
            entity.Property(e => e.OrdenColumnas).HasColumnType("jsonb");
            entity.Property(e => e.ColumnasEditables).HasColumnType("jsonb");
            entity.Property(e => e.ColumnasVisiblesAdmin).HasColumnType("jsonb");
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Pais>().WithMany().HasForeignKey(e => e.PaisId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Titular>().WithMany().HasForeignKey(e => e.TitularId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertaSaldo>(entity =>
        {
            entity.ToTable("ALERTAS_SALDO");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SaldoMinimo).HasPrecision(18, 4);
            entity.HasIndex(e => e.CuentaId)
                .IsUnique()
                .HasDatabaseName("ix_alertas_saldo_cuenta_id_unique")
                .HasFilter("\"cuenta_id\" IS NOT NULL");
            entity.HasIndex(e => e.TipoTitular)
                .IsUnique()
                .HasDatabaseName("ix_alertas_saldo_tipo_titular_unique")
                .HasFilter("\"cuenta_id\" IS NULL AND \"tipo_titular\" IS NOT NULL");
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AlertaDestinatario>(entity =>
        {
            entity.ToTable("ALERTA_DESTINATARIOS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.AlertaId, e.UsuarioId }).IsUnique();
            entity.HasOne<AlertaSaldo>().WithMany().HasForeignKey(e => e.AlertaId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Auditoria>(entity =>
        {
            entity.ToTable("AUDITORIAS");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IpAddress).HasColumnType("inet");
            // V-02.07: json y NO jsonb. jsonb normaliza el texto (reordena
            // claves, quita espacios), asi que la cadena releida no coincidiria
            // con la que se firmo y toda la auditoria pareceria manipulada. json
            // conserva el texto tal cual y sigue validando que sea JSON valido.
            // Nada consulta AUDITORIAS.detalles_json con operadores jsonb.
            entity.Property(e => e.DetallesJson).HasColumnType("json");
            // Secuencia monotonica generada por Postgres: los huecos delatan
            // borrados en una tabla que ya es append-only por trigger.
            entity.Property(e => e.Secuencia).ValueGeneratedOnAdd();
            entity.HasAlternateKey(e => e.Secuencia);
            entity.Property(e => e.UserAgent).HasMaxLength(AuditRequestContext.MaxUserAgentLength);
            entity.Property(e => e.SessionId).HasMaxLength(AuditRequestContext.MaxSessionIdLength);
            entity.Property(e => e.Origen).HasMaxLength(16).IsRequired();
            // Base64 de un HMAC-SHA256: 44 caracteres exactos.
            entity.Property(e => e.Firma).HasMaxLength(64);
            entity.HasIndex(e => new { e.UsuarioId, e.Timestamp });
            entity.HasIndex(e => e.TipoAccion);
            entity.HasIndex(e => e.EntidadId);
            entity.HasIndex(e => e.Timestamp);
            // Las alertas de seguridad agrupan por IP y ventana temporal.
            entity.HasIndex(e => new { e.IpAddress, e.Timestamp });
            entity.HasIndex(e => new { e.TipoAccion, e.Timestamp });
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IaUsoUsuario>(entity =>
        {
            entity.ToTable("IA_USO_USUARIOS");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MonthKey).HasMaxLength(7).IsRequired();
            entity.Property(e => e.CosteEstimadoEur).HasPrecision(18, 8);
            entity.HasIndex(e => new { e.UsuarioId, e.MonthKey }).IsUnique();
            entity.HasIndex(e => e.FechaModificacion);
            // M-9: el indice ya existe en BD; se declara para alinear modelo y snapshot.
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne(e => e.Usuario).WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IaConexion>(entity =>
        {
            entity.ToTable("IA_CONEXIONES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Nombre).HasMaxLength(120);
            entity.Property(e => e.Proveedor).HasMaxLength(32);
            entity.Property(e => e.BaseUrl).HasMaxLength(512);
            entity.Property(e => e.OauthClientId).HasMaxLength(256);
            entity.Property(e => e.OauthSub).HasMaxLength(256);
            entity.Property(e => e.CuentaEmail).HasMaxLength(320);
            entity.Property(e => e.UltimoError).HasMaxLength(300);
            entity.Property(e => e.Modelo).HasMaxLength(256);
            entity.Property(e => e.ModelosJson).HasColumnType("jsonb");
            // Una sola conexion activa para toda la aplicacion.
            entity.HasIndex(e => e.Activa).IsUnique().HasFilter("\"activa\"");
            entity.HasIndex(e => e.CreadoPorId);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.CreadoPorId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IntegrationToken>(entity =>
        {
            entity.ToTable("INTEGRATION_TOKENS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.Estado);
            entity.HasIndex(e => e.FechaExpiracion);
            entity.HasIndex(e => e.RotatedFromTokenId);
            entity.Property(e => e.EndpointScopesJson).HasColumnType("jsonb");
            entity.Property(e => e.AnonimizarNombres).HasDefaultValue(true).HasSentinel(true);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreadorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<IntegrationToken>().WithMany().HasForeignKey(e => e.RotatedFromTokenId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IntegrationPermission>(entity =>
        {
            entity.ToTable("INTEGRATION_PERMISSIONS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenId);
            entity.HasIndex(e => e.TitularId);
            entity.HasIndex(e => e.CuentaId);
            entity.HasIndex(e => e.PaisId);
            entity.HasOne<IntegrationToken>().WithMany().HasForeignKey(e => e.TokenId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Titular>().WithMany().HasForeignKey(e => e.TitularId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Pais>().WithMany().HasForeignKey(e => e.PaisId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AuditoriaIntegracion>(entity =>
        {
            entity.ToTable("AUDITORIA_INTEGRACIONES");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Parametros).HasColumnType("jsonb");
            entity.Property(e => e.IpAddress).HasColumnType("inet");
            entity.HasIndex(e => e.TokenId);
            entity.HasIndex(e => e.Timestamp);
            entity.HasIndex(e => e.CodigoRespuesta);
            entity.HasOne<IntegrationToken>().WithMany().HasForeignKey(e => e.TokenId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TipoCambio>(entity =>
        {
            entity.ToTable("TIPOS_CAMBIO");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Tasa).HasPrecision(18, 8);
            entity.HasIndex(e => new { e.DivisaOrigen, e.DivisaDestino }).IsUnique();
        });

        modelBuilder.Entity<MovimientoEsperado>(entity =>
        {
            entity.ToTable("MOVIMIENTOS_ESPERADOS");
            entity.HasKey(e => e.Id);
            // V-02-03 (H6): concurrencia optimista xmin.
            // V-03.01: equivalente a UseXminAsConcurrencyToken(), eliminado en Npgsql EF 10.
            entity.Property<uint>("xmin")
                .HasColumnType("xid")
                .IsRowVersion();
            entity.Property(e => e.Monto).HasPrecision(18, 4);
            entity.Property(e => e.Divisa).HasMaxLength(8).IsRequired();
            entity.Property(e => e.Referencia).HasMaxLength(128);
            entity.Property(e => e.Concepto).HasMaxLength(512);
            entity.Property(e => e.Estado).HasMaxLength(24).IsRequired();
            entity.Property(e => e.Origen).HasMaxLength(32).IsRequired();
            // V-02-05 (MED-21): CHECK constraint sobre Estado. Evita valores basura.
            entity.ToTable(t => t.HasCheckConstraint("ck_movimientos_esperados_estado",
                "\"estado\" IN ('pendiente','sugerida','conciliada','excepcion','resuelta')"));
            entity.HasIndex(e => new { e.CuentaId, e.Estado });
            entity.HasIndex(e => new { e.CuentaId, e.FechaEsperada, e.Monto });
            entity.HasIndex(e => e.Referencia);
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioCreacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioModificacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Conciliacion>(entity =>
        {
            entity.ToTable("CONCILIACIONES");
            entity.HasKey(e => e.Id);
            // V-02-03 (H6): concurrencia optimista xmin.
            // V-03.01: equivalente a UseXminAsConcurrencyToken(), eliminado en Npgsql EF 10.
            entity.Property<uint>("xmin")
                .HasColumnType("xid")
                .IsRowVersion();
            entity.Property(e => e.Estado).HasMaxLength(24).IsRequired();
            entity.Property(e => e.Regla).HasMaxLength(64).IsRequired();
            entity.Property(e => e.ReferenciaNormalizada).HasMaxLength(256);
            entity.Property(e => e.ConceptoNormalizado).HasMaxLength(512);
            entity.Property(e => e.Observacion).HasMaxLength(1000);
            // V-02-05 (MED-21): CHECK constraint sobre Estado.
            entity.ToTable(t => t.HasCheckConstraint("ck_conciliaciones_estado",
                "\"estado\" IN ('sugerida','conciliada','excepcion','resuelta')"));
            // V-02-05 (MED-22): soft delete explicito en conciliacion.
            entity.HasIndex(e => new { e.CuentaId, e.Estado });
            entity.HasIndex(e => e.MovimientoEsperadoId);
            // B-6: un mismo extracto no puede quedar conciliado dos veces.
            // UNIQUE parcial: solo afecta a las conciliaciones en estado
            // 'conciliada' y no borradas logicamente. Sustituye al indice
            // simple sobre extracto_id.
            entity.HasIndex(e => e.ExtractoId)
                .IsUnique()
                .HasDatabaseName("ix_conciliaciones_extracto_id_conciliada")
                .HasFilter("\"estado\" = 'conciliada' AND \"extracto_id\" IS NOT NULL AND \"deleted_at\" IS NULL");
            entity.HasIndex(e => new { e.MovimientoEsperadoId, e.ExtractoId }).IsUnique().HasFilter("\"deleted_at\" IS NULL");
            entity.HasIndex(e => e.DeletedAt);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            // V-02-03 (MEDIUM): cascade a restrict. Borrar un movimiento esperado
            // NO debe destruir su historial de conciliacion.
            entity.HasOne<MovimientoEsperado>().WithMany().HasForeignKey(e => e.MovimientoEsperadoId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Extracto>().WithMany().HasForeignKey(e => e.ExtractoId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioSugerenciaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioConfirmacionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioResolucionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DivisaActiva>(entity =>
        {
            entity.ToTable("DIVISAS_ACTIVAS");
            entity.HasKey(e => e.Codigo);
        });

        modelBuilder.Entity<Configuracion>(entity =>
        {
            entity.ToTable("CONFIGURACION");
            entity.HasKey(e => e.Clave);
            entity.Property(e => e.EsSecreto).HasDefaultValue(false);
            entity.HasIndex(e => e.EsSecreto);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioModificacionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Backup>(entity =>
        {
            entity.ToTable("BACKUPS");
            entity.HasKey(e => e.Id);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.IniciadoPorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BackupOperation>(entity =>
        {
            entity.ToTable("BACKUP_OPERATIONS");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Tipo).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Estado).HasMaxLength(16).IsRequired();
            entity.Property(e => e.ResultadoJson).HasColumnType("jsonb");
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("ck_backup_operations_estado", "\"estado\" IN ('PENDING','RUNNING','SUCCESS','FAILED')");
                t.HasCheckConstraint("ck_backup_operations_tipo", "\"tipo\" IN ('MANUAL','DRIVE_IMPORT','RESTORE')");
            });
            entity.HasIndex(e => new { e.UsuarioId, e.FechaCreacion });
            entity.HasIndex(e => e.Estado);
            entity.HasIndex(e => e.DeletedById);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.UsuarioId).OnDelete(DeleteBehavior.SetNull).HasConstraintName("fk_backup_operations_usuario_id");
            entity.HasOne<Backup>().WithMany().HasForeignKey(e => e.BackupId).OnDelete(DeleteBehavior.SetNull).HasConstraintName("fk_backup_operations_backup_id");
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_backup_operations_deleted_by_id");
        });

        modelBuilder.Entity<BackupCloudConnection>(entity =>
        {
            entity.ToTable("BACKUP_CLOUD_CONNECTIONS");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Provider, e.DeletedAt });
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BackupCloudCopy>(entity =>
        {
            entity.ToTable("BACKUP_CLOUD_COPIES");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.BackupId);
            entity.HasIndex(e => new { e.Provider, e.Estado });
            entity.HasOne(e => e.Backup).WithMany().HasForeignKey(e => e.BackupId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Connection).WithMany().HasForeignKey(e => e.ConnectionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Exportacion>(entity =>
        {
            entity.ToTable("EXPORTACIONES");
            entity.HasKey(e => e.Id);
            entity.HasOne<Cuenta>().WithMany().HasForeignKey(e => e.CuentaId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.IniciadoPorId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Usuario>().WithMany().HasForeignKey(e => e.DeletedById).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<NotificacionAdmin>(entity =>
        {
            entity.ToTable("NOTIFICACIONES_ADMIN");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.DetallesJson).HasColumnType("jsonb");
        });

        ApplySoftDeleteQueryFilters(modelBuilder);
    }

    private static void ApplySoftDeleteQueryFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (!typeof(ISoftDelete).IsAssignableFrom(entityType.ClrType))
            {
                continue;
            }

            var parameter = Expression.Parameter(entityType.ClrType, "e");
            var deletedAtProp = Expression.Property(parameter, nameof(ISoftDelete.DeletedAt));
            var nullConstant = Expression.Constant(null, typeof(DateTime?));
            var body = Expression.Equal(deletedAtProp, nullConstant);
            var lambda = Expression.Lambda(body, parameter);
            modelBuilder.Entity(entityType.ClrType).HasQueryFilter(lambda);
        }
    }
}
