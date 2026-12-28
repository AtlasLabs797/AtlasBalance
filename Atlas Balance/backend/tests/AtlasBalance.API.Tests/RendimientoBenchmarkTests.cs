using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace AtlasBalance.API.Tests;

// Benchmark optativo de las rutas de lectura calientes contra PostgreSQL real
// con RLS real. No asserts de negocio: mide y deja huella de la respuesta.
// Se salta salvo ATLAS_BENCH=1 porque siembra 200.000 extractos.
public sealed partial class RowLevelSecurityTests
{
    private const int BenchEjecucionesMedidas = 5;
    private const string BenchPeriodoLargo = "24m";
    private const string BenchEmailAdmin = "bench.admin@atlas.local";
    private const string BenchEmailGerente = "bench.gerente@atlas.local";
    private const string BenchPrefijoTitular = "Titular bench ";
    private const string BenchPrefijoCuenta = "Cuenta bench ";

    private static readonly JsonSerializerOptions BenchJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    [Fact(Timeout = 1800000)]
    public async Task Benchmark_RutasCalientes()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("ATLAS_BENCH"), "1", StringComparison.Ordinal))
        {
            Assert.Skip("Benchmark optativo: ATLAS_BENCH=1");
        }

        var filas = 5000;
        var filasEnv = Environment.GetEnvironmentVariable("ATLAS_BENCH_FILAS");
        if (!string.IsNullOrWhiteSpace(filasEnv)
            && int.TryParse(filasEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var filasLeidas)
            && filasLeidas > 0)
        {
            filas = filasLeidas;
        }

        // ATLAS_BENCH_SOLO=texto ejecuta solo los escenarios cuyo nombre lo contenga.
        var solo = Environment.GetEnvironmentVariable("ATLAS_BENCH_SOLO") ?? string.Empty;

        // El periodo mas largo admitido por PeriodoHelper; se comprueba para no
        // medir en silencio un periodo que el helper descartaria.
        PeriodoHelper.Normalize(BenchPeriodoLargo, "1m").Should().Be(BenchPeriodoLargo);

        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);
        // Igual que Program.cs.
        runtimeConnection += ";Options=-c jit=off";

        using var escritor = new BenchEscritor();
        BenchSemilla? semilla = null;

        try
        {
            semilla = await BenchSembrarAsync(_fixture.ConnectionString, filas);
            await BenchAnalizarAsync(migrationConnection);

            var escenarios = BenchConstruirEscenarios(semilla.CuentaObjetivo);

            foreach (var rol in new[] { RolUsuario.ADMIN, RolUsuario.GERENTE })
            {
                var userId = rol == RolUsuario.ADMIN ? semilla.AdminId : semilla.GerenteId;
                var rolTexto = rol == RolUsuario.ADMIN ? "admin" : "gerente";

                foreach (var escenario in escenarios.Where(x => x.Nombre.Contains(solo, StringComparison.Ordinal)))
                {
                    var resultado = await BenchMedirAsync(runtimeConnection, userId, rol, escenario);
                    var linea = FormattableString.Invariant(
                        $"BENCH|{rolTexto}|{escenario.Nombre}|{resultado.MedianaMs:F2}|{resultado.MinimoMs:F2}|{resultado.ComandosSql}|{resultado.Huella}");
                    escritor.Linea(linea);

                    if (resultado.ComandosUltimaEjecucion.Count > 0 || escritor.TieneSql)
                    {
                        escritor.Sql($"=== {rolTexto} {escenario.Nombre}");
                        for (var i = 0; i < resultado.ComandosUltimaEjecucion.Count; i++)
                        {
                            var comando = resultado.ComandosUltimaEjecucion[i];
                            escritor.Sql(FormattableString.Invariant($"[{i}] {comando.Duracion.TotalMilliseconds:F3} ms"));
                            escritor.Sql(comando.Sql);
                        }
                    }
                }
            }

            if ("importar_lote".Contains(solo, StringComparison.Ordinal))
            {
                escritor.Linea(await BenchImportarAsync(runtimeConnection, semilla, int.TryParse(Environment.GetEnvironmentVariable("ATLAS_BENCH_IMPORTAR"), out var n) ? n : 1000));
            }
        }
        finally
        {
            if (semilla is not null)
            {
                await BenchLimpiarAsync(_fixture.ConnectionString, semilla);
            }
        }
    }

    // ---------------------------------------------------------------------
    // Siembra determinista: todo id sale de md5('texto' || n)::uuid.
    // ---------------------------------------------------------------------
    private static async Task<BenchSemilla> BenchSembrarAsync(string adminConnection, int filas)
    {
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandTimeout = 900;
            command.CommandText = """
                INSERT INTO "TITULARES" (id, nombre, tipo, fecha_creacion)
                SELECT md5('atlas-bench-titular-' || i)::uuid,
                       'Titular bench ' || lpad(i::text, 2, '0'),
                       0,
                       TIMESTAMPTZ '2026-01-01 00:00:00+00'
                FROM generate_series(1, 10) AS i
                ON CONFLICT DO NOTHING;

                INSERT INTO "CUENTAS" (id, titular_id, nombre, divisa, banco_nombre, tipo_cuenta, es_efectivo, activa, fecha_creacion)
                SELECT md5('atlas-bench-cuenta-' || i)::uuid,
                       md5('atlas-bench-titular-' || ((i - 1) % 10 + 1))::uuid,
                       'Cuenta bench ' || lpad(i::text, 2, '0'),
                       CASE WHEN i <= 24 THEN 'EUR' WHEN i <= 34 THEN 'USD' ELSE 'GBP' END,
                       'Banco bench',
                       CASE WHEN i IN (39, 40) THEN 2 ELSE 0 END,
                       false,
                       true,
                       TIMESTAMPTZ '2026-01-01 00:00:00+00'
                FROM generate_series(1, 40) AS i
                ON CONFLICT DO NOTHING;

                INSERT INTO "PLAZOS_FIJOS" (id, cuenta_id, fecha_inicio, fecha_vencimiento, interes_previsto, renovable, estado, fecha_creacion)
                SELECT md5('atlas-bench-plazo-' || i)::uuid,
                       md5('atlas-bench-cuenta-' || i)::uuid,
                       DATE '2026-01-01',
                       DATE '2027-01-01',
                       12.50,
                       false,
                       0,
                       TIMESTAMPTZ '2026-01-01 00:00:00+00'
                FROM generate_series(39, 40) AS i
                ON CONFLICT DO NOTHING;

                INSERT INTO "USUARIOS" (id, email, password_hash, nombre_completo, rol, activo, primer_login,
                                        puede_usar_ia, mfa_enabled, failed_login_attempts, security_stamp, fecha_creacion)
                VALUES
                    (md5('atlas-bench-usuario-admin')::uuid, 'bench.admin@atlas.local', 'bench', 'Bench Admin',
                     0, true, false, false, false, 0, 'bench-admin-stamp', TIMESTAMPTZ '2026-01-01 00:00:00+00'),
                    (md5('atlas-bench-usuario-gerente')::uuid, 'bench.gerente@atlas.local', 'bench', 'Bench Gerente',
                     1, true, false, false, false, 0, 'bench-gerente-stamp', TIMESTAMPTZ '2026-01-01 00:00:00+00')
                ON CONFLICT DO NOTHING;

                INSERT INTO "PERMISOS_USUARIO" (id, usuario_id, cuenta_id, titular_id, pais_id,
                                                 puede_ver_cuentas, puede_agregar_lineas, puede_editar_lineas,
                                                 puede_eliminar_lineas, puede_importar, puede_ver_dashboard,
                                                 puede_revisar_lineas, puede_aprobar_importaciones,
                                                 puede_conciliar, puede_cerrar_conciliacion)
                SELECT md5('atlas-bench-permiso-' || u.rol_nombre || '-' || c.nombre)::uuid,
                       u.id,
                       c.id,
                       NULL,
                       NULL,
                       true, false, true, false, true, true, true, true, false, false
                FROM (VALUES (md5('atlas-bench-usuario-admin')::uuid, 'admin'),
                             (md5('atlas-bench-usuario-gerente')::uuid, 'gerente')) AS u(id, rol_nombre)
                CROSS JOIN (SELECT id, nombre FROM "CUENTAS"
                            WHERE nombre IN ('Cuenta bench 01', 'Cuenta bench 02', 'Cuenta bench 03', 'Cuenta bench 04',
                                             'Cuenta bench 05', 'Cuenta bench 06', 'Cuenta bench 07', 'Cuenta bench 08')) AS c
                ON CONFLICT DO NOTHING;
                """;
            await command.ExecuteNonQueryAsync();
        }

        // Extractos: fecha creciente con fila_numero repartida en los 3 anos
        // anteriores a 2026-12-26; 200 plantillas de concepto (2% comision,
        // 1% seguro, 1% nomina); signo alterno salvo comision/seguro, que son
        // cargos para que entren en los listados de revision.
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandTimeout = 1800;
            command.CommandText = """
                INSERT INTO "EXTRACTOS" (id, cuenta_id, fecha, concepto, monto, saldo, fila_numero, checked, flagged, fecha_creacion)
                SELECT md5('atlas-bench-extracto-' || i || '-' || n)::uuid,
                       md5('atlas-bench-cuenta-' || i)::uuid,
                       DATE '2023-12-27' + (((n - 1)::bigint * 1096) / @filas)::int,
                       CASE WHEN (n % 200) < 4 THEN 'Comision mantenimiento ' || (n % 200)
                            WHEN (n % 200) < 6 THEN 'Seguro poliza ' || (n % 200)
                            WHEN (n % 200) < 8 THEN 'Nomina mensual ' || (n % 200)
                            ELSE 'Movimiento generico ' || (n % 200) END,
                       (CASE WHEN (n % 200) < 6 THEN -1 WHEN (n % 2) = 0 THEN 1 ELSE -1 END)
                           * (((n::bigint * 7919) % 9000 + 200)::numeric / 100),
                       ((n::bigint * 104729) % 1000000)::numeric / 100,
                       n,
                       false,
                       false,
                       TIMESTAMPTZ '2026-01-01 00:00:00+00'
                FROM generate_series(1, 40) AS i
                CROSS JOIN generate_series(1, @filas) AS n
                ON CONFLICT DO NOTHING;
                """;
            command.Parameters.Add(new NpgsqlParameter("filas", NpgsqlDbType.Integer) { Value = filas });
            await command.ExecuteNonQueryAsync();
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandTimeout = 1800;
            command.CommandText = """
                INSERT INTO "EXTRACTOS_COLUMNAS_EXTRA" (id, extracto_id, nombre_columna, valor)
                SELECT md5('atlas-bench-extra-' || i || '-' || n || '-' || c)::uuid,
                       md5('atlas-bench-extracto-' || i || '-' || n)::uuid,
                       CASE c WHEN 1 THEN 'Referencia' WHEN 2 THEN 'Oficina' ELSE 'Codigo' END,
                       'V' || i || '-' || n || '-' || c
                FROM generate_series(1, 40) AS i
                CROSS JOIN generate_series(1, @filas) AS n
                CROSS JOIN generate_series(1, 3) AS c
                ON CONFLICT DO NOTHING;
                """;
            command.Parameters.Add(new NpgsqlParameter("filas", NpgsqlDbType.Integer) { Value = filas });
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();

        // Divisas y tipos de cambio: ON CONFLICT para respetar lo que ya
        // siembren las migraciones. RETURNING devuelve solo lo insertado aqui,
        // que es lo unico que se retira en la limpieza.
        var divisasInsertadas = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 120;
            command.CommandText = """
                INSERT INTO "DIVISAS_ACTIVAS" (codigo, nombre, simbolo, activa, es_base)
                VALUES ('EUR', 'Euro', 'E', true, true),
                       ('USD', 'Dolar', '$', true, false),
                       ('GBP', 'Libra', 'L', true, false)
                ON CONFLICT (codigo) DO NOTHING
                RETURNING codigo;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                divisasInsertadas.Add(reader.GetString(0));
            }
        }

        var tiposCambioIds = new List<Guid>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 120;
            command.CommandText = """
                INSERT INTO "TIPOS_CAMBIO" (id, divisa_origen, divisa_destino, tasa, fecha_actualizacion, fuente)
                VALUES
                    (md5('atlas-bench-tc-EUR-USD')::uuid, 'EUR', 'USD', 1.08700000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1),
                    (md5('atlas-bench-tc-USD-EUR')::uuid, 'USD', 'EUR', 0.92000000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1),
                    (md5('atlas-bench-tc-EUR-GBP')::uuid, 'EUR', 'GBP', 0.85470000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1),
                    (md5('atlas-bench-tc-GBP-EUR')::uuid, 'GBP', 'EUR', 1.17000000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1),
                    (md5('atlas-bench-tc-USD-GBP')::uuid, 'USD', 'GBP', 0.79000000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1),
                    (md5('atlas-bench-tc-GBP-USD')::uuid, 'GBP', 'USD', 1.26580000, TIMESTAMPTZ '2026-01-01 00:00:00+00', 1)
                ON CONFLICT DO NOTHING
                RETURNING id;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tiposCambioIds.Add(reader.GetGuid(0));
            }
        }

        var titularIds = await BenchLeerGuidsAsync(
            connection,
            $"""SELECT id FROM "TITULARES" WHERE nombre LIKE '{BenchPrefijoTitular}%' ORDER BY nombre""");
        var cuentaIds = await BenchLeerGuidsAsync(
            connection,
            $"""SELECT id FROM "CUENTAS" WHERE nombre LIKE '{BenchPrefijoCuenta}%' ORDER BY nombre""");
        var cuentaObjetivo = await BenchLeerGuidsAsync(
            connection,
            $"""SELECT id FROM "CUENTAS" WHERE nombre = '{BenchPrefijoCuenta}01'""");
        var adminIds = await BenchLeerGuidsAsync(
            connection,
            $"""SELECT id FROM "USUARIOS" WHERE email = '{BenchEmailAdmin}'""");
        var gerenteIds = await BenchLeerGuidsAsync(
            connection,
            $"""SELECT id FROM "USUARIOS" WHERE email = '{BenchEmailGerente}'""");

        cuentaIds.Should().HaveCount(40);
        titularIds.Should().HaveCount(10);
        cuentaObjetivo.Should().HaveCount(1);
        adminIds.Should().HaveCount(1);
        gerenteIds.Should().HaveCount(1);

        return new BenchSemilla(
            cuentaIds,
            titularIds,
            [adminIds[0], gerenteIds[0]],
            tiposCambioIds,
            divisasInsertadas,
            adminIds[0],
            gerenteIds[0],
            cuentaObjetivo[0]);
    }

    private static async Task<List<Guid>> BenchLeerGuidsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = sql;
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    // VACUUM ANALYZE como propietario (estado que deja autovacuum): sin estadisticas el planificador estima 1 fila
    // y elige planes que no se parecen a los de produccion.
    private static async Task BenchAnalizarAsync(string migrationConnection)
    {
        await using var owner = new NpgsqlConnection(migrationConnection);
        await owner.OpenAsync();
        foreach (var tabla in new[]
                 {
                     "USUARIOS", "TITULARES", "CUENTAS", "PLAZOS_FIJOS", "PERMISOS_USUARIO",
                     "EXTRACTOS", "EXTRACTOS_COLUMNAS_EXTRA", "DIVISAS_ACTIVAS", "TIPOS_CAMBIO"
                 })
        {
            await using var analyze = owner.CreateCommand();
            analyze.CommandTimeout = 900;
            analyze.CommandText = $"VACUUM (ANALYZE) \"{tabla}\"";
            await analyze.ExecuteNonQueryAsync();
        }
    }

    private static async Task BenchLimpiarAsync(string adminConnection, BenchSemilla semilla)
    {
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await SetRlsContextAsync(connection, "system", null, null, true, true, "system");
        await using var delete = connection.CreateCommand();
        delete.CommandTimeout = 1800;
        // Superusuario del contenedor de pruebas: sin FKs ni el trigger append-only.
        delete.CommandText = """
            SET session_replication_role = replica;
            DELETE FROM "AUDITORIAS" WHERE usuario_id = ANY(@usuarios);
            DELETE FROM "EXTRACTOS_COLUMNAS_EXTRA" WHERE extracto_id IN (SELECT id FROM "EXTRACTOS" WHERE cuenta_id = ANY(@cuentas));
            DELETE FROM "IMPORTACION_LOTE_FILAS" WHERE lote_id IN (SELECT id FROM "IMPORTACION_LOTES" WHERE cuenta_id = ANY(@cuentas));
            DELETE FROM "EXTRACTOS" WHERE cuenta_id = ANY(@cuentas);
            DELETE FROM "IMPORTACION_LOTES" WHERE cuenta_id = ANY(@cuentas);
            DELETE FROM "PLAZOS_FIJOS" WHERE cuenta_id = ANY(@cuentas);
            DELETE FROM "PERMISOS_USUARIO" WHERE usuario_id = ANY(@usuarios);
            DELETE FROM "CUENTAS" WHERE id = ANY(@cuentas);
            DELETE FROM "TITULARES" WHERE id = ANY(@titulares);
            DELETE FROM "USUARIOS" WHERE id = ANY(@usuarios);
            """;
        delete.Parameters.Add(new NpgsqlParameter("cuentas", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = semilla.CuentaIds.ToArray() });
        delete.Parameters.Add(new NpgsqlParameter("titulares", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = semilla.TitularIds.ToArray() });
        delete.Parameters.Add(new NpgsqlParameter("usuarios", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = semilla.UsuarioIds.ToArray() });
        await delete.ExecuteNonQueryAsync();

        if (semilla.TipoCambioIds.Count > 0)
        {
            await using var borrarTasas = connection.CreateCommand();
            borrarTasas.CommandTimeout = 120;
            borrarTasas.CommandText = """DELETE FROM "TIPOS_CAMBIO" WHERE id = ANY(@ids)""";
            borrarTasas.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = semilla.TipoCambioIds.ToArray() });
            await borrarTasas.ExecuteNonQueryAsync();
        }

        if (semilla.DivisasInsertadas.Count > 0)
        {
            await using var borrarDivisas = connection.CreateCommand();
            borrarDivisas.CommandTimeout = 120;
            borrarDivisas.CommandText = """DELETE FROM "DIVISAS_ACTIVAS" WHERE codigo = ANY(@codigos)""";
            borrarDivisas.Parameters.Add(new NpgsqlParameter("codigos", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = semilla.DivisasInsertadas.ToArray() });
            await borrarDivisas.ExecuteNonQueryAsync();
        }
    }

    // Importacion real de un gerente: crear y confirmar un lote de n filas con dos
    // columnas extra y auditoria. Una sola pasada: escribe y no es repetible.
    private static async Task<string> BenchImportarAsync(string runtimeConnection, BenchSemilla semilla, int filas)
    {
        var raw = string.Join('\n', Enumerable.Range(1, filas).Select(n =>
            FormattableString.Invariant($"{1 + n % 28:00}/06/2026\tImportado bench {n}\t{n}.25\t{1000 + n}.50\tREF-{n}\tOF-{n % 7}")));
        var rol = RolUsuario.GERENTE.ToString();
        var (accessor, http) = BuildUserHttp(semilla.GerenteId, RolUsuario.GERENTE, "/api/importacion/lotes");
        var auditoria = new AuditSaveChangesInterceptor(accessor, NullLogger<AuditSaveChangesInterceptor>.Instance, TestAuditService.Signer());
        var contador = new BenchSqlInterceptor();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(runtimeConnection + ";Command Timeout=1200")
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new RlsDbCommandInterceptor(accessor, new RlsContextSecret(RlsContextSecret)), auditoria, new InsercionEnBloqueInterceptor(), contador)
            .Options);
        var service = new ImportacionService(db, TestAuditService.Create(db, accessor), TestUserAccess.Create(db));

        var reloj = Stopwatch.StartNew();
        var lote = await service.CrearLoteAsync(semilla.GerenteId, rol, new ImportacionLoteCrearRequest
        {
            CuentaId = semilla.CuentaObjetivo,
            RawData = raw,
            Separador = "tab",
            Mapeo = new MapeoColumnasRequest
            {
                Fecha = 0, Concepto = 1, Monto = 2, Saldo = 3,
                ColumnasExtra = [new MapeoColumnaExtraRequest { Nombre = "Referencia", Indice = 4 }, new MapeoColumnaExtraRequest { Nombre = "Oficina", Indice = 5 }]
            }
        }, http, CancellationToken.None);
        var crear = reloj.Elapsed.TotalMilliseconds;
        db.ChangeTracker.Clear();
        reloj.Restart();
        var respuesta = await service.ConfirmarLoteAsync(semilla.GerenteId, rol, lote.Lote.Id, new ImportacionLoteConfirmarRequest { AceptaAdvertencias = true }, http, CancellationToken.None);
        var confirmar = reloj.Elapsed.TotalMilliseconds;
        respuesta.FilasImportadas.Should().Be(filas);
        return FormattableString.Invariant($"BENCH|gerente|importar_lote_{filas}_crear_confirmar|{crear:F0}|{confirmar:F0}|{contador.Comandos.Count}|{respuesta.FilasImportadas}");
    }

    // ---------------------------------------------------------------------
    // Escenarios
    // ---------------------------------------------------------------------
    private static List<BenchEscenario> BenchConstruirEscenarios(Guid cuentaObjetivo)
    {
        var desde = new DateOnly(2026, 11, 26);
        var hasta = new DateOnly(2026, 12, 26);

        return
        [
            new BenchEscenario("extractos_listar_p1", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_cuenta", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, cuentaId: cuentaObjetivo, ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_cuenta_monto", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, sortBy: "monto", sortDir: "desc", cuentaId: cuentaObjetivo, ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_search_nomina", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, search: "nomina", ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_search_zzznoexiste", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, search: "zzznoexiste", ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_p50", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 50, pageSize: 100, ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_listar_ultimo_mes", "/api/extractos", async e =>
            {
                var result = await e.Extractos.Listar(page: 1, pageSize: 100, fechaDesde: desde, fechaHasta: hasta, ct: CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_titulares_resumen_1m", "/api/extractos/titulares-resumen", async e =>
            {
                var result = await e.Extractos.GetTitularesResumen("1m", null, CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_cuenta_resumen", $"/api/extractos/cuentas/{cuentaObjetivo}/resumen", async e =>
            {
                var result = await e.Extractos.GetCuentaResumen(cuentaObjetivo, "1m", null, CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("extractos_columnas_visibles", "/api/extractos/columnas-visibles", async e =>
            {
                var result = await e.Extractos.GetColumnasVisibles(cuentaObjetivo, null, null, CancellationToken.None);
                return result.Should().BeOfType<OkObjectResult>().Subject.Value;
            }),
            new BenchEscenario("dashboard_principal", "/api/dashboard/principal", async e =>
            {
                var respuesta = await e.Dashboard.GetPrincipalAsync(e.UserId, null, null, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            }),
            new BenchEscenario("dashboard_saldos_divisa", "/api/dashboard/saldos-divisa", async e =>
            {
                var respuesta = await e.Dashboard.GetSaldosDivisaAsync(e.UserId, null, null, null, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            }),
            new BenchEscenario("dashboard_evolucion_1m", "/api/dashboard/evolucion", async e =>
            {
                var respuesta = await e.Dashboard.GetEvolucionAsync(e.UserId, "1m", null, null, null, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            }),
            new BenchEscenario("dashboard_evolucion_24m", "/api/dashboard/evolucion", async e =>
            {
                var respuesta = await e.Dashboard.GetEvolucionAsync(e.UserId, BenchPeriodoLargo, null, null, null, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            }),
            new BenchEscenario("revision_comisiones_p1", "/api/revision/comisiones", async e =>
            {
                var scope = await e.Acceso.GetScopeAsync(e.UserId, e.Rol.ToString(), CancellationToken.None);
                var respuesta = await e.Revision.GetComisionesAsync(scope, new RevisionQueryRequest { Page = 1 }, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            }),
            new BenchEscenario("revision_seguros_p1", "/api/revision/seguros", async e =>
            {
                var scope = await e.Acceso.GetScopeAsync(e.UserId, e.Rol.ToString(), CancellationToken.None);
                var respuesta = await e.Revision.GetSegurosAsync(scope, new RevisionQueryRequest { Page = 1 }, CancellationToken.None);
                respuesta.Should().NotBeNull();
                return respuesta;
            })
        ];
    }

    // 1 ejecucion en caliente + 5 medidas; cada una con DbContext y caches nuevos.
    private static async Task<BenchResultado> BenchMedirAsync(
        string runtimeConnection,
        Guid userId,
        RolUsuario rol,
        BenchEscenario escenario)
    {
        var tiempos = new List<double>(BenchEjecucionesMedidas);
        object? ultimaRespuesta = null;
        IReadOnlyList<BenchComando> ultimosComandos = [];

        for (var i = 0; i <= BenchEjecucionesMedidas; i++)
        {
            await using var entorno = new BenchEntorno(runtimeConnection, userId, rol, escenario.Ruta);
            var reloj = Stopwatch.StartNew();
            var respuesta = await escenario.Ejecutar(entorno);
            reloj.Stop();

            if (i == 0)
            {
                continue;
            }

            tiempos.Add(reloj.Elapsed.TotalMilliseconds);
            ultimaRespuesta = respuesta;
            ultimosComandos = entorno.Contador.Comandos;
        }

        tiempos.Sort();
        var mediana = tiempos[tiempos.Count / 2];

        return new BenchResultado(
            mediana,
            tiempos[0],
            ultimosComandos.Count,
            BenchHuella(ultimaRespuesta),
            ultimosComandos);
    }

    private static string BenchHuella(object? respuesta)
    {
        var json = JsonSerializer.Serialize(respuesta, BenchJson);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    // ---------------------------------------------------------------------
    // Tipos de apoyo
    // ---------------------------------------------------------------------
    private sealed record BenchSemilla(
        IReadOnlyList<Guid> CuentaIds,
        IReadOnlyList<Guid> TitularIds,
        IReadOnlyList<Guid> UsuarioIds,
        IReadOnlyList<Guid> TipoCambioIds,
        IReadOnlyList<string> DivisasInsertadas,
        Guid AdminId,
        Guid GerenteId,
        Guid CuentaObjetivo);

    private sealed record BenchEscenario(string Nombre, string Ruta, Func<BenchEntorno, Task<object?>> Ejecutar);

    private sealed record BenchComando(string Sql, TimeSpan Duracion);

    private sealed record BenchResultado(
        double MedianaMs,
        double MinimoMs,
        int ComandosSql,
        string Huella,
        IReadOnlyList<BenchComando> ComandosUltimaEjecucion);

    // Entorno de una sola ejecucion: contexto, caches y servicios sin compartir.
    private sealed class BenchEntorno : IAsyncDisposable
    {
        private readonly MemoryCache _cache;

        public BenchEntorno(string runtimeConnection, Guid userId, RolUsuario rol, string ruta)
        {
            UserId = userId;
            Rol = rol;

            var http = new DefaultHttpContext();
            http.Request.Method = "GET";
            http.Request.Path = ruta;
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, rol.ToString())
                ], "bench"));

            Accessor = new HttpContextAccessor { HttpContext = http };
            Contador = new BenchSqlInterceptor();

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(runtimeConnection + ";Include Error Detail=true")
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(
                    new RlsDbCommandInterceptor(Accessor, new RlsContextSecret(RlsContextSecret)),
                    Contador)
                .Options;

            Db = new AppDbContext(options);
            _cache = new MemoryCache(new MemoryCacheOptions());
            var cacheService = new CacheService(_cache, NullLogger<CacheService>.Instance);
            var cachingOptions = Options.Create(new CachingOptions());

            Acceso = new UserAccessService(Db, cacheService, cachingOptions);
            Extractos = new ExtractosController(Db, new NoOpAlertaService(), NullLogger<ExtractosController>.Instance, Acceso)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
            var tiposCambio = new TiposCambioService(
                Db,
                cacheService,
                new StaticHttpClientFactory(new Uri("https://bench.invalid/")),
                NullLogger<TiposCambioService>.Instance,
                new PlainTextSecretProtector(),
                cachingOptions);
            Dashboard = new DashboardService(Db, cacheService, tiposCambio, cachingOptions);
            Revision = new RevisionService(Db, Acceso);
        }

        public Guid UserId { get; }

        public RolUsuario Rol { get; }

        public AppDbContext Db { get; }

        public HttpContextAccessor Accessor { get; }

        public BenchSqlInterceptor Contador { get; }

        public IUserAccessService Acceso { get; }

        public ExtractosController Extractos { get; }

        public DashboardService Dashboard { get; }

        public RevisionService Revision { get; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            _cache.Dispose();
        }
    }

    // Contador de comandos: registra SQL y duracion en los metodos *Executed*.
    private sealed class BenchSqlInterceptor : DbCommandInterceptor
    {
        private readonly List<BenchComando> _comandos = [];

        public IReadOnlyList<BenchComando> Comandos => _comandos;

        private void Registrar(DbCommand command, CommandExecutedEventData eventData) =>
            _comandos.Add(new BenchComando(command.CommandText, eventData.Duration));

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            Registrar(command, eventData);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Registrar(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
        {
            Registrar(command, eventData);
            return result;
        }

        public override ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            Registrar(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        {
            Registrar(command, eventData);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            Registrar(command, eventData);
            return ValueTask.FromResult(result);
        }
    }

    // Salida: consola siempre y, si estan definidas, ATLAS_BENCH_OUT y ATLAS_BENCH_SQL_OUT.
    private sealed class BenchEscritor : IDisposable
    {
        private readonly StreamWriter? _lineas;
        private readonly StreamWriter? _sql;

        public BenchEscritor()
        {
            var outPath = Environment.GetEnvironmentVariable("ATLAS_BENCH_OUT");
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".");
                _lineas = new StreamWriter(outPath, append: false);
            }

            var sqlPath = Environment.GetEnvironmentVariable("ATLAS_BENCH_SQL_OUT");
            if (!string.IsNullOrWhiteSpace(sqlPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sqlPath)) ?? ".");
                _sql = new StreamWriter(sqlPath, append: false);
            }
        }

        public bool TieneSql => _sql is not null;

        public void Linea(string texto)
        {
            Console.WriteLine(texto);
            if (_lineas is null)
            {
                return;
            }

            _lineas.WriteLine(texto);
            _lineas.Flush();
        }

        public void Sql(string texto)
        {
            if (_sql is null)
            {
                return;
            }

            _sql.WriteLine(texto);
            _sql.Flush();
        }

        public void Dispose()
        {
            _lineas?.Dispose();
            _sql?.Dispose();
        }
    }
}
