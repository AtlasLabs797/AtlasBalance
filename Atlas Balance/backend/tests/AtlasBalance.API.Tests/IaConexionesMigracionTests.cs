using AtlasBalance.API.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// V-03.04: la migracion traslada las claves de IA de CONFIGURACION a
/// IA_CONEXIONES. Se prueba contra PostgreSQL real porque es SQL a mano y
/// perder aqui una clave o el modelo dejaria la IA sin configurar al actualizar.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class IaConexionesMigracionTests(PostgresFixture fixture)
{
    private const string Anterior = "20261226140000_AddIndiceNombreColumnaExtra";
    private const string Nueva = "20261227173612_AddIaConexionesYAnonimizacionToken";

    [Fact(Timeout = 180000)]
    public async Task Traslada_Claves_Borra_El_Origen_Y_Down_Las_Restaura()
    {
        var conexion = await CrearBaseAsync();
        await MigrarAsync(conexion, Anterior);
        await EjecutarAsync(conexion, """
            INSERT INTO "CONFIGURACION" (clave, valor, tipo, es_secreto) VALUES
                ('openrouter_api_key', 'enc:clave-openrouter', 'string', true),
                ('openai_api_key', 'enc:clave-openai', 'string', true),
                ('minimax_api_key', '', 'string', true),
                ('ai_provider', 'OPENAI', 'string', false),
                ('ai_model', 'gpt-4.1-mini', 'string', false),
                ('ai_enabled', 'true', 'bool', false)
            ON CONFLICT (clave) DO UPDATE SET valor = EXCLUDED.valor;
            """);

        await MigrarAsync(conexion, Nueva);

        (await LeerAsync(conexion, """
            SELECT proveedor || '|' || credencial_protegida || '|' || activa || '|' || COALESCE(modelo, '-')
            FROM "IA_CONEXIONES" ORDER BY proveedor
            """)).Should().Equal(
            "OPENAI|enc:clave-openai|true|gpt-4.1-mini",
            "OPENROUTER|enc:clave-openrouter|false|-");
        (await LeerAsync(conexion, """
            SELECT clave FROM "CONFIGURACION"
            WHERE clave IN ('openrouter_api_key', 'openai_api_key', 'minimax_api_key', 'ai_provider', 'ai_model', 'ai_enabled')
            """)).Should().Equal("ai_enabled");

        await MigrarAsync(conexion, Anterior);

        (await LeerAsync(conexion, """
            SELECT clave || '=' || valor FROM "CONFIGURACION"
            WHERE clave IN ('openrouter_api_key', 'openai_api_key', 'minimax_api_key', 'ai_provider', 'ai_model')
            ORDER BY clave COLLATE "C"
            """)).Should().Equal(
            "ai_model=gpt-4.1-mini",
            "ai_provider=OPENAI",
            "openai_api_key=enc:clave-openai",
            "openrouter_api_key=enc:clave-openrouter");
    }

    [Fact(Timeout = 180000)]
    public async Task Sin_Claves_No_Crea_Conexiones()
    {
        var conexion = await CrearBaseAsync();

        await MigrarAsync(conexion, Nueva);

        (await LeerAsync(conexion, """SELECT nombre FROM "IA_CONEXIONES" """)).Should().BeEmpty();
    }

    [Fact(Timeout = 180000)]
    public async Task Solo_Puede_Haber_Una_Conexion_Activa()
    {
        var conexion = await CrearBaseAsync();
        await MigrarAsync(conexion, Nueva);
        const string alta = """
            INSERT INTO "IA_CONEXIONES" (id, nombre, proveedor, credencial_protegida, estado, activa, modelos_json, fecha_creacion)
            VALUES (gen_random_uuid(), 'x', 'OPENAI', 'enc:x', 0, true, '[]', now())
            """;
        await EjecutarAsync(conexion, alta);

        var segunda = () => EjecutarAsync(conexion, alta);

        (await segunda.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    // Base propia: la del fixture la comparten otros tests que esperan la ultima version.
    private async Task<string> CrearBaseAsync()
    {
        var nombre = $"ia_{Guid.NewGuid():N}";
        await EjecutarAsync(fixture.ConnectionString, $"CREATE DATABASE {nombre}");
        return new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = nombre, Pooling = false }.ConnectionString;
    }

    private static async Task MigrarAsync(string conexion, string destino)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(conexion)
            .UseSnakeCaseNamingConvention()
            .Options);
        await db.GetService<IMigrator>().MigrateAsync(destino, TestContext.Current.CancellationToken);
    }

    private static async Task EjecutarAsync(string conexion, string sql)
    {
        await using var abierta = new NpgsqlConnection(conexion);
        await abierta.OpenAsync(TestContext.Current.CancellationToken);
        await using var comando = new NpgsqlCommand(sql, abierta);
        await comando.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<List<string>> LeerAsync(string conexion, string sql)
    {
        await using var abierta = new NpgsqlConnection(conexion);
        await abierta.OpenAsync(TestContext.Current.CancellationToken);
        await using var comando = new NpgsqlCommand(sql, abierta);
        await using var lector = await comando.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var filas = new List<string>();
        while (await lector.ReadAsync(TestContext.Current.CancellationToken))
        {
            filas.Add(lector.GetString(0));
        }

        return filas;
    }
}
