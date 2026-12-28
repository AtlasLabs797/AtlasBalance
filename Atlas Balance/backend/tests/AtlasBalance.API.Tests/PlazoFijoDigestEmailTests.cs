using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Xunit;

namespace AtlasBalance.API.Tests;

// El digest de PlazoFijoService agrupa varios plazos en un solo correo y llega
// con Guid.Empty y DateOnly.MinValue: no hay una cuenta ni una fecha unicas. El
// correo no puede ensenar "Vencimiento: 01/01/0001" ni enlazar a una ficha que
// no existe.
public sealed class PlazoFijoDigestEmailTests
{
    private const string AppBaseUrl = "https://atlas.test";

    [Fact]
    public void El_Digest_No_Debe_Mostrar_Fecha_Ni_Enlace_A_Una_Cuenta_Inexistente()
    {
        var html = EmailService.BuildPlazoFijoVencimientoHtml(
            "Titular Digest",
            "Digest: Plazo A (vence 25/04/2026); Plazo B (vence 01/05/2026)",
            Guid.Empty,
            DateOnly.MinValue,
            EstadoPlazoFijo.PROXIMO_VENCER,
            AppBaseUrl);

        html.Should().NotContain("Vencimiento:");
        html.Should().NotContain(DateOnly.MinValue.ToString("dd/MM/yyyy"));
        html.Should().NotContain(Guid.Empty.ToString());
        html.Should().Contain($"href=\"{AppBaseUrl}/cuentas\"");
        html.Should().Contain(">Ver cuentas</a>");
        html.Should().NotContain("Abrir cuenta");
    }

    [Fact]
    public void El_Aviso_Individual_Mantiene_Fecha_Y_Enlace_A_La_Cuenta()
    {
        var cuentaId = Guid.NewGuid();
        var fechaVencimiento = new DateOnly(2026, 4, 25);

        var html = EmailService.BuildPlazoFijoVencimientoHtml(
            "Titular",
            "Plazo A",
            cuentaId,
            fechaVencimiento,
            EstadoPlazoFijo.VENCIDO,
            AppBaseUrl);

        html.Should().Contain("Vencimiento:");
        html.Should().Contain(fechaVencimiento.ToString("dd/MM/yyyy"));
        html.Should().Contain($"href=\"{AppBaseUrl}/cuentas/{cuentaId}\"");
        html.Should().Contain(">Abrir cuenta</a>");
        html.Should().Contain("Plazo fijo vencido");
    }
}
