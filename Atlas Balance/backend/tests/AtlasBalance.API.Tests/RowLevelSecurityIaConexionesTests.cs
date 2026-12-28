using FluentAssertions;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

// V-03.04: IA_CONEXIONES guarda credenciales y es general para toda la app. Un
// usuario normal la lee y la actualiza (el chat marca su estado), pero no la
// crea ni la borra; una integracion no ve nada; el sistema y el admin, todo.
public sealed partial class RowLevelSecurityTests
{
    [Fact(Timeout = 180000)]
    public async Task IaConexiones_Un_Usuario_Ve_Y_Actualiza_Pero_No_Inserta_Ni_Borra()
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);
        var (usuarioA, _) = await SeedManagerAsync(runtimeConnection, importar: false, conciliar: false);
        Guid abierta = Guid.NewGuid(), chatGpt = Guid.NewGuid(), sobrante = Guid.NewGuid();
        await using var connection = await OpenSystemAsync(runtimeConnection);
        await InsertarConexionIaAsync(connection, abierta, "OPENROUTER");
        await InsertarConexionIaAsync(connection, chatGpt, "CHATGPT");
        await InsertarConexionIaAsync(connection, sobrante, "OPENAI");

        // Sistema: lo ve todo.
        (await CountByIdsAsync(connection, "IA_CONEXIONES", abierta, chatGpt, sobrante)).Should().Be(3);

        await SetRlsContextAsync(connection, "user", usuarioA, null, isAdmin: false, isSystem: false, "data");
        (await CountByIdsAsync(connection, "IA_CONEXIONES", abierta, chatGpt, sobrante)).Should().Be(3);
        (await UpdateByIdAsync(connection, "IA_CONEXIONES", chatGpt, "ultimo_error = 'x'")).Should().Be(1);
        (await DeleteByIdAsync(connection, "IA_CONEXIONES", sobrante)).Should().Be(0);
        var alta = () => InsertarConexionIaAsync(connection, Guid.NewGuid(), "OPENAI");
        (await alta.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        // Admin: ve y borra.
        await SetRlsContextAsync(connection, "user", Guid.NewGuid(), null, isAdmin: true, isSystem: false, "data");
        (await CountByIdsAsync(connection, "IA_CONEXIONES", abierta, chatGpt, sobrante)).Should().Be(3);
        (await DeleteByIdAsync(connection, "IA_CONEXIONES", sobrante)).Should().Be(1);

        await SetRlsContextAsync(connection, "integration", null, Guid.NewGuid(), isAdmin: false, isSystem: false, "integration");
        (await CountByIdsAsync(connection, "IA_CONEXIONES", abierta, chatGpt)).Should().Be(0);

        // Down con el rol propietario, sin superusuario: FORCE RLS no puede dejarlo a cero filas.
        await MigrateAsync(migrationConnection, "20261226140000_AddIndiceNombreColumnaExtra");
        try
        {
            await using var propietario = new NpgsqlConnection(migrationConnection);
            await propietario.OpenAsync(TestContext.Current.CancellationToken);
            (await ExecuteScalarAsync<string>(propietario, """SELECT valor FROM "CONFIGURACION" WHERE clave = 'openrouter_api_key'""")).Should().Be("enc:x");
        }
        finally
        {
            await MigrateAsync(migrationConnection);
        }
    }

    private static Task<int> InsertarConexionIaAsync(NpgsqlConnection connection, Guid id, string proveedor) =>
        ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO "IA_CONEXIONES"
                (id, nombre, proveedor, credencial_protegida, estado, activa, modelos_json, fecha_creacion)
            VALUES (@id, 'x', @proveedor, 'enc:x', 0, false, '[]', now())
            """,
            command =>
            {
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("proveedor", proveedor);
            });
}
