using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using FluentAssertions;
using Xunit;

namespace AtlasBalance.API.Tests;

public class IaProveedoresBaseUrlTests
{
    [Theory]
    [InlineData("https://api.ejemplo.com/v1", "https://api.ejemplo.com/v1/")]
    [InlineData("https://api.ejemplo.com/v1/", "https://api.ejemplo.com/v1/")]
    [InlineData("https://api.ejemplo.com/v1/chat/completions", "https://api.ejemplo.com/v1/")]
    [InlineData("https://api.ejemplo.com/v1/models", "https://api.ejemplo.com/v1/")]
    [InlineData("https://api.ejemplo.com", "https://api.ejemplo.com/")]
    [InlineData("http://localhost:1234/v1", "http://localhost:1234/v1/")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("http://10.1.2.3/v1", "http://10.1.2.3/v1/")]
    [InlineData("http://172.16.0.5/v1", "http://172.16.0.5/v1/")]
    [InlineData("http://192.168.1.10:3000/v1", "http://192.168.1.10:3000/v1/")]
    public void ValidarBaseUrl_Acepta_Y_Normaliza(string entrada, string esperado)
    {
        IaProveedores.ValidarBaseUrl(entrada).Should().Be(esperado);
    }

    [Theory]
    [InlineData("http://ejemplo.com/v1")]          // http fuera de localhost/IP privada
    [InlineData("http://169.254.169.254/v1")]      // link-local
    [InlineData("https://169.254.169.254/v1")]     // link-local aunque sea https
    [InlineData("http://0.0.0.0:8080")]
    [InlineData("https://0.0.0.0:8080")]
    [InlineData("https://usuario:clave@api.ejemplo.com/v1")]
    [InlineData("https://api.ejemplo.com/v1?x=1")]
    [InlineData("https://api.ejemplo.com/v1#fragmento")]
    [InlineData("ftp://api.ejemplo.com/v1")]
    [InlineData("no-es-una-url")]
    [InlineData("")]
    public void ValidarBaseUrl_Rechaza(string entrada)
    {
        var act = () => IaProveedores.ValidarBaseUrl(entrada);

        act.Should().Throw<IaConfigurationException>();
    }

    [Fact]
    public void ValidarBaseUrl_Rechaza_Mas_De_512_Caracteres()
    {
        var larga = "https://api.ejemplo.com/" + new string('a', 512);

        var act = () => IaProveedores.ValidarBaseUrl(larga);

        act.Should().Throw<IaConfigurationException>();
    }

    [Fact]
    public void ValidarBaseUrl_Rechaza_Ipv6_De_Enlace_Local()
    {
        var act = () => IaProveedores.ValidarBaseUrl("http://[fe80::1]/v1");

        act.Should().Throw<IaConfigurationException>();
    }

    [Fact]
    public void Buscar_Normaliza_Mayusculas_Y_Devuelve_Null_Si_No_Existe()
    {
        IaProveedores.Buscar("openai")!.Id.Should().Be("OPENAI");
        IaProveedores.Buscar("CHATGPT")!.Protocolo.Should().Be(IaProtocolo.Responses);
        IaProveedores.Buscar("ANTHROPIC")!.Protocolo.Should().Be(IaProtocolo.AnthropicMessages);
        IaProveedores.Buscar("NO_EXISTE").Should().BeNull();
        IaProveedores.Buscar(null).Should().BeNull();
    }

    [Fact]
    public void Tabla_Asigna_Cliente_Y_Prefijo_De_Referencia()
    {
        IaProveedores.Buscar("OPENAI")!.HttpClientName.Should().Be("openai");
        IaProveedores.Buscar("CHATGPT")!.HttpClientName.Should().Be("openai");
        IaProveedores.Buscar("OPENROUTER")!.HttpClientName.Should().Be("openrouter");
        IaProveedores.Buscar("MINIMAX")!.HttpClientName.Should().Be("minimax");
        IaProveedores.Buscar("ANTHROPIC")!.HttpClientName.Should().Be("ia-generico");

        IaProveedores.Buscar("OPENAI")!.PrefijoReferencia.Should().Be("openai");
        IaProveedores.Buscar("ANTHROPIC")!.PrefijoReferencia.Should().Be("anthropic");
        IaProveedores.Buscar("GOOGLE")!.PrefijoReferencia.Should().Be("google");
        IaProveedores.Buscar("MISTRAL")!.PrefijoReferencia.Should().Be("mistralai");
        IaProveedores.Buscar("DEEPSEEK")!.PrefijoReferencia.Should().Be("deepseek");
        IaProveedores.Buscar("XAI")!.PrefijoReferencia.Should().Be("x-ai");
        IaProveedores.Buscar("MINIMAX")!.PrefijoReferencia.Should().Be("minimax");
        IaProveedores.Buscar("GROQ")!.PrefijoReferencia.Should().BeNull();
        IaProveedores.Buscar("PERSONALIZADO")!.PrefijoReferencia.Should().BeNull();
    }

    [Fact]
    public void CrearUri_Usa_Ruta_Relativa_En_Clientes_Con_Nombre_Y_Absoluta_En_El_Generico()
    {
        var openai = IaProveedores.Buscar("OPENAI")!;
        var anthropic = IaProveedores.Buscar("ANTHROPIC")!;
        var personalizado = IaProveedores.Buscar("PERSONALIZADO")!;

        IaProveedores.CrearUri(openai, null, "chat/completions").IsAbsoluteUri.Should().BeFalse();
        IaProveedores.CrearUri(anthropic, null, "messages").ToString()
            .Should().Be("https://api.anthropic.com/v1/messages");
        IaProveedores.CrearUri(personalizado, "https://mia.local/v1/", "models").ToString()
            .Should().Be("https://mia.local/v1/models");
    }
}
