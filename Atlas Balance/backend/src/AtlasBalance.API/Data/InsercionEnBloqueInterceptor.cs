using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AtlasBalance.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using NpgsqlTypes;

namespace AtlasBalance.API.Data;

/// <summary>
/// EF envia un INSERT por fila y PostgreSQL recalcula los permisos RLS en cada
/// sentencia: importar 1.000 filas con dos columnas extra eran unas 7.000
/// sentencias y varios minutos. Este interceptor agrupa las altas masivas de
/// movimientos en un INSERT ... SELECT por tabla. Las policies siguen
/// comprobando cada fila.
///
/// Se registra DESPUES del interceptor de auditoria (para incluir sus filas) y
/// del de cache. Solo actua dentro de una transaccion ya abierta y si el
/// guardado contiene unicamente altas de estas entidades; el resto sigue igual.
/// </summary>
public sealed class InsercionEnBloqueInterceptor : SaveChangesInterceptor
{
    private const int MinimoFilas = 20;

    // Orden de insercion: el movimiento va antes que sus columnas extra (FK).
    private static readonly Type[] Entidades =
        [typeof(Extracto), typeof(ExtractoColumnaExtra), typeof(ImportacionLoteFila), typeof(Auditoria)];

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is AppDbContext db && db.Database.IsNpgsql() && db.Database.CurrentTransaction is not null)
        {
            var cambios = db.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .ToList();
            if (cambios.Count >= MinimoFilas &&
                cambios.All(e => e.State == EntityState.Added && Entidades.Contains(e.Metadata.ClrType)))
            {
                await InsertarAsync(db, cambios, cancellationToken);
            }
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static async Task InsertarAsync(AppDbContext db, List<EntityEntry> altas, CancellationToken cancellationToken)
    {
        // La ultima fila la inserta EF: asi SaveChanges devuelve mas de cero y el
        // interceptor de cache invalida como siempre.
        var enBloque = altas
            .OrderBy(e => Array.IndexOf(Entidades, e.Metadata.ClrType))
            .SkipLast(1)
            .GroupBy(e => e.Metadata)
            .ToList();
        foreach (var grupo in enBloque)
        {
            var tabla = StoreObjectIdentifier.Table(grupo.Key.GetTableName()!, grupo.Key.GetSchema());
            // Lo que genera la base de datos (xmin, secuencia de auditoria) no se envia.
            var columnas = grupo.Key.GetProperties()
                .Where(p => p.ValueGenerated == ValueGenerated.Never || p.IsPrimaryKey())
                .Select(p => (Propiedad: p, Nombre: p.GetColumnName(tabla)!, EsJson: p.GetColumnType().StartsWith("json", StringComparison.Ordinal)))
                .ToList();
            var lista = string.Join(", ", columnas.Select(c => $"\"{c.Nombre}\""));
            // Los nombres salen del modelo de EF; los valores van en un unico parametro.
            var sql = $"INSERT INTO \"{tabla.Name}\" ({lista}) SELECT {lista} FROM json_populate_recordset(NULL::\"{tabla.Name}\", @filas)";
            var filas = new NpgsqlParameter("filas", NpgsqlDbType.Json) { Value = Serializar(grupo, columnas) };
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql, [filas], cancellationToken);
            }
            catch (PostgresException ex)
            {
                // Mismo tipo que lanza EF: los llamantes distinguen los 409 por el indice violado.
                throw new DbUpdateException("No se pudieron insertar las filas en bloque.", ex);
            }

            foreach (var entrada in grupo)
            {
                entrada.State = EntityState.Detached;
            }
        }
    }

    private static string Serializar(
        IEnumerable<EntityEntry> filas,
        List<(IProperty Propiedad, string Nombre, bool EsJson)> columnas)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartArray();
            foreach (var fila in filas)
            {
                json.WriteStartObject();
                foreach (var (propiedad, nombre, esJson) in columnas)
                {
                    json.WritePropertyName(nombre);
                    switch (fila.Property(propiedad).CurrentValue)
                    {
                        case null: json.WriteNullValue(); break;
                        case string texto when esJson: json.WriteRawValue(texto); break;
                        case string texto: json.WriteStringValue(texto); break;
                        case bool valor: json.WriteBooleanValue(valor); break;
                        case int valor: json.WriteNumberValue(valor); break;
                        case decimal valor: json.WriteNumberValue(valor); break;
                        // Microsegundos truncados, como Npgsql: la firma de auditoria cubre la fecha.
                        case DateTime valor: json.WriteStringValue(valor.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffK", CultureInfo.InvariantCulture)); break;
                        case DateOnly valor: json.WriteStringValue(valor.ToString("O", CultureInfo.InvariantCulture)); break;
                        case Guid valor: json.WriteStringValue(valor); break;
                        case System.Net.IPAddress valor: json.WriteStringValue(valor.ToString()); break;
                        case var otro: throw new NotSupportedException($"Tipo sin soporte en la insercion en bloque: {otro.GetType()}");
                    }
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
