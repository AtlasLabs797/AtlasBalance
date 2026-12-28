using AtlasBalance.API.Services;
using FluentAssertions;
using Xunit;

namespace AtlasBalance.API.Tests;

// B-16: "hoy" no puede ser el dia UTC. Entre las 00:00 y la 01:00 (invierno) o
// las 02:00 (verano) de la zona operativa el dia UTC es el anterior: el corte
// de mes del dashboard, el vencimiento de plazos fijos y la renovacion
// razonarian sobre el dia equivocado.
//
// El reloj del proceso no se puede manipular en los tests, asi que se comprueba
// el cableado: cada ruta debe pedir la fecha operativa al helper
// (FechasOperativas) y no a DateTime.UtcNow.
public class FechasOperativasDiaOperativoTests
{
    [Theory]
    [InlineData("Services", "DashboardService.cs")]
    [InlineData("Jobs", "PlazoFijoVencimientoJob.cs")]
    [InlineData("Services", "PlazoFijoService.cs")]
    [InlineData("Controllers", "CuentasController.cs")]
    public void El_Dia_Operativo_Sale_De_FechasOperativas_Y_No_Del_Dia_Utc(string carpeta, string archivo)
    {
        var contenido = File.ReadAllText(TestSourceLocator.Find("AtlasBalance.API", carpeta, archivo));

        contenido.Should().NotContain("DateTime.UtcNow.Date");
        contenido.Should().Contain("FechasOperativas.HoyLocal()");
    }

    [Fact]
    public void La_Fecha_Operativa_Es_El_Dia_De_Europe_Madrid()
    {
        var zona = TimeZoneInfo.FindSystemTimeZoneById(FechasOperativas.ZonaHorariaId);
        var esperado = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zona);

        FechasOperativas.HoyLocal().Should().Be(DateOnly.FromDateTime(esperado));
    }
}
