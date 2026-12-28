using AtlasBalance.API.Logging;
using FluentAssertions;
using Xunit;

namespace AtlasBalance.API.Tests.Logging;

public sealed class LogScrubberTests
{
    [Fact]
    public void Scrub_Should_ReturnNull_When_Null()
    {
        LogScrubber.Scrub(null).Should().BeNull();
    }

    [Fact]
    public void Scrub_Should_ReturnEmpty_When_Empty()
    {
        LogScrubber.Scrub(string.Empty).Should().Be(string.Empty);
    }

    [Fact]
    public void Scrub_Should_Strip_CrLf()
    {
        var input = "Mozilla/5.0\r\n2026-01-01 FAKE LOG ENTRY\r\n";
        var output = LogScrubber.Scrub(input);

        output.Should().NotContain("\r");
        output.Should().NotContain("\n");
        output.Should().Be("Mozilla/5.0 2026-01-01 FAKE LOG ENTRY ");
    }

    [Fact]
    public void Scrub_Should_Keep_Unicode_Line_Separators_Out_Of_Logs()
    {
        LogScrubber.Scrub("uno\u0085dos\u2028tres\u2029cuatro").Should().Be("uno dos tres cuatro");
    }

    [Fact]
    public void Scrub_Should_Strip_Tabs()
    {
        var input = "col1\tcol2\tcol3";
        LogScrubber.Scrub(input).Should().Be("col1 col2 col3");
    }

    [Fact]
    public void Scrub_Should_Truncate_At_256()
    {
        var input = new string('a', 500);
        var output = LogScrubber.Scrub(input);

        output.Should().NotBeNull();
        output!.Length.Should().Be(256);
    }

    [Fact]
    public void Scrub_Should_Neutralize_Control_Chars()
    {
        // ESC (secuencia de color ANSI) y NUL: sin neutralizar podrian falsear
        // el render de la consola o colar un terminador en el fichero de log.
        LogScrubber.Scrub("a\u001b[31mb\0c").Should().Be("a [31mb c");
    }

    [Fact]
    public void Scrub_Should_Keep_Clean_Ascii_Intact()
    {
        var input = "192.168.1.42 - GET /api/usuarios";
        LogScrubber.Scrub(input).Should().Be(input);
    }

    [Fact]
    public void RedactPii_Should_ReturnNull_When_Null()
    {
        LogScrubber.RedactPii(null).Should().BeNull();
    }

    [Fact]
    public void RedactPii_Should_ReturnEmpty_When_Empty()
    {
        LogScrubber.RedactPii(string.Empty).Should().Be(string.Empty);
    }

    [Fact]
    public void RedactPii_Should_Mask_Simple_Email()
    {
        LogScrubber.RedactPii("usuario@dominio.com").Should().Be("u***@dominio.com");
    }

    [Fact]
    public void RedactPii_Should_Mask_Email_Inside_Longer_Phrase()
    {
        var input = "Fallo al enviar email de prueba SMTP a usuario@dominio.com";
        var output = LogScrubber.RedactPii(input);

        output.Should().NotContain("usuario@dominio.com");
        output.Should().Be("Fallo al enviar email de prueba SMTP a u***@dominio.com");
    }

    [Fact]
    public void RedactPii_Should_Mask_Spanish_Iban_Without_Spaces()
    {
        LogScrubber.RedactPii("ES9121000418450200051332").Should().Be("ES****[IBAN redactado]");
    }

    [Fact]
    public void RedactPii_Should_Mask_Spanish_Iban_With_Spaces()
    {
        LogScrubber.RedactPii("ES91 2100 0418 4502 0005 1332").Should().Be("ES****[IBAN redactado]");
    }

    [Fact]
    public void RedactPii_Should_Keep_Text_Without_Pii_Intact()
    {
        var input = "192.168.1.42 - GET /api/usuarios";
        LogScrubber.RedactPii(input).Should().Be(input);
    }

    [Fact]
    public void RedactPii_Should_Mask_Email_And_Iban_In_The_Same_Text()
    {
        var input = "Error al enviar a usuario@dominio.com desde ES9121000418450200051332";

        var output = LogScrubber.RedactPii(input);

        output.Should().NotContain("usuario@dominio.com");
        output.Should().NotContain("ES9121000418450200051332");
        output.Should().Contain("u***@dominio.com");
        output.Should().Contain("ES****[IBAN redactado]");
    }

    [Fact]
    public void RedactPii_Should_Truncate_At_256_By_Default()
    {
        var output = LogScrubber.RedactPii(new string('a', 500));

        output.Should().NotBeNull();
        output!.Length.Should().Be(256);
    }

    [Fact]
    public void RedactPii_Should_Neutralize_Line_Endings_And_Control_Chars()
    {
        var output = LogScrubber.RedactPii("linea1\r\nlinea2\u001b[31m");

        output.Should().NotBeNull();
        output.Should().NotContain("\r");
        output.Should().NotContain("\n");
        output.Should().NotContain("\u001b");
    }

    [Fact]
    public void RedactPii_Should_Neutralize_Without_Truncating_At_256()
    {
        var output = LogScrubber.RedactPii(new string('a', 500) + "\n", 4000);

        output.Should().NotBeNull();
        output!.Length.Should().Be(501, "RedactPii respeta su propio maxLength, no el tope de 256 de Scrub");
        output.Should().NotContain("\n");
    }

    [Fact]
    public void RedactPii_Should_Respect_Custom_MaxLength()
    {
        var output = LogScrubber.RedactPii(new string('a', 500), 4000);

        output.Should().NotBeNull();
        output!.Length.Should().Be(500, "con tope propio no se recorta a 256");
    }

    // V-03.04: las credenciales y los parametros OAuth no pueden llegar al log.
    [Theory]
    [InlineData("Authorization: Bearer abc.def-ghi_jkl", "abc.def-ghi_jkl")]
    [InlineData("clave sk-proj-ABCDEFGHIJKLMNOP", "sk-proj-ABCDEFGHIJKLMNOP")]
    [InlineData("clave sk-ant-api03-ABCDEFGHIJKLMNOP", "sk-ant-api03-ABCDEFGHIJKLMNOP")]
    [InlineData("clave AIzaSyABCDEFGHIJKLMNOP", "AIzaSyABCDEFGHIJKLMNOP")]
    [InlineData("clave gsk_ABCDEFGHIJKLMNOP", "gsk_ABCDEFGHIJKLMNOP")]
    [InlineData("clave xai-ABCDEFGHIJKLMNOP", "xai-ABCDEFGHIJKLMNOP")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.firma", "eyJhbGciOiJIUzI1NiJ9")]
    public void Scrub_Should_Redact_Credentials(string entrada, string noDebeAparecer)
    {
        var output = LogScrubber.Scrub(entrada);

        output.Should().NotBeNull();
        output!.Should().NotContain(noDebeAparecer);
        output.Should().Contain("[REDACTED]");
    }

    [Theory]
    [InlineData("code=abc123")]
    [InlineData("state=xyz789")]
    [InlineData("id_token_hint=abc123")]
    [InlineData("access_token=abc123")]
    [InlineData("refresh_token=abc123")]
    public void Scrub_Should_Redact_Url_OAuth_Parameters(string parametro)
    {
        var output = LogScrubber.Scrub("http://127.0.0.1:1455/auth/callback?" + parametro + "&otro=1");

        output.Should().NotBeNull();
        output!.Should().NotContain(parametro.Split('=')[1]);
        output.Should().Contain("[REDACTED]");
        output.Should().Contain("otro=1");
    }

    [Fact]
    public void Scrub_Should_Not_Redact_Clean_Text()
    {
        LogScrubber.Scrub("GET /api/usuarios?pagina=2").Should().Be("GET /api/usuarios?pagina=2");
    }
}
