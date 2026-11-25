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
}
